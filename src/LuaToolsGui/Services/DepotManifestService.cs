using System.IO;
using System.IO.Compression;
using LuaToolsGui.Services.Downloads;

namespace LuaToolsGui.Services;

/// <summary>
/// Fetches one depot's raw <c>.manifest</c> from the API and installs it into Steam's depotcache.
/// Shared by the Depots page download path and the post-install installability check so both validate
/// and install manifests the same way.
/// </summary>
public interface IManifestFetcher
{
    /// <summary>Whether missing manifests can be fetched (signed in to lua.tools).</summary>
    bool CanFetch { get; }

    /// <summary>True when Steam's depotcache already has a valid copy of this depot/manifest.</summary>
    bool IsCached(long depotId, string manifestId);

    /// <summary>Ensure the manifest is in depotcache, fetching it if needed. Returns its path.</summary>
    Task<string> EnsureManifestAsync(long depotId, string manifestId,
        IProgress<DownloadProgress>? progress, CancellationToken ct);
}

public class DepotManifestService(
    LuaToolsApiClient api, LuaInstaller installer, DepotDownloaderService depotTool) : IManifestFetcher
{
    public bool CanFetch => depotTool.CanFetchManifests;

    public bool IsCached(long depotId, string manifestId) =>
        depotTool.ResolveManifestPath(depotId, manifestId) is not null;

    /// <summary>
    /// The depotcache path for a depot's manifest, fetching it from the API and installing it there if
    /// it's missing. Never returns null — it throws with a user-facing reason instead.
    /// </summary>
    public async Task<string> EnsureManifestAsync(
        long depotId, string manifestId, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        // Already on disk (a previous run, a pinned install, or Steam's own copy): no request at all.
        // ResolveManifestPath only accepts a file that actually parses as this depot's manifest.
        if (depotTool.ResolveManifestPath(depotId, manifestId) is { } have) return have;

        // Nothing usable — but something may still be sitting there under the right name. It has to go
        // before the fetch, or InstallManifestFile will skip the copy and hand the bad file straight back.
        depotTool.DiscardCachedManifest(depotId, manifestId);

        if (!depotTool.CanFetchManifests)
            throw new DownloadAbortedException(Resources.Strings.Depot_Err_SignIn);

        DownloadedFile staged;
        try
        {
            staged = await api.DownloadDepotManifestAsync(depotId, manifestId, progress, ct);
        }
        catch (AuthException)
        {
            // Signed out between opening the picker and the download starting.
            throw new DownloadAbortedException(Resources.Strings.Depot_Err_SignIn);
        }

        // The API is expected to serve raw manifest bytes, but has been observed returning them inside
        // a ZIP (a single entry named "z"). Sniff rather than assume, exactly as InstallManifest does for
        // lua/zip: writing the wrapper into depotcache yields a file SteamKit rejects with
        // "Unrecognized magic value 4034B50" (0x04034B50 being the PK header), and it is sticky once
        // written because InstallManifestFile skips an existing destination.
        string unzipDir = Path.Combine(Path.GetDirectoryName(staged.FilePath)!, "mf_" + Guid.NewGuid().ToString("N"));
        try
        {
            string manifestFile = staged.FilePath;
            if (FileSniff.IsZip(staged.FilePath))
            {
                Directory.CreateDirectory(unzipDir);
                using var archive = ZipFile.OpenRead(staged.FilePath);
                var entry = archive.Entries.FirstOrDefault(e => !string.IsNullOrEmpty(e.Name))
                    ?? throw new DownloadAbortedException(Resources.Strings.Depot_Err_NoManifest);

                // InstallManifestFile names the destination after this file, so it must already carry
                // the <depot>_<manifest>.manifest name; the entry inside the zip is just called "z".
                manifestFile = Path.Combine(unzipDir, $"{depotId}_{manifestId}.manifest");
                entry.ExtractToFile(manifestFile, overwrite: true);
            }

            // Check BEFORE writing. A bad file that reaches depotcache is sticky, so every later run
            // resolves it locally and fails identically with no way back short of deleting it by hand.
            if (!FileSniff.IsSteamManifest(manifestFile))
                throw new DownloadAbortedException(Resources.Strings.Depot_Err_NoManifest);

            // Reuse the same depotcache write that manifest installs already use: it keeps the
            // <depot>_<manifest>.manifest name, skips an identical existing file and stamps the mtime.
            var result = installer.InstallManifestFile(manifestFile);
            if (result.AnyFailed)
                throw new DownloadAbortedException(result.Error ?? Resources.Strings.Depot_Err_NoManifest);
        }
        finally
        {
            FileSniff.DeleteStaged(staged.FilePath);
            try { if (Directory.Exists(unzipDir)) Directory.Delete(unzipDir, recursive: true); } catch { }
        }

        if (depotTool.ResolveManifestPath(depotId, manifestId) is { } installed) return installed;

        // The file landed but doesn't declare the depot/gid its name claims. Remove it so it can't
        // shadow a later retry, then report the same clean "couldn't get this manifest" error.
        depotTool.DiscardCachedManifest(depotId, manifestId);
        throw new DownloadAbortedException(Resources.Strings.Depot_Err_NoManifest);
    }
}
