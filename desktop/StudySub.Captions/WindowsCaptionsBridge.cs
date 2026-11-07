// Windows UI Automation caption reader adapted from SakiRinn/LiveCaptions-Translator
// v1.7.1300.1822 (Apache-2.0). See upstream/NOTICE.md and LICENSE.
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace StudySub.Captions;

internal interface ICaptionUiDriver
{
    object? FindWindow(int processId);
    object? FindCaptionText(object window);
    string ReadCaptionText(object textNode);
    int GetWindowHandle(object window);
    void ApplyBackground(int windowHandle, out int originalStyle);
    void RestoreForeground(int windowHandle, int originalStyle);
}

internal enum CaptionProcessStatus { Alive, Exited, IdentityMismatch, Unverifiable }

internal sealed class WindowsCaptionUiDriver : ICaptionUiDriver
{
    public object? FindWindow(int processId)
    {
        var condition = new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, processId),
            new PropertyCondition(AutomationElement.ClassNameProperty, "LiveCaptionsDesktopWindow"));
        return AutomationElement.RootElement.FindFirst(TreeScope.Children, condition);
    }

    public object? FindCaptionText(object window) => ((AutomationElement)window).FindFirst(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.AutomationIdProperty, "CaptionsTextBlock"));

    public string ReadCaptionText(object textNode) => ((AutomationElement)textNode).Current.Name;
    public int GetWindowHandle(object window) => ((AutomationElement)window).Current.NativeWindowHandle;

    public void ApplyBackground(int windowHandle, out int originalStyle)
    {
        var handle = new nint(windowHandle);
        if (!IsWindow(handle)) throw new ElementNotAvailableException();
        originalStyle = GetWindowLong(handle, -20);
        ShowWindow(handle, 6);
        SetWindowLong(handle, -20, originalStyle | 0x80);
        if (!IsWindow(handle)) throw new ElementNotAvailableException();
    }

    public void RestoreForeground(int windowHandle, int originalStyle)
    {
        var handle = new nint(windowHandle);
        if (!IsWindow(handle)) return;
        SetWindowLong(handle, -20, originalStyle);
        ShowWindow(handle, 9);
    }

    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint window, int index, int value);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
}

public sealed class WindowsCaptionsBridge
{
    private readonly object _automationGate = new();
    private readonly ICaptionUiDriver _ui;
    private readonly Func<int, long, CaptionProcessStatus> _checkProcessIdentity;
    private readonly CaptionRecoveryWindow _recovery;
    private object? _window;
    private object? _captionsText;
    private Process? _ownedProcess;
    private Process? _boundProcess;
    private int? _boundProcessId;
    private long? _boundProcessCreated;
    private string? _runId;
    private CaptionProcessIdentity? _expectedIdentity;
    private bool _textNodeDiscovered, _firstTextObserved, _hasObservedNonEmptyText;
    private bool _isBackground, _waitingForCaptionText = true;
    private int _windowHandle, _originalStyle, _backgroundWindowHandle;
    private CaptionBridgeSnapshot _cachedSnapshot = CaptionBridgeSnapshot.Empty;

    public bool IsBackground => Volatile.Read(ref _cachedSnapshot).IsBackground;
    public bool WaitingForCaptionText => Volatile.Read(ref _cachedSnapshot).WaitingForCaptionText;
    public bool HasCaptionTextNode => Volatile.Read(ref _cachedSnapshot).CaptionTextNodeFound;
    internal CaptionBridgeSnapshot CachedSnapshot => Volatile.Read(ref _cachedSnapshot);
    public int? BoundProcessId => Volatile.Read(ref _cachedSnapshot).ProcessId;
    public long? BoundProcessCreated => Volatile.Read(ref _cachedSnapshot).ProcessCreatedFileTimeUtc;
    public long BoundWindowHandle => Volatile.Read(ref _cachedSnapshot).WindowHandle;

    public WindowsCaptionsBridge() : this(new WindowsCaptionUiDriver(), CheckProcessIdentity, null, null) { }

    internal WindowsCaptionsBridge(ICaptionUiDriver ui, Func<int, long, CaptionProcessStatus> checkProcessIdentity,
        Func<DateTimeOffset>? utcNow, TimeSpan? recoveryTimeout)
    {
        _ui = ui;
        _checkProcessIdentity = checkProcessIdentity;
        _recovery = new CaptionRecoveryWindow(utcNow, recoveryTimeout);
    }

    internal void InitializeSyntheticForTest(int processId, long createdFileTimeUtc, string runId = "00000000000000000000000000000001")
    {
        lock (_automationGate)
        {
            _runId = runId;
            _boundProcessId = processId;
            _boundProcessCreated = createdFileTimeUtc;
            _expectedIdentity = new CaptionProcessIdentity(processId, createdFileTimeUtc, runId);
            _window = _ui.FindWindow(processId);
            if (_window is not null) _windowHandle = _ui.GetWindowHandle(_window);
            PublishSnapshot();
        }
    }

    internal async Task ConnectAsync(CancellationToken cancellationToken, CaptionProcessIdentity? expectedIdentity = null, string? runId = null)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "LiveCaptions.exe");
        if (!File.Exists(path)) throw new FileNotFoundException("没有找到 Windows 实时字幕。请先更新 Windows，并按 Win + Ctrl + L 完成语言包设置。");
        _runId = expectedIdentity?.RunId ?? runId ?? Guid.NewGuid().ToString("N");
        _expectedIdentity = expectedIdentity;
        if (expectedIdentity is not null && expectedIdentity.RunId != _runId)
            throw new InvalidOperationException("route-identity-mismatch: run ID 与字幕实例身份不一致。");
        CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _runId, "bridge", "bridge-connect-requested", new
        { expectedPid = expectedIdentity?.ProcessId, expectedCreated = expectedIdentity?.CreatedFileTimeUtc, requireExactInstance = expectedIdentity is not null });
        await Task.Run(async () =>
        {
            Process? target = null;
            if (expectedIdentity is not null)
            {
                try { target = Process.GetProcessById(expectedIdentity.ProcessId); }
                catch (ArgumentException) { throw new CaptionBridgeException("caption-process-exited", "系统字幕实例已退出，无法连接。"); }
                var created = CaptionProcessIdentity.CreationTimeUtc(target);
                if (!expectedIdentity.Matches(target.Id, created, !target.HasExited))
                {
                    target.Dispose();
                    throw new CaptionBridgeException("caption-identity-mismatch", "系统字幕实例身份已变化，无法连接。");
                }
                if (!string.Equals(target.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase))
                {
                    target.Dispose();
                    throw new CaptionBridgeException("caption-image-mismatch", "目标进程不是 Windows 实时字幕。");
                }
            }
            else
            {
                foreach (var candidate in Process.GetProcessesByName("LiveCaptions"))
                {
                    try
                    {
                        if (!candidate.HasExited && string.Equals(candidate.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase)) { target = candidate; break; }
                        candidate.Dispose();
                    }
                    catch (System.ComponentModel.Win32Exception) { candidate.Dispose(); }
                }
                if (target == null)
                {
                    _ownedProcess = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    target = _ownedProcess ?? throw new InvalidOperationException("Windows 字幕启动失败。");
                }
            }
            lock (_automationGate)
            {
                _boundProcess = target;
                _boundProcessId = target.Id;
                _boundProcessCreated = CaptionProcessIdentity.CreationTimeUtc(target);
                _window = _ui.FindWindow(target.Id);
                if (_window is not null) _windowHandle = _ui.GetWindowHandle(_window);
                PublishSnapshot();
            }
            var targetCreated = _boundProcessCreated!.Value;
            CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _runId!, "bridge", "caption-process-bound", new
            { captionPid = target.Id, captionCreated = targetCreated, expectedPid = expectedIdentity?.ProcessId, identityMatches = expectedIdentity is null || expectedIdentity.Matches(target.Id, targetCreated, !target.HasExited) });
            for (var attempt = 0; attempt < 60; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (target.HasExited) throw new CaptionBridgeException("caption-process-exited", "Windows 字幕实例在窗口连接前退出。");
                if (expectedIdentity is not null && !expectedIdentity.Matches(target.Id, CaptionProcessIdentity.CreationTimeUtc(target), !target.HasExited))
                    throw new CaptionBridgeException("caption-identity-mismatch", "Windows 字幕实例身份在窗口连接期间发生变化。");
                try
                {
                    lock (_automationGate)
                    {
                        _window = _ui.FindWindow(target.Id);
                        if (_window is not null)
                        {
                            _windowHandle = _ui.GetWindowHandle(_window);
                            _captionsText = _ui.FindCaptionText(_window);
                            _textNodeDiscovered = _captionsText is not null;
                            _waitingForCaptionText = _captionsText is null;
                            PublishSnapshot();
                        }
                    }
                }
                catch (ElementNotAvailableException) { lock (_automationGate) DiscardAutomationNodes(); }
                if (_window is not null)
                {
                    CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _runId!, "bridge", "caption-window-ready", new
                    { captionPid = target.Id, captionCreated = targetCreated, windowHandle = _windowHandle, expectedPidMatched = expectedIdentity is null || target.Id == expectedIdentity.ProcessId });
                    return;
                }
                await Task.Delay(200, cancellationToken);
            }
            throw new CaptionBridgeException("caption-window-not-ready", "Windows 字幕窗口在准备时限内未就绪。");
        }, cancellationToken);
    }

    internal CaptionReadResult Read()
    {
        lock (_automationGate)
        {
            VerifyBoundIdentity();
            return ReadCore(allowImmediateRebind: true);
        }
    }

    private CaptionReadResult ReadCore(bool allowImmediateRebind)
    {
        try
        {
            if (_window is null)
            {
                if (!_recovery.IsRecovering && !_textNodeDiscovered) return CaptionReadResult.Waiting();
                if (!_recovery.IsRecovering && _textNodeDiscovered) StartRecoveryWindow();
                if (!TryRebind()) return TemporaryOrThrow();
            }
            _captionsText ??= _ui.FindCaptionText(_window!);
            if (_captionsText is null)
            {
                if (_textNodeDiscovered) StartRecoveryWindow();
                _waitingForCaptionText = true;
                PublishSnapshot();
                return _recovery.IsRecovering ? TemporaryOrThrow() : CaptionReadResult.Waiting();
            }

            _textNodeDiscovered = true;
            _waitingForCaptionText = false;
            var text = _ui.ReadCaptionText(_captionsText);
            _recovery.MarkReadable();
            _waitingForCaptionText = text.Length == 0;
            if (text.Length > 0)
            {
                _hasObservedNonEmptyText = true;
                if (!_firstTextObserved)
                {
                    _firstTextObserved = true;
                    CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _runId ?? "", "bridge", "first-caption-text-observed", new
                    { captionPid = _boundProcessId, captionCreated = _boundProcessCreated, textLength = text.Length });
                }
            }
            PublishSnapshot();
            if (text.Length == 0) return CaptionReadResult.Waiting();
            return CaptionReadResult.Available(text);
        }
        catch (ElementNotAvailableException) when (allowImmediateRebind)
        {
            DiscardAutomationNodes();
            StartRecoveryWindow();
            VerifyBoundIdentity();
            try
            {
                if (TryRebind()) return ReadCore(allowImmediateRebind: false);
            }
            catch (ElementNotAvailableException) { DiscardAutomationNodes(); }
            return TemporaryOrThrow();
        }
        catch (ElementNotAvailableException)
        {
            DiscardAutomationNodes();
            StartRecoveryWindow();
            return TemporaryOrThrow();
        }
    }

    private void VerifyBoundIdentity()
    {
        if (_boundProcessId is null || _boundProcessCreated is null)
            throw new CaptionBridgeException("caption-process-unbound", "尚未绑定 Windows 字幕实例。");
        var processStatus = _checkProcessIdentity(_boundProcessId.Value, _boundProcessCreated.Value);
        if (processStatus == CaptionProcessStatus.Exited)
            throw new CaptionBridgeException("caption-process-exited", "Windows 字幕实例已退出。");
        if (processStatus == CaptionProcessStatus.IdentityMismatch)
            throw new CaptionBridgeException("caption-identity-mismatch", "Windows 字幕进程的创建时间与本次绑定身份不符。");
        if (processStatus == CaptionProcessStatus.Unverifiable)
            throw new CaptionBridgeException("caption-process-unverifiable", "无法验证 Windows 字幕进程身份。");
        if (_expectedIdentity is not null && !_expectedIdentity.Matches(_boundProcessId.Value, _boundProcessCreated.Value, true))
            throw new CaptionBridgeException("caption-identity-mismatch", "Windows 字幕实例身份与本次声音路由不一致。");
    }

    private bool TryRebind()
    {
        VerifyBoundIdentity();
        var previousHandle = _windowHandle;
        _window = _ui.FindWindow(_boundProcessId!.Value);
        if (_window is null) { _windowHandle = 0; _captionsText = null; PublishSnapshot(); return false; }
        var reboundHandle = _ui.GetWindowHandle(_window);
        if (previousHandle != 0 && reboundHandle != previousHandle)
        {
            RestoreWindowBeforeRecovery();
            _hasObservedNonEmptyText = false;
        }
        _windowHandle = reboundHandle;
        _captionsText = _ui.FindCaptionText(_window);
        _waitingForCaptionText = _captionsText is null;
        PublishSnapshot();
        return _captionsText is not null;
    }

    private void StartRecoveryWindow()
    {
        if (!_recovery.IsRecovering)
        {
            RestoreWindowBeforeRecovery();
            // A new UIA node/window generation must produce its own nonempty
            // caption before it can be hidden in the background.
            _hasObservedNonEmptyText = false;
            CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _runId ?? "", "bridge", "caption-ui-temporarily-unreadable", new
            { captionPid = _boundProcessId, captionCreated = _boundProcessCreated, recoveryTimeoutMs = CaptionRecoveryWindow.DefaultTimeout.TotalMilliseconds });
        }
        _recovery.MarkUnreadable();
        _waitingForCaptionText = true;
    }

    private void RestoreWindowBeforeRecovery()
    {
        if (!_isBackground || _backgroundWindowHandle == 0) return;
        try { _ui.RestoreForeground(_backgroundWindowHandle, _originalStyle); }
        catch (Exception error) { TraceFailure("background-restore-before-recovery-failed", error); }
        _isBackground = false;
        _backgroundWindowHandle = 0;
    }

    private CaptionReadResult TemporaryOrThrow()
    {
        var expired = _recovery.MarkUnreadable();
        if (expired)
            throw new CaptionBridgeException("caption-ui-recovery-timeout", "Windows 字幕界面在恢复时限内仍无法读取。");
        PublishSnapshot();
        return CaptionReadResult.Temporary();
    }

    private void DiscardAutomationNodes()
    {
        _window = null;
        _captionsText = null;
        _windowHandle = 0;
        _waitingForCaptionText = true;
        PublishSnapshot();
    }

    public bool TrySetBackground(bool background, out Exception? error)
    {
        lock (_automationGate)
        {
            error = null;
            if (background && _isBackground && _backgroundWindowHandle != 0 && _backgroundWindowHandle == _windowHandle)
                return true;
            if (!background)
            {
                try
                {
                    if (_backgroundWindowHandle != 0) _ui.RestoreForeground(_backgroundWindowHandle, _originalStyle);
                    _isBackground = false;
                    _backgroundWindowHandle = 0;
                    PublishSnapshot();
                    return true;
                }
                catch (Exception ex) { error = ex; return false; }
            }
            if (_window is null || _windowHandle == 0)
            {
                _waitingForCaptionText = true;
                PublishSnapshot();
                return true;
            }
            try
            {
                VerifyBoundIdentity();
                _backgroundWindowHandle = _windowHandle;
                _ui.ApplyBackground(_backgroundWindowHandle, out _originalStyle);
                _isBackground = true;
                _waitingForCaptionText = !_hasObservedNonEmptyText;
                PublishSnapshot();
                return true;
            }
            catch (Exception ex)
            {
                error = ex;
                Exception? restoreFailure = null;
                try
                {
                    if (_backgroundWindowHandle != 0) _ui.RestoreForeground(_backgroundWindowHandle, _originalStyle);
                    else if (_windowHandle != 0) _ui.RestoreForeground(_windowHandle, _originalStyle);
                }
                catch (Exception restoreError) { restoreFailure = restoreError; }
                _isBackground = false;
                _backgroundWindowHandle = 0;
                if (ex is ElementNotAvailableException)
                {
                    DiscardAutomationNodes();
                    StartRecoveryWindow();
                }
                PublishSnapshot();
                TraceFailure("background-transition-failed", ex, restoreFailure);
                return false;
            }
        }
    }

    public void CloseOwnedWindow()
    {
        lock (_automationGate)
        {
            var oldPid = _boundProcessId;
            var oldCreated = _boundProcessCreated;
            if (_backgroundWindowHandle != 0)
            {
                try { _ui.RestoreForeground(_backgroundWindowHandle, _originalStyle); }
                catch (Exception error) { TraceFailure("background-restore-on-close-failed", error); }
            }
            _isBackground = false;
            _backgroundWindowHandle = 0;
            _waitingForCaptionText = false;
            _captionsText = null;
            _window = null;
            // Only a process launched by this bridge is closed. A route controller's
            // process and a user's system-caption process are borrowed handles.
            try { if (_ownedProcess is { HasExited: false }) _ownedProcess.CloseMainWindow(); }
            catch (Exception error) { TraceFailure("owned-caption-close-failed", error); }
            _ownedProcess?.Dispose(); _ownedProcess = null;
            _boundProcess?.Dispose(); _boundProcess = null;
            _boundProcessId = null; _boundProcessCreated = null; _windowHandle = 0;
            _expectedIdentity = null; _textNodeDiscovered = _firstTextObserved = _hasObservedNonEmptyText = false;
            _recovery.MarkReadable();
            Volatile.Write(ref _cachedSnapshot, CaptionBridgeSnapshot.Empty);
            if (_runId is not null) CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _runId, "bridge", "bridge-closed", new { captionPid = oldPid, captionCreated = oldCreated });
        }
    }

    private void PublishSnapshot() => Volatile.Write(ref _cachedSnapshot,
        new CaptionBridgeSnapshot(_boundProcessId, _boundProcessCreated, _windowHandle, _captionsText is not null, _isBackground, _waitingForCaptionText));

    private void TraceFailure(string eventName, Exception error, Exception? secondary = null)
    {
        if (_runId is null) return;
        CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _runId, "bridge", eventName, new
        {
            exceptionType = error.GetType().FullName, hresult = error.HResult,
            secondaryExceptionType = secondary?.GetType().FullName, secondaryHresult = secondary?.HResult,
            safeDescription = "系统字幕界面操作未完成。"
        });
    }

    private static CaptionProcessStatus CheckProcessIdentity(int processId, long created)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited) return CaptionProcessStatus.Exited;
            return CaptionProcessIdentity.CreationTimeUtc(process) == created ? CaptionProcessStatus.Alive : CaptionProcessStatus.IdentityMismatch;
        }
        catch (ArgumentException) { return CaptionProcessStatus.Exited; }
        catch (InvalidOperationException) { return CaptionProcessStatus.Exited; }
        catch (System.ComponentModel.Win32Exception) { return CaptionProcessStatus.Unverifiable; }
    }
}
