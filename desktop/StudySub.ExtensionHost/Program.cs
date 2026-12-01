using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using StudySub.Captions.Core;

internal static class Program
{
    const int MaximumMessage = 1024 * 1024;
    static NamedPipeServerStream? _pipe;
    static Process? _app;
    static Process? _settingsApp;
    static Process? _setupApp;
    static string? _directory;
    static bool _started;
    static AudioSourceKind? _startedSourceKind;
    static bool _sharedRuntime;
    static volatile bool _sharedPaused;
    static volatile bool _sharedFinished;
    static string? _sharedSessionId;
    static SessionCoordinatorClient? _sharedRuntimeClient;
    static CancellationTokenSource? _snapshotPushCancellation;
    static readonly SourceTokenRegistry SourceTokens = new();
    static readonly BrowserWindowPin WindowPin = new();
    static readonly SemaphoreSlim OutputLock = new(1);
    // Temporary opt-in diagnostics: timing and sequence numbers only, no audio or captions.
    static void AudioDiagnostic(string kind, int sequence, long elapsedMs, string phase = "")
    {
        var marker = Path.Combine(AppContext.BaseDirectory, "audio-diagnostics.flag");
        if (!File.Exists(marker)) return;
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "StudySub-audio-diagnostics-" + Environment.ProcessId + ".jsonl");
            if (File.Exists(path) && new FileInfo(path).Length > 4 * 1024 * 1024) return;
            File.AppendAllText(path, JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, kind, sequence, elapsedMs, phase }) + Environment.NewLine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    static readonly ConcurrentDictionary<string, TaskCompletionSource<BrowserControlResponse>> ControlCalls = new(StringComparer.Ordinal);
    static string? _connectionRole;
    static CancellationTokenSource? _controlStop;
    static Task? _controlServerTask;
    static TaskCompletionSource<bool>? _controlDescriptorReady;
    static TaskCompletionSource<bool>? _controlListenerReady;
    static string? _controlGeneration;
    static string? _controlNonce;
    static string? _claimedDesktopBindingId;
    static string? _claimedDesktopRequestId;
    static bool _claimedDesktopStartAttempted;
    static readonly Dictionary<string, BrowserControlResponse> ControlRecent = new(StringComparer.Ordinal);
    static BrowserControlPendingStore PendingDesktopStore => new(BrowserControlDescriptorDirectory);
    static bool UninstallMaintenancePending => UninstallMaintenanceGate.IsBlocked(
        File.Exists(Path.Combine(AppContext.BaseDirectory, "installed-mode.flag")),
        File.Exists(Path.Combine(AppContext.BaseDirectory, "uninstall-pending.flag")));
    static void TraceSyntheticStartup(string eventName, object details)
    {
        if (Environment.GetEnvironmentVariable("STUDYSUB_AUDIO_TRACE") != "synthetic") return;
        var directory = Environment.GetEnvironmentVariable("STUDYSUB_AUDIO_TRACE_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;
        try
        {
            Directory.CreateDirectory(directory);
            var line = JsonSerializer.Serialize(new { timestampUtc = DateTimeOffset.UtcNow, component = "extension-host", eventName, details });
            File.AppendAllText(Path.Combine(directory, "extension-host-startup.jsonl"), line + Environment.NewLine);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine("Optional synthetic startup trace could not be written: " + error.GetType().Name); }
    }
    static async Task Send(object message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        if (bytes.Length > MaximumMessage) throw new InvalidDataException("Response too large");
        await OutputLock.WaitAsync();
        try { var output = Console.OpenStandardOutput(); await output.WriteAsync(BitConverter.GetBytes(bytes.Length)); await output.WriteAsync(bytes); await output.FlushAsync(); }
        finally { OutputLock.Release(); }
    }
    static async Task<JsonDocument?> Read(Stream input)
    {
        var header = new byte[4]; var first = await input.ReadAsync(header.AsMemory(0, 1)); if (first == 0) return null;
        await input.ReadExactlyAsync(header.AsMemory(1)); var size = BitConverter.ToInt32(header);
        if (size is <= 0 or > MaximumMessage) throw new InvalidDataException("Invalid native message size");
        var body = new byte[size]; await input.ReadExactlyAsync(body); return JsonDocument.Parse(body);
    }

    static async Task StartBrowserControlAsync()
    {
        if (_controlServerTask is { IsCompleted: false }) return;
        _controlStop?.Cancel(); _controlStop?.Dispose(); _controlStop = new CancellationTokenSource();
        _controlGeneration = BrowserControlProtocol.CreateSecret(16);
        _controlNonce = BrowserControlProtocol.CreateSecret();
        _controlDescriptorReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _controlListenerReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = _controlStop.Token;
        _controlServerTask = Task.Run(() => BrowserControlServiceAsync(token));
        var descriptorReady = _controlDescriptorReady.Task;
        var listenerReady = _controlListenerReady.Task;
        var readyTask = Task.WhenAll(descriptorReady, listenerReady);
        var startupDeadline = Task.Delay(TimeSpan.FromSeconds(3), token);
        var completed = await Task.WhenAny(readyTask, _controlServerTask, startupDeadline);
        if (completed == _controlServerTask)
        {
            await _controlServerTask; // Preserve the original startup exception and phase.
            throw new InvalidOperationException("Browser control service ended before becoming ready.");
        }
        if (completed == startupDeadline)
        {
            token.ThrowIfCancellationRequested();
            var missing = new List<string>(2);
            if (!descriptorReady.IsCompletedSuccessfully) missing.Add("descriptor-publication");
            if (!listenerReady.IsCompletedSuccessfully) missing.Add("pipe-listener");
            throw new TimeoutException("Browser control startup timed out waiting for: " + string.Join(",", missing));
        }
        await readyTask;
        var theme = ReadThemePreference();
        await Send(new { type = "control_ready", protocol = BrowserControlProtocol.CurrentVersion, generation = _controlGeneration,
            theme = UiThemeResolver.ToWireName(theme.Theme), themeRevision = theme.Revision });
    }

    static UiThemePreferenceSnapshot ReadThemePreference() =>
        new UiThemePreferenceStore(RuntimePaths.Resolve(AppContext.BaseDirectory).ConfigDirectory).LoadSnapshot();

    static async Task HandleThemeMessage(JsonElement message)
    {
        var requestId = message.TryGetProperty("requestId", out var requestElement) ? requestElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 80)
            throw new InvalidDataException("Theme request ID is invalid.");
        var store = new UiThemePreferenceStore(RuntimePaths.Resolve(AppContext.BaseDirectory).ConfigDirectory);
        var accepted = true;
        UiThemePreferenceSnapshot snapshot;
        if (message.GetProperty("type").GetString() == "theme_get") snapshot = store.LoadSnapshot();
        else
        {
            var themeName = message.TryGetProperty("theme", out var themeElement) ? themeElement.GetString() : null;
            if (!UiThemeResolver.TryParseWireName(themeName, out var choice))
                throw new InvalidDataException("Unsupported theme value.");
            if (!message.TryGetProperty("baseRevision", out var revisionElement) || !revisionElement.TryGetInt64(out var revision) || revision < 0)
                throw new InvalidDataException("Theme revision is invalid.");
            accepted = store.TrySave(choice, revision, out snapshot);
        }
        await Send(new { type = "theme_state", requestId, accepted,
            theme = UiThemeResolver.ToWireName(snapshot.Theme), themeRevision = snapshot.Revision });
    }

    static string BrowserControlDescriptorDirectory => Path.Combine(RuntimePaths.Resolve(AppContext.BaseDirectory).DataDirectory, "control");
    static string BrowserControlDescriptorPath => Path.Combine(BrowserControlDescriptorDirectory,
        $"browser-control-{_controlGeneration}.json");

    static async Task BrowserControlServiceAsync(CancellationToken cancellationToken)
    {
        using var serviceStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewalTask = Task.Run(() => RenewBrowserControlDescriptorAsync(serviceStop.Token));
        var pipeTask = BrowserControlPipeLoopAsync(serviceStop.Token);
        try
        {
            var completed = await Task.WhenAny(pipeTask, renewalTask);
            if (completed == renewalTask)
            {
                // Descriptor renewal is part of discovery, not optional telemetry. If it
                // fails, stop accepting stale control connections and surface the error.
                try { await renewalTask; }
                finally { serviceStop.Cancel(); }
                await pipeTask;
            }
            else
            {
                serviceStop.Cancel();
                await pipeTask;
                await renewalTask;
            }
        }
        finally
        {
            serviceStop.Cancel();
            try { await renewalTask; } catch (OperationCanceledException) { }
            try { await pipeTask; } catch (OperationCanceledException) { }
        }
    }

    static async Task RenewBrowserControlDescriptorAsync(CancellationToken cancellationToken)
    {
        var process = Process.GetCurrentProcess();
        var created = process.StartTime.ToUniversalTime().ToFileTimeUtc();
        var hostPath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "StudySub.ExtensionHost.exe");
        var path = BrowserControlDescriptorPath;
        Directory.CreateDirectory(BrowserControlDescriptorDirectory);
        while (!cancellationToken.IsCancellationRequested)
        {
            var descriptor = new BrowserControlDiscovery(BrowserControlProtocol.CurrentVersion, "StudySub.Control." + _controlGeneration,
                process.Id, created, hostPath, _controlNonce!, _controlGeneration!,
                DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
            var temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, BrowserControlProtocol.Serialize(descriptor), cancellationToken);
            File.Move(temp, path, true);
            _controlDescriptorReady?.TrySetResult(true);
            var removed = PendingDesktopStore.Prune(DateTimeOffset.UtcNow);
            foreach (var item in removed.Where(item => !item.Claimed))
            {
                try { await Send(new { type = "control_cancel_pending", requestId = item.RequestId, bindingId = item.BindingId, state = item.State }); }
                catch (Exception error) when (error is IOException or InvalidOperationException)
                { TraceSyntheticStartup("expired-desktop-pending-notice-failed", new { exceptionType = error.GetType().Name }); }
            }
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    static async Task BrowserControlPipeLoopAsync(CancellationToken cancellationToken)
    {
        var clientPath = Path.Combine(AppContext.BaseDirectory, "StudySub.Captions.exe");
        var pipeName = "StudySub.Control." + _controlGeneration;
        var descriptorPath = BrowserControlDescriptorPath;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);
                _controlListenerReady?.TrySetResult(true);
                using (var waitLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    var wait = server.WaitForConnectionAsync(waitLifetime.Token);
                    var refresh = Task.Delay(TimeSpan.FromSeconds(20), cancellationToken);
                    var completed = await Task.WhenAny(wait, refresh);
                    if (completed == refresh)
                    {
                        waitLifetime.Cancel();
                        try { await wait; }
                        catch (OperationCanceledException) when (waitLifetime.IsCancellationRequested) { }
                        catch (IOException) when (waitLifetime.IsCancellationRequested) { }
                        continue;
                    }
                    await wait;
                }
                try
                {
                    using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var handshake = await BrowserControlProtocol.ReadFrameAsync<BrowserControlHandshake>(server, handshakeTimeout.Token);
                    if (handshake is null || string.IsNullOrWhiteSpace(handshake.ClientExecutablePath) ||
                        !StringComparer.Ordinal.Equals(handshake.Nonce, _controlNonce) ||
                        !StringComparer.Ordinal.Equals(handshake.Generation, _controlGeneration) ||
                        !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(handshake.ClientExecutablePath), Path.GetFullPath(clientPath)) ||
                        !BrowserControlPipeIdentity.IsExpectedClient(server, handshake.ClientProcessId,
                            handshake.ClientCreatedFileTimeUtc, clientPath))
                        throw new UnauthorizedAccessException("Browser control client identity rejected.");
                    using var frameTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    frameTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var call = await BrowserControlProtocol.ReadFrameAsync<BrowserControlPipeCall>(server, frameTimeout.Token);
                    var request = BrowserControlProtocol.ValidateCall(call, _controlNonce, _controlGeneration);
                    var response = await ForwardControlCallAsync(request, handshake, cancellationToken);
                    using var responseTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    responseTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                    await BrowserControlProtocol.WriteFrameAsync(server, response, responseTimeout.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or OperationCanceledException or ArgumentException)
                { TraceSyntheticStartup("control-client-rejected", new { exceptionType = error.GetType().Name, hresult = error.HResult }); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            try
            {
                if (File.Exists(descriptorPath))
                {
                    var current = JsonSerializer.Deserialize<BrowserControlDiscovery>(await File.ReadAllTextAsync(descriptorPath),
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (current?.Generation == _controlGeneration) File.Delete(descriptorPath);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        }
    }

    static TimeSpan ControlDeadline(string operation) => operation switch
    {
        "stop_save" or "set_paused" => TimeSpan.FromSeconds(80),
        "prepare_start" => TimeSpan.FromSeconds(20),
        _ => TimeSpan.FromSeconds(10)
    };

    static async Task<BrowserControlResponse> ForwardControlCallAsync(BrowserControlRequest request,
        BrowserControlHandshake client, CancellationToken cancellationToken)
    {
        if (ControlRecent.TryGetValue(request.RequestId, out var cached)) return cached;
        var effectiveRequest = request;
        BrowserControlPendingBinding? pendingStart = null;
        if (request.Operation == "prepare_start")
        {
            if (UninstallMaintenancePending)
                return new BrowserControlResponse(request.RequestId, request.Generation, false, "failed_before_start",
                    Error: "StudySub is preparing to uninstall; new capture is unavailable.");
            var bindingId = BrowserControlProtocol.CreateSecret(16);
            pendingStart = PendingDesktopStore.Prepare(new BrowserControlPendingBinding(request.RequestId, bindingId,
                client.ClientProcessId, client.ClientCreatedFileTimeUtc, Path.GetFullPath(client.ClientExecutablePath),
                DateTimeOffset.UtcNow.AddSeconds(90).ToUnixTimeMilliseconds(), false));
            var data = request.Data.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(request.Data.GetRawText()) ?? new()
                : new Dictionary<string, JsonElement>();
            data["desktopBindingId"] = JsonSerializer.SerializeToElement(bindingId);
            effectiveRequest = request with { Data = JsonSerializer.SerializeToElement(data) };
        }
        else if (request.Operation == "cancel_pending")
        {
            var pendingRequestId = request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("requestId", out var idValue)
                ? idValue.GetString() : null;
            if (string.IsNullOrWhiteSpace(pendingRequestId))
                return new BrowserControlResponse(request.RequestId, request.Generation, false, "failed", Error: "pending-request-id-required");
            var result = PendingDesktopStore.CancelPending(pendingRequestId, client.ClientProcessId,
                client.ClientCreatedFileTimeUtc, client.ClientExecutablePath, DateTimeOffset.UtcNow);
            if (!result.Owned)
                return new BrowserControlResponse(request.RequestId, request.Generation, false, result.State, Error: "pending-request-unknown-or-not-owned");
            if (result.State is BrowserControlPendingStates.Cancelled or BrowserControlPendingStates.ExpiredUnclaimed)
            {
                try { await Send(new { type = "control_cancel_pending", requestId = pendingRequestId,
                    bindingId = PendingDesktopStore.FindRequestOwned(pendingRequestId, client.ClientProcessId, client.ClientCreatedFileTimeUtc, client.ClientExecutablePath)?.BindingId,
                    state = result.State }); }
                catch (Exception error) when (error is IOException or InvalidOperationException)
                { TraceSyntheticStartup("desktop-pending-cancel-notice-failed", new { exceptionType = error.GetType().Name }); }
            }
            var terminalResponse = new BrowserControlResponse(request.RequestId, request.Generation, true, result.State,
                result.SessionId, JsonSerializer.SerializeToElement(new { pendingRequestId }));
            ControlRecent[request.RequestId] = terminalResponse;
            return terminalResponse;
        }
        var pending = new TaskCompletionSource<BrowserControlResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!ControlCalls.TryAdd(request.RequestId, pending)) throw new InvalidOperationException("Duplicate browser control request.");
        try
        {
            await Send(new { type = "control_request", requestId = effectiveRequest.RequestId, generation = effectiveRequest.Generation,
                operation = effectiveRequest.Operation, sessionId = effectiveRequest.SessionId, data = effectiveRequest.Data.ValueKind == JsonValueKind.Undefined ? (object?)null : effectiveRequest.Data });
            using var operationDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            operationDeadline.CancelAfter(ControlDeadline(request.Operation));
            BrowserControlResponse response;
            try { response = await pending.Task.WaitAsync(operationDeadline.Token); }
            catch
            {
                if (pendingStart is not null) PendingDesktopStore.TryCancel(pendingStart.RequestId, client.ClientProcessId, client.ClientCreatedFileTimeUtc, client.ClientExecutablePath);
                throw;
            }
            if (pendingStart is not null)
            {
                if (!response.Ok) PendingDesktopStore.CancelPending(pendingStart.RequestId, client.ClientProcessId, client.ClientCreatedFileTimeUtc,
                    client.ClientExecutablePath, DateTimeOffset.UtcNow);
                else if (response.Data.ValueKind == JsonValueKind.Object && response.Data.TryGetProperty("targetContextId", out var contextId))
                    PendingDesktopStore.SetTargetContext(pendingStart.BindingId, contextId.GetString());
            }
            if (response.Ok && request.Operation == "get_state" && request.Data.ValueKind == JsonValueKind.Object &&
                request.Data.TryGetProperty("pendingRequestId", out var pendingRequest) && pendingRequest.GetString() is string pendingId &&
                PendingStateFromResponse(response.State) is string pendingState)
                PendingDesktopStore.TrySetRequestState(pendingId, client.ClientProcessId, client.ClientCreatedFileTimeUtc,
                    client.ClientExecutablePath, pendingState, response.SessionId);
            if (response.Ok && (request.Operation is "set_paused" or "stop_save") && _claimedDesktopBindingId is { } claimedBinding &&
                PendingStateFromResponse(response.State) is string sessionState)
                PendingDesktopStore.TrySetBindingState(claimedBinding, sessionState, response.SessionId);
            ControlRecent[request.RequestId] = response;
            while (ControlRecent.Count > 64) ControlRecent.Remove(ControlRecent.Keys.First());
            return response;
        }
        finally { ControlCalls.TryRemove(request.RequestId, out _); }
    }

    static string? PendingStateFromResponse(string state) => state switch
    {
        "claimed" => BrowserControlPendingStates.Claimed,
        "starting" => BrowserControlPendingStates.Starting,
        "running" => BrowserControlPendingStates.Running,
        "paused" => BrowserControlPendingStates.Paused,
        "saved" => BrowserControlPendingStates.Saved,
        "failed_before_start" => BrowserControlPendingStates.FailedBeforeStart,
        "unknown" => BrowserControlPendingStates.Unknown,
        _ => null
    };

    static void CompleteControlCall(JsonElement message)
    {
        var response = message.Deserialize<BrowserControlResponse>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (response is not null && StringComparer.Ordinal.Equals(response.Generation, _controlGeneration) &&
            ControlCalls.TryGetValue(response.RequestId, out var pending)) pending.TrySetResult(response);
    }
    static async Task<JsonDocument> WaitFile(string name, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            var error = Path.Combine(_directory!, "error.json");
            if (File.Exists(error))
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(error));
                    throw new InvalidOperationException(ExtensionStartupErrorProtocol.GetMessage(document.RootElement));
                }
                catch (JsonException)
                {
                    throw new InvalidOperationException(ExtensionStartupErrorProtocol.GenericFailure);
                }
            }
            if (_app?.HasExited == true) throw new InvalidOperationException("桌面字幕组件已退出。");
            var path = Path.Combine(_directory!, name);
            if (File.Exists(path)) { try { return JsonDocument.Parse(File.ReadAllText(path)); } catch (IOException) { } }
            await Task.Delay(100);
        }
        throw new TimeoutException("本地字幕组件响应超时。");
    }
    static async Task Start(JsonElement message)
    {
        if (UninstallMaintenancePending) throw new InvalidOperationException("StudySub is preparing to uninstall; new capture is unavailable.");
        if (_setupApp is { HasExited: false }) throw new InvalidOperationException("请先关闭首次设置窗口，再开始标签页捕获。");
        if (_started || _app is not null) throw new InvalidOperationException("已有扩展会话，请先停止并保存，再重置连接。");
        var hasDesktopBinding = message.TryGetProperty("desktop_binding_id", out var bindingElement);
        var desktopBindingId = hasDesktopBinding ? bindingElement.GetString() : null;
        var desktopRequestId = message.TryGetProperty("desktop_request_id", out var requestElement) ? requestElement.GetString() : null;
        if (_claimedDesktopBindingId is not null)
        {
            if (_claimedDesktopStartAttempted || !StringComparer.Ordinal.Equals(desktopBindingId, _claimedDesktopBindingId) ||
                !StringComparer.Ordinal.Equals(desktopRequestId, _claimedDesktopRequestId))
                throw new InvalidOperationException("桌面授权已消费或已变化，请重新从桌面准备标签页请求。");
            _claimedDesktopStartAttempted = true;
        }
        else if (hasDesktopBinding)
            throw new InvalidOperationException("桌面标签页授权无效，请重新发起请求。");
        var legacyTabStart = !message.TryGetProperty("source_kind", out var kindElement);
        var kindText = legacyTabStart ? "browser-tab" : kindElement.GetString();
        if (!SourceDescriptor.TryParseWireKind(kindText, out var kind)) throw new InvalidDataException("不支持所选声音来源，请刷新来源列表。");
        SourceDescriptor source;
        if (legacyTabStart)
            source = SourceDescriptor.Create(AudioSourceKind.BrowserTab, "浏览器标签页", DateTimeOffset.UtcNow.AddMinutes(1));
        else
        {
            var token = message.TryGetProperty("source_token", out var tokenElement) ? tokenElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("缺少声音来源令牌，请刷新来源列表后重试。");
            if (!SourceTokens.TryResolve(token, kind, DateTimeOffset.UtcNow, out var resolved, out var tokenFailure) || resolved is null)
                throw new InvalidOperationException("声音来源已过期或无效（" + tokenFailure + "），请刷新来源列表后重试。");
            source = resolved;
        }
        ValidateSourceStillPresent(source);
        var dependencies = await CheckDependencies(kind);
        if (dependencies.Readiness != DependencyReadiness.Ready)
            throw new InvalidOperationException("所选声音来源依赖尚未就绪。请先运行 StudySub 设置检查；当前不会开始捕获。" +
                (dependencies.Missing.Count > 0 ? " " + string.Join("；", dependencies.Missing.Select(item => item.Message)) : " 状态未知：" + string.Join("、", dependencies.Unknown)));
        if (_settingsApp is { HasExited: false }) throw new InvalidOperationException("请先保存并关闭翻译设置窗口，再开始翻译。");
        var isTab = kind == AudioSourceKind.BrowserTab;
        var rate = isTab && message.TryGetProperty("sample_rate", out var rateElement) ? rateElement.GetInt32() : 0;
        if (isTab && rate is < 8000 or > 96000) throw new InvalidDataException("Invalid sample rate");
        if (!isTab && message.TryGetProperty("sample_rate", out _)) throw new InvalidDataException("非标签页音源不能提交浏览器音频参数。");
        var title = message.TryGetProperty("title", out var text) ? text.GetString() ?? "网页翻译" : "网页翻译";
        title = new string(title.Where(c => !char.IsControl(c)).Take(100).ToArray());
        if (source.Kind == AudioSourceKind.Application || source.Kind == AudioSourceKind.Microphone) title = source.Label;
        var id = Guid.NewGuid().ToString("N"); var pipeName = isTab ? "studysub-tab-" + id : null;
        if (!isTab)
        {
            await StartSharedRuntimeAsync(kind, source, title);
            return;
        }
        _pipe = new NamedPipeServerStream(pipeName!, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 65536, 65536);
        var pipeConnection = _pipe.WaitForConnectionAsync();
        if (kind == AudioSourceKind.BrowserTab && _claimedDesktopBindingId is { } startingBinding)
            PendingDesktopStore.TrySetBindingState(startingBinding, BrowserControlPendingStates.Starting);
        try
        {
            await StartSharedRuntimeAsync(kind, source, title, pipeName, rate, pipeConnection, desktopRequestId, desktopBindingId);
        }
        catch
        {
            if (_sharedRuntime && _sharedSessionId is not null)
            {
                try { await SessionClient().RequestAsync("stop_save", _sharedSessionId, timeout: TimeSpan.FromSeconds(65)); }
                catch { /* The WPF owner monitor retains and recovers an unconfirmed session. */ }
            }
            _pipe?.Dispose(); _pipe = null;
            throw;
        }
    }

    static string SessionCoordinatorDescriptorPath => Path.Combine(RuntimePaths.Resolve(AppContext.BaseDirectory).DataDirectory,
        "control", "session-coordinator.json");
    static string CaptionsExecutablePath => Path.Combine(AppContext.BaseDirectory, "StudySub.Captions.exe");
    static SessionCoordinatorClient SessionClient() => _sharedRuntimeClient ??= new SessionCoordinatorClient(
        SessionCoordinatorDescriptorPath, CaptionsExecutablePath);

    static async Task<SessionCoordinatorResponse> ConnectOrStartRuntimeAsync(CancellationToken cancellationToken = default)
    {
        var client = SessionClient();
        try { return await client.RequestAsync("get_state", timeout: TimeSpan.FromSeconds(2), cancellationToken: cancellationToken); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                                      System.Text.Json.JsonException or OperationCanceledException or ArgumentException)
        {
            if (error is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            var info = new ProcessStartInfo(CaptionsExecutablePath) { UseShellExecute = false, CreateNoWindow = false };
            info.ArgumentList.Add("--runtime");
            _ = Process.Start(info) ?? throw new InvalidOperationException("StudySub 主程序无法启动。");
        }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        Exception? lastError = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return await client.RequestAsync("get_state", timeout: TimeSpan.FromSeconds(2), cancellationToken: cancellationToken); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                                          System.Text.Json.JsonException or OperationCanceledException or ArgumentException)
            {
                if (error is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
                lastError = error;
            }
            await Task.Delay(250, cancellationToken);
        }
        throw new TimeoutException("等待 StudySub 主会话服务超时。", lastError);
    }

    static async Task StartSharedRuntimeAsync(AudioSourceKind kind, SourceDescriptor source, string title,
        string? pipeName = null, int sampleRate = 0, Task? pipeConnection = null,
        string? desktopRequestId = null, string? desktopBindingId = null)
    {
        if ((kind == AudioSourceKind.BrowserTab) != (pipeName is not null) ||
            (pipeName is not null && (!System.Text.RegularExpressions.Regex.IsMatch(pipeName, "^studysub-tab-[a-f0-9]{32}$") || sampleRate is < 8000 or > 96000)))
            throw new InvalidDataException("浏览器音频管道参数无效。");
        var current = await ConnectOrStartRuntimeAsync();
        if (!current.Ok) throw new InvalidOperationException(current.Error ?? "StudySub 主会话当前不可用。");
        if (current.Snapshot.State is not (SessionCoordinatorStates.Idle or SessionCoordinatorStates.Saved))
            throw new InvalidOperationException("StudySub 已有会话正在运行或收尾，请先停止并保存。");
        var data = JsonSerializer.SerializeToElement(new
        {
            sourceKind = SourceDescriptor.ToWireKind(kind), sourceLabel = source.Label,
            processId = source.ProcessId, processCreatedFileTimeUtc = source.ProcessCreatedFileTimeUtc,
            deviceId = source.DeviceId, title, pipeName, sampleRate, desktopRequestId, desktopBindingId,
            ownerPid = pipeName is null ? (int?)null : Environment.ProcessId,
            ownerCreatedFileTimeUtc = pipeName is null ? (long?)null : Process.GetCurrentProcess().StartTime.ToUniversalTime().ToFileTimeUtc()
        });
        var result = await SessionClient().RequestAsync("start", data: data, timeout: TimeSpan.FromSeconds(85));
        if (!result.Ok || result.Snapshot.State is not (SessionCoordinatorStates.Running or SessionCoordinatorStates.Paused))
            throw new InvalidOperationException(result.Error ?? "StudySub 主会话未确认开始。");
        if (!Guid.TryParseExact(result.Snapshot.SessionId, "N", out _))
            throw new InvalidDataException("StudySub 返回的会话编号无效。");
        if (pipeConnection is not null) await pipeConnection.WaitAsync(TimeSpan.FromSeconds(8));
        _sharedRuntime = true; _sharedFinished = false;
        _sharedSessionId = result.Snapshot.SessionId;
        _sharedPaused = result.Snapshot.State == SessionCoordinatorStates.Paused;
        _started = true;
        _startedSourceKind = kind;
        await Send(new { type = "started", sample_rate = sampleRate, data = new
        { sample_rate = sampleRate, source_kind = SourceDescriptor.ToWireKind(kind), session_id = _sharedSessionId } });
        _snapshotPushCancellation?.Cancel(); _snapshotPushCancellation?.Dispose();
        _snapshotPushCancellation = new CancellationTokenSource();
        _ = PushNativeSnapshots(_snapshotPushCancellation.Token);
    }

    static async Task SendHelloAsync()
    {
        object? activeSession = null;
        try
        {
            var current = await SessionClient().RequestAsync("get_state", timeout: TimeSpan.FromSeconds(2));
            if (!current.Ok)
            {
                activeSession = new { state = "unknown", unknown = true, busy = true };
            }
            else if (current.Snapshot.State is not (SessionCoordinatorStates.Idle or SessionCoordinatorStates.Saved) &&
                     SourceDescriptor.TryParseWireKind(current.Snapshot.SourceKind, out var activeKind) && activeKind == AudioSourceKind.BrowserTab)
            {
                activeSession = new { state = "busy", busy = true, source_kind = current.Snapshot.SourceKind,
                    snapshot = ProjectSharedSnapshot(current.Snapshot) };
            }
            else if (current.Snapshot.State is not (SessionCoordinatorStates.Idle or SessionCoordinatorStates.Saved))
            {
                if (!SourceDescriptor.TryParseWireKind(current.Snapshot.SourceKind, out var kind))
                    activeSession = new { state = "unknown", unknown = true, busy = true };
                else
                {
                    _sharedRuntime = true; _sharedFinished = false;
                    _sharedSessionId = current.Snapshot.SessionId;
                    _sharedPaused = current.Snapshot.State == SessionCoordinatorStates.Paused;
                    _sharedRuntimeClient = SessionClient();
                    _started = true;
                    _startedSourceKind = kind;
                    activeSession = new { state = "running", busy = true, source_kind = current.Snapshot.SourceKind,
                        snapshot = ProjectSharedSnapshot(current.Snapshot) };
                    _snapshotPushCancellation?.Cancel(); _snapshotPushCancellation?.Dispose();
                    _snapshotPushCancellation = new CancellationTokenSource();
                    _ = PushNativeSnapshots(_snapshotPushCancellation.Token);
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                                      JsonException or OperationCanceledException or ArgumentException or TimeoutException)
        { activeSession = new { state = "unknown", unknown = true, busy = true, error = error.GetType().Name }; }
        await Send(new { type = "hello", protocol = 2, source_protocol = 1, version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "unknown", engine = "windows-captions",
            capabilities = new[] { "browser-tab", "system", "application", "microphone" }, active_session = activeSession });
    }

    static object ProjectSharedSnapshot(SessionCoordinatorSnapshot snapshot) => new
    {
        running = snapshot.State is not (SessionCoordinatorStates.Idle or SessionCoordinatorStates.Saved),
        paused = snapshot.State == SessionCoordinatorStates.Paused,
        total = snapshot.Total, records = snapshot.Records.Select(record => new { source = record.Source, chinese = record.Chinese }),
        source = snapshot.SourceText, chinese = snapshot.TranslationText,
        status = snapshot.Status, session_id = snapshot.SessionId, revision = snapshot.Revision,
        terminalReason = snapshot.TerminalReason is null ? null : new { source = "automatic-stop", safeDescription = snapshot.TerminalReason }
    };

    static async Task<object> HandleSharedRuntimeCommand(string type, JsonElement message)
    {
        var sessionId = _sharedSessionId ?? throw new InvalidOperationException("共享会话编号缺失。");
        if (message.TryGetProperty("session_id", out var suppliedSession) && suppliedSession.ValueKind == JsonValueKind.String &&
            !StringComparer.Ordinal.Equals(suppliedSession.GetString(), sessionId))
            throw new InvalidOperationException("翻译会话已变化，请刷新面板状态。");
        switch (type)
        {
            case "pause":
            case "set_paused":
            {
                var current = await SessionClient().RequestAsync("get_state", sessionId, timeout: TimeSpan.FromSeconds(3));
                var desiredPaused = type == "pause"
                    ? current.Snapshot.State != SessionCoordinatorStates.Paused
                    : message.TryGetProperty("paused", out var paused) && paused.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? paused.GetBoolean()
                        : throw new InvalidDataException("缺少明确的暂停状态。");
                var data = JsonSerializer.SerializeToElement(new { paused = desiredPaused });
                var changed = await SessionClient().RequestAsync("set_paused", sessionId, current.Snapshot.Revision, data,
                    TimeSpan.FromSeconds(50));
                if (!changed.Ok && (changed.Snapshot.State is SessionCoordinatorStates.Running or SessionCoordinatorStates.Paused) &&
                    changed.Snapshot.Paused != desiredPaused)
                    changed = await SessionClient().RequestAsync("set_paused", sessionId, changed.Snapshot.Revision, data,
                        TimeSpan.FromSeconds(50));
                if (!changed.Ok) throw new InvalidOperationException(changed.Error ?? "暂停状态未确认。");
                _sharedPaused = changed.Snapshot.State == SessionCoordinatorStates.Paused;
                return new { ok = true, paused = changed.Snapshot.Paused, snapshot = ProjectSharedSnapshot(changed.Snapshot) };
            }
            case "stop":
            case "stop_save":
            {
                _snapshotPushCancellation?.Cancel();
                var code = message.TryGetProperty("reason_code", out var reasonElement) && reasonElement.ValueKind == JsonValueKind.String ? reasonElement.GetString() : null;
                if (code is not (null or "user-stop" or "track-ended" or "audio-backlog" or "audio-error" or "idle-timeout")) throw new InvalidDataException("无效浏览器停止原因。");
                var stopped = await SessionClient().RequestAsync("stop_save", sessionId, data: JsonSerializer.SerializeToElement(new { reasonCode = code }), timeout: TimeSpan.FromSeconds(65));
                var projected = ProjectSharedSnapshot(stopped.Snapshot);
                if (stopped.Ok && stopped.Snapshot.State == SessionCoordinatorStates.Saved)
                {
                    _started = false; _startedSourceKind = null; _sharedPaused = false; _pipe?.Dispose(); _pipe = null;
                    if (_claimedDesktopBindingId is { } savedBinding)
                        PendingDesktopStore.TrySetBindingState(savedBinding, BrowserControlPendingStates.Saved, sessionId);
                }
                return new { ok = stopped.Ok, paused = false, snapshot = projected, error = stopped.Error };
            }
            case "show":
            {
                var shown = await SessionClient().RequestAsync("show_dashboard", sessionId, timeout: TimeSpan.FromSeconds(3));
                return new { ok = shown.Ok, paused = shown.Snapshot.Paused, snapshot = ProjectSharedSnapshot(shown.Snapshot), error = shown.Error };
            }
            case "export":
            {
                var format = message.TryGetProperty("format", out var formatValue) && formatValue.ValueKind == JsonValueKind.String
                    ? formatValue.GetString() : null;
                var data = JsonSerializer.SerializeToElement(new { format });
                var exported = await SessionClient().RequestAsync("export", sessionId, data: data, timeout: TimeSpan.FromSeconds(15));
                if (!exported.Ok) throw new InvalidOperationException(exported.Error ?? "导出未完成。");
                if (exported.Data.ValueKind != JsonValueKind.Object || !exported.Data.TryGetProperty("content", out var content) ||
                    content.ValueKind != JsonValueKind.String || !exported.Data.TryGetProperty("format", out var returnedFormat) ||
                    returnedFormat.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("导出内容不完整。");
                return new { ok = true, content = content.GetString(), format = returnedFormat.GetString() };
            }
            default:
                throw new InvalidOperationException("此操作暂不支持通过扩展面板控制共享会话。");
        }
    }

    static async Task PushNativeSnapshots(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && _started &&
               (_sharedRuntime || _directory is not null))
        {
            try
            {
                if (_sharedRuntime && _sharedSessionId is not null)
                {
                    var response = await SessionClient().RequestAsync("get_state", _sharedSessionId,
                        timeout: TimeSpan.FromSeconds(2), cancellationToken: cancellationToken);
                    _sharedPaused = response.Snapshot.State == SessionCoordinatorStates.Paused;
                    if (response.Snapshot.State is SessionCoordinatorStates.Saved or SessionCoordinatorStates.Idle) _sharedFinished = true;
                    await Send(new { type = "snapshot", data = ProjectSharedSnapshot(response.Snapshot) });
                    if (response.Snapshot.State is SessionCoordinatorStates.Saved or SessionCoordinatorStates.Idle)
                    {
                        _started = false; _startedSourceKind = null; _sharedPaused = false;
                        _pipe?.Dispose(); _pipe = null;
                        if (response.Snapshot.State == SessionCoordinatorStates.Saved && _claimedDesktopBindingId is { } savedBinding)
                            PendingDesktopStore.TrySetBindingState(savedBinding, BrowserControlPendingStates.Saved, _sharedSessionId);
                        break;
                    }
                }
                else
                {
                    var snapshotPath = Path.Combine(_directory!, "snapshot.json");
                    if (File.Exists(snapshotPath))
                    {
                        using var snapshot = JsonDocument.Parse(await File.ReadAllTextAsync(snapshotPath, cancellationToken));
                        await Send(new { type = "snapshot", data = snapshot.RootElement.Clone() });
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            { /* WPF atomically replaces the snapshot; a later poll can recover. */ }
            try { await Task.Delay(700, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    static void ValidateSourceStillPresent(SourceDescriptor source)
    {
        if (source.Kind == AudioSourceKind.Application)
        {
            try
            {
                using var process = Process.GetProcessById(source.ProcessId!.Value);
                if (!source.MatchesProcess(process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc(), !process.HasExited))
                    throw new InvalidOperationException("所选应用已退出或 PID 已被复用，请刷新来源列表。");
            }
            catch (ArgumentException) { throw new InvalidOperationException("所选应用已退出，请刷新来源列表。"); }
        }
        else if (source.Kind == AudioSourceKind.Microphone)
        {
            var current = ReadMicrophoneIdsAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (!current.Contains(source.DeviceId!, StringComparer.Ordinal))
                throw new InvalidOperationException("所选麦克风设备已不存在，请刷新来源列表；不会自动切换到其他设备。");
        }
    }

    static async Task<DependencyCheckResult> CheckDependencies(AudioSourceKind sourceKind)
    {
        var probe = await DependencyProbe.CheckAsync(sourceKind, AppContext.BaseDirectory,
            RuntimePaths.Resolve(AppContext.BaseDirectory), EnumeratePlaybackDevicesAsync);
        return probe.Check;
    }

    static async Task<IReadOnlyCollection<string>> EnumeratePlaybackDevicesAsync(CancellationToken cancellationToken)
    {
        var helper = Path.Combine(AppContext.BaseDirectory, "audio-helper", "StudySub.AudioRelay.exe");
        using var inventory = Process.Start(new ProcessStartInfo(helper, "inventory")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })
            ?? throw new InvalidOperationException("播放设备枚举进程未启动。");
        var output = inventory.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = inventory.StandardError.ReadToEndAsync(cancellationToken);
        try { await inventory.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(12), cancellationToken); }
        catch
        {
            try { if (!inventory.HasExited) inventory.Kill(entireProcessTree: true); } catch { }
            try { await inventory.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            throw;
        }
        if (inventory.ExitCode != 0) throw new InvalidOperationException("播放设备枚举返回失败：" + await error);
        using var devices = JsonDocument.Parse(await output);
        return devices.RootElement.GetProperty("devices").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString() ?? "").ToArray();
    }

    static async Task<IReadOnlyCollection<string>> ReadMicrophoneIdsAsync(CancellationToken cancellationToken)
    {
        var helper = Path.Combine(AppContext.BaseDirectory, "audio-helper", "StudySub.AudioRelay.exe");
        using var inventory = Process.Start(new ProcessStartInfo(helper, "inputs")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })
            ?? throw new InvalidOperationException("无法枚举麦克风设备。");
        var output = inventory.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = inventory.StandardError.ReadToEndAsync(cancellationToken);
        try { await inventory.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(12), cancellationToken); }
        catch
        {
            try { if (!inventory.HasExited) inventory.Kill(entireProcessTree: true); } catch { }
            try { await inventory.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            throw;
        }
        if (inventory.ExitCode != 0) throw new InvalidOperationException("麦克风设备枚举失败：" + await error);
        using var devices = JsonDocument.Parse(await output);
        return devices.RootElement.GetProperty("inputs").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString() ?? "").Where(id => id.Length > 0).ToArray();
    }

    static async Task EnumerateSources(AudioSourceKind requestedKind)
    {
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(2);
        // A failed refresh must not leave stale opaque choices usable in this host session.
        SourceTokens.Clear();
        var sources = new List<SourceDescriptor>();
        if (requestedKind is AudioSourceKind.BrowserTab or AudioSourceKind.SystemPlayback)
            sources.Add(SourceDescriptor.Create(requestedKind, requestedKind == AudioSourceKind.BrowserTab ? "当前浏览器标签页" : "默认系统整体声音", expiresAt));
        if (requestedKind == AudioSourceKind.Application)
        foreach (var process in AudioSessionInventory.Read())
            sources.Add(SourceDescriptor.Create(AudioSourceKind.Application,
                $"{process.Name} · PID {process.Pid}" + (process.Active ? "（音频会话活动）" : "（音频会话待机）"),
                expiresAt, process.Pid, process.Created));        var helper = Path.Combine(AppContext.BaseDirectory, "audio-helper", "StudySub.AudioRelay.exe");
        if (requestedKind == AudioSourceKind.Microphone)
        {
            if (!File.Exists(helper)) throw new InvalidOperationException("找不到本地音频枚举组件，麦克风列表状态无法确认。请先检查组件依赖。");
            try
            {
                var inputs = await ReadMicrophonesAsync();
                foreach (var (id, name, isDefault) in inputs)
                    sources.Add(SourceDescriptor.Create(AudioSourceKind.Microphone,
                        isDefault ? name + "（默认）" : name, expiresAt, deviceId: id));
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or JsonException or TimeoutException)
            { throw new InvalidOperationException("麦克风设备列表无法确认；未将枚举失败当作没有设备。请重试或检查本地音频组件。", error); }
        }
        var issued = SourceTokens.Replace(sources);
        await Send(new { type = "sources", data = new
        {
            source_protocol = 1, expires_at = expiresAt,
            sources = issued.Select(item => new { token = item.Token, kind = SourceDescriptor.ToWireKind(item.Kind), label = item.Label })
        } });
    }

    static async Task<(string Id, string Name, bool IsDefault)[]> ReadMicrophonesAsync()
    {
        var helper = Path.Combine(AppContext.BaseDirectory, "audio-helper", "StudySub.AudioRelay.exe");
        using var inventory = Process.Start(new ProcessStartInfo(helper, "inputs")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })
            ?? throw new InvalidOperationException("无法枚举麦克风设备。");
        var output = inventory.StandardOutput.ReadToEndAsync(); var error = inventory.StandardError.ReadToEndAsync();
        try { await inventory.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12)); }
        catch
        {
            try { if (!inventory.HasExited) inventory.Kill(entireProcessTree: true); } catch { }
            try { await inventory.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            throw;
        }
        if (inventory.ExitCode != 0) throw new InvalidOperationException("麦克风设备枚举失败：" + await error);
        using var json = JsonDocument.Parse(await output);
        var preferred = json.RootElement.GetProperty("defaultInputId").GetString();
        return json.RootElement.GetProperty("inputs").EnumerateArray()
            .Select(item => (item.GetProperty("id").GetString() ?? "", item.GetProperty("name").GetString() ?? "未知设备", item.GetProperty("id").GetString() == preferred))
            .Where(item => item.Item1.Length > 0).ToArray();
    }

    static async Task OpenSetup(JsonElement message)
    {
        if (_started)
            throw new InvalidOperationException("请先停止并保存当前标签页会话，再打开依赖设置。");
        var app = Path.Combine(AppContext.BaseDirectory, "StudySub.Captions.exe");
        if (!File.Exists(app)) throw new FileNotFoundException("找不到 StudySub 设置窗口程序。", app);
        var info = new ProcessStartInfo(app) { UseShellExecute = false };
        info.ArgumentList.Add("--setup");
        info.ArgumentList.Add("--feature");
        var feature = message.TryGetProperty("source_kind", out var sourceKindElement) && sourceKindElement.GetString() is string sourceKind &&
            SourceDescriptor.TryParseWireKind(sourceKind, out var parsedKind) ? parsedKind : AudioSourceKind.BrowserTab;
        info.ArgumentList.Add(feature switch
        {
            AudioSourceKind.SystemPlayback => "system",
            AudioSourceKind.Application => "application",
            AudioSourceKind.Microphone => "microphone",
            _ => "browser-tab"
        });
        if (_setupApp is { HasExited: false })
        {
            await Send(new { type = "setup", data = new { ok = true, opened = true } });
            return;
        }
        _setupApp?.Dispose();
        _setupApp = Process.Start(info) ?? throw new InvalidOperationException("无法打开可见的首次设置窗口。");
        await Send(new { type = "setup", data = new { ok = true, opened = true } });
    }
    static async Task<JsonElement> Command(string action, JsonElement message)
    {
        if (_directory is null) throw new InvalidOperationException("尚未连接桌面字幕组件。");
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(_directory, "command.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new { id, action,
            format = message.TryGetProperty("format", out var format) ? format.GetString() : null,
            session_id = message.TryGetProperty("session_id", out var sessionId) ? sessionId.GetString() : null,
            reason_code = message.TryGetProperty("reason_code", out var reasonCode) ? reasonCode.GetString() : null,
            paused = message.TryGetProperty("paused", out var paused) && paused.GetBoolean() }));
        File.Move(path + ".tmp", path, true);
        using var reply = await WaitFile("reply-" + id + ".json", action == "stop" ? 30 : 10);
        return reply.RootElement.Clone();
    }
    static async Task Main(string[] args)
    {
        using var currentHost = Process.GetCurrentProcess();
        TraceSyntheticStartup("host-started", new { hostPid = currentHost.Id, hostCreated = currentHost.StartTime.ToUniversalTime().ToFileTimeUtc() });
        // Browser supplies its extension origin. A test may invoke --stdio-test,
        // which still exercises real IPC/audio routing, never fake recognition.
        if (!(args.Length >= 1 && (args[0] == "--stdio-test" || System.Text.RegularExpressions.Regex.IsMatch(args[0], "^chrome-extension://[a-p]{32}/?$")))) return;
        try
        {
            var input = Console.OpenStandardInput();
            while (true)
            {
                using var json = await Read(input); if (json is null) break;
                var message = json.RootElement;
                var type = message.GetProperty("type").GetString();
                var diagnosticStart = Stopwatch.GetTimestamp();
                var diagnosticId = type == "audio" && message.TryGetProperty("request_id", out var diagnosticRequest) ? diagnosticRequest.GetInt32() : 0;
                if (type is "audio" or "snapshot") AudioDiagnostic("received-" + type, diagnosticId, 0);
                if (type == "audio" && message.TryGetProperty("diagnostic_sent_ms", out var sent) && sent.TryGetInt64(out var sentMs))
                    AudioDiagnostic("browser-to-host", diagnosticId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - sentMs);
                try
                {
                    if (_connectionRole is null)
                    {
                        _connectionRole = type == "control_hello" ? "control" : type == "hello" ? "audio" : null;
                        if (_connectionRole is null) throw new InvalidDataException("Native connection role must be selected by its first message.");
                    }
                    if (_connectionRole == "control")
                    {
                        if (type == "control_hello") await StartBrowserControlAsync();
                        else if (type == "control_response") CompleteControlCall(message.GetProperty("response"));
                        else if (type is "theme_get" or "theme_set") await HandleThemeMessage(message);
                        else throw new InvalidDataException("Audio operations are not available on the browser control connection.");
                        continue;
                    }
                    if (type is "control_hello" or "control_response")
                        throw new InvalidDataException("Browser control messages are not available on the audio connection.");
                    if (type == "pin")
                    {
                        var pinned = WindowPin.Set(message.GetProperty("token").GetString()!, message.GetProperty("enabled").GetBoolean());
                        await Send(new { type = "pin", data = new { ok = true, pinned } });
                    }
                    else if (type == "reset")
                    {
                        if (_started) throw new InvalidOperationException("请先停止并保存当前翻译。");
                        if (_app is { HasExited: false })
                        {
                            var reply = await Command("finish", message);
                            if (!reply.GetProperty("ok").GetBoolean()) throw new InvalidOperationException("上次翻译尚未完成收尾。");
                            await _app.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                        }
                        _app?.Dispose(); _app = null; _pipe?.Dispose(); _pipe = null; _directory = null;
                        _sharedRuntime = false; _sharedSessionId = null; _sharedRuntimeClient = null; _sharedPaused = false; _sharedFinished = false;
                        _startedSourceKind = null;
                        _claimedDesktopBindingId = null; _claimedDesktopRequestId = null; _claimedDesktopStartAttempted = false;
                        await Send(new { type = "reset", data = new { ok = true } });
                    }
                    else if (type == "hello") await SendHelloAsync();
                    else if (type == "ensure_runtime")
                    {
                        // Invoked only as part of an explicit start request. Merely opening
                        // an extension panel or checking its connection must not launch UI.
                        var current = await ConnectOrStartRuntimeAsync();
                        if (!current.Ok) throw new InvalidOperationException(current.Error ?? "无法确认主程序会话状态。");
                        await Send(new { type = "ensure_runtime", data = new { ok = true } });
                    }
                    else if (type == "sources")
                    {
                        var kind = AudioSourceKind.BrowserTab;
                        if (message.TryGetProperty("source_kind", out var sourceKindElement) &&
                            !SourceDescriptor.TryParseWireKind(sourceKindElement.GetString(), out kind))
                            throw new InvalidDataException("不支持的声音来源类型。");
                        await EnumerateSources(kind);
                    }
                    else if (type == "claim_pending")
                    {
                        var bindingId = message.TryGetProperty("binding_id", out var bindingValue) ? bindingValue.GetString() : null;
                        if (_started || _app is { HasExited: false } || (_claimedDesktopBindingId is not null && !_claimedDesktopStartAttempted))
                            throw new InvalidOperationException("当前本地连接已有会话或未消费的桌面授权，不能重复认领。");
                        if (!PendingDesktopStore.TryClaim(bindingId ?? "", DateTimeOffset.UtcNow, out var claimedBinding) || claimedBinding is null)
                            throw new InvalidOperationException("桌面标签页请求已取消、过期或所属程序已关闭，请重新刷新并发起请求。");
                        _claimedDesktopBindingId = bindingId;
                        _claimedDesktopRequestId = claimedBinding.RequestId;
                        _claimedDesktopStartAttempted = false;
                        await Send(new { type = "claim_pending", data = new { ok = true } });
                    }
                    else if (type == "dependencies")
                    {
                        var kind = AudioSourceKind.BrowserTab;
                        if (message.TryGetProperty("source_kind", out var requestedKind))
                        {
                            if (!SourceDescriptor.TryParseWireKind(requestedKind.GetString(), out kind))
                                throw new InvalidDataException("不支持所选声音来源。");
                        }
                        var result = await CheckDependencies(kind);
                        await Send(new { type = "dependencies", data = new
                        { readiness = result.Readiness.ToString().ToLowerInvariant(), missing = result.Missing.Select(item => new { code = item.Code, message = item.Message }), unknown = result.Unknown.Select(code => new { code, message = DependencyRequirements.UnknownMessage(code) }), languageReadiness = result.LanguageReadiness } });
                    }
                    else if (type == "setup") await OpenSetup(message);
                    else if (type == "start") await Start(message);
                    else if (type == "audio")
                    {
                        // Once the desktop has confirmed a saved session, old
                        // in-flight browser blocks must not tear down the port
                        // before the browser receives its final save response.
                        if (_sharedRuntime && _sharedFinished)
                        {
                            await Send(new { type = "ack", request_id = message.GetProperty("request_id").GetInt32() });
                            continue;
                        }
                        if (_startedSourceKind is not { } sourceKind || !SourceDescriptor.AcceptsBrowserPcm(sourceKind))
                            throw new InvalidOperationException("所选音源不接受浏览器 PCM 帧；不会将标签页声音混入当前会话。");
                        var sharedTabPipe = _sharedRuntime && sourceKind == AudioSourceKind.BrowserTab;
                        if (!_started || _pipe is null || !_pipe.IsConnected ||
                            (sharedTabPipe ? _sharedSessionId is null : _app?.HasExited != false))
                            throw new InvalidOperationException("字幕声音通道未连接。");
                        var encoded = message.GetProperty("pcm16_base64").GetString()!;
                        if (encoded.Length > 90000) throw new InvalidDataException("Audio frame too large");
                        var pcm = Convert.FromBase64String(encoded);
                        if (pcm.Length is < 2 or > 65536 || pcm.Length % 2 != 0) throw new InvalidDataException("Invalid PCM block");
                        var requestId = message.GetProperty("request_id").GetInt32();
                        if (sharedTabPipe && _sharedPaused)
                        {
                            await Send(new { type = "ack", request_id = requestId });
                            continue;
                        }
                        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await FramedPipeWriter.WriteFrameAndAcknowledgeAsync(_pipe, pcm, limit.Token,
                            async () => { AudioDiagnostic("pipe-written", requestId, (long)Stopwatch.GetElapsedTime(diagnosticStart).TotalMilliseconds); await Send(new { type = "ack", request_id = requestId }); });
                        AudioDiagnostic("ack-sent", requestId, (long)Stopwatch.GetElapsedTime(diagnosticStart).TotalMilliseconds);
                    }
                    else if (type == "snapshot")
                    {
                        if (_sharedRuntime && _sharedSessionId is not null)
                        {
                            var shared = await SessionClient().RequestAsync("get_state", _sharedSessionId, timeout: TimeSpan.FromSeconds(3));
                            await Send(new { type = "snapshot", data = ProjectSharedSnapshot(shared.Snapshot) });
                        }
                        else
                        {
                            if (_directory is null) throw new InvalidOperationException("尚未开始。");
                            using var snapshot = await WaitFile("snapshot.json", 3); await Send(new { type = "snapshot", data = snapshot.RootElement.Clone() });
                        }
                        AudioDiagnostic("snapshot-complete", 0, (long)Stopwatch.GetElapsedTime(diagnosticStart).TotalMilliseconds);
                    }
                    else if (type == "dashboard")
                    {
                        var current = await ConnectOrStartRuntimeAsync();
                        if (!current.Ok) throw new InvalidOperationException(current.Error ?? "StudySub 主面板当前不可用。");
                        var shown = await SessionClient().RequestAsync("show_dashboard", current.Snapshot.SessionId,
                            timeout: TimeSpan.FromSeconds(5));
                        if (!shown.Ok) throw new InvalidOperationException(shown.Error ?? "无法打开桌面主面板。");
                        await Send(new { type = "dashboard", data = new { ok = true } });
                    }
                    else if (type == "history")
                    {
                        var current = await ConnectOrStartRuntimeAsync();
                        if (!current.Ok) throw new InvalidOperationException(current.Error ?? "StudySub 主面板当前不可用。");
                        var page = JsonSerializer.SerializeToElement(new { page = "history" });
                        var shown = await SessionClient().RequestAsync("show_dashboard", current.Snapshot.SessionId,
                            data: page, timeout: TimeSpan.FromSeconds(5));
                        if (!shown.Ok) throw new InvalidOperationException(shown.Error ?? "无法打开桌面主面板历史记录。");
                        await Send(new { type = "history", data = new { ok = true } });
                    }
                    else if (type == "settings" && _directory is null)
                    {
                        if (_settingsApp is { HasExited: false }) throw new InvalidOperationException("翻译设置窗口已打开，请在任务栏中切换到该窗口。");
                        _settingsApp?.Dispose();
                        var settingsInfo = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "StudySub.Captions.exe")) { UseShellExecute = false };
                        settingsInfo.ArgumentList.Add("--translation-settings-only");
                        _settingsApp = Process.Start(settingsInfo) ?? throw new InvalidOperationException("无法打开翻译设置。");
                        await Send(new { type = "settings", data = new { ok = true } });
                    }
                    else if (type is "stop" or "stop_save" or "pause" or "set_paused" or "settings" or "show" or "export")
                    {
                        if (_sharedRuntime && _sharedSessionId is not null)
                        {
                            var shared = await HandleSharedRuntimeCommand(type, message);
                            await Send(new { type, data = shared });
                            continue;
                        }
                        if (type is "stop" or "stop_save")
                        {
                            _snapshotPushCancellation?.Cancel();
                            _snapshotPushCancellation?.Dispose();
                            _snapshotPushCancellation = null;
                        }
                        var reply = await Command(type, message);
                        if ((type is "stop" or "stop_save") && reply.TryGetProperty("ok", out var ok) && ok.GetBoolean() &&
                            reply.TryGetProperty("snapshot", out var stoppedSnapshot) && !stoppedSnapshot.GetProperty("running").GetBoolean())
                        {
                            _started = false; _startedSourceKind = null;
                            if (type == "stop_save" && _claimedDesktopBindingId is { } savedBinding)
                            {
                                var savedSession = reply.TryGetProperty("session_id", out var savedSessionValue) ? savedSessionValue.GetString() : null;
                                PendingDesktopStore.TrySetBindingState(savedBinding, BrowserControlPendingStates.Saved, savedSession);
                            }
                        }
                        await Send(new { type, data = reply });
                    }
                    else throw new InvalidDataException("Unknown message type");
                }
                catch (FramedPipeWriteException error)
                {
                    AudioDiagnostic("pipe-error", diagnosticId, (long)Stopwatch.GetElapsedTime(diagnosticStart).TotalMilliseconds, error.Stage);
                    if (type == "audio" && _sharedRuntime && _sharedSessionId is { } sharedSession)
                    {
                        try
                        {
                            var state = await SessionClient().RequestAsync("get_state", sharedSession, timeout: TimeSpan.FromSeconds(2));
                            if (state.Snapshot.State is SessionCoordinatorStates.Stopping or SessionCoordinatorStates.Saved)
                            {
                                var requestId = message.GetProperty("request_id").GetInt32();
                                await Send(new { type = "ack", request_id = requestId });
                                continue;
                            }
                        }
                        catch (Exception stateError) when (stateError is IOException or InvalidDataException or UnauthorizedAccessException or
                                                           JsonException or OperationCanceledException or ArgumentException or TimeoutException) { }
                    }
                    await Send(new
                    {
                        type = "error",
                        error = error.Message,
                        phase = "audio-pipe-" + error.Stage,
                        exceptionType = error.OriginalExceptionType,
                        hresult = error.OriginalHResult
                    });
                    if (type == "audio") break;
                }
                catch (Exception error)
                {
                    if (type is "audio" or "snapshot") AudioDiagnostic("error-" + type, diagnosticId, (long)Stopwatch.GetElapsedTime(diagnosticStart).TotalMilliseconds, error.GetType().Name);
                    if (type == "start" && !_started && _claimedDesktopStartAttempted && _claimedDesktopBindingId is { } failedBinding)
                        PendingDesktopStore.TrySetBindingState(failedBinding, BrowserControlPendingStates.FailedBeforeStart);
                    await Send(new { type = "error", error = error.Message }); if (_connectionRole is null || type is "start" or "audio") break;
                }
            }
        }
        catch (Exception) { /* EOF/malformed framing ends only this owned session. */ }
        finally
        {
            _controlStop?.Cancel();
            if (_controlServerTask is not null) try { await _controlServerTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            WindowPin.Dispose();
            _snapshotPushCancellation?.Cancel();
            _snapshotPushCancellation?.Dispose();
            _snapshotPushCancellation = null;
            _pipe?.Dispose();
            if (_app is { HasExited: false } && _directory is not null)
            {
                // WPF watches this host's exact process identity; once this host
                // exits it stops/saves/restores and closes itself. Do not kill it.
            }
            _app?.Dispose();
            _settingsApp?.Dispose();
            _setupApp?.Dispose();
        }
    }
}
