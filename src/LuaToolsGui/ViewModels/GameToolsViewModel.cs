using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LuaToolsGui.Services;
using LuaToolsGui.Services.AppInfo;
using LuaToolsGui.Services.GameData;

namespace LuaToolsGui.ViewModels;

/// <summary>One section of the achievement list: the base game, or one DLC's set (schema <c>groups</c>).</summary>
public partial class AchievementSetViewModel(string title) : ObservableObject
{
    public string Title { get; } = title;
    public List<AchievementRowViewModel> Rows { get; } = [];

    /// <summary>"12/27": unlocked out of total, counting unsaved toggles.</summary>
    public string Summary => $"{Rows.Count(r => r.Unlocked)}/{Rows.Count}";

    public void Refresh() => OnPropertyChanged(nameof(Summary));

    /// <summary>Click the header to fold the section, like the Depots page's depot sections.</summary>
    [ObservableProperty][NotifyPropertyChangedFor(nameof(ToggleLabel))] private bool _isExpanded = true;
    public string ToggleLabel => $"{(IsExpanded ? "▾" : "▸")} {Title}";

    [RelayCommand] private void Toggle() => IsExpanded = !IsExpanded;
}

/// <summary>One achievement row. Tracks its own unsaved change against what was loaded.</summary>
public partial class AchievementRowViewModel : ObservableObject
{
    public AchievementInfo Info { get; }
    public AchievementSetViewModel Set { get; }
    private bool _original;

    public AchievementRowViewModel(AchievementInfo info, AchievementSetViewModel set)
    {
        Info = info;
        Set = set;
        set.Rows.Add(this);
        _original = _unlocked = info.Unlocked;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty), nameof(IconPath), nameof(ShowProgress))]
    private bool _unlocked;

    /// <summary>Steam's progress bar, on every locked achievement that has one, including at 0 ("0/10"), so
    /// collectible-style achievements read as such before they're started.</summary>
    public bool ShowProgress => !Unlocked && Info.Progress is not null;
    public double ProgressMin => Info.Progress?.Min ?? 0;
    public double ProgressMax => Info.Progress?.Max ?? 1;
    public double ProgressValue => Math.Clamp(Info.Progress?.Value ?? 0, ProgressMin, ProgressMax);
    public string? ProgressText => Info.Progress is { } p
        ? $"{ProgressValue.ToString("0.##", CultureInfo.CurrentCulture)}/{p.Max.ToString("0.##", CultureInfo.CurrentCulture)}"
        : null;

    [ObservableProperty][NotifyPropertyChangedFor(nameof(IconPath))] private string? _colorIcon;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(IconPath))] private string? _grayIcon;

    public bool IsDirty => Unlocked != _original;

    /// <summary>The achievement search: name, description or Steam's API name.</summary>
    public bool Matches(string query) =>
        string.IsNullOrWhiteSpace(query)
        || Info.Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)
        || Info.Description.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)
        || Info.ApiName.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Gray until unlocked, like Steam, falling back to whichever icon exists.</summary>
    public string? IconPath => Unlocked ? ColorIcon ?? GrayIcon : GrayIcon ?? ColorIcon;

    /// <summary>Protected ones belong to the game; Steam rejects client writes to them.</summary>
    public bool CanToggle => !Info.Protected;

    public string? UnlockedText => Info.UnlockedAt is { } at
        ? string.Format(Resources.Strings.GameTools_UnlockedAt, at.LocalDateTime.ToString("g", CultureInfo.CurrentCulture))
        : null;

    /// <summary>After a live save the file may not be rewritten yet, so adopt the new state in place
    /// rather than re-reading something stale.</summary>
    public void Commit()
    {
        _original = Unlocked;
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(CanToggle));
    }
}

/// <summary>One plain stat row. Edited as text so a half-typed number isn't fought by the binding.</summary>
public partial class StatRowViewModel : ObservableObject
{
    public StatInfo Info { get; }
    private double _original;

    public StatRowViewModel(StatInfo info)
    {
        Info = info;
        _original = info.Value;
        _text = Format(info.Value);
    }

    [ObservableProperty][NotifyPropertyChangedFor(nameof(IsDirty), nameof(IsValid))] private string _text;

    /// <summary>The typed value, or null if it isn't a number (or isn't a whole one for an int stat).</summary>
    public double? Parsed =>
        double.TryParse(Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double v)
        || double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out v)
            ? (Info.IsFloat || v == Math.Floor(v) ? v : null)
            : null;

    public bool IsValid => Parsed is not null;
    public bool IsDirty => Parsed is { } v && v != _original;
    public bool IsReadOnly => Info.Protected;

    public void Commit() { _original = Parsed ?? _original; OnPropertyChanged(nameof(IsDirty)); }

    private string Format(double v) => Info.IsFloat ? v.ToString("0.###", CultureInfo.CurrentCulture) : ((long)v).ToString();
}

/// <summary>
/// The achievements, stats, launch options and playtime tabs of the Game tools page. The page itself (game
/// list, header, Depots tab) is <see cref="BuildsViewModel"/>, which sets <see cref="ActiveGame"/>.
/// </summary>
public partial class GameToolsViewModel : ObservableObject
{
    private readonly SteamService _steam;
    private readonly SteamAppListCache _appList;
    private readonly GameStatsService _stats;
    private readonly PlaytimeService _playtime;
    private readonly AchievementIconCache _icons;
    private readonly ToastService _toast;

    // Games we've already asked Steam to fetch the achievement list for this session. Once is enough:
    // a game Steam still has no list for after that most likely has no achievements at all, and asking
    // again on every click would keep briefly showing the user "playing" it. The value is why that attempt failed,
    // or null if Steam answered: only then does "no list" mean "no achievements".
    private readonly Dictionary<long, string?> _schemaFetch = [];
    private CancellationTokenSource? _iconLoad;
    private int? _originalMinutes;

    public GameToolsViewModel(SteamService steam, SteamAppListCache appList, GameStatsService stats, PlaytimeService playtime,
        AchievementIconCache icons, ToastService toast, LaunchModStore launchMods)
    {
        _steam = steam;
        _appList = appList;
        _stats = stats;
        _playtime = playtime;
        _icons = icons;
        _toast = toast;
        _launchMods = launchMods;

        // Sections per achievement set, and the search. The ListBox shows the default view, so grouping and
        // filtering it here applies to the list; a set the search empties drops out along with its header.
        var view = CollectionViewSource.GetDefaultView(Achievements);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(AchievementRowViewModel.Set)));
        view.Filter = o => o is AchievementRowViewModel r && r.Matches(AchievementSearchText);
    }

    // ── Launch options: an overview here; editing happens in the popup Manage also opens ──
    private readonly LaunchModStore _launchMods;

    /// <summary>Set by the host: open the launch-option editor for one game. Modal, so it has closed by
    /// the time this returns.</summary>
    public Action<long, string>? OpenLaunchOptions { get; set; }

    /// <summary>Set by the host: open the list of every game's changed launch options. Modal.</summary>
    public Action? OpenAllLaunchOverrides { get; set; }

    /// <summary>The active game's launch options as the user changed them; empty if they never did.</summary>
    public ObservableCollection<LaunchEntryViewModel> LaunchOverrides { get; } = [];

    [ObservableProperty] private bool _hasLaunchOverrides;

    private void RefreshLaunchOverrides()
    {
        LaunchOverrides.Clear();
        if (ActiveGame is { } game && _launchMods.Get((int)game.AppId) is { } mod)
            foreach (var option in mod.Desired) LaunchOverrides.Add(new LaunchEntryViewModel(option));
        HasLaunchOverrides = LaunchOverrides.Count > 0;
    }

    [RelayCommand]
    private void EditLaunchOptions()
    {
        if (ActiveGame is not { } game) return;
        OpenLaunchOptions?.Invoke(game.AppId, game.Name);
        RefreshLaunchOverrides();
    }

    [RelayCommand]
    private void ShowAllLaunchOverrides()
    {
        OpenAllLaunchOverrides?.Invoke();
        RefreshLaunchOverrides(); // its Edit buttons may have changed this game too
    }

    /// <summary>The game being edited, set by the page. The page's game list holds new objects after every
    /// rescan, so revisiting or refreshing the page re-reads the game here too: a list Steam downloaded in the
    /// meantime (say, from opening the game's achievements page in Steam) shows without re-selecting it.</summary>
    [ObservableProperty] private LuaTileViewModel? _activeGame;
    partial void OnActiveGameChanged(LuaTileViewModel? oldValue, LuaTileViewModel? newValue)
    {
        if (newValue is null) return;
        // A search carried over to a different game would hide its achievements for no visible reason.
        if (oldValue?.AppId != newValue.AppId) AchievementSearchText = "";
        _ = LoadGameAsync(newValue);
    }

    /// <summary>For the page's Refresh: let the next load ask Steam for a missing achievement list again, which
    /// otherwise happens once per session (say, after the stats account fetcher was fixed).</summary>
    public void AllowSchemaRefetch(long appId) => _schemaFetch.Remove(appId);

    // ── Selected game ────────────────────────────────────────────────

    public ObservableCollection<AchievementRowViewModel> Achievements { get; } = [];
    public ObservableCollection<StatRowViewModel> Stats { get; } = [];

    [ObservableProperty][NotifyPropertyChangedFor(nameof(StatsRestartNote), nameof(PlaytimeRestartNote))] private bool _steamRunning;

    /// <summary>Shown only when Save is clickable and will close and reopen Steam: locking an achievement on a
    /// CloudRedirect game with Steam open (see GameStatsService.SaveAsync). Null otherwise.</summary>
    public string? StatsRestartNote =>
        CanSaveStats() && SteamRunning && CloudRedirectManaged && Achievements.Any(a => a.IsDirty && !a.Unlocked)
            ? string.Format(Resources.Strings.GameTools_RestartRequired, Resources.Strings.GameTools_RestartReason_CloudRedirect)
            : null;

    /// <summary>Why the achievements tab is empty, or null when it has rows.</summary>
    [ObservableProperty] private string? _achievementsMessage;
    [ObservableProperty] private string? _statsMessage;

    /// <summary>The game has DLC achievement sets, so the list shows section headers.</summary>
    [ObservableProperty] private bool _showsSets;

    public bool HasAchievements => Achievements.Count > 0;

    [ObservableProperty] private string _achievementSearchText = "";

    partial void OnAchievementSearchTextChanged(string value)
    {
        CollectionViewSource.GetDefaultView(Achievements).Refresh();
        OnPropertyChanged(nameof(HasNoAchievementMatches));
    }

    /// <summary>A search is active and hides every achievement. Shows a "no matches" line instead of a blank list.</summary>
    public bool HasNoAchievementMatches =>
        !string.IsNullOrWhiteSpace(AchievementSearchText) && Achievements.Count > 0
        && !Achievements.Any(r => r.Matches(AchievementSearchText));
    [ObservableProperty][NotifyPropertyChangedFor(nameof(StatsRestartNote))] private bool _cloudRedirectManaged;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveStatsCommand), nameof(UnlockAllCommand), nameof(LockAllCommand))]
    [NotifyPropertyChangedFor(nameof(StatsRestartNote))]
    private bool _isSaving;

    public bool HasStatChanges => Achievements.Any(a => a.IsDirty) || Stats.Any(s => s.IsDirty);

    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(SavePlaytimeCommand))] private string _playtimeHours = "";
    [ObservableProperty] private string? _playtimeMessage;
    public bool PlaytimeDirty => ParseHours(PlaytimeHours) is { } m && m != (_originalMinutes ?? 0);

    /// <summary>Saving playtime with Steam open closes and reopens it; shown only while there's a change to save.</summary>
    public string? PlaytimeRestartNote => PlaytimeDirty && SteamRunning
        ? string.Format(Resources.Strings.GameTools_RestartRequired, Resources.Strings.GameTools_RestartReason_Playtime)
        : null;

    partial void OnPlaytimeHoursChanged(string value)
    {
        SteamRunning = SteamService.IsSteamRunning(); // Steam may have opened or closed since the game loaded
        OnPropertyChanged(nameof(PlaytimeDirty));
        OnPropertyChanged(nameof(PlaytimeRestartNote));
    }

    private async Task LoadGameAsync(LuaTileViewModel game)
    {
        SteamRunning = SteamService.IsSteamRunning();
        var snap = await Task.Run(() => _stats.Load(game.AppId));
        int? minutes = await Task.Run(() => _playtime.GetMinutes(game.AppId));
        if (ActiveGame != game) return; // the user moved on while this loaded

        ShowStats(snap);
        RefreshLaunchOverrides();

        // Steam has never fetched this game's achievement list. With Steam open, get it to — exactly what
        // SAM does — rather than sending the user off to launch the game. Once per game per session.
        if (!snap.HasSchema && snap.AccountId is not null && SteamRunning && _schemaFetch.TryAdd(game.AppId, null))
        {
            AchievementsMessage = StatsMessage = Resources.Strings.GameTools_FetchingSchema;
            var (fetched, error) = await _stats.FetchSchemaAsync(game.AppId);
            _schemaFetch[game.AppId] = error;
            if (ActiveGame != game) return;
            if (fetched) ShowStats(await Task.Run(() => _stats.Load(game.AppId)));
            else ShowStats(snap);
        }
        _originalMinutes = minutes;
        PlaytimeHours = minutes is { } m ? (m / 60.0).ToString("0.#", CultureInfo.CurrentCulture) : "0";
        PlaytimeMessage = minutes is null ? Resources.Strings.GameTools_Playtime_None : null;
        OnPropertyChanged(nameof(PlaytimeDirty));
        OnPropertyChanged(nameof(PlaytimeRestartNote));
        SavePlaytimeCommand.NotifyCanExecuteChanged();
    }

    private void ShowStats(GameStatsSnapshot snap)
    {
        foreach (var r in Achievements) r.PropertyChanged -= OnRowChanged;
        foreach (var r in Stats) r.PropertyChanged -= OnRowChanged;
        Achievements.Clear();
        Stats.Clear();

        CloudRedirectManaged = snap.CloudRedirectManaged;
        // No list with Steam open means Steam was already asked for it: if it answered and had none, the game
        // almost certainly has no achievements; if the request failed, say so rather than claim there are none.
        // "Open Steam and come back" only makes sense while Steam is closed.
        string? fetchFailed = _schemaFetch.GetValueOrDefault(snap.AppId) is { } err
            ? string.Format(Resources.Strings.GameTools_FetchFailed, err) : null;
        string? NoSchema(string noneText) => snap.HasSchema ? null
            : !SteamRunning ? Resources.Strings.GameTools_NoSchema
            : fetchFailed ?? noneText;
        AchievementsMessage = snap.AccountId is null ? Resources.Strings.GameTools_NoAccount
            : NoSchema(Resources.Strings.GameTools_NoAchievements)
            ?? (snap.Achievements.Count == 0 ? Resources.Strings.GameTools_NoAchievements : null);
        StatsMessage = snap.AccountId is null ? Resources.Strings.GameTools_NoAccount
            : NoSchema(Resources.Strings.GameTools_NoStats)
            ?? (snap.Stats.Count == 0 ? Resources.Strings.GameTools_NoStats : null);

        // Base game first, then each DLC set in schema order. OrderBy is stable, so each set keeps its own order.
        var sets = new Dictionary<int, AchievementSetViewModel>();
        AchievementSetViewModel SetFor(int? groupId)
        {
            int key = groupId ?? 0;
            if (!sets.TryGetValue(key, out var set))
                sets[key] = set = new AchievementSetViewModel(groupId is { } id ? SetTitle(snap, id) : Resources.Strings.GameTools_Set_Base);
            return set;
        }
        foreach (var a in snap.Achievements.OrderBy(a => a.GroupId is null ? 0 : 1).ThenBy(a => a.GroupId ?? 0))
        {
            var row = new AchievementRowViewModel(a, SetFor(a.GroupId));
            row.PropertyChanged += OnRowChanged;
            Achievements.Add(row);
        }
        ShowsSets = sets.Count > 1;
        OnPropertyChanged(nameof(HasAchievements));
        OnPropertyChanged(nameof(HasNoAchievementMatches));
        foreach (var s in snap.Stats)
        {
            var row = new StatRowViewModel(s);
            row.PropertyChanged += OnRowChanged;
            Stats.Add(row);
        }
        RowsChanged();
        _ = LoadIconsAsync([.. Achievements]);
    }

    /// <summary>Icons after the list is on screen, so a game with hundreds of them doesn't stall the page.</summary>
    private async Task LoadIconsAsync(IReadOnlyList<AchievementRowViewModel> rows)
    {
        _iconLoad?.Cancel();
        var cts = _iconLoad = new CancellationTokenSource();
        try
        {
            await Task.WhenAll(rows.Select(async r =>
            {
                r.GrayIcon = await _icons.GetAsync(r.Info.IconGrayUrl, cts.Token);
                r.ColorIcon = await _icons.GetAsync(r.Info.IconUrl, cts.Token);
            }));
        }
        catch (OperationCanceledException) { /* switched games */ }
    }

    /// <summary>A set's name from the schema (already the DLC's name, localized), else the DLC app's name.</summary>
    private string SetTitle(GameStatsSnapshot snap, int groupId)
    {
        var group = snap.Groups.FirstOrDefault(g => g.Id == groupId);
        if (!string.IsNullOrEmpty(group?.Name)) return group.Name;
        long id = group?.DlcAppId ?? groupId;
        return _appList.GetName(id) ?? string.Format(Resources.Strings.Common_AppFallback, id);
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AchievementRowViewModel.Unlocked) && sender is AchievementRowViewModel row) row.Set.Refresh();
        if (e.PropertyName is nameof(AchievementRowViewModel.IsDirty) or nameof(StatRowViewModel.IsDirty)) RowsChanged();
    }

    private void RowsChanged()
    {
        SteamRunning = SteamService.IsSteamRunning(); // Steam may have opened or closed since the game loaded
        OnPropertyChanged(nameof(HasStatChanges));
        OnPropertyChanged(nameof(StatsRestartNote));
        SaveStatsCommand.NotifyCanExecuteChanged();
        RevertStatsCommand.NotifyCanExecuteChanged();
        // CanBulk depends on whether the list has rows, which only changes when ShowStats rebuilds it.
        UnlockAllCommand.NotifyCanExecuteChanged();
        LockAllCommand.NotifyCanExecuteChanged();
    }

    // ── Achievements / stats commands ────────────────────────────────

    private bool CanBulk() => !IsSaving && Achievements.Count > 0;

    [RelayCommand(CanExecute = nameof(CanBulk))]
    private void UnlockAll() { foreach (var r in BulkTargets()) r.Unlocked = true; }

    [RelayCommand(CanExecute = nameof(CanBulk))]
    private void LockAll() { foreach (var r in BulkTargets()) r.Unlocked = false; }

    /// <summary>Unlock all / Lock all act on what the search shows, so "search, then unlock all" does what it looks like.</summary>
    private IEnumerable<AchievementRowViewModel> BulkTargets() =>
        Achievements.Where(r => r.CanToggle && r.Matches(AchievementSearchText));

    private bool CanSaveStats() => !IsSaving && HasStatChanges && Stats.All(s => s.IsValid);

    [RelayCommand(CanExecute = nameof(CanSaveStats))]
    private async Task SaveStatsAsync()
    {
        if (ActiveGame is not { } game) return;
        var edit = new GameStatsEdit(
            Achievements.Where(a => a.IsDirty).ToDictionary(a => a.Info.ApiName, a => a.Unlocked),
            Stats.Where(s => s.IsDirty && s.Parsed is not null).ToDictionary(s => s.Info.ApiName, s => s.Parsed!.Value));

        IsSaving = true;
        try { await HandleSave(game, edit, await _stats.SaveAsync(game.AppId, edit)); }
        finally { IsSaving = false; }
    }

    private bool CanRevertStats() => !IsSaving && HasStatChanges;

    [RelayCommand(CanExecute = nameof(CanRevertStats))]
    private Task RevertStatsAsync() => ActiveGame is { } g ? LoadGameAsync(g) : Task.CompletedTask;

    private async Task HandleSave(LuaTileViewModel game, GameStatsEdit edit, StatsSaveResult r)
    {
        switch (r.Outcome)
        {
            case StatsSaveOutcome.SavedLive:
                // Steam may not have rewritten its file yet, so keep what's on screen as the new baseline.
                foreach (var a in Achievements) a.Commit();
                foreach (var s in Stats) s.Commit();
                RowsChanged();
                _toast.Show(Resources.Strings.Nav_GameTools, Resources.Strings.GameTools_Saved_Live);
                break;

            case StatsSaveOutcome.SavedToFile:
                _toast.Show(Resources.Strings.Nav_GameTools, Resources.Strings.GameTools_Saved_File);
                await LoadGameAsync(game);
                break;

            case StatsSaveOutcome.LiveRejected:
                // Never claim success Steam didn't give. Offer the file route, which needs Steam closed.
                _toast.ShowAction(Resources.Strings.Nav_GameTools,
                    string.Format(Resources.Strings.GameTools_LiveRejected, r.Error),
                    Resources.Strings.Mode_CloseSteamContinue,
                    () => _ = SaveViaFileAsync(game, edit), error: true);
                break;

            default:
                _toast.Show(Resources.Strings.Nav_GameTools,
                    string.Format(Resources.Strings.GameTools_SaveFailed, r.Error), error: true);
                break;
        }
    }

    /// <summary>Fallback after Steam refused a live save: close it, write the file, reopen it.</summary>
    private async Task SaveViaFileAsync(LuaTileViewModel game, GameStatsEdit edit)
    {
        var r = await Task.Run(() =>
        {
            _steam.StopSteam();
            var result = _stats.SaveToFile(game.AppId, edit);
            _steam.StartSteam();
            return result;
        });
        await HandleSave(game, edit, r);
    }

    // ── Playtime ─────────────────────────────────────────────────────

    private static int? ParseHours(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double h) && h >= 0
            ? (int)Math.Round(h * 60) : null;

    private bool CanSavePlaytime() => PlaytimeDirty;

    /// <summary>Playtime has no Steam API, so it's always a file edit; if Steam's running it's closed and
    /// reopened around the write, the same way launch options are applied.</summary>
    [RelayCommand(CanExecute = nameof(CanSavePlaytime))]
    private async Task SavePlaytimeAsync()
    {
        if (ActiveGame is not { } game || ParseHours(PlaytimeHours) is not { } minutes) return;

        string? error = await Task.Run(() =>
        {
            bool wasRunning = SteamService.IsSteamRunning();
            if (wasRunning) _steam.StopSteam();
            string? err = _playtime.SetMinutes(game.AppId, minutes);
            if (wasRunning) _steam.StartSteam();
            return err;
        });

        if (error is null)
        {
            _toast.Show(Resources.Strings.Nav_GameTools, Resources.Strings.GameTools_Saved_File);
            await LoadGameAsync(game);
        }
        else
        {
            _toast.Show(Resources.Strings.Nav_GameTools, string.Format(Resources.Strings.GameTools_SaveFailed, error), error: true);
        }
    }
}
