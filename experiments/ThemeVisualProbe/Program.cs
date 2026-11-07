using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using StudySub.Captions;
using StudySub.Captions.Core;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Do not run the normal app startup, coordinator, audio or visible windows.
        if (!args.SequenceEqual(new[] { "--translation-settings-only" }))
            throw new ArgumentException("Pass --translation-settings-only to keep the main constructor in its non-capture path.");
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, RuntimePaths.InstalledModeMarker)) ||
            File.Exists(Path.Combine(AppContext.BaseDirectory, RuntimePaths.DataLocationFileName)))
            throw new InvalidOperationException("Use an isolated build directory with no installed-mode marker or data pointer.");
        var app = new App(); app.InitializeComponent();
        ThemeService.Initialize(Path.Combine(AppContext.BaseDirectory, "probe-config"));
        var window = new MainWindow();
        var tabs = (TabControl)window.FindName("MainTabs");
        var root = (FrameworkElement)window.Content;
        ((FrameworkElement)window.FindName("FirstRunGuideBanner")).Visibility = Visibility.Collapsed;
        ((TextBox)window.FindName("LiveOriginal")).Text = "But what truly matters is not whether we fall,\nbut whether we choose to rise again.";
        ((TextBox)window.FindName("LiveChinese")).Text = "但真正重要的不是我们是否会跌倒，\n而在于我们是否选择再次站起来。";
        ((TextBlock)window.FindName("StatusText")).Text = "主题外观检查 · 示例字幕\n未开始采集声音";
        var output = Path.Combine(AppContext.BaseDirectory, "screenshots"); Directory.CreateDirectory(output);
        var settings = new TranslationSettingsWindow(new TranslationSettingsStore(Path.Combine(AppContext.BaseDirectory, "probe-config")));
        var setup = new SetupWindow();
        foreach (var theme in new[] { UiThemeChoice.CrimsonTrial, UiThemeChoice.ElectricHeart, UiThemeChoice.GrayLight })
        {
            ThemeService.SetPreference(theme);
            foreach (var dialog in new Window[] { settings, setup })
            {
                var visual = (FrameworkElement)dialog.Content;
                var width = (int)dialog.MinWidth - 16; var height = 640;
                visual.Measure(new Size(width, height)); visual.Arrange(new Rect(0, 0, width, height)); visual.UpdateLayout();
                var selector = (ComboBox)dialog.FindName("ThemeSelector");
                var bounds = selector.TransformToAncestor(visual).TransformBounds(new Rect(selector.RenderSize));
                if (selector.ActualWidth < 240 || bounds.Right > width || (UiThemeChoice)selector.SelectedValue != theme)
                    throw new InvalidOperationException("Settings theme selector is clipped or not synchronized.");
                Render(visual, width, height, Path.Combine(output, $"{UiThemeResolver.ToWireName(theme)}-{dialog.GetType().Name}.png"));
                Console.WriteLine($"PASS {theme}: {dialog.GetType().Name} selector and layout.");
            }
            if ((UiThemeChoice)((ComboBox)window.FindName("ThemeSelector")).SelectedValue != theme)
                throw new InvalidOperationException("Theme selector did not follow the shared preference.");
            foreach (var (width, height) in new[] { (1380, 900), (944, 640) })
            {
                tabs.SelectedIndex = 0;
                var size = new Size(width, height); root.Measure(size); root.Arrange(new Rect(size)); root.UpdateLayout();
                foreach (var name in new[] { "ThemeSelector", "StartButton", "PauseButton", "StopButton", "LiveOriginal", "LiveChinese" })
                {
                    var el = (FrameworkElement)window.FindName(name);
                    var bounds = el.TransformToAncestor(root).TransformBounds(new Rect(el.RenderSize));
                    if (el.ActualWidth < 30 || bounds.Left < 0 || bounds.Right > width + 1)
                        throw new InvalidOperationException($"{theme} {width}: {name} is horizontally clipped: {bounds}.");
                }
                Render(root, width, height, Path.Combine(output, $"{UiThemeResolver.ToWireName(theme)}-{width}.png"));
                tabs.SelectedIndex = 1; root.Measure(size); root.Arrange(new Rect(size)); root.UpdateLayout();
                if (((DataGrid)window.FindName("HistoryGrid")).ActualWidth < 100)
                    throw new InvalidOperationException("History tab no longer lays out.");
                Render(root, width, height, Path.Combine(output, $"{UiThemeResolver.ToWireName(theme)}-history-{width}.png"));
                Console.WriteLine($"PASS {theme}: {width}x{height}, theme selector, captions, controls and history.");
            }
        }
        ThemeService.Shutdown();
        Console.WriteLine("Screenshots: " + output);
    }

    private static void Render(FrameworkElement root, int width, int height, string path)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen())
            dc.DrawRectangle((Brush)Application.Current.Resources["AppBackgroundBrush"], null, new Rect(0, 0, width, height));
        bitmap.Render(background); bitmap.Render(root);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path); encoder.Save(stream);
    }
}
