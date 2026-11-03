using System.Windows;
using System.Windows.Controls;
using LuaToolsGui.Services;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class GameListSidebar : UserControl
{
    public GameListSidebar() => InitializeComponent();

    /// <summary>Scroll the game list back to offset 0. Dispatched so it runs after the new page's items
    /// have been laid out (the ScrollViewer exists once the control is templated).</summary>
    public void ScrollListToTop() => Dispatcher.BeginInvoke(() =>
    {
        if (FindDescendant<ScrollViewer>(GameList) is { } sv) sv.ScrollToTop();
    }, System.Windows.Threading.DispatcherPriority.Background);

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } found) return found;
        }
        return null;
    }

    // Both fire as a virtualized game row is realized/scrolled into view. Resolve its cover.
    // EnsureResolvedAsync is idempotent (skips if a cover is already loaded), so double-firing is safe.
    private void GameRow_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is LuaTileViewModel game) (DataContext as IGameListHost)?.ResolveGame(game);
    }

    private void GameRow_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LuaTileViewModel game }) (DataContext as IGameListHost)?.ResolveGame(game);
    }
}
