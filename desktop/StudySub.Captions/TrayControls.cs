using System.Windows;
using Forms = System.Windows.Forms;

namespace StudySub.Captions;

public partial class MainWindow
{
    private Forms.NotifyIcon? _tray;
    private Forms.ContextMenuStrip? _trayMenu;
    private void ShowMainPanel()
    {
        Opacity = 1; ShowInTaskbar = true; Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
    private void InitializeTray()
    {
        var trayIcon = System.Drawing.SystemIcons.Application;
        try
        {
            if (Environment.ProcessPath is { } executablePath)
                trayIcon = System.Drawing.Icon.ExtractAssociatedIcon(executablePath) ?? trayIcon;
        }
        catch { /* Keep a visible system icon if the executable has no readable icon resource. */ }
        _trayMenu = new Forms.ContextMenuStrip();
        _trayMenu.Items.Add("打开主面板", null, (_, _) => ShowMainPanel());
        var settings = _trayMenu.Items.Add("翻译与识别设置", null, (_, _) => TranslationSettingsClick(this, new RoutedEventArgs()));
        var pause = _trayMenu.Items.Add("暂停翻译", null, (_, _) => PauseClick(this, new RoutedEventArgs()));
        var stop = _trayMenu.Items.Add("停止并保存", null, async (_, _) => await StopAsync());
        var overlays = _trayMenu.Items.Add("显示双语悬浮字幕", null, (_, _) => OverlayToggle.IsChecked = OverlayToggle.IsChecked != true);
        _trayMenu.Items.Add("退出 StudySub（停止并保存）", null, (_, _) => { _extensionExiting = true; Close(); });
        _trayMenu.Opening += (_, _) =>
        {
            var available = !_starting && !_stopping && !_pausing;
            settings.Enabled = available && !_running && !_pumping;
            pause.Enabled = stop.Enabled = available && _running;
            pause.Text = _paused ? "继续翻译" : "暂停翻译";
            overlays.Text = _overlay?.IsVisible == true ? "隐藏双语悬浮字幕" : "显示双语悬浮字幕";
        };
        _tray = new Forms.NotifyIcon {
            Icon = (System.Drawing.Icon)trayIcon.Clone(),
            Text = "StudySub · 点击打开主面板，右键控制翻译", ContextMenuStrip = _trayMenu,
            Visible = true
        };
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowMainPanel(); };
        Closed += (_, _) =>
        {
            _tray.Visible = false; var icon = _tray.Icon; _tray.Dispose(); icon?.Dispose();
            _trayMenu.Dispose();
        };
    }
}
