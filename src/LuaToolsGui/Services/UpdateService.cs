using Velopack;
using Velopack.Sources;

namespace LuaToolsGui.Services;

/// <summary>What one update check ended in.</summary>
public enum UpdateCheckResult
{
    /// <summary>Not a Velopack install (`dotnet run`, an unpacked zip): it cannot update itself.</summary>
    NotInstalled,
    UpToDate,
    /// <summary>An update is downloaded and staged, ready to apply.</summary>
    Ready,
    /// <summary>Every repo was unreachable or the download failed.</summary>
    Failed,
}

/// <summary>
/// Silent background auto-update via Velopack + GitHub Releases. Checks on launch,
/// downloads the (delta) update in the background, and stages it to apply on next exit.
/// <para>
/// Resilience is two-layered: (1) <see cref="ProxiedFileDownloader"/> routes each repo's feed + package
/// downloads through GitHub mirrors for blocked/throttled regions (e.g. China); (2) it tries each repo in
/// <see cref="AppConfig.GithubReleasesRepos"/> in order, so if the PRIMARY repo is gone entirely
/// (banned / DMCA'd / account removed. Something the mirrors can't fix) it falls through to a backup repo.
/// </para>
/// </summary>
public class UpdateService
{
    // One UpdateManager per configured repo, in priority order (primary first). All share the proxied
    // downloader so every repo is also mirror-resilient.
    private readonly UpdateManager[] _managers =
        AppConfig.GithubReleasesRepos
            .Select(repo => new UpdateManager(
                new GithubSource(repo, accessToken: null, prerelease: false,
                    downloader: new ProxiedFileDownloader())))
            .ToArray();

    // The manager whose repo actually produced the staged update. Apply against this same one.
    private UpdateManager? _stagedMgr;
    private UpdateInfo? _staged;

    // The check currently running, if any. Startup's check and a Settings button press can overlap, and
    // two DownloadUpdatesAsync calls at once would fight over Velopack's lock, so a second caller just
    // awaits the first one's result.
    private Task<UpdateCheckResult>? _inFlight;
    private readonly object _gate = new();

    /// <summary>True once an update is downloaded and waiting to be applied.</summary>
    public bool HasStagedUpdate => _staged is not null;

    /// <summary>The running version, or null for an un-installed (dev) build.</summary>
    public string? CurrentVersion => _managers.Length > 0 ? _managers[0].CurrentVersion?.ToString() : null;

    /// <summary>The version that is downloaded and waiting, or null if nothing is staged.</summary>
    public string? StagedVersion => _staged?.TargetFullRelease.Version.ToString();

    /// <summary>Check for, download, and stage an update. Tries each repo in order until one yields a
    /// usable update; the first success wins. Concurrent calls share one check.</summary>
    public Task<UpdateCheckResult> CheckAndStageAsync()
    {
        lock (_gate)
        {
            if (_inFlight is { IsCompleted: false }) return _inFlight;
            return _inFlight = RunCheckAsync();
        }
    }

    private async Task<UpdateCheckResult> RunCheckAsync()
    {
        // IsInstalled is a property of the Velopack install, not the repo, so any manager answers it.
        if (_managers.Length == 0 || !_managers[0].IsInstalled) return UpdateCheckResult.NotInstalled;
        if (_staged is not null) return UpdateCheckResult.Ready; // already downloaded; don't do it twice

        foreach (var mgr in _managers)
        {
            try
            {
                var info = await mgr.CheckForUpdatesAsync();
                // A reachable repo returning null means we're already up to date. STOP. Don't fall
                // through to a backup (it may lag behind the primary and would offer no/older update).
                // Backups exist for an UNreachable primary, which surfaces as an exception below.
                if (info is null) return UpdateCheckResult.UpToDate;

                await mgr.DownloadUpdatesAsync(info);
                _stagedMgr = mgr;
                _staged = info;
                return UpdateCheckResult.Ready;
            }
            catch
            {
                // This repo is unreachable/gone (or a download failed). Fall through to the next backup.
            }
        }
        // Every repo failed (offline, or all repos down). Startup ignores this and retries next launch.
        return UpdateCheckResult.Failed;
    }

    /// <summary>Apply the staged update now and relaunch into the new version. <paramref name="restartArgs"/>
    /// are passed to the relaunched process (e.g. the loader's --minimized --tray-locked) so the new
    /// instance keeps its session semantics.</summary>
    public void ApplyAndRestart(string[]? restartArgs = null)
    {
        if (_stagedMgr is not null && _staged is not null)
            _stagedMgr.ApplyUpdatesAndRestart(_staged, restartArgs);
    }

    /// <summary>Apply the staged update after the app exits (no forced restart).</summary>
    public void ApplyOnExit()
    {
        if (_stagedMgr is not null && _staged is not null)
            _stagedMgr.WaitExitThenApplyUpdates(_staged, silent: true, restart: false);
    }
}
