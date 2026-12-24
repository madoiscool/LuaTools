using System.IO;
using LuaToolsGui.Services.Downloads;

namespace LuaToolsGui.Services;

/// <summary>One depot the post-install check will pin and make sure Steam has a manifest for.</summary>
public record DepotPlan(long DepotId, string ManifestId, long? Size, string? ExistingPin);

/// <summary>One depot whose manifest could not be fetched or installed.</summary>
public record ManifestFetchFailure(long DepotId, string Reason);

/// <summary>Outcome of making a freshly-installed lua installable in Steam.</summary>
public record InstallabilityResult(
    int ManifestsInstalled,
    int ManifestsAlreadyPresent,
    int PinsUpdated,
    IReadOnlyList<ManifestFetchFailure> Failed,
    IReadOnlyList<long> Unresolved,
    IReadOnlyList<long> Skipped,
    bool NeedsSignIn,
    string? Error,
    bool ParseFailed = false)
{
    public bool Ok => Error is null && !ParseFailed && !NeedsSignIn && Failed.Count == 0 && Unresolved.Count == 0;
}

/// <summary>
/// Pure planning half of <see cref="LuaInstallabilityService"/>: decide which depots need a manifest,
/// which manifest id to pin, and which depots are irrelevant on this machine. Kept separate so the
/// rules can be tested without touching Steam or the network.
/// </summary>
public static class InstallabilityPlanner
{
    public static (List<DepotPlan> Plans, List<long> Unresolved, List<long> Skipped) Build(
        LuaContents parsed, long appId, IReadOnlyDictionary<long, ContentDepot> depots,
        bool preferPublic, string? steamLanguage)
    {
        var plans = new List<DepotPlan>();
        var unresolved = new List<long>();
        var skipped = new List<long>();

        foreach (var entry in parsed.Entries)
        {
            if (entry.Id == appId) continue; // the app id itself is not a depot
            bool hasPin = entry.ManifestId is not null || entry.CommentedManifestId is not null;
            if (!entry.HasKey && !hasPin) continue; // bare DLC entitlement, not a content depot

            depots.TryGetValue(entry.Id, out var depot);
            string? existingPin = entry.ManifestId ?? entry.CommentedManifestId;
            string? publicPin = depot?.PublicManifestId;
            string? manifestId = preferPublic ? (publicPin ?? existingPin) : (existingPin ?? publicPin);
            if (manifestId is null)
            {
                unresolved.Add(entry.Id);
                continue;
            }

            if (!IsNeededOnThisMachine(depot, steamLanguage))
            {
                skipped.Add(entry.Id);
                continue;
            }

            long? size = manifestId == existingPin && entry.SizeOnDisk is > 0 ? entry.SizeOnDisk
                       : depot is { Size: > 0 } ? depot.Size
                       : entry.SizeOnDisk;
            plans.Add(new DepotPlan(entry.Id, manifestId, size, existingPin));
        }

        return (plans, unresolved, skipped);
    }

    /// <summary>
    /// A depot is needed when it targets Windows (or declares no OS) and either has no language or
    /// matches the Steam client's language. Unknown depot info is included: better to fetch a manifest
    /// we might not need than to leave a required depot unpinned.
    /// </summary>
    public static bool IsNeededOnThisMachine(ContentDepot? depot, string? steamLanguage)
    {
        if (depot is null) return true;

        if (!string.IsNullOrWhiteSpace(depot.Os) &&
            !depot.Os.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(o => o.Equals("windows", StringComparison.OrdinalIgnoreCase)))
            return false;

        if (!string.IsNullOrWhiteSpace(depot.Language) &&
            !string.IsNullOrWhiteSpace(steamLanguage) &&
            !depot.Language.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(l => l.Equals(steamLanguage, StringComparison.OrdinalIgnoreCase)))
            return false;

        return true;
    }
}

/// <summary>
/// Makes a lua installed by the app actually installable in Steam. Steam cannot fetch manifests for an
/// app the user doesn't own, so a lua whose <c>setManifestid</c> pins are missing/commented out (or
/// whose manifests aren't in depotcache) fails with "NO INTERNET CONNECTION". After every lua install
/// this resolves each content depot's manifest id (the lua's pin, or the latest public manifest from
/// steamcmd), fetches the manifest through the API, installs it into depotcache, and writes an ACTIVE
/// pin into the installed lua.
/// </summary>
public class LuaInstallabilityService(SteamDepotInfo depotInfo, IManifestFetcher manifests, LuaVault vault)
{
    public async Task<InstallabilityResult> EnsureInstallableAsync(
        long appId, string installedLuaPath, bool preferPublic,
        IProgress<string>? progress = null, CancellationToken ct = default, string? steamLanguage = null)
    {
        ct.ThrowIfCancellationRequested();
        string oldText;
        try { oldText = File.ReadAllText(installedLuaPath); }
        catch (Exception ex) { return Empty(error: ex.Message); }

        var parsed = LuaFileParser.ParseText(oldText, appId);
        if (parsed is null) return Empty(parseFailed: true);

        // A DLC unlock lua (bare addappid only) has no content depots to pin or fetch.
        bool hasContentDepots = parsed.Entries.Any(e => e.Id != appId &&
            (e.HasKey || e.ManifestId is not null || e.CommentedManifestId is not null));
        if (!hasContentDepots) return Empty();

        var depots = await ResolveDepotsAsync(appId, parsed, ct);
        var (plans, unresolved, skipped) = InstallabilityPlanner.Build(
            parsed, appId, depots, preferPublic, steamLanguage ?? SteamService.SteamLanguage);

        int installed = 0, already = 0;
        var failed = new List<ManifestFetchFailure>();
        bool needsSignIn = false;

        if (plans.Count > 0)
        {
            bool canFetch = manifests.CanFetch;
            for (int i = 0; i < plans.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var plan = plans[i];
                progress?.Report(string.Format(Resources.Strings.Add_Status_FetchingManifests, i + 1, plans.Count));

                if (manifests.IsCached(plan.DepotId, plan.ManifestId))
                {
                    already++;
                    continue;
                }
                if (!canFetch)
                {
                    needsSignIn = true;
                    continue;
                }

                try
                {
                    await manifests.EnsureManifestAsync(plan.DepotId, plan.ManifestId, null, ct);
                    installed++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (ex is AuthException ||
                        (ex is DownloadAbortedException && ex.Message == Resources.Strings.Depot_Err_SignIn))
                    {
                        needsSignIn = true;
                        break;
                    }
                    failed.Add(new ManifestFetchFailure(plan.DepotId, ex.Message));
                }
            }
        }

        string newText = oldText;
        int pinsUpdated = 0;
        foreach (var plan in plans)
        {
            string updated = LuaEditor.EnsurePin(newText, plan.DepotId, plan.ManifestId, plan.Size);
            if (updated != newText)
            {
                newText = updated;
                pinsUpdated++;
            }
        }

        string? error = null;
        if (newText != oldText)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string oldHash = LuaVault.HashFile(installedLuaPath);
                string tmp = installedLuaPath + ".tmp";
                File.WriteAllText(tmp, newText);
                File.Move(tmp, installedLuaPath, overwrite: true);
                RefreshVault(appId, oldHash, newText);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                try { File.Delete(installedLuaPath + ".tmp"); } catch { /* best effort */ }
            }
        }

        return new InstallabilityResult(installed, already, pinsUpdated, failed, unresolved, skipped, needsSignIn, error);
    }

    private static InstallabilityResult Empty(string? error = null, bool parseFailed = false) =>
        new(0, 0, 0, [], [], [], false, error, parseFailed);

    /// <summary>
    /// Resolve the app's depots, including shared redistributables (whose manifest id lives under the
    /// owning app) and any depot that only appears under a DLC app declared in the lua.
    /// </summary>
    private async Task<IReadOnlyDictionary<long, ContentDepot>> ResolveDepotsAsync(
        long appId, LuaContents parsed, CancellationToken ct)
    {
        var map = new Dictionary<long, ContentDepot>();
        var appInfo = await depotInfo.GetAsync(appId, ct);
        if (appInfo is not null)
            foreach (var d in appInfo.Depots) map[d.Id] = d;

        var ownerCache = new Dictionary<long, AppDepotInfo?>();
        var dlcCache = new Dictionary<long, AppDepotInfo?>();
        var bareDlcIds = parsed.Entries
            .Where(e => !e.HasKey && e.Id != appId)
            .Select(e => e.Id)
            .Distinct()
            .ToList();

        async Task<ContentDepot> ResolveSharedAsync(ContentDepot d)
        {
            if (d.FromAppId is not { } owner) return d;
            if (!ownerCache.TryGetValue(owner, out var ownerInfo))
            {
                ownerInfo = await depotInfo.GetAsync(owner, ct);
                ownerCache[owner] = ownerInfo;
            }
            var owned = ownerInfo?.Depots.FirstOrDefault(x => x.Id == d.Id);
            if (owned is null) return d;
            return new ContentDepot(d.Id, owned.Size, d.DlcAppId, d.IsShared, owned.Os, owned.Language,
                owned.PublicManifestId)
            {
                FromAppId = d.FromAppId,
            };
        }

        var neededIds = parsed.Entries
            .Where(e => e.Id != appId && (e.HasKey || e.ManifestId is not null || e.CommentedManifestId is not null))
            .Select(e => e.Id)
            .Distinct()
            .ToList();

        foreach (long id in neededIds)
        {
            ct.ThrowIfCancellationRequested();
            if (map.TryGetValue(id, out var d))
            {
                map[id] = await ResolveSharedAsync(d);
                continue;
            }

            // Not in the base app's depot list: try the DLC apps the lua declares.
            foreach (long dlcId in bareDlcIds)
            {
                if (!dlcCache.TryGetValue(dlcId, out var dlcInfo))
                {
                    dlcInfo = await depotInfo.GetAsync(dlcId, ct);
                    dlcCache[dlcId] = dlcInfo;
                }
                if (dlcInfo?.Depots.FirstOrDefault(x => x.Id == id) is { } dd)
                {
                    map[id] = await ResolveSharedAsync(dd);
                    break;
                }
            }
        }

        return map;
    }

    /// <summary>
    /// Keep the vault in step with the rewritten live lua. A build variant is updated in place (so the
    /// build keeps its identity); a plain lua re-points the Default slot via the normal live sync.
    /// </summary>
    private void RefreshVault(long appId, string oldHash, string newText)
    {
        try
        {
            var variant = vault.GetVariants(appId).FirstOrDefault(v => v.Hash == oldHash);
            if (variant is { Kind: LuaVariantKind.Build })
                vault.UpdateVariant(appId, oldHash, newText);
            else
                vault.SyncDefaultFromLive(appId);
        }
        catch { /* the vault is a convenience. A hiccup here must never fail an install */ }
    }
}
