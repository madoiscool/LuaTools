using System.IO;
using System.Text;

namespace LuaToolsGui.Services.GameData;

/// <summary>
/// Reads and edits the playtime Steam shows for a game:
/// <c>userdata/&lt;acct&gt;/config/localconfig.vdf</c> → <c>UserLocalConfigStore/Software/Valve/Steam/apps/&lt;app&gt;/Playtime</c>,
/// in minutes.
/// </summary>
/// <remarks>
/// <para>
/// A scoped text edit, not a VDF serializer: the file is large and Steam's own, so everything outside the one
/// value is left byte-identical (encoding and BOM included). Steam must be closed — it holds this file in
/// memory and rewrites it on exit.
/// </para>
/// <para>
/// Known limit: for CloudRedirect games CR tracks playtime itself and reconciles it with this file, so an
/// edit here may be pulled back toward CR's tally.
/// </para>
/// </remarks>
public class PlaytimeService
{
    private static readonly string[] AppsPath = ["UserLocalConfigStore", "Software", "Valve", "Steam", "apps"];

    private readonly Func<string?> _steamPath;
    private readonly Func<bool> _isSteamRunning;

    public PlaytimeService(SteamService steam) : this(() => steam.EffectivePath, SteamService.IsSteamRunning) { }

    internal PlaytimeService(Func<string?> steamPath, Func<bool> isSteamRunning)
    {
        _steamPath = steamPath;
        _isSteamRunning = isSteamRunning;
    }

    private string? ConfigPath => _steamPath() is { } p && SteamAccount.Current(p) is { } acct
        ? Path.Combine(p, "userdata", acct.ToString(), "config", "localconfig.vdf") : null;

    /// <summary>Minutes played, or null if Steam has no record (never played, or no file).</summary>
    public int? GetMinutes(long appId)
    {
        try
        {
            if (ConfigPath is not { } path || !File.Exists(path)) return null;
            return GetMinutes(Decode(File.ReadAllBytes(path)).Text, appId);
        }
        catch { return null; }
    }

    /// <summary>Set minutes played. Steam must be closed. Returns an error message, or null on success.</summary>
    public string? SetMinutes(long appId, int minutes)
    {
        if (_isSteamRunning()) return "Steam is running; it would overwrite the file on exit.";
        if (ConfigPath is not { } path || !File.Exists(path)) return "Steam's localconfig.vdf wasn't found.";

        try
        {
            var (text, bom) = Decode(File.ReadAllBytes(path));
            string updated = SetMinutes(text, appId, Math.Max(0, minutes))
                             ?? throw new InvalidDataException("No apps section in localconfig.vdf.");

            string bak = path + ".bak";
            if (!File.Exists(bak)) File.Copy(path, bak); // the first backup is the original; keep that one

            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, [.. bom, .. Encoding.UTF8.GetBytes(updated)]);
            File.Move(tmp, path, overwrite: true);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    // ── Pure text logic (tested directly) ────────────────────────────

    internal static int? GetMinutes(string vdf, long appId)
    {
        var app = FindApp(vdf, appId);
        if (app is not { } a) return null;
        var value = FindValue(vdf, a.Open, a.Close, "Playtime");
        return value is { } v && int.TryParse(vdf.AsSpan(v.Start, v.Length), out int m) ? m : null;
    }

    /// <summary>The file with the value replaced (or inserted), or null if it has no apps section.</summary>
    internal static string? SetMinutes(string vdf, long appId, int minutes)
    {
        string number = minutes.ToString();

        if (FindApp(vdf, appId) is { } app)
        {
            if (FindValue(vdf, app.Open, app.Close, "Playtime") is { } v)
                return vdf[..v.Start] + number + vdf[(v.Start + v.Length)..];

            // App block exists without a Playtime: add one just inside its closing brace.
            string indent = IndentBefore(vdf, app.Close) + "\t";
            return vdf.Insert(LineStart(vdf, app.Close), $"{indent}\"Playtime\"\t\t\"{number}\"\n");
        }

        // No block for this app yet: add one to the end of "apps".
        if (FindBlock(vdf, AppsPath) is not { } apps) return null;
        string ind = IndentBefore(vdf, apps.Close) + "\t";
        return vdf.Insert(LineStart(vdf, apps.Close),
            $"{ind}\"{appId}\"\n{ind}{{\n{ind}\t\"Playtime\"\t\t\"{number}\"\n{ind}}}\n");
    }

    private static (int Open, int Close)? FindApp(string vdf, long appId) =>
        FindBlock(vdf, [.. AppsPath, appId.ToString()]);

    /// <summary>
    /// Walk the tokens tracking the key path; return the brace positions of the block at
    /// <paramref name="path"/> (case-insensitive, like Steam's own KeyValues).
    /// </summary>
    private static (int Open, int Close)? FindBlock(string vdf, string[] path)
    {
        var stack = new List<string>();
        string? lastKey = null;
        int openAt = -1;

        foreach (var t in Tokens(vdf))
        {
            if (t.Kind == '{')
            {
                stack.Add(lastKey ?? "");
                lastKey = null;
                if (openAt < 0 && Matches(stack, path)) openAt = t.Start;
            }
            else if (t.Kind == '}')
            {
                if (openAt >= 0 && Matches(stack, path)) return (openAt, t.Start);
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                lastKey = null;
            }
            else
            {
                // A string is a key unless the previous string was a key awaiting its value.
                lastKey = lastKey is null ? vdf.Substring(t.Start, t.Length) : null;
            }
        }
        return null;
    }

    /// <summary>The span of a direct child's value inside a block (nested blocks are skipped).</summary>
    private static (int Start, int Length)? FindValue(string vdf, int open, int close, string key)
    {
        int depth = 0;
        bool expectValue = false;
        bool match = false;

        foreach (var t in Tokens(vdf))
        {
            if (t.Start <= open) continue;
            if (t.Start >= close) break;

            if (t.Kind == '{') { depth++; expectValue = false; continue; }
            if (t.Kind == '}') { depth--; continue; }
            if (depth > 0) continue;

            if (expectValue)
            {
                if (match) return (t.Start, t.Length);
                expectValue = false;
            }
            else
            {
                match = string.Equals(vdf.Substring(t.Start, t.Length), key, StringComparison.OrdinalIgnoreCase);
                expectValue = true;
            }
        }
        return null;
    }

    private static bool Matches(List<string> stack, string[] path) =>
        stack.Count == path.Length &&
        stack.Zip(path).All(p => string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase));

    private readonly record struct Token(char Kind, int Start, int Length); // Kind: '{', '}' or '"' (contents span)

    private static IEnumerable<Token> Tokens(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c is '{' or '}') { yield return new Token(c, i, 1); continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (c != '"') continue;

            int start = ++i;
            while (i < s.Length && s[i] != '"') i += s[i] == '\\' ? 2 : 1;
            yield return new Token('"', start, Math.Min(i, s.Length) - start);
        }
    }

    private static int LineStart(string s, int pos) => s.LastIndexOf('\n', Math.Max(0, pos - 1)) + 1;

    private static string IndentBefore(string s, int pos)
    {
        int start = LineStart(s, pos);
        int end = start;
        while (end < s.Length && s[end] is ' ' or '\t') end++;
        return s[start..end];
    }

    private static (string Text, byte[] Bom) Decode(byte[] bytes)
    {
        bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        return (Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)),
                bom ? [0xEF, 0xBB, 0xBF] : []);
    }
}
