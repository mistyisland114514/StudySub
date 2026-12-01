using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using StudySub.Captions.Core;

namespace StudySub.Captions;

public partial class MainWindow : Window
{
    private const string FirstCaptionWaitStatus = "已连接，等待 Windows 首段字幕。";
    private const string FirstCaptionPromptStatus = "约15秒未出现新字幕。请检查 Windows 字幕语言与音源；会话仍在运行。";
    private const string ActiveCaptionStatus = "正在记录系统字幕并在线翻译。请确认系统字幕选用了正确语言，并暂停不相关声音。";
    private const string CaptionUiRecoveryStatus = "Windows 字幕界面暂时无法读取，正在恢复连接；已有字幕内容已保留。";
    private readonly ObservableCollection<CaptionSession> _sessions = new();
    private readonly CaptionAccumulator _accumulator = new();
    private readonly WindowsCaptionsBridge _bridge = new();
    private readonly TranslationService _translator = new();
    private readonly RuntimePaths _paths = RuntimePaths.Resolve(AppContext.BaseDirectory);
    private readonly TranslationSettingsStore _translationSettings;
    private string? _translationSetupError;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Dictionary<string, TranslationJob> _pending = new();
    private SessionStore _store;
    private CaptionSession? _active;
    private CaptionSession? Selected => SessionBox.SelectedItem as CaptionSession;
    private bool _running, _starting, _polling, _stopping, _pumping, _allowClose;
    private int _sourceEnumerationRequest;
    private bool _extensionMode, _extensionExiting, _historyOnly;
    private string _lastSnapshot = "", _reconciledText = "", _busyKey = "";
    private readonly CaptionTerminalReasonState _terminalReason = new();
    private readonly FirstCaptionWaitState _firstCaptionWait = new();
    private readonly SentenceTranslationGate _sentenceGate = new();
    private TimeSpan _lastSavedAt;
    private readonly CaptionIdleTimer _captionIdleTimer = new();
    private int _idleStopMinutes = 8;
    private TimeSpan _nextIdleRetryAt;
    private bool _overlayStopPending;
    private readonly LiveTranslation _liveTranslation = new();
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private CancellationTokenSource _translations = new();
    private DualCaptionOverlay? _overlay;
    private bool _overlayPreferenceReady;
    private bool _showingOverlayPreview;
    private bool _closingOverlayForShutdown;
    private bool _closingOverlayAfterStop;
    private string OverlayPreferencePath => Path.Combine(_paths.ConfigDirectory, "overlay-visible.txt");
    private readonly PreviewTranslation _preview;
    private string _demoSource = "", _demoChinese = "";
    private bool _demoLong, _paused, _pausing;
    private AudioRouteClient? _audioRoute;
    private UserSessionLease? _sessionLease;
    private sealed record BrowserTabChoice(string Token, string Label, string? ConnectionId = null, bool IsConnection = false);
    private string? _browserSelectedConnectionId;
    private BrowserControlClient? _browserControlClient;
    private readonly DispatcherTimer _browserRemoteTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly SemaphoreSlim _browserRemoteRpcGate = new(1, 1);
    private bool _browserRemotePending, _browserRemoteBusy, _browserRemotePolling, _coordinatorBrowserHandoff;
    private long _browserRemoteGeneration;
    private string? _browserRemoteSessionId, _browserPendingRequestId;
    private string _browserRemoteState = "idle";
    private string? _currentRunId;
    private int _demoStep;
    private int _previewSegmentStart;
    private sealed record TranslationJob(CaptionSession Session, CaptionRecord Record, int Revision, string Source);
    private string FirstCaptionDisplayStatus => _firstCaptionWait.Display switch
    {
        FirstCaptionWaitDisplay.Waiting => FirstCaptionWaitStatus,
        FirstCaptionWaitDisplay.Prompt => FirstCaptionPromptStatus,
        _ => ActiveCaptionStatus
    };

    public MainWindow()
    {
        CaptionStartupTrace.Write("main-constructor-enter", new { });
        _translationSettings = new TranslationSettingsStore(_paths.ConfigDirectory);
        var launchArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
        var settingsOnly = launchArgs.SequenceEqual(new[] { "--translation-settings-only" }) ||
            string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "StudySub.Companion", StringComparison.OrdinalIgnoreCase);
        var historyOnly = launchArgs.SequenceEqual(new[] { "--history-only" });
        _historyOnly = historyOnly;
        CaptionStartupTrace.Write("initialize-component-begin", new { historyOnly, settingsOnly });
        InitializeComponent();
        try { OverlayToggle.IsChecked = !File.Exists(OverlayPreferencePath) || File.ReadAllText(OverlayPreferencePath).Trim() != "false"; }
        catch (IOException) { OverlayToggle.IsChecked = true; }
        catch (UnauthorizedAccessException) { OverlayToggle.IsChecked = true; }
        _overlayPreferenceReady = true;
        ThemeService.BindSelector(ThemeSelector, this);
        UpdateSourceControls();
        CaptionStartupTrace.Write("initialize-component-complete", new { historyOnly, settingsOnly });
        try { var settings = _translationSettings.Load(); _translator.Configure(settings, settings.Provider == "compatible" ? _translationSettings.ReadKey() : ""); }
        catch (Exception error) { _translationSetupError = error.Message; StatusText.Text = "请检查翻译设置：" + error.Message; }
        _preview = new PreviewTranslation((text, token) => _translator.TranslateAsync(text, _active?.TargetLanguage ?? "zh-CN", token));
        _preview.Changed += PreviewChanged;
        _preview.Failed += message => StatusText.Text = "实时预览暂不可用，稍后自动重试：" + message;
        CaptionStartupTrace.Write("history-load-begin", new { historyOnly, settingsOnly });
        _store = LoadHistoryStore();
        var historyCount = 0;
        if (!settingsOnly && _historySetupError is null)
            foreach (var session in _store.Load(message => StatusText.Text = message).OrderByDescending(s => s.StartedAt))
            { _sessions.Add(session); historyCount++; }
        CaptionStartupTrace.Write("history-load-complete", new { historyOnly, settingsOnly, historyCount, historySetupFailed = _historySetupError is not null });
        RefreshHistoryLocation();
        SessionBox.ItemsSource = _sessions;
        if (_sessions.Count > 0) SessionBox.SelectedIndex = 0;
        _timer.Tick += PollTick;
        _browserRemoteTimer.Tick += async (_, _) => await PollBrowserRemoteAsync();
        var extensionLaunch = launchArgs.Length == 2 && launchArgs[0] == "--extension-session";
        if (launchArgs.SequenceEqual(new[] { "--runtime" }))
        {
            ShowActivated = false; ShowInTaskbar = false; Opacity = 0;
            Loaded += (_, _) => Hide();
        }
        if (!settingsOnly && !historyOnly && !extensionLaunch && SourceMode.SelectedIndex is 1 or 2)
        {
            CaptionStartupTrace.Write("audio-enumeration-requested", new { mode = SourceMode.SelectedIndex });
            RefreshApplicationsClick(this, new RoutedEventArgs());
        }
        else CaptionStartupTrace.Write("audio-enumeration-skipped", new { historyOnly, settingsOnly, extensionLaunch, mode = SourceMode.SelectedIndex });
        Loaded += async (_, _) =>
        {
            CaptionStartupTrace.Write("loaded-handler-begin", new { historyOnly, settingsOnly, extensionMode = _extensionMode });
            if (settingsOnly || historyOnly || _extensionMode || !AudioRouteClient.RecoveryPending)
            {
                CaptionStartupTrace.Write("route-recovery-skipped", new { historyOnly, settingsOnly, extensionMode = _extensionMode });
                if (!settingsOnly && !historyOnly && !_extensionMode)
                    try { await StartSessionCoordinatorAsync(); }
                    catch (Exception error) { StatusText.Text = "共享会话入口未能启动：" + error.Message; }
                CaptionStartupTrace.Write("loaded-handler-complete", new { historyOnly, settingsOnly });
                return;
            }
            StartButton.IsEnabled = false;
            try { await AudioRouteClient.RecoverAsync(); StatusText.Text = "上次字幕声音设置已恢复。"; }
            catch (Exception error) { StatusText.Text = error.Message; }
            finally { StartButton.IsEnabled = !_extensionMode && !AudioRouteClient.RecoveryPending; }
            if (!AudioRouteClient.RecoveryPending)
                try { await StartSessionCoordinatorAsync(); }
                catch (Exception error) { StatusText.Text = "共享会话入口未能启动：" + error.Message; }
            CaptionStartupTrace.Write("loaded-handler-complete", new { historyOnly, settingsOnly });
        };
        if (launchArgs.Length == 2 && launchArgs[0] == "--extension-session")
        {
            _extensionMode = true; ShowActivated = false; ShowInTaskbar = false; Opacity = 0;
            InvalidateSourceEnumeration();
            UpdateSourceControls();
            StartButton.IsEnabled = false;
            Loaded += async (_, _) => { Hide(); await RunExtensionSessionAsync(launchArgs[1]); };
        }
        if (settingsOnly)
        {
            ShowActivated = false; ShowInTaskbar = false; Opacity = 0;
            Loaded += (_, _) => { Hide(); TranslationSettingsClick(this, new RoutedEventArgs()); _allowClose = true; Close(); };
        }
        if (historyOnly)
        {
            Loaded += (_, _) => { MainTabs.SelectedItem = HistoryTab; CourseControls.Visibility = Visibility.Collapsed; StartButton.IsEnabled = false; };
        }
        if (!settingsOnly && !historyOnly && !extensionLaunch &&
            !File.Exists(Path.Combine(_paths.ConfigDirectory, "first-run-guide-dismissed")))
            FirstRunGuideBanner.Visibility = Visibility.Visible;
        if (Environment.GetCommandLineArgs().Skip(1).SequenceEqual(new[] { "--synthetic-acceptance" }))
            Loaded += async (_, _) => await RunSyntheticAcceptanceAsync();
        if (launchArgs.SequenceEqual(new[] { "--synthetic-lifecycle-acceptance" }))
            Loaded += async (_, _) => await RunLifecycleAcceptanceAsync();
        if (!settingsOnly && !historyOnly)
        {
            CaptionStartupTrace.Write("tray-initialize-begin", new { });
            InitializeTray();
            CaptionStartupTrace.Write("tray-initialize-complete", new { });
        }
        else CaptionStartupTrace.Write("tray-initialize-skipped", new { historyOnly, settingsOnly });
        CaptionStartupTrace.Write("main-constructor-complete", new { historyOnly, settingsOnly, extensionMode = _extensionMode });
    }

    private void OpenCaptionLanguageClick(object sender, RoutedEventArgs e)
    {
        if (_running || _starting || _stopping) { StatusText.Text = "请先停止翻译，再切换系统识别语言。"; return; }
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "LiveCaptions.exe");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            StatusText.Text = "请在 Windows 字幕齿轮菜单选择与音频一致的字幕语言，准备完成后再开始翻译。";
        }
        catch { StatusText.Text = "Windows 字幕无法打开，请按 Win + Ctrl + L 后选择识别语言。"; }
    }

    private void TranslationSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_running || _starting || _stopping || _pumping) { StatusText.Text = "请先停止翻译并等待补译完成，再修改服务。"; return; }
        var dialog = new TranslationSettingsWindow(_translationSettings) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Saved is not null)
        {
            _translator.Configure(dialog.Saved, dialog.SavedKey); _translationSetupError = null;
            StatusText.Text = dialog.Saved.Provider == "google" ? "已选择免费 Google 翻译。" : "已选择自己的 API；字幕文字将发送到所填服务，可能产生费用。";
        }
        else
        {
            // Clearing a stored key must also invalidate the already-loaded key.
            try { var settings = _translationSettings.Load(); _translator.Configure(settings, settings.Provider == "compatible" ? _translationSettings.ReadKey() : ""); _translationSetupError = null; }
            catch (Exception error) { _translationSetupError = error.Message; StatusText.Text = error.Message; }
        }
    }

    private void SetupClick(object sender, RoutedEventArgs e)
    {
        if (_running || _starting || _stopping) { StatusText.Text = "请先停止并保存当前翻译，再打开依赖设置。"; return; }
        new SetupWindow(feature: CurrentDependencyFeature()) { Owner = this }.ShowDialog();
    }

    private void InfoClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button button && button.ContextMenu is not null)
        {
            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.IsOpen = true;
        }
    }

    private void ShowGettingStartedClick(object sender, RoutedEventArgs e)
    {
        if (_extensionMode) return;
        MainTabs.SelectedItem = GettingStartedTab;
        DismissFirstRunGuideClick(sender, e);
        StatusText.Text = "已打开首次使用说明；浏览器连接步骤也可在此查看。";
    }

    private void DismissFirstRunGuideClick(object sender, RoutedEventArgs e)
    {
        FirstRunGuideBanner.Visibility = Visibility.Collapsed;
        try
        {
            Directory.CreateDirectory(_paths.ConfigDirectory);
            File.WriteAllText(Path.Combine(_paths.ConfigDirectory, "first-run-guide-dismissed"), "1", System.Text.Encoding.UTF8);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { StatusText.Text = "已关闭首次使用提示，但未能保存已读状态；下次启动仍会显示。"; }
    }

    private string CurrentDependencyFeature() => SourceMode.SelectedIndex switch
    {
        1 => "application",
        2 => "microphone",
        3 => "browser-tab",
        _ => "system"
    };

    private async void StartClick(object sender, RoutedEventArgs e)
    {
        if (_historyOnly) return;
        if (UninstallMaintenanceGate.IsBlocked(_paths.IsInstalledMode,
            File.Exists(Path.Combine(_paths.ProgramDirectory, "uninstall-pending.flag"))))
        { StatusText.Text = "StudySub 正在卸载维护中，请先取消卸载程序或等待其完成；当前不会启动新会话。"; return; }
        var startSourceMode = SourceMode.SelectedIndex;
        var browserRemote = startSourceMode == 3;
        if (_running || _starting) return;
        if (_browserRemotePending && !_coordinatorBrowserHandoff) { StatusText.Text = "浏览器标签页请求仍在等待或控制，请先停止或取消。"; return; }
        if (!browserRemote && _translationSetupError is not null) { StatusText.Text = "请先打开翻译设置并保存：" + _translationSetupError; return; }
        if (!browserRemote && _historySetupError is not null) { StatusText.Text = _historySetupError; return; }
        if (!browserRemote && _pumping) { StatusText.Text = "正在补译历史，请等待完成后再开始本次翻译。"; return; }
        if (_sessionLease is not null)
        { StatusText.Text = "已有本窗口的翻译会话仍在停止、保存或恢复声音，请先完成收尾。"; return; }
        if (browserRemote)
        {
            _starting = true; StartButton.IsEnabled = false; InvalidateSourceEnumeration(); UpdateSourceControls();
            try { await StartBrowserRemoteAsync(); }
            catch (Exception error) { StatusText.Text = "浏览器控制请求失败：" + error.Message; }
            finally { _starting = false; UpdateSourceControls(); UpdateRemoteButtons(); UpdateCourseControlsVisibility(); }
            return;
        }
        var selectedAudio = ApplicationBox.SelectedItem as AudioApplication;
        _terminalReason.Reset(); _firstCaptionWait.Reset();
        _starting = true; StartButton.IsEnabled = false;
        InvalidateSourceEnumeration();
        UpdateSourceControls();
        StatusText.Text = "正在连接 Windows 实时字幕；若系统提示首次设置，请自行完成语言包下载。";
        var beganJournal = false;
        try
        {
            _idleStopMinutes = _translationSettings.Load().IdleStopMinutes;
            if (_idleStopMinutes is < 0 or > 1440) throw new InvalidDataException("无新字幕自动停止设置无效，请重新保存设置。");
            var sourceKind = selectedAudio?.PipeName is not null ? AudioSourceKind.BrowserTab : startSourceMode switch
            {
                1 => AudioSourceKind.Application,
                2 => AudioSourceKind.Microphone,
                _ => AudioSourceKind.SystemPlayback
            };
            using var dependencyService = new CableOnboardingService(_paths);
            var dependencyCheck = await dependencyService.CheckAsync(sourceKind);
            if (dependencyCheck.Result.Readiness != DependencyReadiness.Ready)
            {
                var detail = dependencyCheck.Result.Missing.Count > 0
                    ? string.Join("；", dependencyCheck.Result.Missing.Select(item => item.Message))
                    : "有依赖状态无法确认：" + string.Join("；", dependencyCheck.Result.Unknown.Select(DependencyRequirements.UnknownMessage));
                StatusText.Text = "尚未开始：" + detail + " 请先完成首次设置检查。";
                if (!_extensionMode) new SetupWindow(feature: CurrentDependencyFeature()) { Owner = this }.ShowDialog();
                return;
            }
            if (!UserSessionLease.TryAcquire("Local\\StudySub.CaptionSession", out var acquiredLease) || acquiredLease is null)
            { StatusText.Text = "已有另一个翻译会话正在停止、保存或恢复声音，请先完成收尾。"; return; }
            _sessionLease = acquiredLease;
            if (startSourceMode is 1 or 2)
            {
                var application = selectedAudio ?? throw new InvalidOperationException("请先刷新并选择声音来源。");
                if ((startSourceMode == 2) != (application.MicrophoneId is not null))
                    throw new InvalidOperationException("声音来源列表尚未更新，请刷新后重试。");
                _audioRoute = new AudioRouteClient();
                await _audioRoute.StartAsync(application);
            }
            _currentRunId = _audioRoute?.RunId ?? Guid.NewGuid().ToString("N");
            CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _currentRunId, "main", "caption-connect-start", new
            { sourceMode = startSourceMode, expectedPid = _audioRoute?.CaptionIdentity?.ProcessId, expectedCreated = _audioRoute?.CaptionIdentity?.CreatedFileTimeUtc });
            await _bridge.ConnectAsync(CancellationToken.None, _audioRoute?.CaptionIdentity, _currentRunId);
            if (_audioRoute is not null)
            {
                StatusText.Text = "声音捕获已连接，正在等待系统字幕准备；请在开始状态出现后播放翻译。";
                await Task.Delay(3000);
            }
            var baselineRead = await Task.Run(_bridge.Read);
            var baseline = baselineRead.Disposition == CaptionReadDisposition.TextAvailable ? baselineRead.Text : "";
            CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _currentRunId, "main", "baseline-read", new { baselineHasText = baseline.Length > 0, baselineLength = baseline.Length, captionPid = _bridge.BoundProcessId, captionCreated = _bridge.BoundProcessCreated });
            _accumulator.Reset(baseline); _lastSnapshot = baseline; _reconciledText = "";
            _active = new CaptionSession { Title = string.IsNullOrWhiteSpace(TitleBox.Text) ? "未命名翻译" : TitleBox.Text.Trim() };
            if (_audioRoute is not null) _active.SourceLabel = (((AudioApplication)ApplicationBox.SelectedItem).PipeName is not null ? "标签页：" : startSourceMode == 2 ? "麦克风：" : "指定应用：") + ((AudioApplication)ApplicationBox.SelectedItem).Label;
            else _active.SourceLabel = "默认系统整体声音";
            HistorySearch.Text = ""; _sessions.Insert(0, _active); SessionBox.SelectedItem = _active;
            _translations.Dispose(); _translations = new CancellationTokenSource();
            _store.BeginLive(_active); beganJournal = true;
            _running = true; _paused = false; _previewSegmentStart = 0; _sentenceGate.Reset(); _liveTranslation.Reset(); _preview.Reset(); _lastSavedAt = _clock.Elapsed; _captionIdleTimer.Start(_clock.Elapsed); _nextIdleRetryAt = TimeSpan.Zero;
            if (OverlayToggle.IsChecked == true) ToggleOverlay(this, new RoutedEventArgs());
            HistoryGrid.IsReadOnly = true; SessionBox.IsEnabled = false; StopButton.IsEnabled = true;
            TitleBox.IsEnabled = false; RetryButton.IsEnabled = false;
            _demoSource = _demoChinese = "";
            _firstCaptionWait.Start(_clock.Elapsed);
            LiveOriginal.Text = "等待新的字幕内容…"; LiveChinese.Text = ""; TranslatedSource.Text = ""; UpdateOverlay();
            _timer.Start(); PauseButton.IsEnabled = true; PauseButton.Content = "暂停";
            _overlay?.SetPaused(false);
            _overlay?.SetPauseAvailable(true); _overlay?.SetSessionStatus("", true);
            StatusText.Text = FirstCaptionWaitStatus;
            PublishCoordinatorSessionStarted();
            UpdateSourceControls();
            ApplySystemBackground();
        }
        catch (Exception ex)
        {
            var releaseLease = true;
            var historyFailure = "";
            _running = false; _timer.Stop();
            if (beganJournal && _active is not null)
            {
                try { _active.EndedAt = DateTimeOffset.Now; _store.CompleteLive(_active); }
                catch (Exception saveError)
                {
                    _store.AbandonLive(_active);
                    historyFailure = "；历史收尾未确认，已保留可恢复记录：" + saveError.Message;
                }
            }
            _firstCaptionWait.Reset();
            if (_currentRunId is not null) CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _currentRunId, "main", "start-failed", new { phase = "caption-connect-or-session-start", error = ex.Message });
            _bridge.CloseOwnedWindow();
            StatusText.Text = ex.Message + historyFailure; StartButton.IsEnabled = true;
            if (_audioRoute is not null)
            {
                try { await _audioRoute.DisposeAsync(); _audioRoute = null; }
                catch (Exception restore) { StatusText.Text += "；" + restore.Message; releaseLease = false; }
            }
            if (releaseLease && !AudioRouteClient.RecoveryPending) ReleaseSessionLease();
            StartButton.IsEnabled = !_extensionMode && !AudioRouteClient.RecoveryPending;
        }
        finally { _starting = false; UpdateSourceControls(); UpdateCourseControlsVisibility(); }
    }

    private async void PollTick(object? sender, EventArgs e)
    {
        if (!_running || _polling || _stopping || _paused) return;
        _polling = true;
        var phase = "route-monitor";
        try
        {
            if (_audioRoute?.HasExited == true)
            {
                var reason = _audioRoute.Failure();
                await StopAsync(CaptionTerminalReason.Create("poll-read", phase, "所选声音来源已退出，当前记录将保存。"));
                StatusText.Text = reason; return;
            }
            phase = "caption-read";
            var read = await Task.Run(_bridge.Read);
            if (!_running || _stopping || _paused) return;
            if (read.Disposition == CaptionReadDisposition.TemporarilyUnreadable)
            {
                StatusText.Text = CaptionUiRecoveryStatus;
                return;
            }
            if (StatusText.Text == CaptionUiRecoveryStatus && _terminalReason.First is null)
                StatusText.Text = FirstCaptionDisplayStatus;
            if (read.Disposition == CaptionReadDisposition.TextAvailable) Observe(read.Text);
            if (_clock.Elapsed >= _nextIdleRetryAt && _captionIdleTimer.IsExpired(_clock.Elapsed, _idleStopMinutes, _paused))
            {
                var reason = CaptionTerminalReason.Create("idle-timeout", "no-new-caption", $"连续 {_idleStopMinutes} 分钟没有新字幕，已自动停止。");
                if (!await RequestOverlayStopAsync(reason)) _nextIdleRetryAt = _clock.Elapsed + TimeSpan.FromSeconds(15);
                return;
            }
            if (BackgroundToggle.IsChecked == true && (OverlayToggle.IsChecked == true || _extensionMode) && !_bridge.IsBackground)
            {
                phase = "caption-background-transition";
                ApplySystemBackground();
            }
            phase = "translation-update";
            _preview.Tick(_accumulator.Text[Math.Min(_previewSegmentStart, _accumulator.Text.Length)..], _clock.Elapsed);
            Reconcile();
            if (_firstCaptionWait.TryShowPrompt(_clock.Elapsed,
                _running && !_paused && !_stopping && _terminalReason.First is null && StatusText.Text == FirstCaptionWaitStatus))
            {
                StatusText.Text = FirstCaptionPromptStatus;
                UpdateOverlay();
            }
        }
        catch (Exception ex)
        {
            var description = ex is CaptionBridgeException bridgeError ? bridgeError.Message : "字幕读取发生异常，当前记录将保存。";
            var reason = CaptionTerminalReason.Create("poll-read", phase, description, ex);
            StatusText.Text = description;
            await StopAsync(reason);
        }
        finally { _polling = false; }
    }

    private bool Observe(string text)
    {
        if (_active == null || string.IsNullOrWhiteSpace(text) || text == _lastSnapshot) return false;
        _lastSnapshot = text;
        var changed = _accumulator.Observe(text);
        if (changed)
        {
            _captionIdleTimer.ObserveNewText(_clock.Elapsed);
            // Diagnostics retain only this session's accepted text, never the
            // previous viewport baseline or speech observed during a pause.
            // Keep only a short diagnostic tail; the complete source is in
            // the session itself, not sixteen repeated full-session copies.
            var diagnosticText = _accumulator.Text;
            var diagnosticStart = Math.Max(0, diagnosticText.Length - 4000);
            if (diagnosticStart > 0 && char.IsLowSurrogate(diagnosticText[diagnosticStart]) && char.IsHighSurrogate(diagnosticText[diagnosticStart - 1])) diagnosticStart++;
            _active.RecentSnapshots.Add(diagnosticText[diagnosticStart..]);
            if (_active.RecentSnapshots.Count > 16) _active.RecentSnapshots.RemoveAt(0);
            var liveText = string.Join(" ", CaptionAccumulator.SplitSentences(_accumulator.Text).TakeLast(2));
            // Keep the recent end visible even when recognition emits a long
            // unpunctuated sentence; the complete text remains in the session.
            var liveStart = Math.Max(0, liveText.Length - 1000);
            if (liveStart > 0 && char.IsLowSurrogate(liveText[liveStart]) && char.IsHighSurrogate(liveText[liveStart - 1])) liveStart++;
            LiveOriginal.Text = liveText[liveStart..];
            LiveOriginal.ScrollToEnd();
            if (string.IsNullOrEmpty(_preview.Chinese)) LiveChinese.Text = "";
            UpdateOverlay();
            if (_firstCaptionWait.IsWaiting)
            {
                _firstCaptionWait.ObserveFirstText();
                UpdateOverlay();
                if (_terminalReason.First is null && StatusText.Text is FirstCaptionWaitStatus or FirstCaptionPromptStatus)
                    StatusText.Text = ActiveCaptionStatus;
            }
            PublishCoordinatorText();
        }
        return changed;
    }

    private void Reconcile(bool flush = false)
    {
        if (_active == null) return;
        _sentenceGate.Observe(_accumulator.Text, _clock.Elapsed);
        if (_reconciledText != _accumulator.Text)
        {
            // Invalidate old revisions immediately, even when the new text is not
            // ready for translation. A late network response must not revive them.
            _active.Reconcile(_accumulator.Text); _reconciledText = _accumulator.Text;
        }
        if (flush || _clock.Elapsed - _lastSavedAt >= TimeSpan.FromSeconds(2))
        { _store.Save(_active); _lastSavedAt = _clock.Elapsed; }
        QueueMissing(_active, false, flush); RefreshLiveRecords();
    }

    private void QueueMissing(CaptionSession session, bool retry, bool flush = false)
    {
        for (var i = 0; i < session.Records.Count; i++)
        {
            var record = session.Records[i];
            if (!string.IsNullOrWhiteSpace(record.TranslationText) || (!retry && record.Status.StartsWith("翻译失败"))) continue;
            if (_running && session == _active && !_sentenceGate.IsReady(i, record.SourceText, _clock.Elapsed, flush))
            {
                if (record.Status != "等待句尾确认") { record.Status = "等待句尾确认"; record.Notify(); }
                continue;
            }
            var key = session.Id + ":" + record.Id;
            if (_busyKey == key + ":" + record.Revision) continue;
            if (_pending.Count >= 256 && !_pending.ContainsKey(key))
            { record.Status = "队列已满，停止后可重译"; record.Notify(); continue; }
            _pending[key] = new TranslationJob(session, record, record.Revision, record.SourceText);
            record.Status = "等待翻译"; record.Notify();
        }
        if (!_pumping) _ = PumpAsync();
    }

    private async Task PumpAsync()
    {
        _pumping = true;
        try
        {
            while (_pending.Count > 0 && !_translations.IsCancellationRequested)
            {
                if (_running && (_preview.IsBusy || _preview.HasPending)) { await Task.Delay(150); continue; }
                var pair = _pending.First(); _pending.Remove(pair.Key);
                var job = pair.Value;
                if (!IsCurrent(job)) continue;
                _busyKey = pair.Key + ":" + job.Revision;
                job.Record.Status = "正在翻译"; job.Record.Notify();
                try
                {
                    var translated = await _translator.TranslateAsync(job.Source, job.Session.TargetLanguage, _translations.Token);
                    if (IsCurrent(job))
                    {
                        job.Record.TranslationOriginal = translated; job.Record.TranslationSource = job.Source;
                        job.Record.Status = "已翻译"; job.Record.Notify();
                        if (job.Session == _active || (!_running && job.Session == Selected))
                        { RefreshLiveRecords(); }
                    }
                }
                catch (OperationCanceledException) { if (IsCurrent(job)) { job.Record.Status = "未完成，可重译"; job.Record.Notify(); } }
                catch (Exception ex)
                {
                    if (IsCurrent(job)) { job.Record.Status = "翻译失败，可重译"; job.Record.Notify(); }
                    StatusText.Text = ex.Message;
                }
                finally { _busyKey = ""; _store.Save(job.Session); }
                await Task.Delay(350);
            }
        }
        finally { _pumping = false; }
    }
    private static bool IsCurrent(TranslationJob job) => job.Session.Records.Contains(job.Record) && job.Record.Revision == job.Revision && job.Record.SourceText == job.Source;

    private async void StopClick(object sender, RoutedEventArgs e)
    {
        if (_browserRemotePending) { await StopBrowserRemoteAsync(); return; }
        await StopAsync(CaptionTerminalReason.Create("user-stop", "stop-button", "本次翻译已由用户停止。"));
    }

    private async Task StopBrowserRemoteAsync()
    {
        if (_browserRemoteBusy) return;
        _browserRemoteBusy = true; UpdateRemoteButtons();
        var enteredGate = false;
        try
        {
            await _browserRemoteRpcGate.WaitAsync(); enteredGate = true;
            if (_browserRemoteSessionId is null)
            {
                if (_browserPendingRequestId is null) throw new InvalidOperationException("桌面请求身份缺失；远程状态未知，已保留当前请求。");
                var cancel = await BrowserControl().RequestAsync("cancel_pending", data: new { requestId = _browserPendingRequestId });
                switch (BrowserRemoteControlPolicy.ResolveCancelPending(cancel.Ok, cancel.State))
                {
                    case BrowserRemoteCancelAction.ClearUnstartedRequest:
                        _browserRemoteTimer.Stop(); _browserRemotePending = false; _browserPendingRequestId = null;
                        _browserRemoteSessionId = null; _browserRemoteState = cancel.State;
                        StatusText.Text = cancel.State switch
                        {
                            BrowserControlPendingStates.Cancelled => "未建立正式翻译会话；桌面开始请求已取消。",
                            BrowserControlPendingStates.ExpiredUnclaimed => "未建立正式翻译会话；桌面授权已过期，请重新发起。",
                            _ => "未建立正式翻译会话；本次启动未完成，请重新发起。"
                        };
                        break;
                    case BrowserRemoteCancelAction.ClearSavedSession:
                        _browserRemoteTimer.Stop(); _browserRemotePending = false; _browserPendingRequestId = null;
                        _browserRemoteSessionId = null; _browserRemoteState = BrowserControlPendingStates.Saved;
                        ReloadHistoryAfterBrowserSave(); StatusText.Text = "浏览器翻译已停止并由扩展保存；本机历史已刷新。";
                        break;
                    case BrowserRemoteCancelAction.ContinueMonitoring:
                        _browserRemoteState = cancel.State;
                        if (!string.IsNullOrWhiteSpace(cancel.SessionId)) _browserRemoteSessionId = cancel.SessionId;
                        _browserRemoteTimer.Start();
                        StatusText.Text = "桌面请求已被认领或状态尚未确认；继续查询原请求，不会重复开始。";
                        break;
                    default:
                        throw new InvalidOperationException(cancel.Error ?? "远程请求状态未知；已保留当前身份并继续查询。");
                }
                return;
            }
            var response = await BrowserControl().RequestAsync("stop_save", _browserRemoteSessionId);
            if (!response.Ok || response.State != "saved") throw new InvalidOperationException(response.Error ?? "扩展尚未确认停止并保存。");
            _browserRemoteState = "saved"; _browserRemoteTimer.Stop(); _browserRemotePending = false;
            _browserRemoteSessionId = null; _browserPendingRequestId = null;
            if (response.Data.ValueKind == System.Text.Json.JsonValueKind.Object && response.Data.TryGetProperty("snapshot", out var data) && data.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (data.TryGetProperty("source", out var source)) LiveOriginal.Text = source.GetString() ?? "";
                if (data.TryGetProperty("chinese", out var chinese)) LiveChinese.Text = chinese.GetString() ?? "";
            }
            ReloadHistoryAfterBrowserSave(); StatusText.Text = "浏览器翻译已停止并由扩展保存；本机历史已刷新。";
        }
        catch (Exception error) { _browserRemoteState = "disconnected"; StatusText.Text = "停止/保存尚未确认，远程状态未知：" + error.Message + "。请到 Edge 扩展面板确认会话状态；未确认前桌面不会切换音源。"; }
        finally { if (enteredGate) _browserRemoteRpcGate.Release(); _browserRemoteBusy = false; UpdateRemoteButtons(); UpdateSourceControls(); }
    }
    private void RecordStopReason(CaptionTerminalReason reason)
    {
        var first = _terminalReason.TrySet(reason);
        if (_currentRunId is not null)
            CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _currentRunId, "main", "stop-reason-observed", new
            { reason.Source, reason.Phase, reason.ExceptionType, reason.HResult, reason.SafeDescription, firstTerminalReason = first });
    }

    private async Task StopAsync(CaptionTerminalReason? reason = null)
    {
        RecordStopReason(reason ?? CaptionTerminalReason.Create("user-stop", "stop-request", "本次翻译已由用户停止。"));
        if (_stopping || !_running || _pausing) return;
        _stopping = true; _timer.Stop(); _preview.Stop(); StopButton.IsEnabled = false;
        _overlay?.SetPauseAvailable(false);
        var stopDescription = _terminalReason.First is { Source: not "user-stop" } terminalReason
            ? terminalReason.SafeDescription + " 正在停止并保存…" : "正在停止并保存…";
        _overlay?.SetSessionStatus(stopDescription, false);
        PublishCoordinatorStopping();
        var stopCompleted = false;
        InvalidateSourceEnumeration();
        UpdateSourceControls();
        if (_currentRunId is not null) CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _currentRunId, "main", "stop-begin", new { captionPid = _bridge.BoundProcessId, captionCreated = _bridge.BoundProcessCreated, sourceMode = SourceMode.SelectedIndex, terminalReason = _terminalReason.First });
        StatusText.Text = "已停止轮询，正在保存末句并等待待完成的译文…";
        try
        {
            // One last snapshot closes the gap between the last timer tick and Stop.
            if (!_paused)
            {
                try
                {
                    var finalRead = await Task.Run(_bridge.Read);
                    if (finalRead.Disposition == CaptionReadDisposition.TextAvailable) Observe(finalRead.Text);
                }
                catch (Exception error)
                {
                    if (_currentRunId is not null) CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _currentRunId, "main", "stop-final-read-failed", new
                    { exceptionType = error.GetType().FullName, hresult = error.HResult, safeDescription = "停止时未能读取末次字幕；原有内容继续保存。" });
                }
            }
            if (_audioRoute is not null)
            {
                // Restore every routed source before acknowledging stop or releasing the shared lease.
                _bridge.CloseOwnedWindow();
                await _audioRoute.DisposeAsync(); _audioRoute = null;
            }
            if (_translations.IsCancellationRequested)
            {
                while (_pumping) await Task.Delay(50);
                _translations.Dispose(); _translations = new CancellationTokenSource();
            }
            Reconcile(flush: true); _running = false;
            if (_active != null) { _active.EndedAt = DateTimeOffset.Now; _store.Save(_active); }
            var deadline = DateTimeOffset.Now.AddSeconds(15);
            while ((_pumping || _pending.Count > 0) && DateTimeOffset.Now < deadline) await Task.Delay(100);
            if (_pumping || _pending.Count > 0)
            {
                _translations.Cancel();
                foreach (var job in _pending.Values) { job.Record.Status = "未完成，可重译"; job.Record.Notify(); }
                _pending.Clear();
                while (_pumping) await Task.Delay(50);
            }
            if (_active != null) _store.CompleteLive(_active);
            if (_currentRunId is not null) CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _currentRunId, "main", "session-save-complete", new { sessionSaved = _active is not null, captionPid = _bridge.BoundProcessId, captionCreated = _bridge.BoundProcessCreated });
            StatusText.Text = _terminalReason.First is { Source: not "user-stop" } terminal
                ? terminal.SafeDescription + " 记录已保存。可在历史页查看。"
                : "本次翻译已停止并保存。可在历史页修正、重译和导出；不再读取或发送新的字幕。";
            stopCompleted = true;
        }
        catch (Exception error)
        {
            StatusText.Text = "停止、保存或声音恢复尚未确认；当前来源仍被占用。请重试停止或检查恢复状态。" + error.Message;
        }
        finally
        {
            _stopping = false;
            if (!stopCompleted)
            {
                _running = true; _paused = false; _timer.Stop();
                PauseButton.IsEnabled = false; PauseButton.Content = "暂停"; StopButton.IsEnabled = true;
                StartButton.IsEnabled = false; SessionBox.IsEnabled = false; TitleBox.IsEnabled = false; RetryButton.IsEnabled = false;
                UpdateSourceControls(); UpdateCourseControlsVisibility();
            }
            else
            {
                _running = false; _paused = false; HistoryGrid.IsReadOnly = false;
                PauseButton.IsEnabled = false; PauseButton.Content = "暂停";
                _overlay?.SetPaused(true);
                StartButton.IsEnabled = true; SessionBox.IsEnabled = true; TitleBox.IsEnabled = true; RetryButton.IsEnabled = true;
                _bridge.CloseOwnedWindow();
                _currentRunId = null; _firstCaptionWait.Reset();
                UpdateSourceControls(); UpdateCourseControlsVisibility();
                StartButton.IsEnabled = !_extensionMode && !AudioRouteClient.RecoveryPending;
                SessionBox.Items.Refresh(); RefreshSessionSummary();
                if (!AudioRouteClient.RecoveryPending) ReleaseSessionLease();
            }
            PublishCoordinatorStop(stopCompleted);
            _overlay?.SetSessionStatus(stopCompleted ? StatusText.Text : "停止或保存未确认，请点击停止按钮重试或打开主面板。", !_overlayStopPending, stopCompleted);
        }
    }

    private void ReleaseSessionLease()
    {
        _sessionLease?.Dispose();
        _sessionLease = null;
    }

    private async void RefreshApplicationsClick(object sender, RoutedEventArgs e)
    {
        if (_running || _starting || _stopping || _extensionMode) return;
        var mode = SourceMode.SelectedIndex;
        if (mode == 3)
        {
            if (_browserRemotePending) { await PollBrowserRemoteAsync(); return; }
            await RefreshBrowserTabsAsync();
            return;
        }
        if (mode is not (1 or 2))
        {
            InvalidateSourceEnumeration();
            ApplicationBox.ItemsSource = null;
            UpdateSourceControls();
            return;
        }
        var request = InvalidateSourceEnumeration();
        CaptionStartupTrace.Write("audio-enumeration-begin", new { mode });
        var previous = ApplicationBox.SelectedItem as AudioApplication;
        ApplicationBox.ItemsSource = null;
        UpdateSourceControls();
        try
        {
            var sources = mode == 2 ? await AudioRouteClient.MicrophonesAsync() : AudioRouteClient.Applications();
            if (request != _sourceEnumerationRequest || SourceMode.SelectedIndex != mode || _running || _starting || _stopping || _extensionMode) return;
            ApplicationBox.ItemsSource = sources;
            if (previous is not null)
                ApplicationBox.SelectedItem = sources.FirstOrDefault(item => mode == 2
                    ? item.MicrophoneId == previous.MicrophoneId
                    : item.Pid == previous.Pid && item.Created == previous.Created);
            if (previous is null && ApplicationBox.Items.Count > 0) ApplicationBox.SelectedIndex = 0;
            if (previous is not null && ApplicationBox.SelectedItem is null)
                StatusText.Text = "之前选择的声音来源已不可用，请重新选择。";
            else if (mode == 1) StatusText.Text = "请选择实际发声的应用进程。若选定后没有字幕，可先用系统整体声音；刷新不会自动切换为系统声音。";
            CaptionStartupTrace.Write("audio-enumeration-complete", new { mode, sourceCount = sources.Count });
        }
        catch (Exception error)
        {
            if (request == _sourceEnumerationRequest && SourceMode.SelectedIndex == mode && !_extensionMode)
            {
                StatusText.Text = error.Message;
                CaptionStartupTrace.Write("audio-enumeration-failed", new { mode, exceptionType = error.GetType().FullName, hresult = error.HResult });
            }
        }
    }

    private async Task RefreshBrowserTabsAsync(bool allowStarting = false)
    {
        var mode = SourceMode.SelectedIndex;
        if (mode != 3 || _running || (_starting && !allowStarting) || _stopping || _extensionMode || _browserRemotePending) return;
        var browserRequest = InvalidateSourceEnumeration();
        var previousBrowserConnectionId = (ApplicationBox.SelectedItem as BrowserTabChoice)?.ConnectionId;
        ApplicationBox.ItemsSource = null; UpdateSourceControls();
        try
        {
            var controlClient = BrowserControl();
            var connections = await controlClient.DiscoverConnectionsAsync();
            var selectedConnectionId = previousBrowserConnectionId ?? _browserSelectedConnectionId;
            if (connections.Count == 0)
            {
                _browserSelectedConnectionId = null;
                throw new InvalidOperationException(NativeHostRegistration.ExplainCurrentBrowserRegistration(
                    Path.Combine(AppContext.BaseDirectory, "StudySub.ExtensionHost.exe")));
            }
            if (selectedConnectionId is not null && !connections.Any(item => item.Generation == selectedConnectionId)) selectedConnectionId = null;
            if (connections.Count > 1 && selectedConnectionId is null)
            {
                ApplicationBox.ItemsSource = connections.Select(item => new BrowserTabChoice("", item.Label, item.Generation, true)).ToList();
                StatusText.Text = "发现多个扩展实例。请先在列表选择实例，再点“刷新标签页”；不会自动切换实例。";
                return;
            }
            var connection = selectedConnectionId is null ? connections[0] : connections.First(item => item.Generation == selectedConnectionId);
            _browserSelectedConnectionId = connection.Generation;
            controlClient.SelectConnection(connection.Generation);
            var response = await controlClient.RequestAsync("list_tabs");
            if (!response.Ok) throw new InvalidOperationException(response.Error ?? "标签页列表不可用。");
            var choices = new List<BrowserTabChoice>();
            if (response.Data.ValueKind == System.Text.Json.JsonValueKind.Object && response.Data.TryGetProperty("tabs", out var tabs))
                foreach (var tab in tabs.EnumerateArray())
                {
                    var token = tab.GetProperty("token").GetString();
                    var title = tab.GetProperty("title").GetString() ?? "网页";
                    var window = tab.GetProperty("windowId").GetInt32();
                    var display = tab.GetProperty("displayId").GetInt32();
                    if (!string.IsNullOrWhiteSpace(token)) choices.Add(new BrowserTabChoice(token, $"{display}. 窗口 {window} · {title}", connection.Generation));
                }
            if (browserRequest != _sourceEnumerationRequest || SourceMode.SelectedIndex != mode || (_starting && !allowStarting) || _stopping) return;
            ApplicationBox.ItemsSource = choices;
            if (choices.Count > 0) ApplicationBox.SelectedIndex = 0;
            StatusText.Text = choices.Count > 0 ? $"已发现扩展实例 {connection.Label}，标签页列表已刷新；选好目标后再开始。" : $"已发现扩展实例 {connection.Label}，但没有可用的普通网页标签页。";
        }
        catch (Exception error)
        {
            if (browserRequest == _sourceEnumerationRequest && SourceMode.SelectedIndex == mode) StatusText.Text = error.Message;
        }
        finally { UpdateSourceControls(); }
    }
    private void SourceModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ApplicationBox is null || StatusText is null) return;
        if (_coordinatorSettingSource) { UpdateSourceControls(); return; }
        if (!_extensionMode) ApplicationBox.ItemsSource = null;
        UpdateSourceControls();
        if (!_extensionMode) RefreshApplicationsClick(this, new RoutedEventArgs());
    }

    private int InvalidateSourceEnumeration() => ++_sourceEnumerationRequest;

    private void UpdateSourceControls()
    {
        if (SourceMode is null || ApplicationBox is null || RefreshApplicationsButton is null) return;
        var mode = SourceMode.SelectedIndex;
        var selectableListMode = mode is 1 or 2 or 3;
        var locked = _running || _starting || _stopping || _extensionMode || _browserRemotePending;

        ApplicationBox.Visibility = selectableListMode ? Visibility.Visible : Visibility.Collapsed;
        RefreshApplicationsButton.Visibility = selectableListMode ? Visibility.Visible : Visibility.Collapsed;
        RefreshApplicationsButton.Content = mode == 2 ? "刷新设备" : mode == 3 ? _browserRemotePending ? "检查会话状态" : "刷新标签页" : "刷新应用";
        SourceMode.IsEnabled = !locked;
        ApplicationBox.IsEnabled = selectableListMode && !locked;
        RefreshApplicationsButton.IsEnabled = mode == 3 && _browserRemotePending
            ? !_browserRemoteBusy && !_browserRemotePolling
            : selectableListMode && !locked;
    }

    private BrowserControlClient BrowserControl() => _browserControlClient ??= new BrowserControlClient(_paths, AppContext.BaseDirectory);

    private async Task StartBrowserRemoteAsync()
    {
        if (ApplicationBox.SelectedItem is not BrowserTabChoice choice || choice.IsConnection)
        {
            await RefreshBrowserTabsAsync(allowStarting: true);
            if (StatusText.Text.StartsWith("已发现扩展实例", StringComparison.Ordinal))
                StatusText.Text += " 请在列表中选中目标标签页后再开始。";
            return;
        }
        if (choice.ConnectionId is null) throw new InvalidOperationException("控制连接已失效，请先重新选择连接并刷新标签页。");
        BrowserControl().SelectConnection(choice.ConnectionId);
        var response = await BrowserControl().RequestAsync("prepare_start", data: new { tabToken = choice.Token });
        if (!response.Ok) throw new InvalidOperationException(response.Error ?? "标签页准备请求被拒绝。");
        _browserRemotePending = true; _browserRemoteSessionId = response.SessionId;
        _browserRemoteGeneration++;
        _browserPendingRequestId = response.RequestId; _browserRemoteState = response.State;
        StatusText.Text = response.Data.ValueKind == System.Text.Json.JsonValueKind.Object && response.Data.TryGetProperty("message", out var message)
            ? message.GetString() ?? "请求已接受；请在扩展面板确认开始。"
            : "请求已接受；请在目标网页工具栏授权，并在扩展面板点击开始。";
        _browserRemoteTimer.Start(); UpdateSourceControls(); UpdateRemoteButtons();
    }

    private async Task PollBrowserRemoteAsync()
    {
        if (!_browserRemotePending || _browserRemoteBusy || _browserRemotePolling) return;
        if (!await _browserRemoteRpcGate.WaitAsync(0)) return;
        _browserRemotePolling = true;
        var expectedSessionId = _browserRemoteSessionId;
        var expectedRequestId = _browserPendingRequestId;
        var expectedGeneration = _browserRemoteGeneration;
        try
        {
            var response = await BrowserControl().RequestAsync("get_state", expectedSessionId,
                expectedRequestId is null ? null : new { pendingRequestId = expectedRequestId });
            if (expectedGeneration != _browserRemoteGeneration) return;
            if (!response.Ok) throw new InvalidOperationException(response.Error ?? "远程状态无法确认。");
            if (expectedRequestId is null || response.Data.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !response.Data.TryGetProperty("pendingRequestId", out var pendingRequestId) || pendingRequestId.GetString() != expectedRequestId)
                throw new InvalidOperationException("远程状态不属于本次桌面开始请求。");
            if (expectedSessionId is not null && response.SessionId != expectedSessionId)
                throw new InvalidOperationException("远程会话身份已变化；已保留当前会话标识并停止接管状态。");
            _browserRemoteState = response.State == "failed" ? BrowserControlPendingStates.Unknown : response.State;
            if (!string.IsNullOrWhiteSpace(response.SessionId)) _browserRemoteSessionId = response.SessionId;
            var snapshot = response.Data.ValueKind == System.Text.Json.JsonValueKind.Object && response.Data.TryGetProperty("snapshot", out var value) ? value : default;
            if (snapshot.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (snapshot.TryGetProperty("source", out var source)) LiveOriginal.Text = source.GetString() ?? "";
                if (snapshot.TryGetProperty("chinese", out var chinese)) LiveChinese.Text = chinese.GetString() ?? "";
                if (snapshot.TryGetProperty("status", out var status) && status.ValueKind == System.Text.Json.JsonValueKind.String)
                    StatusText.Text = status.GetString() ?? StatusText.Text;
            }
            if (_browserRemoteState == "saved")
            {
                _browserRemoteGeneration++; _browserRemoteTimer.Stop(); _browserRemotePending = false; _browserRemoteSessionId = null; _browserPendingRequestId = null;
                ReloadHistoryAfterBrowserSave(); StatusText.Text = "浏览器翻译已停止并由扩展保存；本机历史已刷新。";
            }
            else if (BrowserRemoteControlPolicy.IsUnstartedTerminalState(_browserRemoteState))
            {
                _browserRemoteGeneration++; _browserRemoteTimer.Stop(); _browserRemotePending = false; _browserRemoteSessionId = null; _browserPendingRequestId = null;
                StatusText.Text = _browserRemoteState switch
                {
                    BrowserControlPendingStates.Cancelled => "未建立正式翻译会话；桌面开始请求已取消。",
                    BrowserControlPendingStates.ExpiredUnclaimed => "未建立正式翻译会话；桌面授权已过期，请重新发起。",
                    _ => "未建立正式翻译会话；本次启动未完成。请重新发起桌面请求。"
                };
            }
            else if (_browserRemoteState == "disconnected") StatusText.Text = "扩展控制连接已断开；远程会话状态未知，请到扩展面板确认。";
            else if (_browserRemoteState == "unknown") StatusText.Text = "启动结果未确认；此授权已锁定，不能重用。请检查扩展面板状态后刷新连接。";
            else if (_browserRemoteState == "running") StatusText.Text = "浏览器标签页会话正在运行；桌面仅显示扩展实际状态。";
            else if (_browserRemoteState == "paused") StatusText.Text = "浏览器标签页会话已暂停。";
            UpdateRemoteButtons();
        }
        catch (Exception)
        {
            _browserRemoteState = "disconnected";
            StatusText.Text = "浏览器会话状态尚未确认；可点“检查会话状态”重试。若控制通道已断开，请到 Edge 扩展面板确认并停止会话，再回桌面刷新；字幕已保留，确认前不会切换音源。";
            UpdateRemoteButtons();
        }
        finally { _browserRemotePolling = false; _browserRemoteRpcGate.Release(); UpdateSourceControls(); }
    }

    private void UpdateRemoteButtons()
    {
        if (SourceMode is null || PauseButton is null || StopButton is null) return;
        var active = _browserRemotePending && _browserRemoteSessionId is not null && _browserRemoteState is ("running" or "paused");
        PauseButton.IsEnabled = active && !_browserRemoteBusy;
        StopButton.IsEnabled = _browserRemotePending && !_browserRemoteBusy &&
            (_browserPendingRequestId is not null || _browserRemoteSessionId is not null);
        StopButton.Content = !_browserRemotePending ? "停止并保存" : _browserRemoteSessionId is null ? "取消/检查" : "停止并保存";
        PauseButton.Content = _browserRemoteState == "paused" ? "继续" : "暂停";
        StartButton.IsEnabled = !_browserRemotePending && !_starting && !_running;
    }

    private void ReloadHistoryAfterBrowserSave()
    {
        var loaded = _store.Load(message => StatusText.Text = message).OrderByDescending(session => session.StartedAt).ToArray();
        _sessions.Clear(); foreach (var session in loaded) _sessions.Add(session);
        SessionBox.ItemsSource = _sessions; if (_sessions.Count > 0) SessionBox.SelectedIndex = 0;
        SessionBox.Items.Refresh(); RefreshSessionSummary();
    }

    private void SessionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryGrid == null) return;
        HistoryGrid.ItemsSource = Selected?.Records;
        if (HistoryTitleBox is not null) HistoryTitleBox.Text = Selected?.Title ?? "";
        RefreshSessionSummary();
    }
    private void HistoryEdited(object sender, DataGridCellEditEndingEventArgs e)
    {
        var edited = Selected; var store = _store;
        Dispatcher.BeginInvoke(() => { HistoryGrid.CommitEdit(DataGridEditingUnit.Row, true); if (edited is not null && _sessions.Contains(edited) && ReferenceEquals(_store, store)) store.Save(edited); });
    }
    private void RetryClick(object sender, RoutedEventArgs e)
    {
        if (_running || _stopping || Selected == null) return;
        if (_translationSetupError is not null) { StatusText.Text = "请先检查翻译设置。"; return; }
        HistoryGrid.CommitEdit(DataGridEditingUnit.Cell, true); HistoryGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_translations.IsCancellationRequested) { _translations.Dispose(); _translations = new CancellationTokenSource(); }
        QueueMissing(Selected, true);
        StatusText.Text = "正在重译缺失内容；手工修正的译文会保留。";
    }
    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        if (Selected == null) { StatusText.Text = "请先选择一条翻译记录。"; return; }
        HistoryGrid.CommitEdit(DataGridEditingUnit.Cell, true); HistoryGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var format = (FormatBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "docx";
        var name = string.Concat(Selected.Title.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var dialog = new SaveFileDialog { Filter = $"导出文件 (*.{format})|*.{format}", DefaultExt = "." + format, FileName = name };
        if (dialog.ShowDialog(this) != true) return;
        // Snapshot the editable state so translations completing during export cannot change it.
        var snapshot = System.Text.Json.JsonSerializer.Deserialize<CaptionSession>(System.Text.Json.JsonSerializer.Serialize(Selected, SessionStore.JsonOptions), SessionStore.JsonOptions)!;
        ExportButton.IsEnabled = false;
        try { await Task.Run(() => SessionExporter.Write(snapshot, dialog.FileName, format)); StatusText.Text = "导出完成：" + dialog.FileName + (_running || _pumping ? "（包含导出时已完成的译文）" : ""); }
        catch (Exception ex) { StatusText.Text = "导出失败，历史仍保留：" + ex.Message; }
        finally { ExportButton.IsEnabled = true; }
    }

    private void ToggleOverlay(object sender, RoutedEventArgs e)
    {
        if (!_overlayPreferenceReady) return;
        try { Directory.CreateDirectory(_paths.ConfigDirectory); File.WriteAllText(OverlayPreferencePath, OverlayToggle.IsChecked == true ? "true" : "false"); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (!_running && !_showingOverlayPreview && OverlayToggle.IsChecked == true) return;
        if (OverlayToggle.IsChecked == true && _overlay == null)
        {
            _overlay = new DualCaptionOverlay(this, _paths.OverlaySettingsPath);
            _overlay.PauseRequested += () => { if (_running) PauseClick(this, new RoutedEventArgs()); };
            _overlay.StopRequested += async () =>
            {
                var currentOverlay = _overlay;
                if (_stopping || _starting || _pausing) return;
                if (_running && !await RequestOverlayStopAsync(CaptionTerminalReason.Create("user-stop", "overlay-stop-save", "已从字幕窗请求停止并保存。"))) return;
                if (!_running && !_stopping && ReferenceEquals(currentOverlay, _overlay))
                {
                    _closingOverlayAfterStop = true;
                    try { currentOverlay?.Close(); }
                    finally { _closingOverlayAfterStop = false; }
                }
            };
            _overlay.Closed += () =>
            {
                _overlay = null;
                if (!_closingOverlayForShutdown && !_closingOverlayAfterStop) OverlayToggle.IsChecked = false;
                _bridge.TrySetBackground(false, out _); ApplySystemBackground();
                if (_extensionMode && _extensionExiting && !_closingOverlayForShutdown) _ = Dispatcher.BeginInvoke(() => Close());
            };
            _overlay.SetPaused(!_running || _paused);
            _overlay.Show(); UpdateOverlay(); ApplySystemBackground();
        }
        else if (OverlayToggle.IsChecked != true) _overlay?.Close();
    }

    private async Task<bool> RequestOverlayStopAsync(CaptionTerminalReason reason)
    {
        if (_overlayStopPending) return false;
        _overlayStopPending = true;
        try
        {
            var browserTab = _coordinatorSourceKind == AudioSourceKind.BrowserTab ||
                (ApplicationBox.SelectedItem as AudioApplication)?.PipeName is not null;
            if (!browserTab)
            {
                await StopAsync(reason);
                _overlay?.SetSessionStatus(!_running ? StatusText.Text : "停止或保存未确认，请重试或打开主面板。", true, !_running);
                return !_running && !_stopping;
            }

            var sessionId = _extensionSessionId ?? _currentRunId;
            if (sessionId is null) throw new InvalidOperationException("无法确认浏览器会话编号。");
            _overlay?.SetPauseAvailable(false);
            _overlay?.SetSessionStatus("正在请求停止并保存…", false);
            var client = new BrowserControlClient(_paths, AppContext.BaseDirectory);
            foreach (var connection in await client.DiscoverConnectionsAsync())
            {
                client.SelectConnection(connection.Generation);
                BrowserControlResponse state;
                try { state = await client.RequestAsync("get_state", sessionId, new { pendingRequestId = _coordinatorDesktopRequestId }); }
                catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or TimeoutException or OperationCanceledException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException) { continue; }
                if (!state.Ok || state.SessionId != sessionId || state.State is not ("running" or "paused")) continue;
                var code = reason.Source == "idle-timeout" ? "idle-timeout" : "user-stop";
                var stopped = await client.RequestAsync("stop_save", sessionId, new { reasonCode = code });
                if (!stopped.Ok || stopped.State != "saved") throw new InvalidOperationException(stopped.Error ?? "浏览器尚未确认停止和保存。");
                if (!_running && !_stopping) _overlay?.SetSessionStatus(StatusText.Text, true, true);
                return !_running && !_stopping;
            }
            throw new InvalidOperationException("无法确认当前浏览器会话。请在控制窗停止并保存。");
        }
        catch (Exception error)
        {
            StatusText.Text = "停止或保存尚未确认：" + error.Message;
            _overlay?.SetSessionStatus(_running ? "停止或保存尚未确认，请重试或在控制窗停止。" : "本机记录已保存，但控制窗状态尚未确认，请在控制窗检查。", true, !_running);
            _overlay?.SetPauseAvailable(_running && !_pausing);
            return false;
        }
        finally { _overlayStopPending = false; }
    }
    private void BackgroundChanged(object sender, RoutedEventArgs e) => ApplySystemBackground();
    private void ApplySystemBackground()
    {
        if (!_running) return;
        var wasBackground = _bridge.IsBackground;
        var shouldBackground = BackgroundToggle.IsChecked == true && (OverlayToggle.IsChecked == true || _extensionMode);
        if (!_bridge.TrySetBackground(shouldBackground, out var error))
        {
            var restored = _bridge.TrySetBackground(false, out var restoreError);
            if (_currentRunId is not null) CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _currentRunId, "main", "background-transition-failed", new
            {
                exceptionType = error?.GetType().FullName, hresult = error?.HResult,
                restoreExceptionType = restoreError?.GetType().FullName, restoreHresult = restoreError?.HResult,
                windowRestored = restored, safeDescription = "系统字幕窗口暂时无法放到后台；翻译继续运行。"
            });
            StatusText.Text = "系统字幕窗口暂时无法放到后台；已尝试恢复窗口，翻译继续运行。";
            return;
        }
        if (!_firstCaptionWait.IsWaiting && !wasBackground && _bridge.IsBackground)
            StatusText.Text = "系统字幕已放到后台，正在读取新字幕并翻译。取消勾选可恢复系统窗口。";
    }
    private async void PauseClick(object sender, RoutedEventArgs e)
    {
        if (_browserRemotePending)
        {
            if (_browserRemoteBusy || _browserRemoteSessionId is null || _browserRemoteState is not ("running" or "paused")) return;
            _browserRemoteBusy = true; UpdateRemoteButtons();
            var enteredGate = false;
            try
            {
                await _browserRemoteRpcGate.WaitAsync(); enteredGate = true;
                var desiredPaused = _browserRemoteState != "paused";
                var response = await BrowserControl().RequestAsync("set_paused", _browserRemoteSessionId, new { paused = desiredPaused });
                if (!response.Ok || response.State is not ("running" or "paused")) throw new InvalidOperationException(response.Error ?? "暂停状态未确认。");
                _browserRemoteState = response.State; _browserRemoteSessionId = response.SessionId ?? _browserRemoteSessionId;
                StatusText.Text = response.State == "paused" ? "浏览器标签页会话已暂停。" : "浏览器标签页会话已继续。";
            }
            catch (Exception error) { StatusText.Text = "暂停状态未知：" + error.Message; }
            finally { if (enteredGate) _browserRemoteRpcGate.Release(); _browserRemoteBusy = false; UpdateRemoteButtons(); }
            return;
        }
        if (_starting || _stopping || _pausing) return;
        if (!_running) { StartClick(sender, e); return; }
        await SetLocalPausedAsync(!_paused);
    }

    private async Task<bool> SetLocalPausedAsync(bool desiredPaused)
    {
        if (_starting || _stopping || _pausing || !_running) return false;
        if (_paused == desiredPaused) return true;
        _pausing = true;
        _overlay?.SetPauseAvailable(false);
        try
        {
            if (desiredPaused)
            {
                _firstCaptionWait.Pause();
                _paused = true; _timer.Stop(); _preview.Stop(); _translations.Cancel(); _pending.Clear();
                _overlay?.SetPaused(true); PauseButton.Content = "继续";
                while (_pumping) await Task.Delay(50);
                if (_active != null) { _active.Reconcile(_accumulator.Text); _store.Save(_active); }
                if (SourceMode.SelectedIndex == 2 && _audioRoute is not null)
                {
                    _bridge.CloseOwnedWindow();
                    await _audioRoute.DisposeAsync(); _audioRoute = null;
                }
                StatusText.Text = SourceMode.SelectedIndex == 2 ? "已暂停并释放麦克风。继续时重新连接所选设备。" :
                    "已暂停读取和翻译。继续时跳过暂停期间的字幕；Windows 自身仍在识别。";
                return true;
            }
            else
            {
                StatusText.Text = "正在准备继续，先跳过系统识别的残留字幕…";
                if (SourceMode.SelectedIndex == 2 && _audioRoute is null)
                {
                    var microphone = ApplicationBox.SelectedItem as AudioApplication ?? throw new InvalidOperationException("没有选定麦克风。");
                    _audioRoute = new AudioRouteClient(); await _audioRoute.StartAsync(microphone);
                    _currentRunId = _audioRoute.RunId;
                    await _bridge.ConnectAsync(CancellationToken.None, _audioRoute.CaptionIdentity, _currentRunId); await Task.Delay(3000);
                    ApplySystemBackground();
                }
                var baseline = _lastSnapshot;
                var initialRead = await Task.Run(_bridge.Read);
                if (initialRead.Disposition == CaptionReadDisposition.TextAvailable) baseline = initialRead.Text;
                var started = _clock.Elapsed; var stableSince = started;
                do
                {
                    await Task.Delay(200);
                    var latest = await Task.Run(_bridge.Read);
                    if (latest.Disposition == CaptionReadDisposition.TextAvailable && latest.Text != baseline)
                    { baseline = latest.Text; stableSince = _clock.Elapsed; }
                } while (_clock.Elapsed - started < TimeSpan.FromSeconds(2) ||
                    (_clock.Elapsed - stableSince < TimeSpan.FromSeconds(1) && _clock.Elapsed - started < TimeSpan.FromSeconds(5)));
                _previewSegmentStart = _accumulator.Text.Length;
                _accumulator.ResumeFrom(baseline); _lastSnapshot = baseline;
                _translations.Dispose(); _translations = new CancellationTokenSource();
                _preview.Reset(); _paused = false; _captionIdleTimer.Resume(_clock.Elapsed); _firstCaptionWait.Resume(_clock.Elapsed); _timer.Start();
                _overlay?.SetPaused(false); PauseButton.Content = "暂停";
                StatusText.Text = FirstCaptionDisplayStatus;
                return true;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "暂停/继续失败：" + ex.Message;
            if (SourceMode.SelectedIndex == 2 && _audioRoute is not null)
            {
                _paused = true; _timer.Stop(); _bridge.CloseOwnedWindow();
                try { await _audioRoute.DisposeAsync(); } catch (Exception restore) { StatusText.Text += "；" + restore.Message; }
                _audioRoute = null;
            }
            return false;
        }
        finally
        {
            _pausing = false;
            _overlay?.SetPauseAvailable(_running);
            if (_running) PublishCoordinatorPaused(_paused);
        }
    }
    private void PreviewChanged()
    {
        if (!_running) return;
        LiveChinese.Text = _preview.Chinese;
        TranslatedSource.Text = "实时预览对应原文（随后文修订）：" + _preview.Source;
        UpdateOverlay();
        PublishCoordinatorText();
    }
    private void UpdateOverlay()
    {
        if (!_running && !string.IsNullOrEmpty(_demoSource))
            _overlay?.Update(_demoSource, _demoChinese);
        else if (!_running && _active?.Records.Any(row => !string.IsNullOrWhiteSpace(row.TranslationText)) == true)
            _overlay?.Update(LiveOriginal.Text, LiveChinese.Text);
        else if (_running && _firstCaptionWait.IsWaiting && string.IsNullOrEmpty(_liveTranslation.Source) && string.IsNullOrEmpty(_preview.Source))
            _overlay?.Update(_firstCaptionWait.Display == FirstCaptionWaitDisplay.Prompt
                ? "等待字幕输入：请确认正在播放声音。"
                : "等待字幕输入：请播放声音。",
                _firstCaptionWait.Display == FirstCaptionWaitDisplay.Prompt
                ? "约15秒未收到字幕，请检查 Windows 字幕语言和音源；翻译仍在运行。"
                : "等待 Windows 实时字幕识别；文字出现后会在这里显示译文。");
        else if (!string.IsNullOrEmpty(_preview.Source))
            _overlay?.Update(_preview.Source, _preview.Chinese);
        else
            _overlay?.Update(_liveTranslation.Source, _liveTranslation.Chinese);
    }
    private void PreviewOverlayClick(object sender, RoutedEventArgs e)
    {
        if (_running || _starting || _stopping) { StatusText.Text = "请先停止翻译，再测试悬浮窗。"; return; }
        _demoStep = (_demoStep + 1) % 3;
        _demoLong = _demoStep == 1;
        _demoSource = _demoLong
            ? "A neural network learns patterns from training data. As more examples arrive, the explanation grows and the two caption windows expand independently, keeping both the English text and the Chinese translation visible without pushing either language out of view."
            : "A neural network learns patterns from training data.";
        _demoChinese = _demoLong
            ? "神经网络从训练数据中学习规律。随着更多例子出现，说明文字逐渐增长。两个字幕窗口会独立扩展，让英文和中文都保持可见，不再让长英文把中文挤出窗口。可使用拖动按钮、调整窗口宽度，或右键设置透明度、字号以及是否关联移动。"
            : "神经网络从训练数据中学习规律。";
        if (_demoStep == 0) _demoSource = _demoChinese = "";
        _showingOverlayPreview = true;
        try { OverlayToggle.IsChecked = true; ToggleOverlay(this, new RoutedEventArgs()); }
        finally { _showingOverlayPreview = false; }
        _overlay?.Update(_demoSource, _demoChinese);
        StatusText.Text = "正在显示固定合成示例：未读取字幕、未发送网络请求，也不写入翻译历史。再次点击依次切换长文本、短文本、空白，检查自动增高与收回。";
    }
    private void RefreshLiveRecords()
    {
        if (_active == null || _running) return;
        var recent = _active.Records
            .Where(row => !string.IsNullOrWhiteSpace(row.TranslationText))
            .TakeLast(3)
            .ToArray();
        if (recent.Length == 0) return;

        LiveOriginal.Text = string.Join(Environment.NewLine, recent.Select(row => row.SourceText));
        TranslatedSource.Text = "最近几句译文对应原文：" + string.Join(" / ", recent.Select(row => row.SourceText));
        LiveChinese.Text = string.Join(Environment.NewLine, recent.Select(row => row.TranslationText));
        _overlay?.Update(LiveOriginal.Text, LiveChinese.Text);
        PublishCoordinatorText();
    }
    private void ShowTranslation(int position, int revision, string source, string chinese)
    {
        if (!_liveTranslation.Accept(position, revision, source, chinese)) return;
        LiveOriginal.Text = _liveTranslation.Source;
        TranslatedSource.Text = "定稿译文对应原文：" + _liveTranslation.Source;
        LiveChinese.Text = _liveTranslation.Chinese;
        UpdateOverlay();
        PublishCoordinatorText();
    }
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_extensionMode && !_extensionExiting) { Hide(); ShowInTaskbar = false; return; }
        if (_starting || _stopping || _pausing) { StatusText.Text = "正在启动或保存，请稍候再关闭。"; return; }
        if (SessionPanelClosePolicy.ShouldKeepRuntimeOnPanelClose(_running || _sessionLease is not null,
                extensionWorker: false, explicitExit: _extensionExiting))
        {
            Hide(); ShowInTaskbar = false;
            if (_running || _sessionLease is not null)
                _tray?.ShowBalloonTip(2500, "StudySub", "翻译仍在后台运行，可从托盘打开面板、暂停或停止并保存。", System.Windows.Forms.ToolTipIcon.Info);
            return;
        }
        try
        {
            if (_running) await StopAsync();
            if (_running || _sessionLease is not null)
                throw new InvalidOperationException("声音来源或单会话租约仍未确认释放，窗口保持打开。请先完成恢复。");
            _preview.Stop();
            if (_pumping) { _translations.Cancel(); while (_pumping) await Task.Delay(50); }
            // Historical edits save when committed. Rewriting every loaded
            // session here could overwrite changes made by a newer instance.
            HistoryGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            HistoryGrid.CommitEdit(DataGridEditingUnit.Row, true);
            _bridge.CloseOwnedWindow(); _closingOverlayForShutdown = true; _overlay?.Close();
            await StopSessionCoordinatorAsync();
            _allowClose = true;
            // Closing can execute synchronously when no network job is pending.
            // Schedule the final Close after the cancelled Closing event returns.
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
        catch (Exception ex) { StatusText.Text = "保存失败，窗口保留以免丢失内容：" + ex.Message; }
    }
}
