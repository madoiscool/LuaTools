using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LuaToolsGui.ViewModels;

namespace LuaToolsGui.Views;

public partial class SettingsView : UserControl
{
    private readonly SettingsViewModel _vm;
    private bool _loadingTheme;

    private static readonly string[] Flavors =
        { "Pink", "Mauve", "Red", "Peach", "Yellow", "Green", "Teal", "Blue", "Charcoal" };

    // Palette token order: desktop, surface, hover, section, input, primary text,
    // secondary text, border, accent, accent hover, shadow.
    private static readonly string[][] DarkPalettes =
    {
        new[] { "#190A15", "#34142E", "#4A2042", "#371A32", "#2D1028", "#FFE3F3", "#E0A8C8", "#FFB8E0", "#FF9ED2", "#E07FB7", "#12040E" },
        new[] { "#100722", "#22123C", "#32205A", "#231640", "#1E1033", "#E9DEFC", "#B3A0D8", "#C9A9F7", "#CBA6F7", "#AD8DD2", "#0D0518" },
        new[] { "#190A1C", "#32162C", "#452041", "#301A33", "#2A1228", "#F7DFE9", "#C49AAD", "#E5A0B8", "#F38BA8", "#CF768F", "#0D0518" },
        new[] { "#190B10", "#32161D", "#46202A", "#301B22", "#2A1218", "#F9E2CF", "#CFA086", "#ECB691", "#FAB387", "#D49873", "#0D0518" },
        new[] { "#171006", "#2F1C0B", "#422812", "#2E2010", "#271808", "#F7ECD2", "#CBB083", "#E6CB96", "#F9E2AF", "#D4C095", "#0D0518" },
        new[] { "#0B1411", "#16261F", "#20352C", "#1A2620", "#122019", "#DFF2DA", "#9DBE9F", "#AED6AE", "#A6E3A1", "#8DC189", "#0D0518" },
        new[] { "#091418", "#14262C", "#1E363E", "#18262B", "#102027", "#D7F2EA", "#8FBDB5", "#A0D6CC", "#94E2D5", "#7EC0B5", "#0D0518" },
        new[] { "#0C0E20", "#1A1E3A", "#252B51", "#1E2140", "#161832", "#DBE7FD", "#9CB4DA", "#A3C2F7", "#89B4FA", "#7499D4", "#0D0518" }
    };

    private static readonly string[][] LightPalettes =
    {
        new[] { "#FFDCEF", "#FFF8FC", "#FFD9EC", "#FFD9EB", "#FFF6FB", "#4A0C2A", "#9C3560", "#8A3F60", "#FF9ED2", "#E882B9", "#B06A86" },
        new[] { "#CFB5EE", "#F0E6FD", "#DBC2F7", "#D2BDEF", "#F6ECFE", "#2B1749", "#563A83", "#563A83", "#CBA6F7", "#B48CE6", "#8A76A8" },
        new[] { "#F2D3D9", "#FFF7F8", "#F6D3DA", "#EED0D8", "#FFFAFA", "#3D0F24", "#8E3A56", "#8E3A56", "#F38BA8", "#DC7290", "#B06A86" },
        new[] { "#F2D9C4", "#FFFAF4", "#F5D9C2", "#EED7BF", "#FFFDF9", "#3F1C0B", "#8A4D22", "#8A4D22", "#FAB387", "#E5996B", "#B57A55" },
        new[] { "#EED9B4", "#FFFAF0", "#EEDCB8", "#E9D6AE", "#FFFDF6", "#3A2404", "#6E4E17", "#6E4E17", "#F9E2AF", "#E5CA8F", "#A58A52" },
        new[] { "#CFE6C9", "#F7FCF5", "#CFE8C9", "#CBDFC2", "#FBFEFB", "#0F2E1A", "#33683F", "#33683F", "#A6E3A1", "#89CF84", "#6F9877" },
        new[] { "#C6E2DA", "#F4FBFA", "#C6E6DF", "#C2DCD4", "#FAFEFE", "#07302F", "#245C58", "#245C58", "#94E2D5", "#78CCBE", "#5E918D" },
        new[] { "#CCD7F2", "#F5F8FF", "#CCD9F7", "#C9D4EE", "#FAFCFF", "#101D42", "#344A8E", "#344A8E", "#89B4FA", "#6D9BE8", "#7186B8" }
    };

    public SettingsView(SettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        _vm = viewModel;
        Loaded += (_, _) =>
        {
            _loadingTheme = true;
            var saved = ReadSavedTheme().Split('|');
            var mode = saved.Length > 0 ? saved[0] : "Dark";
            var flavor = saved.Length > 1 ? saved[1] : "Mauve";
            var gray = saved.Length > 2 && bool.TryParse(saved[2], out var parsed) && parsed;
            ThemeModePicker.SelectedIndex = mode.Equals("Light", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            ThemeFlavorPicker.SelectedIndex = Array.IndexOf(Flavors, flavor);
            if (ThemeFlavorPicker.SelectedIndex < 0) ThemeFlavorPicker.SelectedIndex = 1;
            GrayscalePicker.IsChecked = gray;
            _loadingTheme = false;
            ApplyTheme(mode, flavor, gray);
            _vm.OnViewLoaded();
        };
    }

    private static string ThemeFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LuaTools", "desktop-theme.txt");

    private static string ReadSavedTheme()
    {
        try { return File.Exists(ThemeFile) ? File.ReadAllText(ThemeFile).Trim() : "Dark|Mauve|false"; }
        catch { return "Dark|Mauve|false"; }
    }

    private void ThemePicker_SelectionChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingTheme) return;
        if (ThemeModePicker.SelectedItem is not ComboBoxItem modeItem ||
            ThemeFlavorPicker.SelectedItem is not ComboBoxItem flavorItem) return;
        var mode = modeItem.Tag?.ToString() ?? "Dark";
        var flavor = flavorItem.Tag?.ToString() ?? "Mauve";
        var gray = GrayscalePicker.IsChecked == true;
        ApplyTheme(mode, flavor, gray);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ThemeFile)!);
            File.WriteAllText(ThemeFile, $"{mode}|{flavor}|{gray}");
        }
        catch { /* The selected theme remains active for this session. */ }
    }

    public static void ApplySavedTheme()
    {
        var saved = ReadSavedTheme().Split('|');
        var mode = saved.Length > 0 ? saved[0] : "Dark";
        var flavor = saved.Length > 1 ? saved[1] : "Mauve";
        var gray = saved.Length > 2 && bool.TryParse(saved[2], out var parsed) && parsed;
        ApplyTheme(mode, flavor, gray);
    }

    private static void ApplyTheme(string mode, string flavor, bool grayscale)
    {
        var index = Array.IndexOf(Flavors, flavor);
        if (index < 0) index = 1;
        string[] colors;
        if (flavor == "Charcoal")
        {
            colors = mode == "Light"
                ? new[] { "#D7DADD", "#F1F3F5", "#DDE1E5", "#E8EBEE", "#FFFFFF", "#17191C", "#555D66", "#89919A", "#343A40", "#252A30", "#737B84" }
                : new[] { "#17191C", "#24282D", "#30363D", "#292D32", "#202328", "#F0F2F4", "#AEB6BF", "#454D56", "#B8C0C8", "#929BA5", "#090A0C" };
        }
        else
        {
            colors = (mode == "Light" ? LightPalettes : DarkPalettes)[index];
        }

        if (grayscale)
        {
            for (int i = 0; i < colors.Length; i++)
            {
                var c = (Color)ColorConverter.ConvertFromString(colors[i]);
                byte y = (byte)Math.Clamp((int)Math.Round(c.R * 0.299 + c.G * 0.587 + c.B * 0.114), 0, 255);
                colors[i] = $"#{y:X2}{y:X2}{y:X2}";
            }
        }

        var app = Application.Current;
        if (app is null) return;
        string[] keys = { "PixelDesktopBrush", "PixelSurfaceBrush", "PixelSurfaceHoverBrush", "PixelSectionBrush", "PixelInputBrush", "PixelTextBrush", "PixelMutedTextBrush", "PixelBorderBrush", "PixelAccentBrush", "PixelAccentHoverBrush", "PixelShadowBrush" };
        for (int i = 0; i < keys.Length; i++)
            app.Resources[keys[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));

        // Shell-specific surfaces follow the same palette family.
        app.Resources["PixelBackgroundBrush"] = app.Resources["PixelDesktopBrush"];
        app.Resources["PixelSidebarBrush"] = app.Resources["PixelDesktopBrush"];
        app.Resources["PixelWindowTitleBarBrush"] = app.Resources["PixelSurfaceBrush"];
        app.Resources["PixelTaskbarBrush"] = app.Resources["PixelDesktopBrush"];
    }
}
