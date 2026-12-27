using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Skyreach.App.ViewModels;
using Skyreach.Core.Pets;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.App.Views;

public partial class SettingsWindow : Window
{
    private static readonly string[] DynamicThemeKeys =
    [
        "TextBrush", "MutedTextBrush", "FaintTextBrush",
        "AccentBrush", "AccentDeepBrush", "AccentHoverBrush", "AccentSoftBrush", "AccentSoftHoverBrush", "InkBrush",
        "SurfaceBrush", "SurfaceHoverBrush", "PanelBorderBrush", "WarningBrush",
        "SettingsCardBackground", "SettingsCardBorderBrush",
        "SettingsWindowBackground", "SettingsSidebarBackground", "SettingsSidebarBorderBrush",
        "SettingsAgentBackground", "SettingsAgentBorderBrush", "SettingsAgentMainBackground",
        "SettingsNavSelectedBackground"
    ];

    public SettingsWindow() => InitializeComponent();

    public SettingsWindow(SettingsViewModel vm) : this()
    {
        DataContext = vm;
        ApplyPetTheme(vm.SelectedPet?.Pet.Theme);
        void OnVmChanged(object? _, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SettingsViewModel.SelectedPet))
                ApplyPetTheme(vm.SelectedPet?.Pet.Theme);
        }
        vm.PropertyChanged += OnVmChanged;
        Closed += (_, _) => vm.PropertyChanged -= OnVmChanged;

        // A minimized window has no use for the microphone.
        void ShowLevel() => vm.SetRecordingPageOpen(NavList.SelectedItem == RecordingPage && WindowState != WindowState.Minimized);
        void PageOpened()
        {
            vm.SetReadingPageOpen(NavList.SelectedItem == ReadingPage);
            vm.SetChatPageOpen(NavList.SelectedItem == ChatPage);
            vm.SetTasksPageOpen(NavList.SelectedItem == TasksPage);
            ShowLevel();
            if (NavList.SelectedItem == GuidePage) vm.OpenGuidePage();
        }
        NavList.SelectionChanged += (_, e) => { if (e.Source == NavList) PageOpened(); };
        // The first page is selected already.
        Opened += (_, _) => PageOpened();
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty && IsVisible) ShowLevel(); };
        // The user may come back from the settings of Windows.
        Activated += (_, _) => vm.VoiceClarity.Refresh();
        // Their roles only tell Windows what they are, for its snap layouts. The clicks arrive here.
        MinimizeButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaximizeButton.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        CloseButton.Click += (_, _) => Close();
        foreach (var box in new[] { TalkBox, FreeMicBox }) box.RecordingChanged += vm.SetRecordingShortcut;
        LocalInput.IsExpanded = vm.UseSherpaInput;
    }

    private void ApplyPetTheme(PetTheme? theme)
    {
        static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
        static Color Mix(Color a, Color b, double t) => Color.FromArgb(
            (byte)Math.Clamp(Math.Round(a.A + (b.A - a.A) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.R + (b.R - a.R) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.G + (b.G - a.G) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.B + (b.B - a.B) * t), 0, 255));

        foreach (var key in DynamicThemeKeys) Resources.Remove(key);

        if (theme is null)
        {
            RequestedThemeVariant = ThemeVariant.Dark;
            ClearValue(FontFamilyProperty);
            Resources["SettingsWindowBackground"] = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#CC0E1736"), 0), new GradientStop(Color.Parse("#D4070D24"), 1) }
            };
            Resources["SettingsSidebarBackground"] = new SolidColorBrush(Color.Parse("#B8060C1E"));
            Resources["SettingsSidebarBorderBrush"] = new SolidColorBrush(Color.Parse("#265A78B4"));
            Resources["SettingsCardBackground"] = new SolidColorBrush(Color.Parse("#14FFFFFF"));
            Resources["SettingsCardBorderBrush"] = new SolidColorBrush(Color.Parse("#1FFFFFFF"));
            Resources["SettingsAgentBackground"] = new SolidColorBrush(Color.Parse("#0DFFFFFF"));
            Resources["SettingsAgentBorderBrush"] = new SolidColorBrush(Color.Parse("#24FFFFFF"));
            Resources["SettingsAgentMainBackground"] = new SolidColorBrush(Color.Parse("#1A4CC9F0"));
            Resources["SettingsNavSelectedBackground"] = new SolidColorBrush(Color.Parse("#2E4CC9F0"));
            return;
        }

        var isLight = theme.IsLight == true;
        RequestedThemeVariant = isLight ? ThemeVariant.Light : ThemeVariant.Dark;
        if (!string.IsNullOrWhiteSpace(theme.FontFamily))
            FontFamily = new FontFamily(theme.FontFamily);
        else
            ClearValue(FontFamilyProperty);

        var panelTop = Color.TryParse(theme.PanelTop, out var pt) ? pt : Color.Parse(isLight ? "#E4F4F8FF" : "#F2111C42");
        var panelBot = Color.TryParse(theme.PanelBottom, out var pb) ? pb : Color.Parse(isLight ? "#E4F2EEFF" : "#F2070E26");
        var borderTop = Color.TryParse(theme.PanelBorderTop, out var bt) ? bt : Color.Parse(isLight ? "#CC88C8FF" : "#405A78B4");

        var text = Color.TryParse(theme.TextColor, out var tc) ? tc : Color.Parse(isLight ? "#1B2642" : "#F2F5FF");
        var muted = Color.TryParse(theme.MutedTextColor, out var mc) ? mc : Color.Parse(isLight ? "#55688A" : "#93A3C8");
        var faint = Color.TryParse(theme.FaintTextColor, out var fc) ? fc : Color.Parse(isLight ? "#7D8FAD" : "#5E6E96");
        var accent = Color.TryParse(theme.Accent, out var ac) ? ac : Color.Parse(isLight ? "#2E8BE6" : "#4CC9F0");
        var accentDeep = Color.TryParse(theme.AccentDeep, out var ad) ? ad : Mix(accent, Colors.Black, 0.25);
        var accentFg = Color.TryParse(theme.AccentForeground, out var af) ? af : (isLight ? Colors.White : Color.Parse("#050A1C"));
        var surface = Color.TryParse(theme.Surface, out var sc) ? sc : (isLight ? WithAlpha(accent, 0x22) : Color.Parse("#1A2B4370"));
        var surfaceHover = Color.TryParse(theme.SurfaceHover, out var sh) ? sh : (isLight ? WithAlpha(accent, 0x3A) : Color.Parse("#33466CB4"));

        Resources["TextBrush"] = new SolidColorBrush(text);
        Resources["MutedTextBrush"] = new SolidColorBrush(muted);
        Resources["FaintTextBrush"] = new SolidColorBrush(faint);
        Resources["AccentBrush"] = new SolidColorBrush(accent);
        Resources["AccentDeepBrush"] = new SolidColorBrush(accentDeep);
        Resources["AccentHoverBrush"] = new SolidColorBrush(Mix(accent, Colors.White, 0.2));
        Resources["AccentSoftBrush"] = new SolidColorBrush(WithAlpha(accent, isLight ? (byte)0x26 : (byte)0x33));
        Resources["AccentSoftHoverBrush"] = new SolidColorBrush(WithAlpha(accent, isLight ? (byte)0x3C : (byte)0x47));
        Resources["InkBrush"] = new SolidColorBrush(accentFg);
        Resources["SurfaceBrush"] = new SolidColorBrush(surface);
        Resources["SurfaceHoverBrush"] = new SolidColorBrush(surfaceHover);
        Resources["PanelBorderBrush"] = new SolidColorBrush(WithAlpha(borderTop, isLight ? (byte)0x78 : (byte)0x4D));
        Resources["WarningBrush"] = new SolidColorBrush(Color.Parse(isLight ? "#C47014" : "#F0A04B"));

        Resources["SettingsWindowBackground"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(WithAlpha(panelTop, isLight ? (byte)0xC2 : (byte)0xCA), 0),
                new GradientStop(WithAlpha(panelBot, isLight ? (byte)0xC2 : (byte)0xD0), 1)
            }
        };
        var sidebarTint = isLight ? Mix(panelTop, accent, 0.08) : Mix(panelBot, Colors.Black, 0.28);
        Resources["SettingsSidebarBackground"] = new SolidColorBrush(WithAlpha(sidebarTint, isLight ? (byte)0xB2 : (byte)0xB8));
        Resources["SettingsSidebarBorderBrush"] = new SolidColorBrush(WithAlpha(borderTop, isLight ? (byte)0x66 : (byte)0x38));
        Resources["SettingsCardBackground"] = new SolidColorBrush(Color.Parse(isLight ? "#99FFFFFF" : "#16FFFFFF"));
        Resources["SettingsCardBorderBrush"] = new SolidColorBrush(WithAlpha(borderTop, isLight ? (byte)0x66 : (byte)0x33));
        Resources["SettingsAgentBackground"] = new SolidColorBrush(Color.Parse(isLight ? "#72FFFFFF" : "#0DFFFFFF"));
        Resources["SettingsAgentBorderBrush"] = new SolidColorBrush(isLight ? WithAlpha(muted, 0x36) : Color.Parse("#24FFFFFF"));
        Resources["SettingsAgentMainBackground"] = new SolidColorBrush(WithAlpha(accent, isLight ? (byte)0x20 : (byte)0x18));
        Resources["SettingsNavSelectedBackground"] = new SolidColorBrush(WithAlpha(accent, isLight ? (byte)0x28 : (byte)0x2E));
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty || MaximizeIcon is null) return;
        var maximized = WindowState == WindowState.Maximized;
        MaximizeIcon.Data = (Geometry?)this.FindResource(maximized ? "IconRestore" : "IconMaximize");
        AutomationProperties.SetName(MaximizeButton, T(maximized ? "Restore" : "Maximize"));
    }

    /// <summary>The pages in the order of the list, for <see cref="ShowPage"/>.</summary>
    public static readonly IReadOnlyList<string> Pages = ["chat", "recording", "reading", "shortcuts", "tasks", "guide", "pet", "general", "about"];

    public void ShowPage(string page) => NavList.SelectedIndex = Math.Max(0, Pages.ToList().IndexOf(page));
}
