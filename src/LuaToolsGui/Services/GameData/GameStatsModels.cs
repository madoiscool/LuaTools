namespace LuaToolsGui.Services.GameData;

/// <summary>One achievement, joined from the schema (what it is) and the user file (whether it's had).</summary>
/// <param name="ApiName">Steam's internal name. What the live Steam API addresses it by.</param>
/// <param name="StatId">The schema stat whose bitfield holds it. What the file addresses it by.</param>
/// <param name="Bit">Its bit (0-31) within that stat.</param>
/// <param name="Protected">Schema <c>permission &amp; 3</c>: Steam rejects client writes to it.</param>
/// <param name="GroupId">The DLC set it belongs to (<see cref="AchievementGroup.Id"/>); null = base game.</param>
/// <param name="Progress">Steam's progress bar for it, if the schema defines one.</param>
public sealed record AchievementInfo(
    string ApiName, int StatId, int Bit,
    string Name, string Description, bool Hidden, bool Protected,
    string? IconUrl, string? IconGrayUrl,
    bool Unlocked, DateTimeOffset? UnlockedAt,
    int? GroupId = null, AchievementProgress? Progress = null);

/// <summary>Schema <c>progress</c>: the bar runs from <paramref name="Min"/> to <paramref name="Max"/> and
/// reads the stat named <paramref name="StatName"/>. <paramref name="Value"/> is that stat's current value.</summary>
public sealed record AchievementProgress(string StatName, double Min, double Max, double Value);

/// <summary>An achievement set from schema <c>groups</c>: a DLC's achievements, shown as their own section.</summary>
/// <param name="Name">Localized set name from the schema (usually the DLC's name); empty if it has none.</param>
public sealed record AchievementGroup(int Id, string Name, long? DlcAppId);

/// <summary>One plain (non-achievement) stat.</summary>
public sealed record StatInfo(
    int StatId, string ApiName, string Name, bool IsFloat, double Value, bool Protected, bool IncrementOnly);

/// <summary>Everything the page shows for one game.</summary>
/// <param name="CloudRedirectManaged">CloudRedirect keeps its own synced copy for this game, so edits also
/// go into that copy and the <c>pending_edits.json</c> note it reads on startup.</param>
public sealed record GameStatsSnapshot(
    long AppId, uint? AccountId, bool HasSchema, bool CloudRedirectManaged,
    IReadOnlyList<AchievementInfo> Achievements, IReadOnlyList<StatInfo> Stats,
    IReadOnlyList<AchievementGroup> Groups);

/// <summary>What the user changed. Keyed by <see cref="AchievementInfo.ApiName"/> /
/// <see cref="StatInfo.ApiName"/>, so the same edit drives either the live or the file backend.</summary>
public sealed record GameStatsEdit(
    IReadOnlyDictionary<string, bool> Achievements,
    IReadOnlyDictionary<string, double> Stats);

/// <summary>How a save went.</summary>
public enum StatsSaveOutcome
{
    SavedLive,
    SavedToFile,
    /// <summary>Steam refused the live store (or never answered). Nothing changed; offer the file route.</summary>
    LiveRejected,
    Failed,
}

public sealed record StatsSaveResult(StatsSaveOutcome Outcome, string? Error = null);
