using System.IO;
using System.Net;
using System.Net.Http;
using LuaToolsGui.Services;
using LuaToolsGui.Services.Downloads;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LuaToolsGui.Tests;

/// <summary>
/// Tests for the post-install installability fix: a lua added through the app must end up with active
/// manifest pins and manifests in depotcache, or Steam shows "NO INTERNET CONNECTION" for an app the
/// user doesn't own.
/// </summary>
public class LuaInstallabilityTests
{
    private const long AppId = 264710;
    private const long WindowsDepot = 264712;
    private const long MacDepot = 264713;
    private const long SharedDepot = 228985;
    private const long OwnerApp = 228980;

    private const string LuieLua = """
        addappid(264710, 1, "basekey")
        addappid(264712, 1, "key1")
        -- setManifestid(264712, "4495119477327785570", 7038266148)
        addappid(264713, 1, "key2")
        -- setManifestid(264713, "6303477024342771846", 7024278574)
        addappid(228985, 1, "key3")
        """;

    private const string WindowsOnlyLua = """
        addappid(264710, 1, "basekey")
        addappid(264712, 1, "key1")
        -- setManifestid(264712, "4495119477327785570", 7038266148)
        """;

    private const string SharedOnlyLua = """
        addappid(264710, 1, "basekey")
        addappid(228985, 1, "key3")
        """;

    private static string AppJson(long appId, string depots) =>
        "{\"data\":{\"" + appId + "\":{\"depots\":{" + depots + "}}}}";

    private static string DepotJson(long depotId, string? gid = null, long size = 0,
        string? os = null, string? language = null, long? fromApp = null, long? dlcApp = null)
    {
        var parts = new List<string>();
        if (gid is not null)
            parts.Add($"\"manifests\":{{\"public\":{{\"gid\":\"{gid}\",\"size\":\"{size}\"}}}}");
        if (os is not null || language is not null)
        {
            var cfg = new List<string>();
            if (os is not null) cfg.Add($"\"oslist\":\"{os}\"");
            if (language is not null) cfg.Add($"\"language\":\"{language}\"");
            parts.Add("\"config\":{" + string.Join(",", cfg) + "}");
        }
        if (fromApp is not null) parts.Add($"\"depotfromapp\":\"{fromApp}\"");
        if (dlcApp is not null) parts.Add($"\"dlcappid\":\"{dlcApp}\"");
        return $"\"{depotId}\":{{{string.Join(",", parts)}}}";
    }

    private static string StandardAppJson() => AppJson(AppId, string.Join(",",
        DepotJson(WindowsDepot, "4495119477327785570", 7038266148, os: "windows"),
        DepotJson(MacDepot, "6303477024342771846", 7024278574, os: "macos"),
        DepotJson(SharedDepot, fromApp: OwnerApp)));

    private static string StandardOwnerJson() => AppJson(OwnerApp,
        DepotJson(SharedDepot, "3966345552745568756", 13699237, os: "windows"));

    private sealed class StubHandler(Dictionary<long, string> bodies) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string idText = request.RequestUri!.AbsolutePath.Split('/').Last();
            if (!long.TryParse(idText, out long id) || !bodies.TryGetValue(id, out var body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body),
            });
        }
    }

    private sealed class FakeFetcher : IManifestFetcher
    {
        public bool CanFetch { get; set; } = true;
        public HashSet<(long DepotId, string ManifestId)> Cached { get; } = [];
        public List<(long DepotId, string ManifestId)> Fetched { get; } = [];
        public Func<long, string, Exception?>? Fail { get; set; }

        public bool IsCached(long depotId, string manifestId) => Cached.Contains((depotId, manifestId));

        public Task<string> EnsureManifestAsync(long depotId, string manifestId,
            IProgress<DownloadProgress>? progress, CancellationToken ct)
        {
            if (Fail?.Invoke(depotId, manifestId) is { } ex) throw ex;
            Fetched.Add((depotId, manifestId));
            Cached.Add((depotId, manifestId));
            return Task.FromResult($"{depotId}_{manifestId}.manifest");
        }
    }

    private sealed class Workspace : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "luatools_test_" + Guid.NewGuid().ToString("N"));
        public string PlugDir => Path.Combine(Root, "stplug-in");
        public string VaultRoot => Path.Combine(Root, "vault");

        public Workspace()
        {
            Directory.CreateDirectory(PlugDir);
            Directory.CreateDirectory(VaultRoot);
        }

        public string WriteLua(string text)
        {
            string path = Path.Combine(PlugDir, $"{AppId}.lua");
            File.WriteAllText(path, text);
            return path;
        }

        public void Dispose()
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
        }
    }

    private static LuaInstallabilityService Service(
        Workspace ws, FakeFetcher fetcher, string? appJson = null, string? ownerJson = null)
    {
        var bodies = new Dictionary<long, string>
        {
            [AppId] = appJson ?? StandardAppJson(),
            [OwnerApp] = ownerJson ?? StandardOwnerJson(),
        };
        var depotInfo = new SteamDepotInfo(new StubHandler(bodies));
        var vault = new LuaVault(() => ws.PlugDir, ws.VaultRoot);
        return new LuaInstallabilityService(depotInfo, fetcher, vault);
    }

    // ── Planner ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Planner_UsesExistingPinWhenNotPreferringPublic()
    {
        var parsed = LuaFileParser.ParseText(WindowsOnlyLua, AppId)!;
        var depots = new Dictionary<long, ContentDepot>
        {
            [WindowsDepot] = new(WindowsDepot, 7038266148, null, false, "windows", null, "9999999999999999999"),
        };

        var (plans, unresolved, skipped) = InstallabilityPlanner.Build(
            parsed, AppId, depots, preferPublic: false, steamLanguage: "english");

        var plan = Assert.Single(plans);
        Assert.Equal(WindowsDepot, plan.DepotId);
        Assert.Equal("4495119477327785570", plan.ManifestId);
        Assert.Equal(7038266148, plan.Size);
        Assert.Empty(unresolved);
        Assert.Empty(skipped);
    }

    [Fact]
    public void Planner_PrefersPublicManifestWhenAutoUpdateIsOn()
    {
        var parsed = LuaFileParser.ParseText(WindowsOnlyLua, AppId)!;
        var depots = new Dictionary<long, ContentDepot>
        {
            [WindowsDepot] = new(WindowsDepot, 7038266148, null, false, "windows", null, "9999999999999999999"),
        };

        var (plans, _, _) = InstallabilityPlanner.Build(
            parsed, AppId, depots, preferPublic: true, steamLanguage: "english");

        var plan = Assert.Single(plans);
        Assert.Equal("9999999999999999999", plan.ManifestId);
    }

    [Fact]
    public void Planner_ResolvesMissingPinFromPublicManifest()
    {
        var parsed = LuaFileParser.ParseText(SharedOnlyLua, AppId)!;
        var depots = new Dictionary<long, ContentDepot>
        {
            [SharedDepot] = new(SharedDepot, 13699237, null, true, "windows", null, "3966345552745568756"),
        };

        var (plans, _, _) = InstallabilityPlanner.Build(
            parsed, AppId, depots, preferPublic: false, steamLanguage: "english");

        var plan = Assert.Single(plans);
        Assert.Equal(SharedDepot, plan.DepotId);
        Assert.Equal("3966345552745568756", plan.ManifestId);
        Assert.Null(plan.ExistingPin);
    }

    [Fact]
    public void Planner_ReportsUnresolvedWhenNoPinAndNoPublicManifest()
    {
        var parsed = LuaFileParser.ParseText(SharedOnlyLua, AppId)!;
        var depots = new Dictionary<long, ContentDepot>
        {
            [SharedDepot] = new(SharedDepot, 0, null, true, null, null, null),
        };

        var (plans, unresolved, _) = InstallabilityPlanner.Build(
            parsed, AppId, depots, preferPublic: false, steamLanguage: "english");

        Assert.Empty(plans);
        Assert.Contains(SharedDepot, unresolved);
    }

    [Fact]
    public void Planner_SkipsOtherPlatformsAndLanguages()
    {
        const string lua = """
            addappid(264710, 1, "basekey")
            addappid(264712, 1, "key1")
            setManifestid(264712, "111", 1)
            addappid(264713, 1, "key2")
            setManifestid(264713, "222", 2)
            addappid(1091502, 1, "key3")
            setManifestid(1091502, "333", 3)
            """;
        var parsed = LuaFileParser.ParseText(lua, AppId)!;
        var depots = new Dictionary<long, ContentDepot>
        {
            [264712] = new(264712, 1, null, false, "windows", null, "111"),
            [264713] = new(264713, 2, null, false, "macos", null, "222"),
            [1091502] = new(1091502, 3, null, false, "windows", "polish", "333"),
        };

        var (plans, _, skipped) = InstallabilityPlanner.Build(
            parsed, AppId, depots, preferPublic: false, steamLanguage: "english");

        Assert.Equal(264712, Assert.Single(plans).DepotId);
        Assert.Contains(264713, skipped);
        Assert.Contains(1091502, skipped);
    }

    [Fact]
    public void Planner_IgnoresBaseAppAndBareDlcEntitlements()
    {
        const string lua = """
            addappid(264710, 1, "basekey")
            addappid(1619300)
            addappid(1619301, 1, "key")
            setManifestid(1619301, "8891334160387689213", 405025205)
            """;
        var parsed = LuaFileParser.ParseText(lua, AppId)!;
        var depots = new Dictionary<long, ContentDepot>
        {
            [1619301] = new(1619301, 405025205, 1619300, false, null, null, "8891334160387689213"),
        };

        var (plans, _, _) = InstallabilityPlanner.Build(
            parsed, AppId, depots, preferPublic: false, steamLanguage: "english");

        Assert.Equal(1619301, Assert.Single(plans).DepotId);
    }

    // ── LuaEditor.EnsurePin ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void EnsurePin_UncommentsExistingPinAndKeepsTrailingComment()
    {
        const string lua = "-- setManifestid(264712, \"4495119477327785570\", 7038266148) -- windows\r\naddappid(264712)";

        string result = LuaEditor.EnsurePin(lua, 264712, "4495119477327785570", 7038266148);

        Assert.StartsWith("setManifestid(264712, \"4495119477327785570\", 7038266148) -- windows\r\n", result);
    }

    [Fact]
    public void EnsurePin_AppendsMissingPinWithCrlf()
    {
        const string lua = "addappid(264710)\r\naddappid(228985, 1, \"key\")\r\n";

        string result = LuaEditor.EnsurePin(lua, 228985, "3966345552745568756", 13699237);

        Assert.EndsWith("addappid(228985, 1, \"key\")\r\nsetManifestid(228985, \"3966345552745568756\", 13699237)", result);
    }

    [Fact]
    public void EnsurePin_UpdatesManifestIdAndKeepsExistingSizeWhenSizeUnknown()
    {
        const string lua = "setManifestid(264712, \"111\", 7038266148)";

        string result = LuaEditor.EnsurePin(lua, 264712, "222", size: null);

        Assert.Equal("setManifestid(264712, \"222\", 7038266148)", result);
    }

    [Fact]
    public void EnsurePin_PreservesIndentation()
    {
        const string lua = "    --setManifestid(228985,\"222222222\")";

        string result = LuaEditor.EnsurePin(lua, 228985, "222222222");

        Assert.Equal("    setManifestid(228985, \"222222222\")", result);
    }

    // ── Service ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task EnsureInstallable_UncommentsPinsAndAddsMissingSharedPin()
    {
        using var ws = new Workspace();
        string luaPath = ws.WriteLua(LuieLua);
        var fetcher = new FakeFetcher();
        var service = Service(ws, fetcher);

        var result = await service.EnsureInstallableAsync(
            AppId, luaPath, preferPublic: false, steamLanguage: "english");

        Assert.True(result.Ok);
        Assert.Equal(2, result.ManifestsInstalled);
        Assert.Equal(2, result.PinsUpdated);
        Assert.Empty(result.Failed);
        Assert.Empty(result.Unresolved);
        Assert.Contains((WindowsDepot, "4495119477327785570"), fetcher.Fetched);
        Assert.Contains((SharedDepot, "3966345552745568756"), fetcher.Fetched);

        string text = File.ReadAllText(luaPath);
        Assert.Contains("setManifestid(264712, \"4495119477327785570\", 7038266148)", text);
        Assert.Contains("setManifestid(228985, \"3966345552745568756\", 13699237)", text);
        Assert.DoesNotContain("-- setManifestid(264712", text);
    }

    [Fact]
    public async Task EnsureInstallable_PreferPublicUpdatesPinToLatest()
    {
        using var ws = new Workspace();
        string luaPath = ws.WriteLua(LuieLua);
        var fetcher = new FakeFetcher();
        string appJson = AppJson(AppId, string.Join(",",
            DepotJson(WindowsDepot, "9999999999999999999", 7038266148, os: "windows"),
            DepotJson(SharedDepot, fromApp: OwnerApp)));
        var service = Service(ws, fetcher, appJson);

        var result = await service.EnsureInstallableAsync(
            AppId, luaPath, preferPublic: true, steamLanguage: "english");

        Assert.True(result.Ok);
        Assert.Contains((WindowsDepot, "9999999999999999999"), fetcher.Fetched);
        Assert.Contains("setManifestid(264712, \"9999999999999999999\", 7038266148)", File.ReadAllText(luaPath));
    }

    [Fact]
    public async Task EnsureInstallable_FetchFailureKeepsLuaAndReports()
    {
        using var ws = new Workspace();
        string luaPath = ws.WriteLua(LuieLua);
        var fetcher = new FakeFetcher
        {
            Fail = (depot, _) => depot == WindowsDepot ? new InvalidOperationException("boom") : null,
        };
        var service = Service(ws, fetcher);

        var result = await service.EnsureInstallableAsync(
            AppId, luaPath, preferPublic: false, steamLanguage: "english");

        Assert.False(result.Ok);
        Assert.Equal(1, result.ManifestsInstalled);
        Assert.Single(result.Failed);
        Assert.Equal(WindowsDepot, result.Failed[0].DepotId);
        Assert.True(File.Exists(luaPath));
        // The pin is still written so a later retry (or a manual manifest download) works.
        Assert.Contains("setManifestid(264712, \"4495119477327785570\"", File.ReadAllText(luaPath));
    }

    [Fact]
    public async Task EnsureInstallable_GuestNeedsSignIn()
    {
        using var ws = new Workspace();
        string luaPath = ws.WriteLua(LuieLua);
        var fetcher = new FakeFetcher { CanFetch = false };
        var service = Service(ws, fetcher);

        var result = await service.EnsureInstallableAsync(
            AppId, luaPath, preferPublic: false, steamLanguage: "english");

        Assert.False(result.Ok);
        Assert.True(result.NeedsSignIn);
        Assert.Empty(fetcher.Fetched);
        Assert.True(File.Exists(luaPath));
    }

    [Fact]
    public async Task EnsureInstallable_CachedManifestsAreNotFetched()
    {
        using var ws = new Workspace();
        string luaPath = ws.WriteLua(LuieLua);
        var fetcher = new FakeFetcher();
        fetcher.Cached.Add((WindowsDepot, "4495119477327785570"));
        fetcher.Cached.Add((SharedDepot, "3966345552745568756"));
        var service = Service(ws, fetcher);

        var result = await service.EnsureInstallableAsync(
            AppId, luaPath, preferPublic: false, steamLanguage: "english");

        Assert.True(result.Ok);
        Assert.Equal(0, result.ManifestsInstalled);
        Assert.Equal(2, result.ManifestsAlreadyPresent);
        Assert.Empty(fetcher.Fetched);
    }

    [Fact]
    public async Task EnsureInstallable_DlcUnlockLuaNeedsNoManifests()
    {
        using var ws = new Workspace();
        string luaPath = ws.WriteLua("addappid(264710, 1, \"basekey\")\naddappid(1619300)\n");
        var fetcher = new FakeFetcher();
        var service = Service(ws, fetcher);

        var result = await service.EnsureInstallableAsync(
            AppId, luaPath, preferPublic: false, steamLanguage: "english");

        Assert.True(result.Ok);
        Assert.Equal(0, result.ManifestsInstalled);
        Assert.Empty(fetcher.Fetched);
    }

    [Fact]
    public async Task EnsureInstallable_UnresolvedDepotIsReported()
    {
        using var ws = new Workspace();
        string luaPath = ws.WriteLua(LuieLua);
        var fetcher = new FakeFetcher();
        string appJson = AppJson(AppId, string.Join(",",
            DepotJson(WindowsDepot, "4495119477327785570", 7038266148, os: "windows"),
            DepotJson(SharedDepot, fromApp: OwnerApp)));
        string ownerJson = AppJson(OwnerApp, DepotJson(SharedDepot, os: "windows"));
        var service = Service(ws, fetcher, appJson, ownerJson);

        var result = await service.EnsureInstallableAsync(
            AppId, luaPath, preferPublic: false, steamLanguage: "english");

        Assert.False(result.Ok);
        Assert.Contains(SharedDepot, result.Unresolved);
    }

    // ── DI graph ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The installability service is resolved through IManifestFetcher; a missing registration would
    /// only show up as a startup crash in the real app. Build the same graph the app does.
    /// </summary>
    [Fact]
    public void AppServices_ResolveInstallabilityGraph()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        LuaToolsGui.App.ConfigureServices(services);
        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IManifestFetcher>());
        Assert.NotNull(provider.GetRequiredService<LuaInstallabilityService>());
        Assert.NotNull(provider.GetRequiredService<ManifestJobFactory>());
        Assert.NotNull(provider.GetRequiredService<LuaToolsGui.ViewModels.DropInstallViewModel>());
    }

    // ── LuaInstaller keeps pins ──────────────────────────────────────────────────────────────────

    [Fact]
    public void InstallLua_KeepsPinsAndReportsBuildId()
    {
        using var ws = new Workspace();
        string steamRoot = Path.Combine(ws.Root, "steam");
        Directory.CreateDirectory(Path.Combine(steamRoot, "config", "stplug-in"));
        Directory.CreateDirectory(Path.Combine(steamRoot, "depotcache"));

        string source = Path.Combine(ws.Root, "264710_12345.lua");
        File.WriteAllText(source, "addappid(264710)\nsetManifestid(264712, \"4495119477327785570\", 7038266148)\n");

        var steam = new SteamService(steamRoot);
        var cache = new CacheService(Path.Combine(ws.Root, "cache"));
        var vault = new LuaVault(() => steam.StPlugInDir, ws.VaultRoot);
        var installer = new LuaInstaller(steam, cache, vault);

        var result = installer.InstallLua(source, AppId);

        Assert.True(result.LuaInstalled);
        Assert.Equal("12345", result.BuildId);
        string installed = File.ReadAllText(Path.Combine(steamRoot, "config", "stplug-in", "264710.lua"));
        Assert.Contains("setManifestid(264712, \"4495119477327785570\", 7038266148)", installed);
        Assert.DoesNotContain("-- setManifestid", installed);
    }
}
