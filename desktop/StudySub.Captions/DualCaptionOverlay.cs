using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Input;

namespace StudySub.Captions;

/// <summary>Two independently resizable, topmost caption windows.</summary>
public sealed class DualCaptionOverlay
{
    private const double Gap = 8;
    private const int CurrentLayoutVersion = 1;
    private readonly Window _owner;
    private readonly string _settingsPath;
    private readonly Window _sourceWindow;
    private readonly Window _chineseWindow;
    private readonly TextBlock _sourceText;
    private readonly TextBlock _chineseText;
    private readonly ScrollViewer _sourceScroll;
    private readonly ScrollViewer _chineseScroll;
    private readonly Button _sourcePauseButton;
    private readonly Button _chinesePauseButton;
    private readonly Button _sourceStopButton, _chineseStopButton;
    private readonly TextBlock _sourceStatus, _chineseStatus;
    private Settings _settings;
    private bool _shown, _closing, _closedRaised, _syncing, _layoutAdjusting;
    private bool _paused;
    private double _sourceLeft, _sourceTop, _chineseLeft, _chineseTop;

    public event Action? Closed;
    public bool IsVisible => _sourceWindow.IsVisible && _chineseWindow.IsVisible;
    public Action? PauseRequested { get; set; }
    public Action? StopRequested { get; set; }

    public DualCaptionOverlay(Window owner, string settingsPath)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _settingsPath = settingsPath ?? throw new ArgumentNullException(nameof(settingsPath));
        _settings = LoadSettings(settingsPath);

        var bounds = VirtualBounds();
        var minWidth = Math.Min(260, bounds.Width);
        _settings.Source.Width = Clamp(_settings.Source.Width, minWidth, bounds.Width);
        _settings.Chinese.Width = Clamp(_settings.Chinese.Width, minWidth, bounds.Width);
        // Keep enough room for both bars and their gap, while allowing slightly
        // more text before scrolling than the previous 45% per-window limit.
        var maxHeight = Math.Max(1, (bounds.Height - Gap) * 0.46);
        (_sourceWindow, _sourceText, _sourceScroll, _sourcePauseButton, _sourceStopButton, _sourceStatus) = CreateWindow("识别原文", 16, _settings.Source, maxHeight);
        (_chineseWindow, _chineseText, _chineseScroll, _chinesePauseButton, _chineseStopButton, _chineseStatus) = CreateWindow("中文字幕", 16, _settings.Chinese, maxHeight);
        // Keep the caption bars visible when the main control window is minimized.

        _sourceWindow.LocationChanged += (_, _) => OnLocationChanged(isSource: true);
        _chineseWindow.LocationChanged += (_, _) => OnLocationChanged(isSource: false);
        _sourceWindow.SizeChanged += (_, e) => OnSourceSizeChanged(e);
        _chineseWindow.SizeChanged += (_, e) => OnChineseSizeChanged(e);
        _sourceWindow.Closing += (_, _) => CloseBoth();
        _chineseWindow.Closing += (_, _) => CloseBoth();
        _sourceWindow.Closed += (_, _) => NotifyClosedOnce();
        _chineseWindow.Closed += (_, _) => NotifyClosedOnce();
        _sourceWindow.SourceInitialized += (_, _) => InstallMoveEndHook(_sourceWindow);
        _chineseWindow.SourceInitialized += (_, _) => InstallMoveEndHook(_chineseWindow);
    }

    public void Show()
    {
        if (_shown || _closing) return;
        _shown = true;
        var bounds = VirtualBounds();
        var totalWidth = Math.Max(_settings.Source.Width, _settings.Chinese.Width);
        var defaultLeft = bounds.Left + Math.Max(0, (bounds.Width - totalWidth) / 2);
        var defaultTop = bounds.Bottom - Math.Min(250, bounds.Height * .3);
        var sourceTop = _settings.Source.HasPosition ? _settings.Source.Top : defaultTop;
        var chineseTop = _settings.Chinese.HasPosition ? _settings.Chinese.Top : defaultTop + 100;
        _chineseWindow.Left = Clamp(_settings.Chinese.HasPosition ? _settings.Chinese.Left : defaultLeft, bounds.Left, bounds.Right - _chineseWindow.Width);
        _chineseWindow.Top = Clamp(chineseTop, bounds.Top, bounds.Bottom - 80);
        _sourceWindow.Left = Clamp(_settings.Source.HasPosition ? _settings.Source.Left : _chineseWindow.Left, bounds.Left, bounds.Right - _sourceWindow.Width);
        _sourceWindow.Top = Clamp(sourceTop, bounds.Top, bounds.Bottom - 80);

        _layoutAdjusting = true;
        _chineseWindow.Show();
        _sourceWindow.Show();
        UpdatePositionCache();
        _layoutAdjusting = false;
        var hasBothPositions = _settings.Source.HasPosition && _settings.Chinese.HasPosition;
        if (!hasBothPositions || _settings.Linked && HorizontalOverlap(_sourceWindow, _chineseWindow))
        {
            var orderedTop = _settings.EnglishOnTop ? _sourceWindow : _chineseWindow;
            var preferredTop = hasBothPositions ? Math.Min(_sourceWindow.Top, _chineseWindow.Top)
                : orderedTop == _sourceWindow && _settings.Source.HasPosition
                ? _sourceWindow.Top
                : orderedTop == _chineseWindow && _settings.Chinese.HasPosition
                    ? _chineseWindow.Top
                    : defaultTop;
            StackWindowsInOrder(preferredTop);
        }
        // Persist the versioned position migration on first display so it is
        // never repeated on a later launch.
        SaveSettings();
    }

    public void Update(string source, string chinese)
    {
        if (_closing) return;
        source ??= string.Empty;
        chinese ??= string.Empty;
        var sourceChanged = !string.Equals(_sourceText.Text, source, StringComparison.Ordinal);
        var chineseChanged = !string.Equals(_chineseText.Text, chinese, StringComparison.Ordinal);
        if (!sourceChanged && !chineseChanged) return;
        if (sourceChanged)
        {
            _sourceText.Text = source;
            _sourceWindow.SizeToContent = SizeToContent.Height;
        }
        if (chineseChanged)
        {
            _chineseText.Text = chinese;
            _chineseWindow.SizeToContent = SizeToContent.Height;
        }
    }

    public void SetPaused(bool paused)
    {
        _paused = paused;
        _sourcePauseButton.Content = paused ? "▶" : "Ⅱ";
        _chinesePauseButton.Content = paused ? "▶" : "Ⅱ";
        _sourcePauseButton.ToolTip = paused ? "恢复识别" : "暂停识别";
        _chinesePauseButton.ToolTip = paused ? "恢复识别" : "暂停识别";
        System.Windows.Automation.AutomationProperties.SetName(_sourcePauseButton, (string)_sourcePauseButton.ToolTip);
        System.Windows.Automation.AutomationProperties.SetName(_chinesePauseButton, (string)_chinesePauseButton.ToolTip);
    }

    public void SetPauseAvailable(bool available)
    {
        _sourcePauseButton.IsEnabled = available;
        _chinesePauseButton.IsEnabled = available;
    }

    public void SetSessionStatus(string status, bool stopAvailable, bool stopped = false)
    {
        foreach (var label in new[] { _sourceStatus, _chineseStatus })
        { label.Text = status; label.Visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible; }
        foreach (var button in new[] { _sourceStopButton, _chineseStopButton })
        {
            button.Content = stopped ? "×" : "■";
            button.ToolTip = stopped ? "关闭字幕窗" : "停止并保存，关闭字幕窗";
            System.Windows.Automation.AutomationProperties.SetName(button, (string)button.ToolTip);
            button.IsEnabled = stopAvailable;
        }
        if (stopped) SetPauseAvailable(false);
    }

    public void Close()
    {
        if (_closing) return;
        SaveSettings();
        _closing = true;
        CloseWindowSafely(_sourceWindow);
        CloseWindowSafely(_chineseWindow);
        NotifyClosedOnce();
    }

    private (Window, TextBlock, ScrollViewer, Button, Button, TextBlock) CreateWindow(string title, double defaultFontSize, PaneSettings pane, double maxHeight)
    {
        var bounds = VirtualBounds();
        if (!double.IsFinite(pane.FontSize) || pane.FontSize < 6 || pane.FontSize > 96) pane.FontSize = defaultFontSize;
        if (pane.Width < 260 || pane.Width > 3000) pane.Width = Math.Min(820, bounds.Width);
        pane.Width = Clamp(pane.Width, Math.Min(260, bounds.Width), bounds.Width);
        if (pane.Opacity < .3 || pane.Opacity > 1) pane.Opacity = .8;
        var text = new TextBlock
        {
            FontSize = pane.FontSize,
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 8, 6, 8)
        };
        var scroll = new ScrollViewer
        {
            Content = text,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(0, maxHeight - 40)
        };
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = CaptionBackground(pane.Opacity),
            BorderBrush = new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true
        };
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 0 });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.Children.Add(scroll);

        var pause = CreateToolButton(_paused ? "▶" : "Ⅱ", _paused ? "恢复识别" : "暂停识别");
        System.Windows.Automation.AutomationProperties.SetName(pause, (string)pause.ToolTip);
        pause.Click += (_, _) => PauseRequested?.Invoke();
        var drag = CreateToolButton("↕", "拖动字幕窗");
        var settingsButton = CreateToolButton("⚙", "字幕设置");
        var stop = CreateToolButton("■", "停止并保存，关闭字幕窗");
        stop.FontSize = 12;
        System.Windows.Automation.AutomationProperties.SetName(stop, "停止并保存，关闭字幕窗");
        stop.Click += (_, _) => StopRequested?.Invoke();
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 5, 0),
            FlowDirection = FlowDirection.LeftToRight
        };
        toolbar.Children.Add(pause);
        toolbar.Children.Add(drag);
        toolbar.Children.Add(settingsButton);
        toolbar.Children.Add(stop);
        var toolbarSpace = new Border { Width = 161, Height = 32 };
        Grid.SetColumn(toolbarSpace, 1); layout.Children.Add(toolbarSpace);
        var status = new TextBlock { Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 2, 12, 8), Visibility = Visibility.Collapsed };
        Grid.SetRow(status, 1); Grid.SetColumnSpan(status, 2); layout.Children.Add(status);

        var resize = new Thumb
        {
            Width = 18,
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.SizeNWSE,
            Background = Brushes.Transparent,
            Template = ResizeGripTemplate()
        };
        Window? window = null;
        resize.DragDelta += (_, e) =>
        {
            var currentBounds = VirtualBounds();
            if (window is null) return;
            window.Width = Clamp(window.Width + e.HorizontalChange, window.MinWidth, Math.Min(window.MaxWidth, currentBounds.Right - window.Left));
        };
        resize.DragCompleted += (_, _) => SaveSettings();
        card.Child = layout;

        window = new Window
        {
            Title = title,
            Width = pane.Width,
            MinWidth = Math.Min(260, bounds.Width),
            MaxWidth = bounds.Width,
            MinHeight = Math.Min(40, maxHeight),
            MaxHeight = maxHeight,
            SizeToContent = SizeToContent.Height,
            Topmost = true,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Content = card
        };

        drag.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (window is null) return;
            e.Handled = true;
            try { window.DragMove(); }
            catch (InvalidOperationException) { }
        };
        if (window is null) throw new InvalidOperationException("字幕窗未初始化。");
        CreateInteractiveLayer(window, toolbar, resize);
        var menu = BuildContextMenu(window, text, pane, card);
        window.ContextMenu = menu;
        card.ContextMenu = menu;
        scroll.ContextMenu = menu;
        text.ContextMenu = menu;
        toolbar.ContextMenu = menu;
        settingsButton.Click += (_, _) => { menu.PlacementTarget = settingsButton; menu.IsOpen = true; };
        return (window, text, scroll, pause, stop, status);
    }

    // A layered visual window can be entirely click-through. A separate,
    // shaped input window keeps only the buttons and resize grip interactive.
    private static void CreateInteractiveLayer(Window window, FrameworkElement toolbar, Thumb resize)
    {
        var inputGrid = new Grid();
        inputGrid.Children.Add(toolbar);
        inputGrid.Children.Add(resize);
        var input = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true, Background = Brushes.Transparent,
            ShowActivated = false, ShowInTaskbar = false, Topmost = true,
            Left = window.Left, Top = window.Top, Width = window.Width,
            Height = Math.Max(window.MinHeight, 40), Content = inputGrid
        };
        resize.Background = new SolidColorBrush(Color.FromArgb(1, 255, 255, 255));
        // The original template only drew the glyph; draw the full hit area too.
        resize.Template = ResizeGripTemplate();
        bool closing = false, updateQueued = false;
        void UpdateInput()
        {
            updateQueued = false;
            if (closing || !input.IsVisible || !window.IsVisible) return;
            input.Left = window.Left; input.Top = window.Top;
            input.Width = Math.Max(1, window.ActualWidth); input.Height = Math.Max(1, window.ActualHeight);
            input.UpdateLayout();
            var handle = new WindowInteropHelper(input).Handle;
            if (handle == IntPtr.Zero || !toolbar.IsVisible || !resize.IsVisible) return;
            var origin = input.PointToScreen(new Point(0, 0));
            IntPtr RectFor(FrameworkElement element)
            {
                var topLeft = element.PointToScreen(new Point(0, 0));
                var bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
                return CreateRectRgn((int)Math.Floor(topLeft.X - origin.X), (int)Math.Floor(topLeft.Y - origin.Y),
                    (int)Math.Ceiling(bottomRight.X - origin.X), (int)Math.Ceiling(bottomRight.Y - origin.Y));
            }
            var area = RectFor(toolbar); var gripArea = RectFor(resize);
            try
            {
                if (area == IntPtr.Zero || gripArea == IntPtr.Zero || CombineRgn(area, area, gripArea, 2) == 0) return;
                if (SetWindowRgn(handle, area, true) != 0) area = IntPtr.Zero; // Windows owns it after success.
            }
            finally { if (area != IntPtr.Zero) DeleteObject(area); if (gripArea != IntPtr.Zero) DeleteObject(gripArea); }
        }
        void ScheduleUpdate()
        {
            if (closing || updateQueued) return;
            updateQueued = true;
            input.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, new Action(UpdateInput));
        }
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            var flags = GetWindowLong(hwnd, -20);
            SetWindowLong(hwnd, -20, flags | 0x20); // WS_EX_TRANSPARENT on layered visual window.
        };
        window.IsVisibleChanged += (_, _) =>
        {
            if (closing || !window.IsVisible) return;
            // Do not show an owned window while the visual window is still
            // inside its initial Show/layout pass: WPF can otherwise replace
            // the requested width with MinWidth before it is persisted.
            window.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (closing || !window.IsVisible || input.IsVisible) return;
                input.Left = window.Left; input.Top = window.Top;
                input.Width = Math.Max(1, window.ActualWidth); input.Height = Math.Max(1, window.ActualHeight);
                input.Owner = window;
                input.Show(); ScheduleUpdate();
            }));
        };
        window.LocationChanged += (_, _) => ScheduleUpdate();
        window.SizeChanged += (_, _) => ScheduleUpdate();
        input.DpiChanged += (_, _) => ScheduleUpdate();
        window.Closed += (_, _) => { closing = true; if (input.IsVisible) input.Close(); };
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(IntPtr destination, IntPtr first, IntPtr second, int mode);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr handle);

    private static Button CreateToolButton(string label, string tooltip) => new()
    {
        Content = label,
        ToolTip = tooltip,
        Width = 35,
        Height = 28,
        Padding = new Thickness(0),
        Margin = new Thickness(2, 0, 2, 0),
        FontSize = 14,
        FontWeight = FontWeights.SemiBold,
        Foreground = Brushes.White,
        Background = new SolidColorBrush(Color.FromArgb(130, 30, 36, 46)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(100, 255, 255, 255)),
        BorderThickness = new Thickness(1),
        Focusable = false
    };

    private static ControlTemplate ResizeGripTemplate()
    {
        var template = new ControlTemplate(typeof(Thumb));
        var baseGrid = new FrameworkElementFactory(typeof(Grid));
        baseGrid.SetValue(Panel.BackgroundProperty, new SolidColorBrush(Color.FromArgb(1, 255, 255, 255)));
        var grip = new FrameworkElementFactory(typeof(TextBlock));
        grip.SetValue(TextBlock.TextProperty, "◢");
        grip.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)));
        grip.SetValue(TextBlock.FontSizeProperty, 13d);
        grip.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        grip.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Bottom);
        baseGrid.AppendChild(grip); template.VisualTree = baseGrid;
        return template;
    }

    private static SolidColorBrush CaptionBackground(double opacity) =>
        new(Color.FromArgb((byte)Math.Clamp((int)Math.Round(230 * opacity), 1, 230), 24, 30, 40));

    private static Window CreateFontSizeDialog(Window owner, double currentSize)
    {
        var input = new TextBox
        {
            Text = currentSize.ToString("0.##", CultureInfo.CurrentCulture),
            MinWidth = 180,
            Margin = new Thickness(0, 0, 0, 6),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        var error = new TextBlock
        {
            Foreground = Brushes.DarkRed,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 20,
            Margin = new Thickness(0, 0, 0, 8)
        };
        var dialog = new Window
        {
            Title = "输入字号",
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Topmost = true,
            WindowStyle = WindowStyle.ToolWindow,
            Content = null,
            Padding = new Thickness(14)
        };
        var panel = new StackPanel { MinWidth = 220 };
        panel.Children.Add(new TextBlock { Text = "请输入 6–96 之间的字号：", Margin = new Thickness(0, 0, 0, 6) });
        panel.Children.Add(input);
        panel.Children.Add(error);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var apply = new Button { Content = "应用", IsDefault = true, MinWidth = 68, Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 68 };
        apply.Click += (_, _) =>
        {
            var valid = double.TryParse(input.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value)
                || double.TryParse(input.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            if (!valid || !double.IsFinite(value) || value < 6 || value > 96)
            {
                error.Text = "请输入 6–96 之间的有效数字，可使用小数。";
                input.Focus();
                input.SelectAll();
                return;
            }

            dialog.Tag = value;
            dialog.DialogResult = true;
        };
        buttons.Children.Add(apply);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog;
    }

    private ContextMenu BuildContextMenu(Window window, TextBlock text, PaneSettings pane, Border card)
    {
        var menu = new ContextMenu();
        var linked = new MenuItem { Header = "关联移动", IsCheckable = true, IsChecked = _settings.Linked };
        menu.Opened += (_, _) => linked.IsChecked = _settings.Linked;
        linked.Click += (_, _) => { _settings.Linked = linked.IsChecked; SaveSettings(); };
        menu.Items.Add(linked);

        var swapOrder = new MenuItem { Header = "交换上下位置" };
        swapOrder.Click += (_, _) =>
        {
            _settings.EnglishOnTop = !_settings.EnglishOnTop;
            var currentTop = Math.Min(_sourceWindow.Top, _chineseWindow.Top);
            StackWindowsInOrder(currentTop);
            SaveSettings();
        };
        menu.Items.Add(swapOrder);

        var opacity = new MenuItem { Header = "透明度" };
        foreach (var (label, value) in new[] { ("60%", .6), ("80%", .8), ("95%", .95) })
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = Math.Abs(pane.Opacity - value) < .01 };
            item.Click += (_, _) => { pane.Opacity = value; card.Background = CaptionBackground(value); SaveSettings(); };
            opacity.Items.Add(item);
        }
        menu.Items.Add(opacity);

        var font = new MenuItem { Header = "字号" };
        foreach (var (label, value) in new[] { ("较小", -2d), ("标准", 0d), ("较大", 4d) })
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) =>
            {
                pane.FontSize = Math.Clamp((value == 0 ? 16 : text.FontSize + value), 6, 96);
                text.FontSize = pane.FontSize;
                SaveSettings();
            };
            font.Items.Add(item);
        }
        var customFont = new MenuItem { Header = "输入字号…" };
        customFont.Click += (_, _) =>
        {
            var dialog = CreateFontSizeDialog(window, pane.FontSize);
            if (dialog.ShowDialog() != true || dialog.Tag is not double selected) return;
            pane.FontSize = selected;
            text.FontSize = selected;
            SaveSettings();
        };
        font.Items.Add(new Separator());
        font.Items.Add(customFont);
        menu.Items.Add(font);
        menu.Items.Add(new Separator());
        var close = new MenuItem { Header = "关闭双窗" };
        close.Click += (_, _) => CloseBoth();
        menu.Items.Add(close);
        return menu;
    }

    private void OnLocationChanged(bool isSource)
    {
        if (_syncing || _layoutAdjusting || !_shown) { UpdatePositionCache(); return; }
        var window = isSource ? _sourceWindow : _chineseWindow;
        var oldLeft = isSource ? _sourceLeft : _chineseLeft;
        var oldTop = isSource ? _sourceTop : _chineseTop;
        var dx = window.Left - oldLeft;
        var dy = window.Top - oldTop;
        UpdatePositionCache();
        if (_settings.Linked && (Math.Abs(dx) > .1 || Math.Abs(dy) > .1))
        {
            var peer = isSource ? _chineseWindow : _sourceWindow;
            _syncing = true;
            peer.Left += dx;
            peer.Top += dy;
            UpdatePositionCache();
            _syncing = false;
        }
    }

    private void StackWindowsInOrder(double preferredTop)
    {
        if (!_shown || _closing || _layoutAdjusting || !_sourceWindow.IsVisible || !_chineseWindow.IsVisible) return;
        var bounds = VirtualBounds();
        var topWindow = _settings.EnglishOnTop ? _sourceWindow : _chineseWindow;
        var bottomWindow = _settings.EnglishOnTop ? _chineseWindow : _sourceWindow;
        var totalHeight = topWindow.ActualHeight + Gap + bottomWindow.ActualHeight;
        _layoutAdjusting = true;
        var top = Clamp(preferredTop, bounds.Top, bounds.Bottom - totalHeight);
        topWindow.Top = top;
        bottomWindow.Top = top + topWindow.ActualHeight + Gap;
        UpdatePositionCache();
        _layoutAdjusting = false;
    }

    private void OnChineseSizeChanged(SizeChangedEventArgs e) => OnCaptionSizeChanged(_chineseWindow, e);

    private void OnSourceSizeChanged(SizeChangedEventArgs e) => OnCaptionSizeChanged(_sourceWindow, e);

    private void OnCaptionSizeChanged(Window window, SizeChangedEventArgs e)
    {
        if (!_shown || _closing || _layoutAdjusting || !e.HeightChanged) return;
        if (!_settings.Linked)
        {
            ClampSingleWindow(window);
            return;
        }

        // Reflow on shrinking as well as growing: wrapped lines determine height,
        // and the lower bar follows the upper one instead of leaving an empty gap.
        if (HorizontalOverlap(_chineseWindow, _sourceWindow))
            StackWindowsInOrder(Math.Min(_chineseWindow.Top, _sourceWindow.Top));
        EnsureLinkedWindowsVisible();
    }

    private void ClampSingleWindow(Window window)
    {
        var bounds = VirtualBounds();
        _layoutAdjusting = true;
        window.Top = Clamp(window.Top, bounds.Top, bounds.Bottom - window.ActualHeight);
        UpdatePositionCache();
        _layoutAdjusting = false;
    }

    private void EnsureLinkedWindowsVisible()
    {
        var bounds = VirtualBounds();
        var top = Math.Min(_chineseWindow.Top, _sourceWindow.Top);
        var bottom = Math.Max(_chineseWindow.Top + _chineseWindow.ActualHeight, _sourceWindow.Top + _sourceWindow.ActualHeight);
        var overflow = Math.Max(0, bottom - bounds.Bottom);
        var availableShift = Math.Max(0, top - bounds.Top);
        var shift = Math.Min(overflow, availableShift);

        _layoutAdjusting = true;
        if (shift > 0)
        {
            _chineseWindow.Top -= shift;
            _sourceWindow.Top -= shift;
        }

        if (HorizontalOverlap(_chineseWindow, _sourceWindow) && VerticalOverlap(_chineseWindow, _sourceWindow))
        {
            var preferredTop = Math.Min(_chineseWindow.Top, _sourceWindow.Top);
            var topWindow = _settings.EnglishOnTop ? _sourceWindow : _chineseWindow;
            var bottomWindow = _settings.EnglishOnTop ? _chineseWindow : _sourceWindow;
            var totalHeight = topWindow.ActualHeight + Gap + bottomWindow.ActualHeight;
            topWindow.Top = Clamp(preferredTop, bounds.Top, bounds.Bottom - totalHeight);
            bottomWindow.Top = topWindow.Top + topWindow.ActualHeight + Gap;
        }
        else
        {
            _chineseWindow.Top = Clamp(_chineseWindow.Top, bounds.Top, bounds.Bottom - _chineseWindow.ActualHeight);
            _sourceWindow.Top = Clamp(_sourceWindow.Top, bounds.Top, bounds.Bottom - _sourceWindow.ActualHeight);
        }
        UpdatePositionCache();
        _layoutAdjusting = false;
    }

    private static bool HorizontalOverlap(Window first, Window second) =>
        first.Left < second.Left + second.ActualWidth && second.Left < first.Left + first.ActualWidth;

    private static bool VerticalOverlap(Window first, Window second) =>
        first.Top < second.Top + second.ActualHeight && second.Top < first.Top + first.ActualHeight;

    private void InstallMoveEndHook(Window window)
    {
        if (PresentationSource.FromVisual(window) is HwndSource source)
            source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == 0x0232) SaveSettings(); // WM_EXITSIZEMOVE: commit drag/resize once it ends.
                return IntPtr.Zero;
            });
    }

    private void CloseBoth()
    {
        if (_closing) return;
        SaveSettings();
        _closing = true;
        CloseWindowSafely(_sourceWindow);
        CloseWindowSafely(_chineseWindow);
        NotifyClosedOnce();
    }

    private static void CloseWindowSafely(Window window)
    {
        if (!window.IsVisible) return;
        try { window.Close(); } catch (InvalidOperationException) { }
    }

    private void NotifyClosedOnce()
    {
        if (_closedRaised) return;
        _closedRaised = true;
        Closed?.Invoke();
    }

    private void SaveSettings()
    {
        _settings.Source.Left = double.IsFinite(_sourceWindow.Left) ? _sourceWindow.Left : 0;
        _settings.Source.Top = double.IsFinite(_sourceWindow.Top) ? _sourceWindow.Top : 0;
        _settings.Source.Width = _sourceWindow.Width;
        _settings.Source.HasPosition = _sourceWindow.IsVisible || _settings.Source.HasPosition;
        _settings.Chinese.Left = double.IsFinite(_chineseWindow.Left) ? _chineseWindow.Left : 0;
        _settings.Chinese.Top = double.IsFinite(_chineseWindow.Top) ? _chineseWindow.Top : 0;
        _settings.Chinese.Width = _chineseWindow.Width;
        _settings.Chinese.HasPosition = _chineseWindow.IsVisible || _settings.Chinese.HasPosition;
        _settings.LayoutVersion = CurrentLayoutVersion;
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(_settingsPath));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    private static Settings LoadSettings(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path));
                if (loaded?.Source is not null && loaded.Chinese is not null)
                {
                    if (loaded.LayoutVersion < CurrentLayoutVersion)
                    {
                        // Version 0 placed Chinese first. Exchange saved vertical
                        // positions once so the user's custom coordinates survive.
                        if (loaded.Source.HasPosition && loaded.Chinese.HasPosition)
                            (loaded.Source.Top, loaded.Chinese.Top) = (loaded.Chinese.Top, loaded.Source.Top);
                        loaded.EnglishOnTop = true;
                        loaded.LayoutVersion = CurrentLayoutVersion;
                    }
                    return loaded;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { }
        var settings = new Settings { LayoutVersion = CurrentLayoutVersion };
        return settings;
    }

    private void UpdatePositionCache()
    {
        _sourceLeft = _sourceWindow.Left; _sourceTop = _sourceWindow.Top;
        _chineseLeft = _chineseWindow.Left; _chineseTop = _chineseWindow.Top;
    }

    private static Rect VirtualBounds() => new(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
        Math.Max(1, SystemParameters.VirtualScreenWidth), Math.Max(1, SystemParameters.VirtualScreenHeight));

    private static double Clamp(double value, double min, double max) => Math.Max(min, Math.Min(value, Math.Max(min, max)));

    private sealed class Settings
    {
        public int LayoutVersion { get; set; }
        public bool EnglishOnTop { get; set; } = true;
        public bool Linked { get; set; } = true;
        public PaneSettings Source { get; set; } = new() { FontSize = 16, Width = 820, Opacity = .8 };
        public PaneSettings Chinese { get; set; } = new() { FontSize = 16, Width = 820, Opacity = .8 };
    }

    private sealed class PaneSettings
    {
        public bool HasPosition { get; set; }
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; } = 820;
        public double Opacity { get; set; } = .8;
        public double FontSize { get; set; }
    }
}
