using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace LuaToolsGui.Services.GameData;

/// <summary>Wire format between the app and its <c>--stats-helper</c> process (one JSON line each way).</summary>
internal sealed record StatsHelperRequest(Dictionary<string, bool> Achievements, Dictionary<string, double> Stats);

internal sealed record StatsHelperResponse(bool Ok, string? Error = null, int? SteamResult = null);

/// <summary>
/// Launches <c>LuaTools.exe --stats-helper &lt;appid&gt;</c> to save through Steam's own stats API.
/// </summary>
/// <remarks>
/// A separate process because SAM.API's <c>Client.Initialize(appId)</c> sets <c>SteamAppId</c> for the
/// whole process and binds it to that one game — SAM itself runs one <c>SAM.Game.exe</c> per game for the
/// same reason. The main app must never be bound to a game, or Steam would show the user playing it for
/// as long as LuaTools is open.
/// </remarks>
public class StatsHelperClient
{
    /// <summary>Long enough for Steam to answer RequestUserStats + StoreStats on a slow connection.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public async Task<StatsSaveResult> SaveAsync(long appId, GameStatsEdit edit, CancellationToken ct = default)
    {
        string? exe = Environment.ProcessPath;
        if (exe is null) return new(StatsSaveOutcome.Failed, "Can't locate LuaTools.exe.");

        var psi = new ProcessStartInfo(exe, $"--stats-helper {appId}")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            // Not our install folder: a helper that outlived us would otherwise hold it as its working
            // directory and block the auto-updater from replacing it.
            WorkingDirectory = Path.GetTempPath(),
        };

        try
        {
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("helper didn't start");
            await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(
                new StatsHelperRequest(new(edit.Achievements), new(edit.Stats))));
            proc.StandardInput.Close();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            string? line;
            try
            {
                line = await proc.StandardOutput.ReadLineAsync(timeout.Token);
                await proc.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested) throw;
                return new(StatsSaveOutcome.LiveRejected, "Steam didn't answer in time.");
            }

            var resp = line is null ? null : JsonSerializer.Deserialize<StatsHelperResponse>(line);
            return resp is { Ok: true }
                ? new(StatsSaveOutcome.SavedLive)
                : new(StatsSaveOutcome.LiveRejected, resp?.Error ?? "No answer from the helper.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new(StatsSaveOutcome.Failed, ex.Message);
        }
    }
}

/// <summary>
/// The <c>--stats-helper</c> process body: bind to one game through SAM.API, apply the edit, store it,
/// and report Steam's verdict. Runs before any WPF or single-instance logic in <see cref="Program.Main"/>.
/// </summary>
internal static class StatsHelper
{
    private const int SteamOk = 1; // k_EResultOK

    /// <summary>
    /// A request with nothing to change just makes Steam fetch the game's stats, which is also what makes
    /// Steam download and write <c>UserGameStatsSchema_&lt;app&gt;.bin</c> for a game it never had the list
    /// for. That's how SAM gets the list too. Nothing is stored afterwards: there's nothing to store.
    /// </summary>
    internal static bool IsFetchOnly(StatsHelperRequest req) => req.Achievements.Count == 0 && req.Stats.Count == 0;

    public static int Run(long appId)
    {
        try
        {
            var req = JsonSerializer.Deserialize<StatsHelperRequest>(Console.In.ReadLine() ?? "")
                      ?? throw new InvalidDataException("empty request");
            var resp = Apply(appId, req);
            Console.Out.WriteLine(JsonSerializer.Serialize(resp));
            return resp.Ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(new StatsHelperResponse(false, ex.Message)));
            return 1;
        }
    }

    private static StatsHelperResponse Apply(long appId, StatsHelperRequest req)
    {
        using var client = new SAM.API.Client();
        try { client.Initialize(appId); }
        catch (Exception ex) { return new(false, "Steam refused to open this game: " + ex.Message); }

        int? received = null, stored = null;
        client.CreateAndRegisterCallback<SAM.API.Callbacks.UserStatsReceived>().OnRun += p => received = p.Result;
        client.CreateAndRegisterCallback<SAM.API.Callbacks.UserStatsStored>().OnRun += p => stored = p.Result;

        // Steam won't accept Set* calls until the current stats are loaded.
        client.SteamUserStats.RequestUserStats(client.SteamUser.GetSteamId());
        if (!Pump(client, () => received is not null) || received != SteamOk)
            return new(false, "Steam didn't load this game's stats.", received);

        if (IsFetchOnly(req)) return new(true, null, received); // the fetch itself was the point

        var failed = new List<string>();
        foreach (var (name, unlock) in req.Achievements)
            if (!client.SteamUserStats.SetAchievement(name, unlock)) failed.Add(name);

        foreach (var (name, value) in req.Stats)
        {
            // The API is typed: an int stat only accepts the int overload, so ask which one it is.
            bool ok = client.SteamUserStats.GetStatValue(name, out int _)
                ? client.SteamUserStats.SetStatValue(name, (int)Math.Round(value))
                : client.SteamUserStats.SetStatValue(name, (float)value);
            if (!ok) failed.Add(name);
        }

        if (!client.SteamUserStats.StoreStats() || !Pump(client, () => stored is not null))
            return new(false, "Steam didn't store the change.", stored);
        if (stored != SteamOk)
            return new(false, $"Steam rejected the change (result {stored}).", stored);

        return failed.Count == 0
            ? new(true, null, stored)
            : new(false, "Steam refused: " + string.Join(", ", failed), stored);
    }

    /// <summary>Run Steam callbacks until <paramref name="done"/> or ~10 s pass.</summary>
    private static bool Pump(SAM.API.Client client, Func<bool> done)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            client.RunCallbacks(false);
            if (done()) return true;
            Thread.Sleep(50);
        }
        return false;
    }
}
