using System.Text.RegularExpressions;

namespace LuaToolsGui.Services;

/// <summary>
/// Toggles individual depot lines in a lua's TEXT, for the Builds page's per-depot switches.
///
/// <para>
/// Both switches work by commenting a line in or out. That's the only mechanism the lua format has,
/// and it's the same mechanism the installer uses to keep manifest pins active:
/// </para>
/// <list type="bullet">
/// <item><b>Lock</b>. <c>setManifestid(depot, "…")</c>. Active = pinned to that manifest. Commented out =
/// Steam is free to update the depot.</item>
/// <item><b>Enable</b>. <c>addappid(depot, 1, "key")</c>. Active = the decryption key applies. Commented
/// out = the depot isn't unlocked at all.</item>
/// </list>
///
/// <para>
/// Pure string→string so it's testable without touching Steam, and so a failed edit can never leave a
/// half-written file: the caller writes the returned text in one go.
/// </para>
/// </summary>
public static class LuaEditor
{
    // A line's leading "--" (with optional space), captured so it can be stripped or re-added while
    // preserving the original indentation.
    private const string CommentPrefix = @"^(?<indent>\s*)(?<comment>--\s*)?";

    /// <summary>Matches setManifestid(&lt;depot&gt;, …. Commented or not.</summary>
    private static Regex PinLine(long depotId) =>
        new(CommentPrefix + @"(?<body>setManifestid\s*\(\s*" + depotId + @"\s*[,)])",
            RegexOptions.IgnoreCase);

    /// <summary>Matches addappid(&lt;depot&gt;…. Commented or not, keyed or bare.</summary>
    private static Regex AddAppIdLine(long depotId) =>
        new(CommentPrefix + @"(?<body>addappid\s*\(\s*" + depotId + @"\s*[,)])",
            RegexOptions.IgnoreCase);

    /// <summary>Lock (pin) or unlock a depot by commenting its setManifestid line in/out.</summary>
    public static string SetDepotLocked(string lua, long depotId, bool locked) =>
        Rewrite(lua, PinLine(depotId), active: locked);

    /// <summary>
    /// Ensure a depot has an ACTIVE <c>setManifestid(depot, "manifestId", size)</c> pin. An existing
    /// line (active or commented) is rewritten in place, keeping its indentation and trailing comment;
    /// a missing line is appended. This is what makes a lua installable in Steam: without an active pin
    /// Steam tries to fetch the manifest for an app the user doesn't own and fails with "NO INTERNET
    /// CONNECTION".
    /// </summary>
    public static string EnsurePin(string lua, long depotId, string manifestId, long? size = null)
    {
        var lines = lua.Split('\n');
        bool found = false;

        for (int i = 0; i < lines.Length; i++)
        {
            var m = PinLine(depotId).Match(lines[i]);
            if (!m.Success) continue;
            found = true;

            string indent = m.Groups["indent"].Value;
            int bodyStart = m.Groups["body"].Index;
            int close = lines[i].IndexOf(')', bodyStart);
            if (close < 0) continue; // malformed line; leave it alone

            string tail = lines[i][(close + 1)..]; // trailing comment and/or '\r'
            long? existingSize = ParsePinSize(lines[i][bodyStart..(close + 1)]);
            long? chosenSize = size ?? existingSize;

            string body = chosenSize is { } s
                ? $"setManifestid({depotId}, \"{manifestId}\", {s})"
                : $"setManifestid({depotId}, \"{manifestId}\")";
            lines[i] = indent + body + tail;
        }

        if (found) return string.Join('\n', lines);

        string newline = lua.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string pin = size is { } sz
            ? $"setManifestid({depotId}, \"{manifestId}\", {sz})"
            : $"setManifestid({depotId}, \"{manifestId}\")";

        if (lua.Length == 0) return pin;
        string separator = lua.EndsWith('\n') ? "" : newline;
        return lua + separator + pin;
    }

    private static long? ParsePinSize(string call)
    {
        var m = Regex.Match(call, @",\s*(\d+)\s*\)$");
        return m.Success && long.TryParse(m.Groups[1].Value, out long size) ? size : null;
    }

    /// <summary>Enable or disable a depot by commenting its addappid (decryption key) line in/out.</summary>
    public static string SetDepotEnabled(string lua, long depotId, bool enabled) =>
        Rewrite(lua, AddAppIdLine(depotId), active: enabled);

    /// <summary>
    /// Comment in/out every line matching <paramref name="line"/>. An id can legitimately appear on more
    /// than one line (e.g. a bare <c>addappid(id)</c> plus a keyed <c>addappid(id, 1, "key")</c>), and
    /// leaving one of them behind would half-apply the toggle, so all matches are rewritten.
    /// </summary>
    private static string Rewrite(string lua, Regex line, bool active)
    {
        // Split on '\n' only, and put it back the same way, so CRLF files keep their '\r' untouched
        // (it rides along at the end of each element).
        var lines = lua.Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            var m = line.Match(lines[i]);
            if (!m.Success) continue;

            bool isCommented = m.Groups["comment"].Success;
            if (isCommented == !active) continue; // already in the requested state

            lines[i] = active
                // Uncomment: drop just the leading "--" run, keep everything after it.
                ? m.Groups["indent"].Value + lines[i][(m.Groups["comment"].Index + m.Groups["comment"].Length)..]
                // Comment: insert "--" after the indent.
                : m.Groups["indent"].Value + "--" + lines[i][m.Groups["indent"].Length..];
        }

        return string.Join('\n', lines);
    }
}
