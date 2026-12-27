using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class SettingsView : UserControl
{
    private readonly SettingsViewModel _vm;
    private bool _loadingTheme;

    public SettingsView(SettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        _vm = viewModel;
        Loaded += (_, _) =>
        {
            _loadingTheme = true;
            var saved = ReadSavedTheme();
            ThemePicker.SelectedIndex = saved switch { "Charcoal" => 1, "Midnight" => 2, "Mint" => 3, _ => 0 };
            _loadingTheme = false;
            _vm.OnViewLoaded();
        };
    }

    private static string ThemeFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LuaTools", "desktop-theme.txt");

    private static string ReadSavedTheme()
    {
        try { return File.Exists(ThemeFile) ? File.ReadAllText(ThemeFile).Trim() : "Lavender"; }
        catch { return "Lavender"; }
    }

    private void ThemePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingTheme || ThemePicker.SelectedItem is not ComboBoxItem item || item.Tag is not string theme) return;
        ApplyTheme(theme);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ThemeFile)!);
            File.WriteAllText(ThemeFile, theme);
        }
        catch { /* Theme still applies for this session if saving is blocked. */ }
    }

    public static void ApplySavedTheme() => ApplyTheme(ReadSavedTheme());

    private static void ApplyTheme(string theme)
    {
        var colors = theme switch
        {
            "Charcoal" => new[] { "#17191C", "#24282D", "#30363D", "#202328", "#F0F2F4", "#AEB6BF", "#454D56", "#B8C0C8", "#D0D5DB", "#090A0C" },
            "Midnight" => new[] { "#101827", "#1B293D", "#293B55", "#172235", "#EAF1FA", "#A9B9CF", "#405572", "#8FB8E8", "#B7D3F2", "#080F1B" },
            "Mint" => new[] { "#B8D4C8", "#E5F1E9", "#C8E0D2", "#F1F7F2", "#243B31", "#61796C", "#A8C5B4", "#568D70", "#3F765B", "#587466" },
            _ => new[] { "#BEB0D8", "#F0E9F8", "#C7B7D9", "#F7F2FC", "#30243F", "#756985", "#B8A8CA", "#8B78A7", "#756985", "#65577C" }
        };
        var app = Application.Current;
        if (app is null) return;
        string[] keys = { "PixelDesktopBrush", "PixelSurfaceBrush", "PixelSurfaceHoverBrush", "PixelSectionBrush", "PixelInputBrush", "PixelTextBrush", "PixelMutedTextBrush", "PixelBorderBrush", "PixelAccentBrush", "PixelShadowBrush" };
        for (int i = 0; i < keys.Length; i++)
            app.Resources[keys[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));
        app.Resources["PixelBackgroundBrush"] = app.Resources["PixelDesktopBrush"];
        app.Resources["PixelAccentHoverBrush"] = app.Resources["PixelMutedTextBrush"];
    }
}
