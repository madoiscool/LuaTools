using System.IO;
using System.Text.Json.Nodes;
using SAM.Game;

namespace LuaToolsGui.Services.GameData;

/// <summary>
/// Reads and edits a game's achievements and stats from Steam's own files.
/// </summary>
/// <remarks>
/// <para>
/// Two files, both binary KeyValues in <c>&lt;steam&gt;/appcache/stats/</c>:
/// <c>UserGameStatsSchema_&lt;app&gt;.bin</c> says what exists (names, icons, which bit of which stat),
/// <c>UserGameStats_&lt;acct&gt;_&lt;app&gt;.bin</c> says what this account has
/// (<c>cache{ &lt;statId&gt;{ data, AchievementTimes{ &lt;bit&gt; = unix } } }</c>). This is exactly what OST
/// (<c>LocalAchievements.cpp</c>) and CloudRedirect (<c>stats_store.cpp</c>) read for OST-unlocked games,
/// and what SAM reads for the schema. Parsing uses SAM's vendored <see cref="KeyValue"/>, whose writer was
/// proven byte-identical against all 1,438 stats files on the dev machine before this ever wrote one.
/// </para>
/// <para>
/// Saving routes on whether Steam is running. Running: Steam holds stats in memory and rewrites the file
/// on exit, so writing underneath it is pointless; the change goes through Steam's own API instead (the
/// <c>--stats-helper</c> process). Closed: the file is edited directly.
/// </para>
/// </remarks>
public class GameStatsService
{
    // Not the older ".../steamcommunity/public/images/apps/" path that SAM still uses: that 404s for newer
    // apps (e.g. 5021380, every icon). This one served every app checked, old and new — 12210 through 5021380.
    private const string IconBase = "https://shared.akamai.steamstatic.com/community_assets/images/apps/";

    private readonly Func<string?> _steamPath;
    private readonly Func<bool> _isSteamRunning;
    private readonly Action _stopSteam;
    private readonly Action _startSteam;
    private readonly Func<long, GameStatsEdit, CancellationToken, Task<StatsSaveResult>> _saveLive;
    private readonly Func<string> _language;
    private readonly Func<DateTimeOffset> _now;

    public GameStatsService(SteamService steam, StatsHelperClient live)
        : this(() => steam.EffectivePath, SteamService.IsSteamRunning, steam.StopSteam, () => steam.StartSteam(),
               live.SaveAsync, () => SteamService.SteamLanguage ?? "english", () => DateTimeOffset.UtcNow)
    { }

    /// <summary>Test seam: a throwaway Steam folder, and no real process control, so a test can never
    /// write to the developer's real stats or kill their Steam.</summary>
    internal GameStatsService(Func<string?> steamPath, Func<bool> isSteamRunning, Action stopSteam, Action startSteam,
        Func<long, GameStatsEdit, CancellationToken, Task<StatsSaveResult>> saveLive,
        Func<string> language, Func<DateTimeOffset> now)
    {
        _steamPath = steamPath;
        _isSteamRunning = isSteamRunning;
        _stopSteam = stopSteam;
        _startSteam = startSteam;
        _saveLive = saveLive;
        _language = language;
        _now = now;
    }

    // ── Paths ────────────────────────────────────────────────────────

    private string? StatsDir => _steamPath() is { } p ? Path.Combine(p, "appcache", "stats") : null;
    private string? SchemaPath(long app) => StatsDir is { } d ? Path.Combine(d, $"UserGameStatsSchema_{app}.bin") : null;
    private string? UserPath(long app, uint acct) => StatsDir is { } d ? Path.Combine(d, $"UserGameStats_{acct}_{app}.bin") : null;

    /// <summary>CloudRedirect's own synced copy. Its existence is what makes a game "CR-managed".</summary>
    private string? CloudRedirectPath(long app, uint acct) =>
        _steamPath() is { } p ? Path.Combine(p, "cloud_redirect", "stats", acct.ToString(), $"{app}.json") : null;

    /// <summary>The note CloudRedirect reads on its next start: which games were edited while it wasn't
    /// running, and which achievements in them were locked. See CR's <c>ApplyPendingEdits</c>.</summary>
    private string? PendingEditsPath => _steamPath() is { } p ? Path.Combine(p, "cloud_redirect", "pending_edits.json") : null;


    private uint? Account => SteamAccount.Current(_steamPath());

    // ── Load ─────────────────────────────────────────────────────────

    public GameStatsSnapshot Load(long appId)
    {
        uint? acct = Account;
        var schema = ReadSchema(appId);
        bool cr = acct is { } a && CloudRedirectPath(appId, a) is { } cp && File.Exists(cp);
        if (schema is null)
            return new GameStatsSnapshot(appId, acct, false, cr, [], [], []);

        var (bits, values, times) = ReadUser(appId, acct);

        var statValues = schema.Stats.DistinctBy(s => s.ApiName)
            .ToDictionary(s => s.ApiName, s => values.GetValueOrDefault(s.StatId, s.Value));
        var achievements = schema.Achievements.Select(d =>
        {
            bool unlocked = (bits.GetValueOrDefault(d.StatId) >> d.Bit & 1u) == 1u;
            DateTimeOffset? at = times.TryGetValue((d.StatId, d.Bit), out uint t) && t != 0
                ? DateTimeOffset.FromUnixTimeSeconds(t) : null;
            // A recorded time means unlocked even if the bit says otherwise, same as OST's reader.
            return d with
            {
                Unlocked = unlocked || at is not null, UnlockedAt = at,
                Progress = d.Progress is { } p && statValues.TryGetValue(p.StatName, out double v) ? p with { Value = v } : d.Progress,
            };
        }).ToList();

        var stats = schema.Stats.Select(s =>
            values.TryGetValue(s.StatId, out double v) ? s with { Value = v } : s).ToList();

        return new GameStatsSnapshot(appId, acct, true, cr, achievements, stats, schema.Groups);
    }

    private sealed record Schema(List<AchievementInfo> Achievements, List<StatInfo> Stats, List<AchievementGroup> Groups);

    /// <summary>Parse the schema the way SAM's <c>LoadUserGameStatsSchema</c> does.</summary>
    private Schema? ReadSchema(long appId)
    {
        if (SchemaPath(appId) is not { } path || KeyValue.LoadAsBinary(path) is not { } root) return null;

        // Root holds a single "<appid>" section; descend to its "stats".
        var app = Child(root, appId.ToString()) ?? root.Children?.FirstOrDefault(c => Child(c, "stats") is not null);
        var stats = Child(app, "stats");
        if (stats?.Children is null) return null;

        string lang = _language();

        // DLC achievement sets: groups/<id>{ name{<lang>}, dlcappid }. Each achievement names its set by groupid.
        var groups = (Child(app, "groups")?.Children ?? [])
            .Where(g => int.TryParse(g.Name, out _))
            .Select(g => new AchievementGroup(int.Parse(g.Name), Localized(Child(g, "name"), lang, ""),
                Child(g, "dlcappid") is { } dlc && Int(dlc) > 0 ? (long?)Int(dlc) : null))
            .ToList();
        var achievements = new List<AchievementInfo>();
        var plain = new List<StatInfo>();

        foreach (var stat in stats.Children)
        {
            if (!int.TryParse(stat.Name, out int statId)) continue;
            string apiName = Str(Child(stat, "name"));
            bool isProtected = (Int(Child(stat, "permission")) & 3) != 0;

            switch (StatType(stat))
            {
                case 1: // int
                case 2: // float
                case 3: // average rate (a float)
                    plain.Add(new StatInfo(statId, apiName, Localized(Child(Child(stat, "display"), "name"), lang, apiName),
                        StatType(stat) != 1, Num(Child(stat, "default")), isProtected,
                        Int(Child(stat, "incrementonly")) != 0));
                    break;

                case 4: // achievements
                case 5: // group achievements
                    foreach (var bitsNode in stat.Children?.Where(c => c.Name.Equals("bits", StringComparison.OrdinalIgnoreCase)) ?? [])
                    foreach (var bit in bitsNode.Children ?? [])
                    {
                        if (!int.TryParse(bit.Name, out int b) || b is < 0 or > 31) continue;
                        var display = Child(bit, "display");
                        string id = Str(Child(bit, "name"));
                        string icon = Str(Child(display, "icon"));
                        string gray = Str(Child(display, "icon_gray"));
                        achievements.Add(new AchievementInfo(id, statId, b,
                            Localized(Child(display, "name"), lang, id),
                            Localized(Child(display, "desc"), lang, ""),
                            Int(Child(display, "hidden")) != 0,
                            (Int(Child(bit, "permission")) & 3) != 0 || isProtected,
                            icon.Length > 0 ? $"{IconBase}{appId}/{icon}" : null,
                            gray.Length > 0 ? $"{IconBase}{appId}/{gray}" : null,
                            false, null,
                            Child(bit, "groupid") is { } gid ? (int?)Int(gid) : null,
                            ReadProgress(Child(bit, "progress"))));
                    }
                    break;
            }
        }
        return new Schema(achievements, plain, groups);
    }

    /// <summary><c>progress{ min_val, max_val, value{ operation, operand1 } }</c>. Only "statvalue" (the bar
    /// reads one stat) is understood; anything else gets no bar rather than a wrong one.</summary>
    private static AchievementProgress? ReadProgress(KeyValue? progress)
    {
        var value = Child(progress, "value");
        if (value is null || !Str(Child(value, "operation")).Equals("statvalue", StringComparison.OrdinalIgnoreCase))
            return null;
        string stat = Str(Child(value, "operand1"));
        double min = Num(Child(progress, "min_val")), max = Num(Child(progress, "max_val"));
        return stat.Length > 0 && max > min ? new AchievementProgress(stat, min, max, min) : null;
    }

    /// <summary>New schemas write the type as a string, old ones as an int (or <c>type_int</c>).</summary>
    private static int StatType(KeyValue stat)
    {
        var node = Child(stat, "type");
        if (node is { Type: KeyValueType.String })
        {
            return Str(node).ToLowerInvariant() switch
            {
                "int" or "integer" => 1, "float" => 2, "avgrate" or "averagerate" => 3,
                "achievements" => 4, "groupachievements" => 5, _ => int.TryParse(Str(node), out int n) ? n : 0,
            };
        }
        return Child(stat, "type_int") is { } ti ? Int(ti) : Int(node);
    }

    private (Dictionary<int, uint> Bits, Dictionary<int, double> Values, Dictionary<(int, int), uint> Times)
        ReadUser(long appId, uint? acct)
    {
        var bits = new Dictionary<int, uint>();
        var values = new Dictionary<int, double>();
        var times = new Dictionary<(int, int), uint>();
        if (acct is not { } a || UserPath(appId, a) is not { } path) return (bits, values, times);

        var cache = KeyValue.LoadAsBinary(path)?.Find("cache");
        foreach (var stat in cache?.Children ?? [])
        {
            if (!int.TryParse(stat.Name, out int statId)) continue; // skip crc / PendingChanges
            if (stat.Find("data") is { } data)
            {
                bits[statId] = data.Type == KeyValueType.Float32 ? 0 : unchecked((uint)Int(data));
                values[statId] = Num(data);
            }
            foreach (var t in stat.Find("AchievementTimes")?.Children ?? [])
                if (int.TryParse(t.Name, out int bit)) times[(statId, bit)] = unchecked((uint)Int(t));
        }
        return (bits, values, times);
    }

    // ── Save ─────────────────────────────────────────────────────────

    /// <summary>Save through Steam if it's running, otherwise straight to the file.</summary>
    /// <remarks>
    /// One exception: a lock on a CloudRedirect game. CR merges by OR, so the only way a lock sticks is the
    /// <c>pending_edits.json</c> note CR reads when it starts — and CR runs inside Steam. So those always go
    /// through the files, closing Steam around the write and reopening it after if it was running, the same
    /// way launch options and playtime are applied. Live unlocks on CR games need none of this: CR captures
    /// Steam's store and uploads it straight away.
    /// </remarks>
    public async Task<StatsSaveResult> SaveAsync(long appId, GameStatsEdit edit, CancellationToken ct = default)
    {
        if (edit.Achievements.Any(e => !e.Value) && IsCloudRedirectManaged(appId))
        {
            if (!_isSteamRunning()) return SaveToFile(appId, edit);
            return await Task.Run(() =>
            {
                _stopSteam();
                try { return SaveToFile(appId, edit); }
                finally { _startSteam(); }
            }, ct);
        }
        return _isSteamRunning() ? await SaveLiveAsync(appId, edit, ct) : SaveToFile(appId, edit);
    }

    /// <summary>
    /// Steam's "stored" reply isn't the last word: on a game the account doesn't own it can come back as a
    /// failure (result 2) after Steam already applied the change and wrote it to disk (it shows the unlock
    /// popups, and CloudRedirect keeps it). So on a refusal, check the file before telling the user it failed.
    /// </summary>
    private async Task<StatsSaveResult> SaveLiveAsync(long appId, GameStatsEdit edit, CancellationToken ct)
    {
        var result = await _saveLive(appId, edit, ct);
        if (result.Outcome != StatsSaveOutcome.LiveRejected) return result;

        // Steam rewrites the file a moment after its reply, so give it a few looks.
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(500, ct);
            if (IsApplied(Load(appId), edit)) return new(StatsSaveOutcome.SavedLive);
        }
        return result;
    }

    internal static bool IsApplied(GameStatsSnapshot snap, GameStatsEdit edit) =>
        snap.HasSchema
        && edit.Achievements.All(e => snap.Achievements.FirstOrDefault(a => a.ApiName == e.Key)?.Unlocked == e.Value)
        && edit.Stats.All(e => snap.Stats.FirstOrDefault(s => s.ApiName == e.Key) is { } s
                               && (s.IsFloat ? (float)s.Value == (float)e.Value : s.Value == Math.Round(e.Value)));

    /// <summary>
    /// Get Steam to download a game's achievement list it has never fetched, the same way SAM does:
    /// request the game's stats, and Steam writes <c>UserGameStatsSchema_&lt;app&gt;.bin</c> as part of
    /// answering. Needs Steam running. Fetched = the list is on disk afterwards. Error = the request itself failed
    /// (so "no list" doesn't mean "no achievements"); null when Steam answered, with or without a list.
    /// </summary>
    public async Task<(bool Fetched, string? Error)> FetchSchemaAsync(long appId, CancellationToken ct = default)
    {
        if (!_isSteamRunning() || SchemaPath(appId) is not { } path) return (false, null);
        var r = await _saveLive(appId, new GameStatsEdit(new Dictionary<string, bool>(), new Dictionary<string, double>()), ct);
        if (r.Outcome != StatsSaveOutcome.SavedLive) return (false, r.Error ?? r.Outcome.ToString());

        // Steam writes the file once the helper's process has gone, not while it runs: seen landing ~0.5s
        // after the helper exited. Checking straight away read "no list" and gave up on one Steam was writing.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!File.Exists(path) && DateTime.UtcNow < deadline)
            await Task.Delay(250, ct);
        return (File.Exists(path), null);
    }

    private bool IsCloudRedirectManaged(long appId) =>
        Account is { } acct && CloudRedirectPath(appId, acct) is { } p && File.Exists(p);

    /// <summary>
    /// Edit Steam's stats file directly. Steam must be closed. Public so the UI can fall back to it after
    /// a rejected live save, once it has closed Steam.
    /// </summary>
    public StatsSaveResult SaveToFile(long appId, GameStatsEdit edit)
    {
        if (_isSteamRunning())
            return new(StatsSaveOutcome.Failed, "Steam is running; it would overwrite the file on exit.");
        if (Account is not { } acct || UserPath(appId, acct) is not { } path)
            return new(StatsSaveOutcome.Failed, "No Steam account found.");
        if (ReadSchema(appId) is not { } schema)
            return new(StatsSaveOutcome.Failed, "No achievement schema for this game.");

        var achByName = schema.Achievements.ToDictionary(a => a.ApiName, StringComparer.Ordinal);
        var statByName = schema.Stats.ToDictionary(s => s.ApiName, StringComparer.Ordinal);
        string? crPath = CloudRedirectPath(appId, acct) is { } c && File.Exists(c) ? c : null;

        try
        {
            KeyValue root;
            if (File.Exists(path))
            {
                root = KeyValue.LoadAsBinary(path)
                       ?? throw new InvalidDataException("The stats file couldn't be read; left untouched.");
                // One backup, ever: the first one is the pre-LuaTools original, which is the one worth keeping.
                string bak = path + ".bak";
                if (!File.Exists(bak)) File.Copy(path, bak);
            }
            else
            {
                root = Section("<root>");
            }

            var cache = GetOrAdd(root, "cache", () => Section("cache"));
            uint now = (uint)_now().ToUnixTimeSeconds();

            foreach (var (name, unlock) in edit.Achievements)
            {
                if (!achByName.TryGetValue(name, out var a)) continue;
                var stat = GetOrAdd(cache, a.StatId.ToString(), () => Section(a.StatId.ToString()));
                var data = GetOrAdd(stat, "data", () => Leaf("data", KeyValueType.Int32, 0));
                uint field = unchecked((uint)Int(data));
                field = unlock ? field | (1u << a.Bit) : field & ~(1u << a.Bit);
                data.Type = KeyValueType.Int32;
                data.Value = unchecked((int)field);

                var times = stat.Find("AchievementTimes");
                string key = a.Bit.ToString();
                if (unlock)
                {
                    times ??= Add(stat, Section("AchievementTimes"));
                    if (times.Find(key) is null) Add(times, Leaf(key, KeyValueType.Int32, unchecked((int)now)));
                }
                else
                {
                    times?.Children?.RemoveAll(t => t.Name == key);
                }
            }

            foreach (var (name, value) in edit.Stats)
            {
                if (!statByName.TryGetValue(name, out var s)) continue;
                var stat = GetOrAdd(cache, s.StatId.ToString(), () => Section(s.StatId.ToString()));
                var data = GetOrAdd(stat, "data",
                    () => Leaf("data", s.IsFloat ? KeyValueType.Float32 : KeyValueType.Int32, 0));
                // Keep whatever type Steam stored; ints stay ints.
                data.Value = data.Type == KeyValueType.Float32 ? (float)value : (object)(int)Math.Round(value);
            }

            // Nothing left for Steam to upload: the file is now the truth.
            if (cache.Find("PendingChanges") is { } pending) pending.Value = 0;

            // Build CloudRedirect's updates before writing anything, so a malformed CR file fails the whole
            // save instead of leaving the copies disagreeing.
            string? crJson = crPath is null ? null : BuildCloudRedirect(crPath, edit, achByName, now);
            string? note = crPath is null ? null : BuildPendingEdits(acct, appId, edit, achByName);

            root.SaveAsBinary(path);
            if (crPath is not null && crJson is not null && note is not null)
            {
                WriteAtomic(crPath, crJson);
                // Even an unlock-only save leaves a note: without it CR doesn't upload an offline edit until
                // that game itself next makes it save. An older CR just ignores the file.
                WriteAtomic(PendingEditsPath!, note);
            }
            return new(StatsSaveOutcome.SavedToFile);
        }
        catch (Exception ex)
        {
            return new(StatsSaveOutcome.Failed, ex.Message);
        }
    }

    /// <summary>
    /// Mirror the edit into CloudRedirect's copy, which OST serves instead of the native file for CR games.
    /// A lock clears the bit, its unlock time, and the same bit in the achievement stat's value — CR keeps
    /// that value mirroring the bitfield, and a stale bit there gets merged back into the block.
    /// </summary>
    private static string BuildCloudRedirect(string path, GameStatsEdit edit,
        Dictionary<string, AchievementInfo> achByName, uint now)
    {
        var json = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                   ?? throw new InvalidDataException("CloudRedirect's stats file couldn't be read.");
        if (json["achievements"] is not JsonArray blocks) json["achievements"] = blocks = new JsonArray();

        foreach (var (name, unlock) in edit.Achievements)
        {
            if (!achByName.TryGetValue(name, out var a)) continue;
            ulong mask = 1UL << a.Bit;

            var block = blocks.OfType<JsonObject>().FirstOrDefault(b => Long(b["stat_id"]) == a.StatId);
            if (block is null)
            {
                if (!unlock) continue; // nothing recorded to lock
                block = new JsonObject
                {
                    ["stat_id"] = (long)a.StatId,
                    ["bits"] = 0L,
                    ["unlock_times"] = new JsonArray(Enumerable.Repeat(0L, 32).Select(z => (JsonNode?)z).ToArray()),
                };
                blocks.Add(block);
            }
            if (block["unlock_times"] is not JsonArray t) block["unlock_times"] = t = new JsonArray();
            while (t.Count < 32) t.Add(0L);

            if (unlock)
            {
                block["bits"] = (long)((ulong)Long(block["bits"]) | mask);
                if (Long(t[a.Bit]) == 0) t[a.Bit] = (long)now;
            }
            else
            {
                block["bits"] = (long)((ulong)Long(block["bits"]) & ~mask);
                t[a.Bit] = 0L;
                foreach (var s in (json["stats"] as JsonArray)?.OfType<JsonObject>() ?? [])
                    if (Long(s["id"]) == a.StatId) s["value"] = (long)((ulong)Long(s["value"]) & ~mask);
            }
        }
        return json.ToJsonString();
    }

    /// <summary>
    /// The updated <c>pending_edits.json</c>: this game listed under this account, with its locked achievements
    /// unioned in. An achievement unlocked again before CR consumed the note is dropped from the list, or CR
    /// would re-lock what the user just unlocked. Other accounts' and games' entries are kept as they are.
    /// </summary>
    private string BuildPendingEdits(uint acct, long appId, GameStatsEdit edit, Dictionary<string, AchievementInfo> achByName)
    {
        JsonObject root;
        try
        {
            root = PendingEditsPath is { } p && File.Exists(p) && JsonNode.Parse(File.ReadAllText(p)) is JsonObject o
                ? o : new JsonObject();
        }
        catch { root = new JsonObject(); } // unreadable: CR would discard it anyway

        if (root[acct.ToString()] is not JsonObject apps) root[acct.ToString()] = apps = new JsonObject();
        if (apps[appId.ToString()] is not JsonArray locked) apps[appId.ToString()] = locked = new JsonArray();

        foreach (var (name, unlock) in edit.Achievements)
        {
            if (!achByName.TryGetValue(name, out var a)) continue;
            for (int i = locked.Count - 1; i >= 0; i--)
                if (locked[i] is JsonObject e && e["name"] is JsonValue v && v.TryGetValue(out string? n) && n == name)
                    locked.RemoveAt(i);
            if (!unlock)
                locked.Add(new JsonObject { ["name"] = name, ["stat"] = (long)a.StatId, ["bit"] = (long)a.Bit });
        }
        return root.ToJsonString();
    }

    private static void WriteAtomic(string path, string text)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// A JSON number as a long, however it was stored. Needed because a <see cref="JsonValue"/> created
    /// from an int throws on <c>GetValue&lt;long&gt;()</c>, while one parsed from text doesn't — so a cast that
    /// works on CloudRedirect's file blows up on a block this code just added.
    /// </summary>
    private static long Long(JsonNode? node) => node is JsonValue v
        ? v.TryGetValue(out long l) ? l
        : v.TryGetValue(out int i) ? i
        : v.TryGetValue(out double d) ? (long)d
        : 0
        : 0;

    // ── KeyValue helpers ─────────────────────────────────────────────

    private static KeyValue? Child(KeyValue? kv, string name) =>
        kv?.Children?.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static KeyValue Section(string name) =>
        new() { Name = name, Type = KeyValueType.None, Children = [], Valid = true };

    private static KeyValue Leaf(string name, KeyValueType type, object value) =>
        new() { Name = name, Type = type, Value = value, Valid = true };

    private static KeyValue Add(KeyValue parent, KeyValue child)
    {
        (parent.Children ??= []).Add(child);
        return child;
    }

    private static KeyValue GetOrAdd(KeyValue parent, string name, Func<KeyValue> make) =>
        parent.Find(name) ?? Add(parent, make());

    private static string Str(KeyValue? kv) => kv?.Value?.ToString() ?? "";

    private static int Int(KeyValue? kv) => kv?.Value switch
    {
        int i => i,
        uint u => unchecked((int)u),
        long l => unchecked((int)l),
        ulong ul => unchecked((int)ul),
        float f => (int)f,
        string s when int.TryParse(s, out int n) => n,
        _ => 0,
    };

    private static double Num(KeyValue? kv) => kv?.Value switch
    {
        float f => f,
        string s when double.TryParse(s, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double d) => d,
        _ => Int(kv),
    };

    /// <summary>Display text in the user's Steam language, then English, then a plain string, then the
    /// fallback. Same order as SAM's <c>GetLocalizedString</c>.</summary>
    private static string Localized(KeyValue? node, string language, string fallback)
    {
        if (node is null) return fallback;
        string s = Str(Child(node, language));
        if (s.Length == 0 && language != "english") s = Str(Child(node, "english"));
        if (s.Length == 0 && node.Type == KeyValueType.String) s = Str(node);
        return s.Length > 0 ? s : fallback;
    }
}
