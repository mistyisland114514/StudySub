using System.Text.Json;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using StudySub.Captions;

internal static class Program
{
[STAThread]
private static int Main()
{
Environment.SetEnvironmentVariable("STUDYSUB_AUDIO_TRACE", null);
var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
var checks = 0;
void Check(bool condition, string message)
{
    checks++;
    if (!condition) throw new InvalidOperationException(message);
}

var clock = new ManualClock(DateTimeOffset.Parse("2026-10-24T00:00:00Z"));
var ui = new SyntheticWpfUiDriver();
ui.SetContent(null);
var processStatus = CaptionProcessStatus.Alive;
var bridge = new WindowsCaptionsBridge(ui, (_, _) => processStatus, () => clock.Now, TimeSpan.FromSeconds(12));
bridge.InitializeSyntheticForTest(Environment.ProcessId, 123456789);
var initial = bridge.Read();
Check(initial.Disposition == CaptionReadDisposition.WaitingForFirstText, "no initial text node should wait without stopping");
ui.SetContent("First synthetic caption.");
var first = bridge.Read();
Check(first.Disposition == CaptionReadDisposition.TextAvailable && first.Text.Contains("First synthetic caption."), "dynamic WPF UIA text node should be found and read");

ui.ReplaceContent("Replacement synthetic caption.");
ui.InvalidateNextRead();
var rebound = bridge.Read();
Check(rebound.Disposition == CaptionReadDisposition.TextAvailable && rebound.Text.Contains("Replacement synthetic caption."), "destroyed UIA node should rebind to same process and read replacement node");

ui.RemoveContent();
ui.InvalidateNextRead();
var unavailable = bridge.Read();
Check(unavailable.Disposition == CaptionReadDisposition.TemporarilyUnreadable, "unavailable UIA node should be transient, not an empty caption or stop");
var applyCountBeforeEmptyGeneration = ui.BackgroundApplyCount;
Check(bridge.TrySetBackground(true, out _) && ui.BackgroundApplyCount == applyCountBeforeEmptyGeneration,
    "a replacement UIA generation must not be backgrounded using text observed from the stale generation");
var lastGoodSnapshot = bridge.CachedSnapshot;
var serialize = JsonSerializer.Serialize(lastGoodSnapshot);
Check(JsonSerializer.Deserialize<CaptionBridgeSnapshot>(serialize)?.ProcessId == Environment.ProcessId, "cached bridge snapshot must serialize without querying UIA or Process state");
clock.Advance(TimeSpan.FromSeconds(11));
Check(bridge.Read().Disposition == CaptionReadDisposition.TemporarilyUnreadable, "recovery must remain active before its deadline");
ui.SetContent("Recovered without clearing prior text.");
Check(bridge.Read().Text.Contains("Recovered without clearing prior text."), "replacement node before deadline should recover");

ui.ReplaceContent("Caption before background transition.");
Check(bridge.Read().Text.Length > 0, "background test requires successful nonempty text");
var originalExtendedStyle = ui.CurrentExtendedStyle;
Check(bridge.TrySetBackground(true, out var firstBackgroundError) && firstBackgroundError is null, "first background transition should succeed");
Check(ui.CurrentWindowMinimized && (ui.CurrentExtendedStyle & SyntheticWpfUiDriver.ToolWindowStyle) != 0,
    "background transition should minimize the real synthetic HWND and apply the tool-window style");
Check(bridge.TrySetBackground(true, out _) && ui.BackgroundApplyCount == 1, "repeated polling must not reapply background style or replace the original style snapshot");
Check(bridge.TrySetBackground(false, out _) && !ui.CurrentWindowMinimized && ui.LastRestoredStyle == originalExtendedStyle && ui.CurrentExtendedStyle == originalExtendedStyle,
    "foreground restore must use the style from before the first background transition");
ui.ReplaceContent("Caption before background transition.");
Check(bridge.Read().Text.Length > 0, "replacement UIA generation must produce its own nonempty text before backgrounding");
ui.FailAndReplaceWindowDuringBackground = true;
var backgroundSucceeded = bridge.TrySetBackground(true, out var backgroundError);
Check(!backgroundSucceeded && backgroundError is ElementNotAvailableException, "replacement during background transition should report its UIA failure");
Check(ui.CurrentWindowVisible && !bridge.IsBackground, "failed background transition should restore a visible window and keep the session active");
_ = JsonSerializer.Serialize(bridge.CachedSnapshot);
Check(bridge.Read().Text.Contains("Caption before background transition."), "window replacement should remain readable after a failed background transition");

ui.RemoveWindow();
ui.InvalidateNextRead();
Check(bridge.Read().Disposition == CaptionReadDisposition.TemporarilyUnreadable, "missing window should enter bounded recovery");
clock.Advance(TimeSpan.FromSeconds(12));
var timeoutReason = CaptureBridgeFailure(bridge);
Check(timeoutReason.Code == "caption-ui-recovery-timeout", "recovery deadline should become a precise terminal failure");

var terminal = new CaptionTerminalReasonState();
var firstReason = CaptionTerminalReason.Create("poll-read", "caption-read", "字幕界面无法读取。", timeoutReason);
Check(terminal.TrySet(firstReason), "first terminal reason should be stored");
Check(!terminal.TrySet(CaptionTerminalReason.Create("user-stop", "stop-button", "用户停止。")), "later cleanup reason must not overwrite the first terminal cause");
Check(terminal.First?.ExceptionType == timeoutReason.GetType().FullName && terminal.First.HResult == timeoutReason.HResult, "terminal reason should retain safe type/HResult metadata");
using (var reasonJson = JsonDocument.Parse(JsonSerializer.Serialize(firstReason.ToWire())))
{
    var reasonFields = reasonJson.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
    Check(reasonFields.Contains("source") && reasonFields.Contains("phase") && reasonFields.Contains("safeDescription") &&
          reasonFields.Contains("exceptionType") && reasonFields.Contains("hResult") && reasonFields.Contains("timestampUtc") &&
          !reasonFields.Contains("Source") && !reasonFields.Contains("SafeDescription"),
        "serialized extension terminalReason must use the camelCase fields consumed by panel.js");
}

processStatus = CaptionProcessStatus.Exited;
Check(CaptureBridgeFailure(bridge).Code == "caption-process-exited", "owned caption exit should be an explicit immediate failure");
processStatus = CaptionProcessStatus.IdentityMismatch;
Check(CaptureBridgeFailure(bridge).Code == "caption-identity-mismatch", "creation-time mismatch should be an explicit immediate failure");

bridge.CloseOwnedWindow();
ui.Close();
app.Shutdown();
Console.WriteLine(JsonSerializer.Serialize(new
{
    checks,
    syntheticWpfUiAutomation = true,
    audioOpened = false,
    paidApiCalled = false,
    scenarios = new[]
    {
        "no text node then dynamic nonempty node", "destroyed node rebinds within exact PID/creation identity",
        "temporarily unreadable preserves last snapshot and recovers before deadline",
        "replacement during background transition restores visibility and remains readable",
        "bounded timeout and process identity failures are explicit", "first terminal reason survives cleanup candidate"
    }
}, new JsonSerializerOptions { WriteIndented = true }));
return 0;

static CaptionBridgeException CaptureBridgeFailure(WindowsCaptionsBridge bridge)
{
    try { _ = bridge.Read(); }
    catch (CaptionBridgeException error) { return error; }
    throw new InvalidOperationException("Expected a caption bridge failure.");
}
}

sealed class ManualClock(DateTimeOffset initial)
{
    internal DateTimeOffset Now { get; private set; } = initial;
    internal void Advance(TimeSpan elapsed) => Now += elapsed;
}
}

sealed class SyntheticWpfUiDriver : ICaptionUiDriver
{
    internal const int ToolWindowStyle = 0x80;
    private const int ExtendedStyleIndex = -20;
    private Window? _window;
    private AutomationElement? _invalidNode;
    private bool _invalidateNextRead;
    private int _nextHandle = 50;
    private int _handle;
    internal bool FailAndReplaceWindowDuringBackground { get; set; }
    internal bool CurrentWindowVisible => _window?.IsVisible == true;
    internal int BackgroundApplyCount { get; private set; }
    internal int LastRestoredStyle { get; private set; }
    internal int CurrentExtendedStyle => _handle == 0 ? 0 : GetWindowLong(new nint(_handle), ExtendedStyleIndex);
    internal bool CurrentWindowMinimized => _handle != 0 && IsIconic(new nint(_handle));

    internal void SetContent(string? text)
    {
        if (_window is null) CreateWindow(text);
        else _window.Content = CreateContent(text);
        Pump();
    }

    internal void ReplaceContent(string? text)
    {
        _invalidNode = FindCurrentNode();
        SetContent(text);
    }

    internal void RemoveContent() => SetContent(null);
    internal void InvalidateNextRead() => _invalidateNextRead = true;
    internal void RemoveWindow()
    {
        _invalidNode = FindCurrentNode();
        _window?.Close(); _window = null; _handle = 0; Pump();
    }

    public object? FindWindow(int processId)
    {
        if (processId != Environment.ProcessId || _window?.IsVisible != true) return null;
        return AutomationElement.FromHandle(new nint(_handle));
    }

    public object? FindCaptionText(object window) => ((AutomationElement)window).FindFirst(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.AutomationIdProperty, "CaptionsTextBlock"));

    public string ReadCaptionText(object textNode)
    {
        if (_invalidateNextRead || ReferenceEquals(textNode, _invalidNode))
        {
            _invalidateNextRead = false; _invalidNode = null;
            throw new ElementNotAvailableException();
        }
        return ((AutomationElement)textNode).Current.Name;
    }

    public int GetWindowHandle(object window) => ((AutomationElement)window).Current.NativeWindowHandle;

    public void ApplyBackground(int windowHandle, out int originalStyle)
    {
        var handle = new nint(windowHandle);
        if (!IsWindow(handle)) throw new ElementNotAvailableException();
        originalStyle = GetWindowLong(handle, ExtendedStyleIndex);
        BackgroundApplyCount++;
        ShowWindow(handle, 6);
        SetWindowLong(handle, ExtendedStyleIndex, originalStyle | ToolWindowStyle);
        Pump();
        if (!FailAndReplaceWindowDuringBackground) return;
        FailAndReplaceWindowDuringBackground = false;
        _window?.Close(); _window = null; _handle = 0;
        CreateWindow("Caption before background transition.");
        throw new ElementNotAvailableException();
    }

    public void RestoreForeground(int windowHandle, int originalStyle)
    {
        LastRestoredStyle = originalStyle;
        var handle = new nint(windowHandle);
        if (!IsWindow(handle)) return;
        SetWindowLong(handle, ExtendedStyleIndex, originalStyle);
        ShowWindow(handle, 9);
        Pump();
    }

    internal void Close() { _window?.Close(); _window = null; Pump(); }

    private AutomationElement? FindCurrentNode()
    {
        try
        {
            var root = _window is { IsVisible: true } ? AutomationElement.FromHandle(new nint(_handle)) : null;
            return root?.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "CaptionsTextBlock"));
        }
        catch (ElementNotAvailableException) { return null; }
    }

    private void CreateWindow(string? text)
    {
        _window = new Window { Width = 400, Height = 100, ShowInTaskbar = false, WindowStyle = WindowStyle.SingleBorderWindow, Content = CreateContent(text) };
        _window.Show();
        _handle = ++_nextHandle;
        // Use the actual HWND for the real Windows UIA provider lookup.
        _handle = new System.Windows.Interop.WindowInteropHelper(_window).Handle.ToInt32();
        Pump();
    }

    private static UIElement CreateContent(string? text)
    {
        var panel = new Grid();
        if (text is not null)
        {
            var block = new TextBlock { Text = text };
            AutomationProperties.SetAutomationId(block, "CaptionsTextBlock");
            AutomationProperties.SetName(block, text);
            panel.Children.Add(block);
        }
        return panel;
    }

    private static void Pump()
    {
        Application.Current.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Thread.Sleep(20);
    }

    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint window, int index, int value);
}
