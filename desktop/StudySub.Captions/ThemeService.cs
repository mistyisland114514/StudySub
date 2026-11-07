using Microsoft.Win32;
using StudySub.Captions.Core;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace StudySub.Captions;

public static class ThemeService
{
    private sealed record ThemeOption(UiThemeChoice Choice, string Label)
    {
        public override string ToString() => Label;
    }
    private static readonly ThemeOption[] Options =
    [
        new(UiThemeChoice.GrayLight, "Pure Light · 黑白"),
        new(UiThemeChoice.PureLight, "Windows Blue · 蓝白"),
        new(UiThemeChoice.PureDark, "Pure Dark · 纯黑"),
        new(UiThemeChoice.NeonLime, "Neon Lime · 黑绿"),
        new(UiThemeChoice.VioletSignal, "Violet Signal · 黑紫"),
        new(UiThemeChoice.System, "跟随系统")
    ];
    private static UiThemePreferenceStore? _store;
    private static DispatcherTimer? _syncTimer;
    private static long _revision;
    private static bool _initialized;
    public static UiThemeChoice Preference { get; private set; } = UiThemeChoice.System;
    public static event Action<UiThemeChoice>? PreferenceChanged;

    public static void Initialize(string configDirectory)
    {
        if (_initialized) return;
        _initialized = true;
        _store = new UiThemePreferenceStore(configDirectory);
        var snapshot = _store.LoadSnapshot();
        Preference = NormalizeTheme(snapshot.Theme);
        _revision = snapshot.Revision;
        SystemEvents.UserPreferenceChanged += SystemPreferenceChanged;
        _syncTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => RefreshSharedPreference(), Application.Current.Dispatcher);
        _syncTimer.Start();
        Apply();
    }

    public static void Shutdown()
    {
        if (!_initialized) return;
        SystemEvents.UserPreferenceChanged -= SystemPreferenceChanged;
        _syncTimer?.Stop(); _syncTimer = null;
        _initialized = false;
    }

    public static void BindSelector(ComboBox selector, Window owner)
    {
        selector.ItemsSource = Options;
        selector.DisplayMemberPath = nameof(ThemeOption.Label);
        selector.SelectedValuePath = nameof(ThemeOption.Choice);
        selector.SelectedValue = Preference;
        SelectionChangedEventHandler selection = (_, _) =>
        {
            if (selector.SelectedValue is UiThemeChoice choice && selector.IsLoaded && choice != Preference) SetPreference(choice);
        };
        Action<UiThemeChoice> changed = choice =>
        {
            if (!owner.Dispatcher.CheckAccess()) owner.Dispatcher.BeginInvoke(() => selector.SelectedValue = choice);
            else selector.SelectedValue = choice;
        };
        selector.SelectionChanged += selection;
        PreferenceChanged += changed;
        owner.Closed += (_, _) => { selector.SelectionChanged -= selection; PreferenceChanged -= changed; };
    }

    public static void SetPreference(UiThemeChoice choice)
    {
        choice = NormalizeTheme(choice);
        if (Preference == choice) return;
        Preference = choice;
        try
        {
            var saved = _store?.Save(choice);
            if (saved is not null) _revision = saved.Revision;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine("Theme preference could not be saved: " + error.GetType().Name); }
        Apply();
        PreferenceChanged?.Invoke(choice);
    }

    private static void RefreshSharedPreference()
    {
        if (_store is null) return;
        try
        {
            var snapshot = _store.LoadSnapshot();
            if (snapshot.Revision <= _revision) return;
            _revision = snapshot.Revision;
            if (Preference == snapshot.Theme) return;
            Preference = NormalizeTheme(snapshot.Theme);
            Apply();
            PreferenceChanged?.Invoke(Preference);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine("Shared theme preference could not be read: " + error.GetType().Name); }
    }

    private static void SystemPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (Preference != UiThemeChoice.System || Application.Current is not { } app) return;
        app.Dispatcher.BeginInvoke(Apply);
    }

    private static bool IsSystemLight()
    {
        try
        {
            var value = Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1);
            return value switch { int integer => integer != 0, long number => number != 0, _ => true };
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
        { return true; }
    }

    private static UiThemeChoice NormalizeTheme(UiThemeChoice choice) =>
        choice is UiThemeChoice.CrimsonTrial or UiThemeChoice.ElectricHeart ? UiThemeChoice.GrayLight : choice;

    private static void Apply()
    {
        var app = Application.Current;
        if (app is null) return;
        var palette = UiThemeResolver.Resolve(Preference, IsSystemLight());
        SetBrush(app, "AppBackgroundBrush", palette.AppBackground);
        SetBrush(app, "SurfaceBrush", palette.Surface);
        SetBrush(app, "RaisedSurfaceBrush", palette.RaisedSurface);
        SetBrush(app, "TextPrimaryBrush", palette.TextPrimary);
        SetBrush(app, "TextSecondaryBrush", palette.TextSecondary);
        SetBrush(app, "BorderBrush", palette.Border);
        SetBrush(app, "AccentBrush", palette.Accent);
        SetBrush(app, "AccentForegroundBrush", palette.AccentForeground);
        SetBrush(app, "InputBackgroundBrush", palette.InputBackground);
        SetBrush(app, "SelectionBrush", palette.Selection);
        SetBrush(app, "StatusBackgroundBrush", palette.StatusBackground);
        ApplyArtwork(app, palette);
    }

    private static void ApplyArtwork(Application app, UiThemePalette palette)
    {
        app.Resources["ActiveUiTheme"] = Preference;
        app.Resources["WorkspaceBackgroundBrush"] = app.Resources["AppBackgroundBrush"];
        app.Resources["SidebarBackgroundBrush"] = app.Resources["RaisedSurfaceBrush"];
        SetBrush(app, "SidebarTextBrush", palette.TextPrimary);
        SetBrush(app, "SidebarSecondaryBrush", palette.TextSecondary);
        SetBrush(app, "SidebarSelectionBrush", palette.Selection);
        SetBrush(app, "SidebarSelectedTextBrush", palette.TextPrimary);
        SetBrush(app, "PrimaryButtonBrush", palette.Accent);
        SetBrush(app, "PrimaryButtonTextBrush", palette.AccentForeground);
        SetBrush(app, "CaptionTranslationBrush", palette.Accent);
        app.Resources["ThemeHeadingFont"] = new FontFamily("/StudySub.Captions;component/Fonts/#Noto Sans SC");
        app.Resources["ThemeContentPadding"] = new Thickness(6);
    }

    private static void SetBrush(Application app, string key, string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        app.Resources[key] = brush;
    }
}
