using System.Windows.Controls;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class BuildsView : UserControl
{
    private readonly BuildsViewModel _viewModel;

    public BuildsView(BuildsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        // On a page change, jump the list back to the top (the new page starts fresh).
        _viewModel.ScrollToTop = Sidebar.ScrollListToTop;
        // Re-scan stplug-in each time the page is shown (lua files change as games are added/switched).
        Loaded += async (_, _) => await _viewModel.LoadAsync();
    }
}
