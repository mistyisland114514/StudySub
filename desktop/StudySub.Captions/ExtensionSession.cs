using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using StudySub.Captions.Core;

namespace StudySub.Captions;

public partial class MainWindow
{
    private string? _extensionSessionId;
    private object ExtensionSnapshot()
    {
        var bridge = _bridge.CachedSnapshot;
        return new {
            session_id = _extensionSessionId,
            running = _running, paused = _paused, systemCaptionsBackground = bridge.IsBackground,
            waitingForCaptionText = bridge.WaitingForCaptionText, trayAvailable = _tray?.Visible == true,
            dualOverlaysVisible = _overlay?.IsVisible == true, source = LiveOriginal.Text,
            chinese = LiveChinese.Text, status = StatusText.Text, total = _active?.Records.Count ?? 0,
            routeRunId = _audioRoute?.RunId ?? _currentRunId,
            routeCaptionPid = _audioRoute?.CaptionIdentity?.ProcessId,
            routeCaptionCreated = _audioRoute?.CaptionIdentity?.CreatedFileTimeUtc,
            bridgeBoundPid = bridge.ProcessId,
            bridgeBoundCreated = bridge.ProcessCreatedFileTimeUtc,
            bridgeWindowHandle = bridge.WindowHandle,
            bridgeCaptionTextBlockFound = bridge.CaptionTextNodeFound,
            terminalReason = _terminalReason.First?.ToWire(),
            sessionLabel = _active?.DisplayTitle,
            records = _active?.Records.TakeLast(20).Select(r => new { source = r.SourceText, chinese = r.TranslationText }).ToArray()
        };
    }
    private sealed record ExtensionRequest(int HostPid, long HostCreated, string? PipeName, int SampleRate, string Title,
        string? SourceKind = null, int? TargetPid = null, long? TargetCreated = null, string? MicrophoneId = null);
    private async Task RunExtensionSessionAsync(string id)
    {
        CaptionStartupTrace.Write("extension-session-enter", new { sessionIdValid = Guid.TryParseExact(id, "N", out _) });
        if (!Guid.TryParseExact(id, "N", out _)) { StatusText.Text = "无效扩展会话。"; Close(); return; }
        _extensionSessionId = id;
        var directory = Path.Combine(RuntimePaths.Resolve(AppContext.BaseDirectory).ExtensionDirectory, id);
        void Write(string name, object value)
        {
            var path = Path.Combine(directory, name);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, SessionStore.JsonOptions));
            File.Move(path + ".tmp", path, true);
        }
        Process? host = null;
        try
        {
            if (_sessions.Count > 0) { /* Existing local history remains in the desktop UI. */ }
            var request = JsonSerializer.Deserialize<ExtensionRequest>(File.ReadAllText(Path.Combine(directory, "request.json")))
                ?? throw new InvalidDataException("扩展启动参数无效。");
            var kind = request.SourceKind is null ? AudioSourceKind.BrowserTab :
                SourceDescriptor.TryParseWireKind(request.SourceKind, out var parsed) ? parsed : throw new InvalidDataException("扩展音源类型无效。");
            if (kind == AudioSourceKind.BrowserTab &&
                (request.PipeName != "studysub-tab-" + id || request.SampleRate is < 8000 or > 96000 || request.MicrophoneId is not null || request.TargetPid is not null || request.TargetCreated is not null))
                throw new InvalidDataException("扩展标签页声音参数无效。");
            if (kind != AudioSourceKind.BrowserTab && (request.PipeName is not null || request.SampleRate != 0))
                throw new InvalidDataException("非标签页音源不得传递浏览器 PCM 通道参数。");
            if (kind == AudioSourceKind.Application && (request.TargetPid is null or <= 0 || request.TargetCreated is null || request.MicrophoneId is not null))
                throw new InvalidDataException("扩展指定应用身份参数无效。");
            if (kind == AudioSourceKind.Microphone && (string.IsNullOrWhiteSpace(request.MicrophoneId) || request.TargetPid is not null || request.TargetCreated is not null))
                throw new InvalidDataException("扩展麦克风设备身份参数无效。");
            if (kind == AudioSourceKind.SystemPlayback && (request.TargetPid is not null || request.TargetCreated is not null || request.MicrophoneId is not null))
                throw new InvalidDataException("系统整体声音请求包含不允许的设备身份。");
            host = Process.GetProcessById(request.HostPid);
            if (host.StartTime.ToUniversalTime().ToFileTimeUtc() != request.HostCreated || host.HasExited)
                throw new InvalidOperationException("扩展连接已退出。");
            if (AudioRouteClient.RecoveryPending) await AudioRouteClient.RecoverAsync();
            TitleBox.Text = request.Title;
            SourceMode.SelectedIndex = kind switch
            {
                AudioSourceKind.SystemPlayback => 0,
                AudioSourceKind.Microphone => 2,
                _ => 1
            };
            if (kind == AudioSourceKind.SystemPlayback)
            {
                ApplicationBox.ItemsSource = null;
                ApplicationBox.SelectedItem = null;
            }
            else
            {
                var selected = kind switch
                {
                    AudioSourceKind.BrowserTab => new AudioApplication(0, 0, request.Title, null, request.PipeName, request.SampleRate),
                    AudioSourceKind.Application => new AudioApplication(request.TargetPid!.Value, request.TargetCreated!.Value, request.Title),
                    AudioSourceKind.Microphone => new AudioApplication(0, 0, request.Title, request.MicrophoneId),
                    _ => throw new InvalidDataException("不支持的扩展音源。")
                };
                ApplicationBox.ItemsSource = new[] { selected };
                ApplicationBox.SelectedIndex = 0;
            }
            StartClick(this, new RoutedEventArgs());
            while (_starting) await Task.Delay(100);
            if (!_running) throw new InvalidOperationException(StatusText.Text);
            var currentProcess = Process.GetCurrentProcess();
            var appCreatedFileTimeUtc = currentProcess.StartTime.ToUniversalTime().ToFileTimeUtc();
            Write("ready.json", new { ready = true, appPid = Environment.ProcessId, appCreatedFileTimeUtc });
            CaptionStartupTrace.Write("extension-session-ready", new { appPid = Environment.ProcessId, appCreatedFileTimeUtc, sourceKind = SourceDescriptor.ToWireKind(kind) });
            var lastCommand = "";
            while (!host.HasExited && !_allowClose && !_extensionExiting)
            {
                try { Write("snapshot.json", ExtensionSnapshot()); }
                catch (Exception error)
                {
                    RecordStopReason(CaptionTerminalReason.Create("extension-snapshot", "write-snapshot", "扩展状态写入失败，正在保存当前记录并停止。", error));
                    throw;
                }
                var commandPath = Path.Combine(directory, "command.json");
                if (File.Exists(commandPath))
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(commandPath));
                    var command = json.RootElement; var commandId = command.GetProperty("id").GetString()!;
                    if (commandId != lastCommand)
                    {
                        lastCommand = commandId; var action = command.GetProperty("action").GetString();
                        object response;
                        try
                        {
                            if ((action is "set_paused" or "stop_save") &&
                                (!command.TryGetProperty("session_id", out var commandSession) || commandSession.GetString() != id))
                                throw new InvalidOperationException("会话已变化；已拒绝过期的浏览器控制请求。");
                            if (action == "stop")
                            {
                                while (_starting || _pausing || _stopping) await Task.Delay(50);
                                await StopAsync(CaptionTerminalReason.Create("user-stop", "extension-stop-command", "本次翻译已由用户停止。"));
                                if (_running || AudioRouteClient.RecoveryPending) throw new InvalidOperationException("本机翻译或声音恢复仍未确认，不能重置来源连接。");
                                response = new { ok = true, snapshot = ExtensionSnapshot() };
                            }
                            else if (action == "stop_save")
                            {
                                while (_starting || _pausing || _stopping) await Task.Delay(50);
                                var code = command.TryGetProperty("reason_code", out var reasonValue) && reasonValue.ValueKind == JsonValueKind.String ? reasonValue.GetString() : null;
                                await StopAsync(CaptionTerminalReason.FromBrowserStopCode(code));
                                if (_running || AudioRouteClient.RecoveryPending) throw new InvalidOperationException("本机翻译或声音恢复仍未确认，不能报告已保存。");
                                response = new { ok = true, state = "saved", snapshot = ExtensionSnapshot() };
                            }
                            else if (action == "finish") { if (_running || _starting || _pausing || _stopping || AudioRouteClient.RecoveryPending) throw new InvalidOperationException("请先停止并确认声音恢复。"); _extensionExiting = true; response = new { ok = true }; }
                            else if (action == "pause") { if (!_running) throw new InvalidOperationException("翻译已停止。"); PauseClick(this, new RoutedEventArgs()); while (_pausing) await Task.Delay(50); response = new { ok = true, paused = _paused, status = StatusText.Text }; }
                            else if (action == "set_paused")
                            {
                                if (!_running) throw new InvalidOperationException("翻译已停止。");
                                var desired = command.GetProperty("paused").GetBoolean();
                                if (_paused != desired) { PauseClick(this, new RoutedEventArgs()); while (_pausing) await Task.Delay(50); }
                                response = new { ok = true, state = _paused ? "paused" : "running", paused = _paused, session_id = id, status = StatusText.Text, snapshot = ExtensionSnapshot() };
                            }
                            else if (action == "settings") { _ = Dispatcher.BeginInvoke(new Action(() => TranslationSettingsClick(this, new RoutedEventArgs()))); response = new { ok = true }; }
                            else if (action == "show") { MainTabs.SelectedItem = HistoryTab; ShowMainPanel(); response = new { ok = true, historyVisible = IsVisible && ReferenceEquals(MainTabs.SelectedItem, HistoryTab) }; }
                            else if (action == "export")
                            {
                                if (_running || _pumping || _active is null) throw new InvalidOperationException("请先停止翻译并等待补译，再导出。");
                                var format = command.GetProperty("format").GetString()!;
                                if (format is not ("md" or "txt" or "csv" or "json" or "docx")) throw new InvalidDataException("无效格式。");
                                var path = Path.Combine(directory, "export." + format); SessionExporter.Write(_active, path, format);
                                if (new FileInfo(path).Length > 512000) throw new InvalidOperationException("记录较大，请在桌面历史窗口导出。");
                                response = new { ok = true, content = Convert.ToBase64String(File.ReadAllBytes(path)), format };
                            }
                            else throw new InvalidDataException("未知扩展命令。");
                        }
                        catch (Exception error) { response = new { ok = false, error = error.Message }; }
                        Write("reply-" + commandId + ".json", response);
                    }
                }
                await Task.Delay(300);
            }
        }
        catch (Exception error)
        {
            RecordStopReason(CaptionTerminalReason.Create("extension-loop", "session-loop", "扩展连接结束，正在保存当前记录。", error));
            if (Directory.Exists(directory))
            {
                try
                {
                    var reason = _terminalReason.First;
                    Write("error.json", new
                    {
                        error = reason?.SafeDescription ?? "扩展连接失败，正在保存当前记录。",
                        terminalReason = reason?.ToWire()
                    });
                }
                catch (Exception writeError)
                {
                    if (_currentRunId is not null) CaptionRunTrace.Write(AudioRouteClient.DirectoryPath, _currentRunId, "main", "extension-error-report-write-failed", new
                    { exceptionType = writeError.GetType().FullName, hresult = writeError.HResult });
                }
            }
        }
        finally
        {
            host?.Dispose();
            CaptionStartupTrace.Write("extension-session-finish-begin", new { });
            try { await FinishExtensionSessionAsync(CaptionTerminalReason.Create("source-disconnected", "host-disconnect", "扩展连接已断开，翻译正在停止。")); }
            finally
            {
                CaptionStartupTrace.Write("extension-session-finish-complete", new { });
            }
        }
    }

    private async Task FinishExtensionSessionAsync(CaptionTerminalReason? reason = null)
    {
        // Closing a panel can race a toolbar pause or the asynchronous stop.
        // Previously StopAsync/OnClosing both returned early, leaving a hidden
        // main window and its two unowned topmost caption windows alive forever.
        while (_starting || _pausing || _stopping) await Task.Delay(50);
        if (_running) await StopAsync(reason ?? CaptionTerminalReason.Create("extension-loop", "session-finish", "扩展会话正在结束。"));
        _extensionExiting = true;
        // A terminal error must remain visible until the user dismisses it;
        // if saving failed, keep the retry button and this process alive too.
        if (_overlay?.IsVisible == true && (_running || _terminalReason.First is { Source: not "user-stop" })) return;
        Close();
    }
}
