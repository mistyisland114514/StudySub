using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using StudySub.Captions.Core;

namespace StudySub.Captions;

public partial class MainWindow
{
    private SessionCoordinatorServer? _sessionCoordinator;
    private SessionCoordinatorLedger? _sessionLedger;
    private readonly SemaphoreSlim _sessionCoordinatorCommands = new(1, 1);
    private bool _coordinatorSettingSource;
    private AudioSourceKind? _coordinatorSourceKind;
    private string? _coordinatorDesktopRequestId;
    private int? _coordinatorPipeOwnerPid;
    private long? _coordinatorPipeOwnerCreated;
    private DispatcherTimer? _coordinatorPipeMonitor;
    private bool _coordinatorPipeMonitorBusy;
    private bool _coordinatorPipeOwnerLost;

    private static bool HasCoordinatorValue(JsonElement data, string property) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(property, out var value) &&
        value.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;

    private async Task StartSessionCoordinatorAsync()
    {
        if (_extensionMode || _historyOnly || _sessionCoordinator is not null) return;
        var directory = Path.Combine(_paths.DataDirectory, "control");
        var descriptor = Path.Combine(directory, "session-coordinator.json");
        var clients = new[]
        {
            Environment.ProcessPath!,
            Path.Combine(AppContext.BaseDirectory, "StudySub.ExtensionHost.exe")
        }.Where(File.Exists);
        SessionCoordinatorServer? server = null;
        try
        {
            server = new SessionCoordinatorServer(descriptor, clients, DispatchSessionCoordinatorAsync);
            const string discoveryWarning = "控制窗连接暂时异常，正在重试；如需停止请在本主面板点击停止并保存。";
            server.DiscoveryHealthChanged += healthy => Dispatcher.BeginInvoke(() =>
            {
                if (!healthy) StatusText.Text = discoveryWarning;
                else if (StatusText.Text == discoveryWarning) StatusText.Text = "控制窗连接已恢复。";
            });
            _sessionLedger = new SessionCoordinatorLedger(server.Generation);
            _sessionCoordinator = server;
            await server.StartAsync();
        }
        catch
        {
            _sessionCoordinator = null;
            _sessionLedger = null;
            if (server is not null) await server.DisposeAsync();
            throw;
        }
    }

    private async ValueTask<SessionCoordinatorResponse> DispatchSessionCoordinatorAsync(
        SessionCoordinatorRequest request, CancellationToken cancellationToken)
    {
        await _sessionCoordinatorCommands.WaitAsync(cancellationToken);
        try
        {
            return await Dispatcher.InvokeAsync(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ledger = _sessionLedger ?? throw new InvalidOperationException("会话服务尚未就绪。");
                var current = ledger.Snapshot;
                string? error = null;
                var ok = true;
                var responseData = default(JsonElement);
                var summaryOnly = false;
                switch (request.Operation)
                {
                    case "get_state":
                        break;
                    case "show_dashboard":
                        ShowMainPanel();
                        if (request.Data.ValueKind == JsonValueKind.Object &&
                            request.Data.TryGetProperty("page", out var requestedPage) &&
                            requestedPage.ValueKind == JsonValueKind.String &&
                            requestedPage.GetString() == "history")
                            MainTabs.SelectedItem = HistoryTab;
                        break;
                    case "detach":
                        break;
                    case "set_paused":
                        if (request.SessionId is null || !StringComparer.Ordinal.Equals(request.SessionId, current.SessionId))
                        { ok = false; error = "翻译会话已变化，请刷新状态后重试。"; break; }
                        if (!request.Data.ValueKind.Equals(JsonValueKind.Object) ||
                            !request.Data.TryGetProperty("paused", out var pausedValue) ||
                            pausedValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        { ok = false; error = "缺少明确的暂停状态。"; break; }
                        if (request.ExpectedRevision is null || request.ExpectedRevision != current.Revision)
                        { ok = false; error = "字幕状态已更新，请刷新后再暂停或继续。"; break; }
                        ok = await SetLocalPausedAsync(pausedValue.GetBoolean());
                        if (!ok) error = "暂停或继续未完成，请在桌面面板检查当前状态。";
                        current = ledger.Snapshot;
                        break;
                    case "stop_save":
                        if (request.SessionId is null || !StringComparer.Ordinal.Equals(request.SessionId, current.SessionId))
                        { ok = false; error = "翻译会话已变化，请刷新状态后重试。"; break; }
                        if (_stopping)
                        {
                            var stopDeadline = DateTimeOffset.UtcNow.AddSeconds(60);
                            while (_stopping && DateTimeOffset.UtcNow < stopDeadline) await Task.Delay(50, cancellationToken);
                        }
                        else if (_running)
                        {
                            var code = request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("reasonCode", out var codeValue) && codeValue.ValueKind == JsonValueKind.String ? codeValue.GetString() : null;
                            await StopAsync(CaptionTerminalReason.FromBrowserStopCode(code));
                        }
                        current = ledger.Snapshot;
                        ok = current.State == SessionCoordinatorStates.Saved;
                        if (!ok) error = "停止、保存或声音恢复尚未确认，请在桌面面板完成收尾。";
                        break;
                    case "start":
                        if (_running || _starting || _stopping || _sessionLease is not null)
                        { ok = false; error = "已有翻译会话或声音恢复操作正在进行。"; break; }
                        if (request.Data.ValueKind != JsonValueKind.Object)
                        { ok = false; error = "开始请求数据格式无效。"; break; }
                        if (!request.Data.TryGetProperty("sourceKind", out var kindValue) || kindValue.ValueKind != JsonValueKind.String ||
                            !request.Data.TryGetProperty("sourceLabel", out var labelValue) || labelValue.ValueKind != JsonValueKind.String)
                        { ok = false; error = "声音来源信息不完整。"; break; }
                        var kind = kindValue.GetString();
                        var label = labelValue.GetString()?.Trim();
                        if (string.IsNullOrWhiteSpace(label) || label.Length > 256 || kind is not ("system" or "application" or "microphone" or "browser-tab"))
                        { ok = false; error = "不支持此声音来源或名称。"; break; }
                        var desktopRequestId = request.Data.TryGetProperty("desktopRequestId", out var desktopRequestValue) && desktopRequestValue.ValueKind == JsonValueKind.String ? desktopRequestValue.GetString() : null;
                        var desktopBindingId = request.Data.TryGetProperty("desktopBindingId", out var desktopBindingValue) && desktopBindingValue.ValueKind == JsonValueKind.String ? desktopBindingValue.GetString() : null;
                        var isBrowserHandoff = desktopRequestId is not null || desktopBindingId is not null;
                        if (_browserRemotePending && (!isBrowserHandoff || !StringComparer.Ordinal.Equals(desktopRequestId, _browserPendingRequestId) ||
                            desktopBindingId is null || !System.Text.RegularExpressions.Regex.IsMatch(desktopBindingId, "^[a-f0-9]{32}$")))
                        { ok = false; error = "浏览器开始请求与当前桌面待处理授权不匹配。"; break; }
                        if (isBrowserHandoff && (kind != "browser-tab" || !_browserRemotePending ||
                            !StringComparer.Ordinal.Equals(desktopRequestId, _browserPendingRequestId)))
                        { ok = false; error = "桌面浏览器授权已取消、过期或不属于当前运行时。"; break; }
                        if ((kind == "browser-tab" && (HasCoordinatorValue(request.Data, "processId") || HasCoordinatorValue(request.Data, "processCreatedFileTimeUtc") || HasCoordinatorValue(request.Data, "deviceId"))) ||
                            (kind != "browser-tab" && (HasCoordinatorValue(request.Data, "pipeName") ||
                                request.Data.TryGetProperty("sampleRate", out var unexpectedRate) &&
                                unexpectedRate.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined &&
                                (unexpectedRate.ValueKind != JsonValueKind.Number || !unexpectedRate.TryGetInt32(out var parsedRate) || parsedRate != 0))))
                        { ok = false; error = "声音来源参数混用。"; break; }
                        AudioApplication? selectedAudio = null;
                        _coordinatorSettingSource = true;
                        try
                        {
                        if (kind == "browser-tab")
                        {
                            if (!request.Data.TryGetProperty("pipeName", out var pipeValue) || pipeValue.ValueKind != JsonValueKind.String ||
                                !System.Text.RegularExpressions.Regex.IsMatch(pipeValue.GetString() ?? "", "^studysub-tab-[a-f0-9]{32}$") ||
                                !request.Data.TryGetProperty("sampleRate", out var rateValue) || !rateValue.TryGetInt32(out var sampleRate) || sampleRate is < 8000 or > 96000 ||
                                !request.Data.TryGetProperty("ownerPid", out var ownerPidValue) || !ownerPidValue.TryGetInt32(out var ownerPid) || ownerPid <= 0 ||
                                !request.Data.TryGetProperty("ownerCreatedFileTimeUtc", out var ownerCreatedValue) || !ownerCreatedValue.TryGetInt64(out var ownerCreated))
                            { ok = false; error = "浏览器标签页音源参数无效。"; break; }
                            try
                            {
                                using var process = System.Diagnostics.Process.GetProcessById(ownerPid);
                                var expectedPath = Path.Combine(AppContext.BaseDirectory, "StudySub.ExtensionHost.exe");
                                if (process.HasExited || process.StartTime.ToUniversalTime().ToFileTimeUtc() != ownerCreated ||
                                    !string.Equals(process.MainModule?.FileName, expectedPath, StringComparison.OrdinalIgnoreCase))
                                { ok = false; error = "浏览器音源连接身份已变化。"; break; }
                            }
                            catch (Exception exception) when (exception is ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException)
                            { ok = false; error = "无法确认浏览器音源连接身份。"; break; }
                            selectedAudio = new AudioApplication(0, 0, label, null, pipeValue.GetString(), sampleRate);
                            ApplicationBox.ItemsSource = new[] { selectedAudio };
                            ApplicationBox.SelectedIndex = 0;
                            SourceMode.SelectedIndex = 1;
                            _coordinatorPipeOwnerPid = ownerPid;
                            _coordinatorPipeOwnerCreated = ownerCreated;
                            _coordinatorPipeOwnerLost = false;
                            StartCoordinatorPipeMonitor();
                        }
                        else if (kind == "application")
                        {
                            if (!request.Data.TryGetProperty("processId", out var processIdValue) || !processIdValue.TryGetInt32(out var processId) || processId <= 0 ||
                                !request.Data.TryGetProperty("processCreatedFileTimeUtc", out var createdValue) || !createdValue.TryGetInt64(out var created))
                            { ok = false; error = "应用来源缺少有效的进程身份。"; break; }
                            try
                            {
                                using var process = System.Diagnostics.Process.GetProcessById(processId);
                                if (process.HasExited || process.StartTime.ToUniversalTime().ToFileTimeUtc() != created)
                                { ok = false; error = "所选应用已退出或进程身份已变化。"; break; }
                            }
                            catch (Exception exception) when (exception is ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException)
                            { ok = false; error = "所选应用已退出，或无法确认其进程身份。"; break; }
                            selectedAudio = new AudioApplication(processId, created, label);
                            ApplicationBox.ItemsSource = new[] { selectedAudio };
                            ApplicationBox.SelectedIndex = 0;
                            SourceMode.SelectedIndex = 1;
                        }
                        else if (kind == "microphone")
                        {
                            if (!request.Data.TryGetProperty("deviceId", out var deviceValue) || deviceValue.ValueKind != JsonValueKind.String ||
                                string.IsNullOrWhiteSpace(deviceValue.GetString()))
                            { ok = false; error = "麦克风来源缺少设备身份。"; break; }
                            selectedAudio = new AudioApplication(0, 0, label, deviceValue.GetString());
                            ApplicationBox.ItemsSource = new[] { selectedAudio };
                            ApplicationBox.SelectedIndex = 0;
                            SourceMode.SelectedIndex = 2;
                        }
                        else
                        {
                            ApplicationBox.ItemsSource = null;
                            SourceMode.SelectedIndex = 0;
                        }
                        }
                        finally { _coordinatorSettingSource = false; }
                        var title = request.Data.TryGetProperty("title", out var titleValue) && titleValue.ValueKind == JsonValueKind.String
                            ? titleValue.GetString()?.Trim() : null;
                        TitleBox.Text = string.IsNullOrWhiteSpace(title) ? label : title[..Math.Min(title.Length, 100)];
                        _coordinatorSourceKind = kind switch
                        {
                            "browser-tab" => AudioSourceKind.BrowserTab,
                            "application" => AudioSourceKind.Application,
                            "microphone" => AudioSourceKind.Microphone,
                            _ => AudioSourceKind.SystemPlayback
                        };
                        _coordinatorDesktopRequestId = desktopRequestId;
                        _coordinatorBrowserHandoff = isBrowserHandoff;
                        try { StartClick(this, new RoutedEventArgs()); }
                        finally { _coordinatorBrowserHandoff = false; }
                        var startDeadline = DateTimeOffset.UtcNow.AddSeconds(75);
                        while (_starting && DateTimeOffset.UtcNow < startDeadline)
                            await Task.Delay(50, cancellationToken);
                        current = ledger.Snapshot;
                        ok = !_starting && _running && current.State == SessionCoordinatorStates.Running;
                        if (!ok) error = _starting ? "开始状态仍在确认；请查询当前会话，不要重复开始。" : StatusText.Text;
                        if (ok && isBrowserHandoff)
                        {
                            _browserRemoteGeneration++;
                            _browserRemoteTimer.Stop(); _browserRemotePending = false;
                            _browserRemoteSessionId = current.SessionId;
                            _browserRemoteState = current.State;
                        }
                        if (!ok && !_running)
                        {
                            _coordinatorSourceKind = null;
                            _coordinatorDesktopRequestId = null;
                            StopCoordinatorPipeMonitor();
                        }
                        break;
                    case "exit_runtime":
                        if (_running) await StopAsync();
                        if (!_running && _sessionLease is null) { _extensionExiting = true; Close(); }
                        else { ok = false; error = "声音恢复或历史保存尚未确认，程序仍保持运行。"; }
                        break;
                    case "export":
                        if (request.SessionId is null || !StringComparer.Ordinal.Equals(request.SessionId, current.SessionId))
                        { ok = false; error = "翻译会话已变化，请刷新后重试。"; break; }
                        if (_running || _pumping || _active is null || current.State != SessionCoordinatorStates.Saved)
                        { ok = false; error = "请先停止翻译并等待补译完成，再导出。"; break; }
                        var format = request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("format", out var formatValue) && formatValue.ValueKind == JsonValueKind.String
                            ? formatValue.GetString() : null;
                        if (format is not ("docx" or "md" or "txt" or "csv" or "json"))
                        { ok = false; error = "不支持此导出格式。"; break; }
                        var bytes = SessionExporter.ToBytes(_active, format);
                        if (bytes.Length > 38_000)
                        { ok = false; error = "本次记录较大，请在桌面历史页导出。"; break; }
                        responseData = JsonSerializer.SerializeToElement(new { content = Convert.ToBase64String(bytes), format });
                        summaryOnly = true;
                        break;
                    default:
                        ok = false;
                        error = "不支持的会话操作。";
                        break;
                }
                current = ledger.Snapshot;
                if (summaryOnly) current = current with { SourceText = "", TranslationText = "", Records = Array.Empty<SessionCoordinatorCaption>() };
                return new SessionCoordinatorResponse(request.RequestId, request.Generation, ok, current, error, responseData);
            }).Task.Unwrap().ConfigureAwait(false);
        }
        finally { _sessionCoordinatorCommands.Release(); }
    }

    private void PublishCoordinatorSessionStarted()
    {
        if (_sessionLedger is null || _active is null || _currentRunId is null) return;
        var sourceKind = _coordinatorSourceKind switch
        {
            AudioSourceKind.BrowserTab => "browser-tab",
            AudioSourceKind.Application => "application",
            AudioSourceKind.Microphone => "microphone",
            AudioSourceKind.SystemPlayback => "system",
            _ => SourceMode.SelectedIndex switch
            {
                1 => "application",
                2 => "microphone",
                3 => "browser-tab",
                _ => "system"
            }
        };
        var sourceLabel = string.IsNullOrWhiteSpace(_active.SourceLabel) ? "默认系统整体声音" : _active.SourceLabel;
        if (_sessionLedger.TryBegin(_sessionLedger.Snapshot.Generation, _currentRunId, sourceKind, sourceLabel, out _) &&
            _sessionLedger.TryMarkRunning(_sessionLedger.Snapshot.Generation, _currentRunId, out _)) return;
        StatusText.Text = "本地翻译已开始，但共享状态未能确认；请勿从其他面板重复开始。";
    }

    private void PublishCoordinatorPaused(bool paused)
    {
        if (_sessionLedger is null) return;
        var current = _sessionLedger.Snapshot;
        if (current.State is not (SessionCoordinatorStates.Running or SessionCoordinatorStates.Paused)) return;
        _sessionLedger.TrySetPaused(current.Generation, current.SessionId, current.Revision, paused, out _);
    }

    private void PublishCoordinatorStop(bool saved)
    {
        if (_sessionLedger is null) return;
        PublishCoordinatorText();
        var current = _sessionLedger.Snapshot;
        if (current.State is SessionCoordinatorStates.Idle or SessionCoordinatorStates.Saved) return;
        if (saved)
        {
            if (current.State != SessionCoordinatorStates.Stopping)
                _sessionLedger.TryBeginStop(current.Generation, current.SessionId, out _);
            var reason = _terminalReason.First is { Source: not "user-stop" } terminal ? terminal.SafeDescription : null;
            _sessionLedger.TryMarkSaved(current.Generation, current.SessionId, out _, reason);
            StopCoordinatorPipeMonitor();
        }
        else _sessionLedger.TryMarkRecoveryRequired(current.Generation, current.SessionId,
            "停止、声音恢复或历史保存尚未确认。", out _);
    }

    private void PublishCoordinatorStopping()
    {
        if (_sessionLedger is null) return;
        var current = _sessionLedger.Snapshot;
        if (current.State is SessionCoordinatorStates.Running or SessionCoordinatorStates.Paused)
            _sessionLedger.TryBeginStop(current.Generation, current.SessionId, out _);
    }

    private async Task StopSessionCoordinatorAsync()
    {
        StopCoordinatorPipeMonitor();
        if (_sessionCoordinator is null) return;
        var server = _sessionCoordinator;
        _sessionCoordinator = null;
        await server.DisposeAsync();
    }

    private void StartCoordinatorPipeMonitor()
    {
        _coordinatorPipeMonitor ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _coordinatorPipeMonitor.Tick -= CoordinatorPipeMonitorTick;
        _coordinatorPipeMonitor.Tick += CoordinatorPipeMonitorTick;
        _coordinatorPipeMonitor.Start();
    }

    private void StopCoordinatorPipeMonitor()
    {
        _coordinatorPipeMonitor?.Stop();
        _coordinatorPipeOwnerPid = null;
        _coordinatorPipeOwnerCreated = null;
        _coordinatorPipeOwnerLost = false;
        _coordinatorSourceKind = null;
        _coordinatorDesktopRequestId = null;
    }

    private async void CoordinatorPipeMonitorTick(object? sender, EventArgs e)
    {
        if (_coordinatorPipeMonitorBusy || _coordinatorPipeOwnerPid is not { } pid || _coordinatorPipeOwnerCreated is not { } created) return;
        var ownerAlive = false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            ownerAlive = !process.HasExited && process.StartTime.ToUniversalTime().ToFileTimeUtc() == created &&
                string.Equals(process.MainModule?.FileName, Path.Combine(AppContext.BaseDirectory, "StudySub.ExtensionHost.exe"), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
        var routeExited = false;
        try { routeExited = _audioRoute?.HasExited == true; }
        catch (InvalidOperationException) { routeExited = true; }
        if (!ownerAlive || routeExited) _coordinatorPipeOwnerLost = true;
        if (!_coordinatorPipeOwnerLost || _stopping) return;
        if (_starting) { StatusText.Text = "浏览器声音连接已中断；正在确认并安全收尾。"; return; }
        if (!_running) { StopCoordinatorPipeMonitor(); return; }
        _coordinatorPipeMonitorBusy = true;
        try
        {
            await StopAsync(CaptionTerminalReason.Create("source-disconnected", "browser-pipe-owner-exited", "浏览器音源连接已结束，本次翻译正在保存。"));
            if (!_running) StopCoordinatorPipeMonitor();
        }
        finally { _coordinatorPipeMonitorBusy = false; }
    }

    private void PublishCoordinatorText()
    {
        if (_sessionLedger is null || _currentRunId is null || _active is null) return;
        _sessionLedger.TryUpdateText(_sessionLedger.Snapshot.Generation, _currentRunId,
            LiveOriginal.Text, LiveChinese.Text, StatusText.Text, _active.Records.Count,
            _active.Records.TakeLast(10).Select(record => new SessionCoordinatorCaption(record.SourceText, record.TranslationText)).ToArray(), out _);
    }
}
