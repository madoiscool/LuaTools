using System.IO;
using System.Text.Json.Nodes;
using LuaToolsGui.Services.GameData;
using SAM.Game;
using Xunit;

namespace LuaToolsGui.Tests;

/// <summary>
/// The Game tools page edits Steam's own files: stats, achievements, playtime. A bad write here corrupts a
/// user's progress, so these pin down the writes, on synthetic files in a throwaway Steam folder. The writer
/// itself was also checked byte-identical against all 1,438 real stats files on the dev machine.
/// </summary>
public class GameDataTests : IDisposable
{
    private const long App = 480;
    private const uint Acct = 1136902497;
    private const ulong SteamId64 = 76561197960265728UL + Acct;

    private readonly string _steam = Path.Combine(Path.GetTempPath(), "lt-gamedata-" + Guid.NewGuid().ToString("N"));
    private string StatsDir => Path.Combine(_steam, "appcache", "stats");
    private string UserFile => Path.Combine(StatsDir, $"UserGameStats_{Acct}_{App}.bin");
    private string CrFile => Path.Combine(_steam, "cloud_redirect", "stats", Acct.ToString(), $"{App}.json");

    private bool _steamRunning;
    private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private readonly List<string> _steamCalls = []; // "stop" / "start", so tests can check the order
    private string NoteFile => Path.Combine(_steam, "cloud_redirect", "pending_edits.json");

    public GameDataTests()
    {
        Directory.CreateDirectory(StatsDir);
        Directory.CreateDirectory(Path.Combine(_steam, "config"));
        File.WriteAllText(Path.Combine(_steam, "config", "loginusers.vdf"),
            $"\"users\"\n{{\n\t\"{SteamId64}\"\n\t{{\n\t\t\"timestamp\"\t\t\"5\"\n\t}}\n}}\n");
        WriteSchema();
    }

    public void Dispose()
    {
        try { Directory.Delete(_steam, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    private GameStatsService Service(Func<long, GameStatsEdit, CancellationToken, Task<StatsSaveResult>>? live = null) =>
        new(() => _steam, () => _steamRunning,
            () => { _steamCalls.Add("stop"); _steamRunning = false; },
            () => { _steamCalls.Add("start"); _steamRunning = true; },
            live ?? ((_, _, _) => Task.FromResult(new StatsSaveResult(StatsSaveOutcome.SavedLive))),
            () => "english", () => _now);

    /// <summary>A CloudRedirect-managed game: CR's own copy exists.</summary>
    private void MakeCloudRedirectGame(string crJson)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CrFile)!);
        File.WriteAllText(CrFile, crJson);
    }

    private JsonNode Note() => JsonNode.Parse(File.ReadAllText(NoteFile))!;

    // ── Fixture files ────────────────────────────────────────────────

    private static KeyValue Sec(string name, params KeyValue[] kids) =>
        new() { Name = name, Type = KeyValueType.None, Children = [.. kids], Valid = true };

    private static KeyValue Int(string name, int v) => new() { Name = name, Type = KeyValueType.Int32, Value = v, Valid = true };
    private static KeyValue Flt(string name, float v) => new() { Name = name, Type = KeyValueType.Float32, Value = v, Valid = true };
    private static KeyValue Str(string name, string v) => new() { Name = name, Type = KeyValueType.String, Value = v, Valid = true };

    private static KeyValue Ach(int bit, string api, string name) =>
        Sec(bit.ToString(), Str("name", api),
            Sec("display", Sec("name", Str("english", name)), Sec("desc", Str("english", name + " desc")),
                Int("hidden", 0), Str("icon", api + ".jpg"), Str("icon_gray", api + "_g.jpg")));

    /// <summary>Stat 1 = achievements (bits 0-1), stat 2 = int "kills", stat 3 = float "distance".</summary>
    private void WriteSchema() =>
        Sec("<root>", Sec(App.ToString(), Sec("stats",
            Sec("1", Str("type", "achievements"), Sec("bits", Ach(0, "WIN", "Winner"), Ach(1, "LOSE", "Loser"))),
            Sec("2", Str("type", "int"), Str("name", "kills"), Sec("display", Str("name", "Kills"))),
            Sec("3", Str("type", "float"), Str("name", "distance"), Sec("display", Str("name", "Distance")))
        ))).SaveAsBinary(Path.Combine(StatsDir, $"UserGameStatsSchema_{App}.bin"));

    private void WriteUser(params KeyValue[] stats) =>
        Sec("<root>", Sec("cache", [Int("crc", 12345), Int("PendingChanges", 1), .. stats])).SaveAsBinary(UserFile);

    private static GameStatsEdit Edit(Dictionary<string, bool>? ach = null, Dictionary<string, double>? stats = null) =>
        new(ach ?? [], stats ?? []);

    private KeyValue ReadCache() => KeyValue.LoadAsBinary(UserFile)!.Find("cache")!;

    // ── KeyValue writer ──────────────────────────────────────────────

    /// <summary>Every value type survives a write/read/write cycle bit for bit, including Int64, which
    /// SAM's original reader threw on.</summary>
    [Fact]
    public void KeyValue_RoundTripsEveryType()
    {
        var tree = Sec("<root>", Sec("s", Int("i", -7), Flt("f", 1.5f), Str("t", "héllo"),
            new KeyValue { Name = "u", Type = KeyValueType.UInt64, Value = ulong.MaxValue, Valid = true },
            new KeyValue { Name = "l", Type = KeyValueType.Int64, Value = long.MinValue, Valid = true },
            Sec("empty")));

        using var first = new MemoryStream();
        tree.WriteAsBinary(first);
        var back = new KeyValue();
        Assert.True(back.ReadAsBinary(new MemoryStream(first.ToArray())));
        using var second = new MemoryStream();
        back.WriteAsBinary(second);

        Assert.Equal(first.ToArray(), second.ToArray());
    }

    // ── Account ──────────────────────────────────────────────────────

    [Fact]
    public void Account_PrefersMostRecentThenNewestTimestamp()
    {
        Assert.Equal(2u, SteamAccount.FromLoginUsers(
            "\"users\"{\"76561197960265729\"{\"timestamp\"\"9\"}\"76561197960265730\"{\"MostRecent\"\"1\"\"timestamp\"\"1\"}}"));
        Assert.Equal(1u, SteamAccount.FromLoginUsers(
            "\"users\"{\"76561197960265729\"{\"timestamp\"\"9\"}\"76561197960265730\"{\"timestamp\"\"1\"}}"));
        Assert.Null(SteamAccount.FromLoginUsers("\"users\"{}"));
    }

    // ── Load ─────────────────────────────────────────────────────────

    [Fact]
    public void Load_JoinsSchemaWithUnlocksAndValues()
    {
        WriteUser(Sec("1", Int("data", 0b01), Sec("AchievementTimes", Int("0", 1_700_000_000))),
                  Sec("2", Int("data", 42)), Sec("3", Flt("data", 2.5f)));

        var s = Service().Load(App);

        Assert.True(s.HasSchema);
        Assert.Equal(Acct, s.AccountId);
        var win = s.Achievements.Single(a => a.ApiName == "WIN");
        Assert.True(win.Unlocked);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), win.UnlockedAt);
        Assert.Equal("Winner", win.Name);
        Assert.EndsWith($"/{App}/WIN.jpg", win.IconUrl);
        Assert.False(s.Achievements.Single(a => a.ApiName == "LOSE").Unlocked);
        Assert.Equal(42, s.Stats.Single(x => x.ApiName == "kills").Value);
        Assert.Equal(2.5, s.Stats.Single(x => x.ApiName == "distance").Value);
        Assert.True(s.Stats.Single(x => x.ApiName == "distance").IsFloat);
    }

    /// <summary>DLC achievement sets and progress bars, laid out the way Forza Horizon 5's schema has them:
    /// <c>groups/&lt;id&gt;{ name, dlcappid }</c> beside <c>stats</c>, and <c>groupid</c> / <c>progress</c>
    /// on each achievement bit.</summary>
    [Fact]
    public void Load_ReadsAchievementSetsAndProgress()
    {
        var dlcAch = Ach(1, "DLC_WIN", "DLC winner");
        dlcAch.Children!.Add(Str("groupid", "1"));
        dlcAch.Children.Add(Sec("progress", Str("min_val", "0"), Str("max_val", "100"),
            Sec("value", Str("operation", "statvalue"), Str("operand1", "kills"))));
        Sec("<root>", Sec(App.ToString(),
            Sec("stats",
                Sec("1", Str("type", "achievements"), Sec("bits", Ach(0, "WIN", "Winner"), dlcAch)),
                Sec("2", Str("type", "int"), Str("name", "kills"), Sec("display", Str("name", "Kills")))),
            Sec("groups", Sec("1", Sec("name", Str("english", "Game: Expansion")), Str("dlcappid", "4801")))
        )).SaveAsBinary(Path.Combine(StatsDir, $"UserGameStatsSchema_{App}.bin"));
        WriteUser(Sec("1", Int("data", 0)), Sec("2", Int("data", 42)));

        var s = Service().Load(App);

        var group = Assert.Single(s.Groups);
        Assert.Equal(new AchievementGroup(1, "Game: Expansion", 4801), group);
        Assert.Null(s.Achievements.Single(a => a.ApiName == "WIN").GroupId);
        var dlc = s.Achievements.Single(a => a.ApiName == "DLC_WIN");
        Assert.Equal(1, dlc.GroupId);
        Assert.Equal(new AchievementProgress("kills", 0, 100, 42), dlc.Progress);
        Assert.Null(s.Achievements.Single(a => a.ApiName == "WIN").Progress);
    }

    [Fact]
    public void Load_WithoutSchema_SaysSo()
    {
        File.Delete(Path.Combine(StatsDir, $"UserGameStatsSchema_{App}.bin"));
        Assert.False(Service().Load(App).HasSchema);
    }

    // ── Save to file ─────────────────────────────────────────────────

    [Fact]
    public void SaveToFile_UnlockSetsBitAndTime_LockClearsBoth()
    {
        WriteUser(Sec("1", Int("data", 0)));
        var svc = Service();

        Assert.Equal(StatsSaveOutcome.SavedToFile, svc.SaveToFile(App, Edit(new() { ["LOSE"] = true })).Outcome);
        var stat = ReadCache().Find("1")!;
        Assert.Equal(0b10, (int)stat.Find("data")!.Value);
        Assert.Equal((int)_now.ToUnixTimeSeconds(), (int)stat.Find("AchievementTimes")!.Find("1")!.Value);

        svc.SaveToFile(App, Edit(new() { ["LOSE"] = false }));
        stat = ReadCache().Find("1")!;
        Assert.Equal(0, (int)stat.Find("data")!.Value);
        Assert.Null(stat.Find("AchievementTimes")!.Find("1"));
    }

    [Fact]
    public void SaveToFile_KeepsUnrelatedNodes_AndClearsPendingChanges()
    {
        WriteUser(Sec("1", Int("data", 0)), Sec("99", Int("data", 7), Str("keep", "me")));

        Service().SaveToFile(App, Edit(new() { ["WIN"] = true }));

        var cache = ReadCache();
        Assert.Equal(12345, (int)cache.Find("crc")!.Value);          // untouched
        Assert.Equal(0, (int)cache.Find("PendingChanges")!.Value);    // nothing left to upload
        Assert.Equal("me", (string)cache.Find("99")!.Find("keep")!.Value);
    }

    [Fact]
    public void SaveToFile_StatsKeepTheirStoredType()
    {
        WriteUser(Sec("2", Int("data", 1)), Sec("3", Flt("data", 1f)));

        Service().SaveToFile(App, Edit(stats: new() { ["kills"] = 9.6, ["distance"] = 3.25 }));

        var cache = ReadCache();
        Assert.Equal(KeyValueType.Int32, cache.Find("2")!.Find("data")!.Type);
        Assert.Equal(10, (int)cache.Find("2")!.Find("data")!.Value);
        Assert.Equal(KeyValueType.Float32, cache.Find("3")!.Find("data")!.Type);
        Assert.Equal(3.25f, (float)cache.Find("3")!.Find("data")!.Value);
    }

    /// <summary>The first backup is the pre-LuaTools original; a second save must not overwrite it.</summary>
    [Fact]
    public void SaveToFile_BacksUpOnlyTheOriginal()
    {
        WriteUser(Sec("1", Int("data", 0)));
        byte[] original = File.ReadAllBytes(UserFile);
        var svc = Service();

        svc.SaveToFile(App, Edit(new() { ["WIN"] = true }));
        svc.SaveToFile(App, Edit(new() { ["LOSE"] = true }));

        Assert.Equal(original, File.ReadAllBytes(UserFile + ".bak"));
    }

    [Fact]
    public void SaveToFile_CreatesTheFileWhenSteamHasNone()
    {
        Assert.False(File.Exists(UserFile));
        Service().SaveToFile(App, Edit(new() { ["WIN"] = true }));
        Assert.Equal(1, (int)ReadCache().Find("1")!.Find("data")!.Value);
    }

    /// <summary>Steam rewrites the file from memory on exit, so a write while it runs would be lost.</summary>
    [Fact]
    public void SaveToFile_RefusesWhileSteamRuns()
    {
        WriteUser(Sec("1", Int("data", 0)));
        byte[] before = File.ReadAllBytes(UserFile);
        _steamRunning = true;

        Assert.Equal(StatsSaveOutcome.Failed, Service().SaveToFile(App, Edit(new() { ["WIN"] = true })).Outcome);
        Assert.Equal(before, File.ReadAllBytes(UserFile));
    }

    [Fact]
    public async Task SaveAsync_RoutesLiveWhileSteamRuns()
    {
        _steamRunning = true;
        long? sentApp = null;
        var svc = Service((app, _, _) => { sentApp = app; return Task.FromResult(new StatsSaveResult(StatsSaveOutcome.SavedLive)); });

        var r = await svc.SaveAsync(App, Edit(new() { ["WIN"] = true }));

        Assert.Equal(StatsSaveOutcome.SavedLive, r.Outcome);
        Assert.Equal(App, sentApp);
        Assert.False(File.Exists(UserFile)); // the file path was never taken
    }

    /// <summary>Steam can answer the store with a failure after it already applied the change (seen live on
    /// an unowned game: unlock popups shown, file written, reply was result 2). The file decides.</summary>
    [Fact]
    public async Task SaveAsync_LiveRefusalButChangeOnDisk_CountsAsSaved()
    {
        _steamRunning = true;
        WriteUser(Sec("1", Int("data", 0)), Sec("2", Int("data", 1)));
        var r = await Service((_, _, _) =>
        {
            WriteUser(Sec("1", Int("data", 0b01)), Sec("2", Int("data", 7))); // what Steam wrote anyway
            return Task.FromResult(new StatsSaveResult(StatsSaveOutcome.LiveRejected, "result 2"));
        }).SaveAsync(App, Edit(new() { ["WIN"] = true }, new() { ["kills"] = 7 }));

        Assert.Equal(StatsSaveOutcome.SavedLive, r.Outcome);
    }

    [Fact]
    public async Task SaveAsync_LiveRefusalAndNothingOnDisk_StaysRejected()
    {
        _steamRunning = true;
        WriteUser(Sec("1", Int("data", 0)));
        var r = await Service((_, _, _) => Task.FromResult(new StatsSaveResult(StatsSaveOutcome.LiveRejected, "result 2")))
            .SaveAsync(App, Edit(new() { ["WIN"] = true }));

        Assert.Equal(StatsSaveOutcome.LiveRejected, r.Outcome);
        Assert.Equal("result 2", r.Error);
    }

    // ── CloudRedirect ────────────────────────────────────────────────

    [Fact]
    public void SaveToFile_MirrorsUnlocksIntoCloudRedirect()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CrFile)!);
        File.WriteAllText(CrFile, """{"crc_stats":5,"achievements":[],"other":"kept"}""");
        WriteUser(Sec("1", Int("data", 0)));

        Assert.True(Service().Load(App).CloudRedirectManaged);
        var result = Service().SaveToFile(App, Edit(new() { ["LOSE"] = true }));
        Assert.True(result.Outcome == StatsSaveOutcome.SavedToFile, result.Error);

        var json = JsonNode.Parse(File.ReadAllText(CrFile))!;
        var block = json["achievements"]!.AsArray().Single()!;
        Assert.Equal(1, (int)block["stat_id"]!);
        Assert.Equal(0b10, (long)block["bits"]!);
        Assert.Equal(_now.ToUnixTimeSeconds(), (long)block["unlock_times"]![1]!);
        Assert.Equal("kept", (string)json["other"]!);
    }

    /// <summary>
    /// An offline unlock still gets a note, with an empty lock list. Without it CR loads the edit on start but
    /// never uploads it until that game itself makes CR save.
    /// </summary>
    [Fact]
    public void SaveToFile_UnlockOnCloudRedirect_LeavesAnUploadNote()
    {
        MakeCloudRedirectGame("""{"achievements":[]}""");
        WriteUser(Sec("1", Int("data", 0)));

        Service().SaveToFile(App, Edit(new() { ["WIN"] = true }));

        Assert.Empty(Note()[Acct.ToString()]![App.ToString()]!.AsArray());
    }

    /// <summary>
    /// A lock clears the bit, its time and the mirrored stat value in CR's copy, and names the achievement in
    /// the note so CR removes it after merging the cloud instead of ORing it back.
    /// </summary>
    [Fact]
    public void SaveToFile_LockOnCloudRedirect_ClearsCopyAndListsItInTheNote()
    {
        MakeCloudRedirectGame("""
            {"stats":[{"id":1,"value":3}],
             "achievements":[{"stat_id":1,"bits":3,"unlock_times":[1700000000,1700000001]}]}
            """);
        WriteUser(Sec("1", Int("data", 0b11), Sec("AchievementTimes", Int("0", 1), Int("1", 2))));

        var r = Service().SaveToFile(App, Edit(new() { ["WIN"] = false }));
        Assert.True(r.Outcome == StatsSaveOutcome.SavedToFile, r.Error);

        var cr = JsonNode.Parse(File.ReadAllText(CrFile))!;
        var block = cr["achievements"]![0]!;
        Assert.Equal(0b10, (long)block["bits"]!);
        Assert.Equal(0, (long)block["unlock_times"]![0]!);
        Assert.Equal(1700000001, (long)block["unlock_times"]![1]!); // the kept one keeps its real date
        Assert.Equal(0b10, (long)cr["stats"]![0]!["value"]!);

        var listed = Note()[Acct.ToString()]![App.ToString()]!.AsArray().Single()!;
        Assert.Equal("WIN", (string)listed["name"]!);
        Assert.Equal(1, (long)listed["stat"]!);
        Assert.Equal(0, (long)listed["bit"]!);
    }

    /// <summary>Unlocking again before CR has read the note must drop the pending lock, or CR would re-lock
    /// what the user just unlocked.</summary>
    [Fact]
    public void SaveToFile_UnlockingAgain_DropsThePendingLock()
    {
        MakeCloudRedirectGame("""{"achievements":[]}""");
        WriteUser(Sec("1", Int("data", 1)));
        var svc = Service();

        svc.SaveToFile(App, Edit(new() { ["WIN"] = false, ["LOSE"] = false }));
        svc.SaveToFile(App, Edit(new() { ["WIN"] = true }));

        var names = Note()[Acct.ToString()]![App.ToString()]!.AsArray().Select(n => (string)n!["name"]!).ToList();
        Assert.Equal(["LOSE"], names);
    }

    [Fact]
    public void SaveToFile_KeepsOtherAccountsAndGamesInTheNote()
    {
        MakeCloudRedirectGame("""{"achievements":[]}""");
        File.WriteAllText(NoteFile, """{"42":{"10":[]},"%ACCT%":{"730":[{"name":"X","stat":2,"bit":3}]}}"""
            .Replace("%ACCT%", Acct.ToString()));
        WriteUser(Sec("1", Int("data", 0)));

        Service().SaveToFile(App, Edit(new() { ["WIN"] = true }));

        var note = Note();
        Assert.NotNull(note["42"]!["10"]);
        Assert.Equal("X", (string)note[Acct.ToString()]!["730"]![0]!["name"]!);
        Assert.NotNull(note[Acct.ToString()]![App.ToString()]);
    }


    /// <summary>
    /// A lock on a CR game only sticks through the note CR reads at startup, so it never goes live: Steam is
    /// closed around the file write and reopened after.
    /// </summary>
    [Fact]
    public async Task SaveAsync_LockOnCloudRedirect_RestartsSteamAroundTheFileWrite()
    {
        MakeCloudRedirectGame("""{"achievements":[]}""");
        WriteUser(Sec("1", Int("data", 1)));
        _steamRunning = true;
        bool wentLive = false;

        var r = await Service((_, _, _) => { wentLive = true; return Task.FromResult(new StatsSaveResult(StatsSaveOutcome.SavedLive)); })
            .SaveAsync(App, Edit(new() { ["WIN"] = false }));

        Assert.Equal(StatsSaveOutcome.SavedToFile, r.Outcome);
        Assert.False(wentLive);
        Assert.Equal(["stop", "start"], _steamCalls);
        Assert.Equal(0, (int)ReadCache().Find("1")!.Find("data")!.Value);
    }

    // ── Fetching an achievement list Steam never downloaded ──────────

    /// <summary>A request with nothing to change is a fetch: it must not go on to StoreStats.</summary>
    [Fact]
    public void Helper_EmptyRequestIsFetchOnly()
    {
        Assert.True(StatsHelper.IsFetchOnly(new([], [])));
        Assert.False(StatsHelper.IsFetchOnly(new(new() { ["WIN"] = true }, [])));
        Assert.False(StatsHelper.IsFetchOnly(new([], new() { ["kills"] = 1 })));
    }

    /// <summary>Only Steam can download the list, so with it closed there's nothing to try.</summary>
    [Fact]
    public async Task FetchSchema_WithSteamClosed_DoesNothing()
    {
        bool called = false;
        var svc = Service((_, _, _) => { called = true; return Task.FromResult(new StatsSaveResult(StatsSaveOutcome.SavedLive)); });

        Assert.False((await svc.FetchSchemaAsync(App)).Fetched);
        Assert.False(called);
    }

    /// <summary>A failed request is reported as such, so the tab doesn't claim the game has no achievements.</summary>
    [Fact]
    public async Task FetchSchema_HelperFails_ReportsTheError()
    {
        File.Delete(Path.Combine(StatsDir, $"UserGameStatsSchema_{App}.bin"));
        _steamRunning = true;
        var svc = Service((_, _, _) => Task.FromResult(new StatsSaveResult(StatsSaveOutcome.LiveRejected, "boom")));

        var started = DateTime.UtcNow;
        Assert.Equal((false, "boom"), await svc.FetchSchemaAsync(App));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2)); // no waiting for a file that won't come
    }

    /// <summary>With Steam open the helper is asked for an empty (fetch-only) save, and success means the
    /// schema file Steam writes as a result is now on disk.</summary>
    [Fact]
    public async Task FetchSchema_WithSteamOpen_AsksSteamAndReportsTheFile()
    {
        string schema = Path.Combine(StatsDir, $"UserGameStatsSchema_{App}.bin");
        File.Delete(schema);
        _steamRunning = true;
        GameStatsEdit? sent = null;
        var svc = Service((_, edit, _) =>
        {
            sent = edit;
            WriteSchema(); // what Steam does when the stats are requested
            return Task.FromResult(new StatsSaveResult(StatsSaveOutcome.SavedLive));
        });

        Assert.Equal(((bool, string?))(true, null), await svc.FetchSchemaAsync(App));
        Assert.NotNull(sent);
        Assert.Empty(sent!.Achievements);
        Assert.Empty(sent.Stats);
    }

    /// <summary>Steam writes the list a moment AFTER the helper exits, so the fetch waits for it instead of
    /// reading "nothing came" straight away.</summary>
    [Fact]
    public async Task FetchSchema_SteamWritesAfterTheHelperExits_StillCounts()
    {
        string schema = Path.Combine(StatsDir, $"UserGameStatsSchema_{App}.bin");
        File.Delete(schema);
        _steamRunning = true;
        var svc = Service((_, _, _) =>
        {
            _ = Task.Delay(400).ContinueWith(_ => WriteSchema());
            return Task.FromResult(new StatsSaveResult(StatsSaveOutcome.SavedLive));
        });

        Assert.True((await svc.FetchSchemaAsync(App)).Fetched);
    }

    /// <summary>Unlocks on a CR game still save live: CR captures Steam's store and uploads it at once.</summary>
    [Fact]
    public async Task SaveAsync_UnlockOnCloudRedirect_StaysLive()
    {
        MakeCloudRedirectGame("""{"achievements":[]}""");
        _steamRunning = true;

        var r = await Service().SaveAsync(App, Edit(new() { ["WIN"] = true }));

        Assert.Equal(StatsSaveOutcome.SavedLive, r.Outcome);
        Assert.Empty(_steamCalls);
    }

    // ── Playtime ─────────────────────────────────────────────────────

    private const string LocalConfig =
        "\"UserLocalConfigStore\"\n{\n\t\"Software\"\n\t{\n\t\t\"Valve\"\n\t\t{\n\t\t\t\"Steam\"\n\t\t\t{\n" +
        "\t\t\t\t\"apps\"\n\t\t\t\t{\n" +
        "\t\t\t\t\t\"730\"\n\t\t\t\t\t{\n\t\t\t\t\t\t\"LastPlayed\"\t\t\"1\"\n\t\t\t\t\t\t\"Playtime\"\t\t\"86\"\n\t\t\t\t\t}\n" +
        "\t\t\t\t\t\"440\"\n\t\t\t\t\t{\n\t\t\t\t\t\t\"cloud\"\n\t\t\t\t\t\t{\n\t\t\t\t\t\t\t\"Playtime\"\t\t\"999\"\n\t\t\t\t\t\t}\n\t\t\t\t\t}\n" +
        "\t\t\t\t}\n\t\t\t}\n\t\t}\n\t}\n\t\"apps\"\n\t{\n\t\t\"730\"\n\t\t{\n\t\t\t\"Playtime\"\t\t\"5\"\n\t\t}\n\t}\n}\n";

    [Fact]
    public void Playtime_ReadsOnlyTheSteamAppsBlock()
    {
        Assert.Equal(86, PlaytimeService.GetMinutes(LocalConfig, 730)); // not the decoy top-level "apps"
        Assert.Null(PlaytimeService.GetMinutes(LocalConfig, 440));      // a nested "Playtime" isn't the app's
        Assert.Null(PlaytimeService.GetMinutes(LocalConfig, 570));
    }

    [Fact]
    public void Playtime_ReplaceChangesOnlyTheValue()
    {
        string updated = PlaytimeService.SetMinutes(LocalConfig, 730, 1234)!;
        Assert.Equal(LocalConfig.Replace("\"Playtime\"\t\t\"86\"", "\"Playtime\"\t\t\"1234\""), updated);
        Assert.Equal(1234, PlaytimeService.GetMinutes(updated, 730));
    }

    [Fact]
    public void Playtime_InsertsIntoAnExistingBlock_LeavingNestedValuesAlone()
    {
        string updated = PlaytimeService.SetMinutes(LocalConfig, 440, 60)!;
        Assert.Equal(60, PlaytimeService.GetMinutes(updated, 440));
        Assert.Contains("\"Playtime\"\t\t\"999\"", updated); // the nested one is untouched
        Assert.Equal(86, PlaytimeService.GetMinutes(updated, 730));
    }

    [Fact]
    public void Playtime_AddsABlockForANewApp()
    {
        string updated = PlaytimeService.SetMinutes(LocalConfig, 570, 30)!;
        Assert.Equal(30, PlaytimeService.GetMinutes(updated, 570));
        Assert.Equal(86, PlaytimeService.GetMinutes(updated, 730));
    }
}
