using System.IO;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Services;

/// <summary>
/// The "games with a lua" list shared by the Depots and Game tools sidebars: which games, under what name,
/// and the "currently running" badge next to each.
/// </summary>
public class LuaGameList
{
    private readonly LuaVault _vault;
    private readonly SteamAppListCache _appList;
    private readonly SteamAppInfoCache _appInfo;

    public LuaGameList(LuaVault vault, SteamAppListCache appList, SteamAppInfoCache appInfo)
    {
        _vault = vault;
        _appList = appList;
        _appInfo = appInfo;
    }

    /// <summary>Scan <paramref name="dir"/> (stplug-in) into tiles, sorted by name.</summary>
    public async Task<List<LuaTileViewModel>> LoadAsync(string dir)
    {
        await _appList.EnsureLoadedAsync();

        return await Task.Run(() =>
        {
            // A game is listed while there is something here to act on:
            //   1. installed: a live <appid>.lua Steam reads
            //   2. loose: <appid>_<buildid>.lua sitting in stplug-in, inert until applied
            //
            // Deliberately NOT a third "every app with vault variants" source. Every install captures
            // a Default variant (LuaInstaller.CaptureInstalled -> SyncDefaultFromLive), so every game
            // has a vault entry — and deleting its lua from Manage doesn't touch the vault. Including
            // vaulted apps therefore kept deleted games on this page forever, offering a Default that
            // mirrored a file Steam no longer had.
            //
            // Nothing is deleted to achieve this: the variants stay on disk untouched and the game
            // reappears with them intact once its lua is added back. Hidden, not discarded.
            var installed = LuaInstaller.EnumerateInstalled(dir).ToDictionary(f => f.AppId, f => f.Path);
            var appIds = new HashSet<long>(installed.Keys);
            foreach (var (appId, _, _) in _vault.EnumerateLooseBuildLuas()) appIds.Add(appId);

            return appIds
                .Select(appId =>
                {
                    string path = installed.TryGetValue(appId, out var p) ? p : Path.Combine(dir, $"{appId}.lua");
                    string? name = _appList.GetName(appId) ?? _appInfo.GetCached(appId)?.Name;
                    var added = File.Exists(path) ? File.GetLastWriteTime(path) : DateTime.MinValue;
                    return new LuaTileViewModel(appId, path, added,
                        name ?? string.Format(Resources.Strings.Common_AppFallback, appId), name is null);
                })
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        });
    }

    /// <summary>Recompute every game's "currently running" badge off the UI thread (one file hash + index
    /// read per vaulted game. Fine once per load, far too slow per keystroke).</summary>
    public async Task RefreshBadgesAsync(IReadOnlyList<LuaTileViewModel> games)
    {
        var snapshot = games.ToList();
        var badges = await Task.Run(() => snapshot.ToDictionary(g => g.AppId, g => BadgeFor(g.AppId)));
        foreach (var g in snapshot)
            if (badges.TryGetValue(g.AppId, out string? badge)) g.VariantBadge = badge;
    }

    /// <summary>
    /// The label shown next to a game in the list: what it's currently running. A game with nothing
    /// captured yet is untracked, not mislabelled, so it gets no badge; the same goes for a live hash the
    /// vault hasn't seen, which only happens before this game's first
    /// <see cref="LuaVault.SyncDefaultFromLive"/> and resolves to "Default" the moment it runs.
    /// </summary>
    public string? BadgeFor(long appId)
    {
        if (!_vault.HasVariants(appId)) return null;      // nothing captured for this game yet
        string? activeHash = _vault.GetActiveHash(appId);
        if (activeHash is null) return null;              // no live lua (a stored build that isn't applied)

        return _vault.GetVariants(appId).FirstOrDefault(v => v.Hash == activeHash)?.DisplayLabel;
    }
}

/// <summary>A page hosting <see cref="Views.GameListSidebar"/>: loads a row's cover as it scrolls into view.</summary>
public interface IGameListHost
{
    void ResolveGame(LuaTileViewModel game);
}
