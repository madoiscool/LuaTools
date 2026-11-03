using System.IO;
using System.Text.RegularExpressions;

namespace LuaToolsGui.Services.GameData;

/// <summary>
/// Which Steam account's files to edit.
/// </summary>
/// <remarks>
/// Stats and playtime are stored per account (<c>UserGameStats_&lt;acct&gt;_&lt;app&gt;.bin</c>,
/// <c>userdata/&lt;acct&gt;/</c>), and a machine that has seen several logins keeps files for all of them —
/// 13 accounts on the dev machine. Guessing would edit someone else's progress, so this follows Steam's
/// own record of who signed in last.
/// </remarks>
public static partial class SteamAccount
{
    /// <summary>SteamID64 of account id 0; the account id is the low 32 bits above this.</summary>
    private const ulong SteamId64Base = 76561197960265728UL;

    [GeneratedRegex(@"""(\d{17})""\s*\{([^}]*)\}")]
    private static partial Regex UserBlock();

    [GeneratedRegex(@"""(\w+)""\s*""([^""]*)""")]
    private static partial Regex Pair();

    /// <summary>The current account id, or null if Steam has no login on record.</summary>
    public static uint? Current(string? steamPath)
    {
        if (steamPath is null) return null;
        try
        {
            string file = Path.Combine(steamPath, "config", "loginusers.vdf");
            return File.Exists(file) ? FromLoginUsers(File.ReadAllText(file)) : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// The <c>MostRecent "1"</c> user from <c>loginusers.vdf</c>, else the newest <c>timestamp</c>.
    /// </summary>
    /// <remarks>
    /// Current Steam builds no longer write <c>MostRecent</c> at all, so in practice the timestamp is
    /// the signal. Verified on the dev machine: it picks the account that owns 695 of the 740 stats files.
    /// </remarks>
    public static uint? FromLoginUsers(string vdf)
    {
        ulong? best = null;
        long bestStamp = long.MinValue;

        foreach (Match user in UserBlock().Matches(vdf))
        {
            ulong id = ulong.Parse(user.Groups[1].Value);
            var fields = Pair().Matches(user.Groups[2].Value)
                .ToDictionary(p => p.Groups[1].Value, p => p.Groups[2].Value, StringComparer.OrdinalIgnoreCase);

            if (fields.GetValueOrDefault("MostRecent") == "1") return ToAccountId(id);

            long stamp = long.TryParse(fields.GetValueOrDefault("timestamp"), out long t) ? t : 0;
            if (stamp > bestStamp) { bestStamp = stamp; best = id; }
        }
        return best is { } b ? ToAccountId(b) : null;
    }

    private static uint? ToAccountId(ulong steamId64) =>
        steamId64 > SteamId64Base ? (uint)(steamId64 - SteamId64Base) : null;
}
