using System.Windows;
using LuaToolsGui.Services;
using LuaToolsGui.Services.AppInfo;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

/// <summary>
/// Every game whose launch options LuaTools changed, from the Tools page's Launch options tab. Each row
/// opens that game's editor (<see cref="LaunchOptionsDialog"/>); the list is re-read when it closes.
/// </summary>
public partial class LaunchOverridesDialog : Wpf.Ui.Controls.FluentWindow
{
    public sealed record Row(long AppId, string Name, IReadOnlyList<LaunchEntryViewModel> Entries);

    private readonly LaunchOptionsService _launch;
    private readonly SteamAppListCache _appList;
    private readonly ToastService _toast;
    private readonly Action<long, string> _openEditor;

    public LaunchOverridesDialog(LaunchOptionsService launch, SteamAppListCache appList, ToastService toast,
        Action<long, string> openEditor)
    {
        InitializeComponent();
        _launch = launch;
        _appList = appList;
        _toast = toast;
        _openEditor = openEditor;
        Reload();
    }

    private void Reload()
    {
        var rows = _launch.Store.All
            .Select(m => new Row(m.AppId,
                _appList.GetName(m.AppId) ?? string.Format(LuaToolsGui.Resources.Strings.Common_AppFallback, m.AppId),
                m.Desired.Select(o => new LaunchEntryViewModel(o)).ToList()))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        Rows.ItemsSource = rows;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RestoreAll.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Row row) return;
        _openEditor(row.AppId, row.Name);
        Reload();
    }

    private async void RestoreAll_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this,
                string.Format(LuaToolsGui.Resources.Strings.Launch_RestoreAll_Body, _launch.Store.All.Count),
                LuaToolsGui.Resources.Strings.Launch_RestoreAll_Title,
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        RestoreAll.IsEnabled = false;
        // Off the UI thread: it closes Steam, rewrites a ~370 MB file and reopens Steam.
        var result = await Task.Run(() => _launch.RestoreAll());
        RestoreAll.IsEnabled = true;

        if (result.Ok)
            _toast.Show(LuaToolsGui.Resources.Strings.Launch_Title, result.SteamWasRunning
                ? LuaToolsGui.Resources.Strings.Launch_Applied_Restarted
                : LuaToolsGui.Resources.Strings.Launch_Applied);
        else
            _toast.Show(LuaToolsGui.Resources.Strings.Launch_Title,
                string.Format(LuaToolsGui.Resources.Strings.Launch_ApplyFailed, result.Error), error: true);
        Reload();
    }
}
