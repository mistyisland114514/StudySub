using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StudySub.Captions.Core;

public static class SessionCoordinatorStates
{
    public const string Idle = "idle";
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Paused = "paused";
    public const string Stopping = "stopping";
    public const string Saved = "saved";
    public const string RecoveryRequired = "recovery_required";
    public const string Unknown = "unknown";
}

public static class SessionPanelClosePolicy
{
    public static bool ShouldKeepRuntimeOnPanelClose(bool sessionOwned, bool extensionWorker, bool explicitExit) =>
        !extensionWorker && !explicitExit;
}

public sealed record SessionCoordinatorSnapshot(
    string Generation,
    string SessionId,
    long Revision,
    string State,
    string SourceKind,
    string SourceLabel,
    bool Paused,
    string SourceText,
    string TranslationText,
    string Status,
    string? TerminalReason,
    long UpdatedAtUnixMilliseconds)
{
    public int Total { get; init; }
    public IReadOnlyList<SessionCoordinatorCaption> Records { get; init; } = Array.Empty<SessionCoordinatorCaption>();
}

public sealed record SessionCoordinatorCaption(string Source, string Chinese);

public sealed record SessionCoordinatorRequest(
    string RequestId,
    string Generation,
    string Operation,
    string? SessionId = null,
    long? ExpectedRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Data = default);

public sealed record SessionCoordinatorResponse(
    string RequestId,
    string Generation,
    bool Ok,
    SessionCoordinatorSnapshot Snapshot,
    string? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Data = default);

public sealed record SessionCoordinatorDiscovery(
    int ProtocolVersion,
    string PipeName,
    int ServerProcessId,
    long ServerCreatedFileTimeUtc,
    string ServerExecutablePath,
    string Nonce,
    string Generation,
    long ExpiresAtUnixMilliseconds);

public sealed record SessionCoordinatorCall(
    string Nonce,
    int ClientProcessId,
    long ClientCreatedFileTimeUtc,
    string ClientExecutablePath,
    SessionCoordinatorRequest Request);

/// <summary>Validation and bounded framing rules for the same-user session coordinator IPC.</summary>
public static class SessionCoordinatorProtocol
{
    public const int CurrentVersion = 1;
    public const int MaximumFrameBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 16
    };

    private static readonly HashSet<string> Operations = new(StringComparer.Ordinal)
    {
        "get_state", "start", "set_paused", "stop_save", "show_dashboard", "detach", "exit_runtime", "export"
    };

    public static bool IsAllowedOperation(string? operation) =>
        operation is not null && Operations.Contains(operation);

    public static string CreateGeneration() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    public static string CreateSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    public static string CreateRequestId() => Guid.NewGuid().ToString("N");
    public static bool IsValidRequestId(string? value) => IsLowerHex(value, 32);
    public static bool IsValidGeneration(string? value) => IsLowerHex(value, 32);

    public static void ValidateBrowserPipeOwner(SessionCoordinatorRequest request, int clientProcessId,
        long clientCreatedFileTimeUtc)
    {
        if (request.Operation != "start" || request.Data.ValueKind != JsonValueKind.Object ||
            !request.Data.TryGetProperty("sourceKind", out var kind) || kind.ValueKind != JsonValueKind.String ||
            kind.GetString() != "browser-tab") return;
        if (!request.Data.TryGetProperty("ownerPid", out var pid) || !pid.TryGetInt32(out var ownerPid) || ownerPid != clientProcessId ||
            !request.Data.TryGetProperty("ownerCreatedFileTimeUtc", out var created) || !created.TryGetInt64(out var ownerCreated) ||
            ownerCreated != clientCreatedFileTimeUtc)
            throw new InvalidDataException("Browser audio pipe owner does not match the authenticated client.");
    }

    public static SessionCoordinatorRequest ValidateRequest(SessionCoordinatorRequest? request, string generation)
    {
        if (request is null || !IsValidRequestId(request.RequestId) ||
            !IsValidGeneration(generation) || !StringComparer.Ordinal.Equals(request.Generation, generation) ||
            !IsAllowedOperation(request.Operation) ||
            request.SessionId is not null && !Guid.TryParseExact(request.SessionId, "N", out _) ||
            request.ExpectedRevision is < 0)
            throw new InvalidDataException("Invalid session coordinator request.");
        return request;
    }

    public static bool ValidateDiscovery(SessionCoordinatorDiscovery? discovery, string expectedServerPath,
        DateTimeOffset now, out string error)
    {
        error = "invalid-discovery";
        if (discovery is null || discovery.ProtocolVersion != CurrentVersion ||
            string.IsNullOrWhiteSpace(discovery.PipeName) || discovery.PipeName.Length > 128 ||
            !discovery.PipeName.StartsWith("StudySub.Session.", StringComparison.Ordinal) ||
            discovery.PipeName.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '.')) ||
            discovery.ServerProcessId <= 0 || discovery.ServerCreatedFileTimeUtc <= 0 ||
            !IsLowerHex(discovery.Nonce, 64) || !IsValidGeneration(discovery.Generation)) return false;
        DateTimeOffset expiry;
        try { expiry = DateTimeOffset.FromUnixTimeMilliseconds(discovery.ExpiresAtUnixMilliseconds); }
        catch (ArgumentOutOfRangeException) { error = "discovery-expiry-invalid"; return false; }
        if (expiry <= now || expiry > now.AddMinutes(2)) { error = "discovery-expired"; return false; }
        try
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(expectedServerPath),
                    Path.GetFullPath(discovery.ServerExecutablePath)))
            { error = "server-path-mismatch"; return false; }
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        { error = "server-path-invalid"; return false; }
        error = "";
        return true;
    }

    public static byte[] Serialize<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        if (bytes.Length is <= 0 or > MaximumFrameBytes)
            throw new InvalidDataException("Session coordinator frame exceeds its size limit.");
        return bytes;
    }

    public static async Task WriteFrameAsync<T>(Stream stream, T value, CancellationToken cancellationToken = default)
    {
        var bytes = Serialize(value);
        var header = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T> ReadFrameAsync<T>(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new byte[4];
        await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false);
        var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaximumFrameBytes)
            throw new InvalidDataException("Invalid session coordinator frame length.");
        var bytes = new byte[length];
        await ReadExactlyAsync(stream, bytes, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes, Options)
            ?? throw new InvalidDataException("Empty session coordinator frame.");
    }

    private static bool IsLowerHex(string? value, int length) => value is { Length: var actual } && actual == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> target, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < target.Length)
        {
            var read = await stream.ReadAsync(target[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("Session coordinator connection closed mid-frame.");
            offset += read;
        }
    }
}

/// <summary>
/// Authenticated, same-user pipe transport. The caller must hold the runtime-instance
/// lease before starting one server for the configured data directory.
/// </summary>
public sealed class SessionCoordinatorServer : IAsyncDisposable
{
    private const int MaximumInstances = 8;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 16
    };
    private readonly string _descriptorPath;
    private readonly string _serverPath;
    private readonly HashSet<string> _allowedClientPaths;
    private readonly Func<SessionCoordinatorRequest, CancellationToken, ValueTask<SessionCoordinatorResponse>> _dispatch;
    private readonly string _generation = SessionCoordinatorProtocol.CreateGeneration();
    private readonly string _nonce = SessionCoordinatorProtocol.CreateSecret();
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<int, Task> _clients = new();
    private readonly TaskCompletionSource _descriptorReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _listenerReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _acceptTask;
    private Task? _renewTask;
    private CancellationTokenSource? _lifetime;
    private int _clientSequence;

    public SessionCoordinatorServer(string descriptorPath, IEnumerable<string> allowedClientPaths,
        Func<SessionCoordinatorRequest, CancellationToken, ValueTask<SessionCoordinatorResponse>> dispatch)
    {
        _descriptorPath = Path.GetFullPath(descriptorPath);
        _serverPath = Path.GetFullPath(Environment.ProcessPath ?? throw new InvalidOperationException("Cannot resolve coordinator executable path."));
        _allowedClientPaths = allowedClientPaths.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_allowedClientPaths.Count == 0) throw new ArgumentException("At least one approved client executable is required.", nameof(allowedClientPaths));
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
    }

    public string Generation => _generation;
    public event Action<bool>? DiscoveryHealthChanged;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_acceptTask is not null) throw new InvalidOperationException("Session coordinator is already started.");
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(_descriptorPath)!);
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        _acceptTask = AcceptLoopAsync(_lifetime.Token);
        _renewTask = RenewDescriptorAsync(_lifetime.Token);
        await WaitReadyOrWorkerFailureAsync(_descriptorReady.Task, _renewTask).ConfigureAwait(false);
        await WaitReadyOrWorkerFailureAsync(_listenerReady.Task, _acceptTask).ConfigureAwait(false);
    }

    private static async Task WaitReadyOrWorkerFailureAsync(Task ready, Task worker)
    {
        var completed = await Task.WhenAny(ready, worker).ConfigureAwait(false);
        if (completed == worker) await worker.ConfigureAwait(false);
        await ready.ConfigureAwait(false);
    }

    private async Task RenewDescriptorAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        var unhealthy = false;
        while (true)
        {
            try
            {
                await PublishDescriptorAsync(token).ConfigureAwait(false);
                if (unhealthy) { unhealthy = false; DiscoveryHealthChanged?.Invoke(true); }
            }
            catch (Exception error) when (_descriptorReady.Task.IsCompletedSuccessfully && (error is IOException or UnauthorizedAccessException))
            {
                // A transient sharing or filesystem error must not permanently
                // stop renewal after the coordinator has successfully started.
                System.Diagnostics.Debug.WriteLine("Session coordinator renewal failed: " + error.GetType().Name);
                if (!unhealthy) { unhealthy = true; DiscoveryHealthChanged?.Invoke(false); }
            }
            await timer.WaitForNextTickAsync(token).ConfigureAwait(false);
        }
    }

    private async Task PublishDescriptorAsync(CancellationToken token)
    {
        var process = Process.GetCurrentProcess();
        var descriptor = new SessionCoordinatorDiscovery(SessionCoordinatorProtocol.CurrentVersion,
            "StudySub.Session." + _generation, process.Id, process.StartTime.ToUniversalTime().ToFileTimeUtc(),
            _serverPath, _nonce, _generation, DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeMilliseconds());
        var temporaryPath = _descriptorPath + "." + _generation + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, JsonSerializer.SerializeToUtf8Bytes(descriptor, JsonOptions), token).ConfigureAwait(false);
            File.Move(temporaryPath, _descriptorPath, true);
            _descriptorReady.TrySetResult();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        { _descriptorReady.TrySetException(error); throw; }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (_clients.Count >= MaximumInstances)
                {
                    await Task.Delay(50, token).ConfigureAwait(false);
                    continue;
                }
                var pipe = new NamedPipeServerStream("StudySub.Session." + _generation,
                    PipeDirection.InOut, MaximumInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, SessionCoordinatorProtocol.MaximumFrameBytes,
                    SessionCoordinatorProtocol.MaximumFrameBytes);
                _listenerReady.TrySetResult();
                try { await pipe.WaitForConnectionAsync(token).ConfigureAwait(false); }
                catch { await pipe.DisposeAsync().ConfigureAwait(false); throw; }
                var clientId = Interlocked.Increment(ref _clientSequence);
                var task = HandleClientAsync(pipe, token);
                _clients[clientId] = task;
                _ = task.ContinueWith(completed => { _clients.TryRemove(clientId, out _); _ = completed.Exception; },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (Exception error)
        {
            _listenerReady.TrySetException(error);
            throw;
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var call = await SessionCoordinatorProtocol.ReadFrameAsync<SessionCoordinatorCall>(pipe, deadline.Token).ConfigureAwait(false);
                if (call is null || !StringComparer.Ordinal.Equals(call.Nonce, _nonce) ||
                    !_allowedClientPaths.Contains(Path.GetFullPath(call.ClientExecutablePath)) ||
                    !BrowserControlPipeIdentity.IsExpectedClient(pipe, call.ClientProcessId,
                        call.ClientCreatedFileTimeUtc, call.ClientExecutablePath))
                    throw new InvalidDataException("Unauthenticated session coordinator client.");
                var request = SessionCoordinatorProtocol.ValidateRequest(call.Request, _generation);
                SessionCoordinatorProtocol.ValidateBrowserPipeOwner(request, call.ClientProcessId,
                    call.ClientCreatedFileTimeUtc);
                deadline.CancelAfter(request.Operation == "start" ? TimeSpan.FromSeconds(90) : TimeSpan.FromSeconds(15));
                var response = await _dispatch(request, deadline.Token).ConfigureAwait(false);
                if (!StringComparer.Ordinal.Equals(response.Generation, _generation) ||
                    !StringComparer.Ordinal.Equals(response.RequestId, request.RequestId) ||
                    !StringComparer.Ordinal.Equals(response.Snapshot.Generation, _generation))
                    throw new InvalidDataException("Coordinator response identity mismatch.");
                await SessionCoordinatorProtocol.WriteFrameAsync(pipe, response, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or
                                          UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                // Invalid and timed-out requests are closed without exposing process details.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _lifetime?.Cancel();
        if (_acceptTask is not null) try { await _acceptTask.ConfigureAwait(false); } catch (Exception error) { System.Diagnostics.Debug.WriteLine("Coordinator listener closed: " + error.GetType().Name); }
        if (_renewTask is not null) try { await _renewTask.ConfigureAwait(false); } catch (Exception error) { System.Diagnostics.Debug.WriteLine("Coordinator renewal closed: " + error.GetType().Name); }
        if (_clients.Count > 0)
            try { await Task.WhenAll(_clients.Values).ConfigureAwait(false); } catch (Exception) { }
        try
        {
            if (File.Exists(_descriptorPath))
            {
                var descriptor = JsonSerializer.Deserialize<SessionCoordinatorDiscovery>(
                    await File.ReadAllBytesAsync(_descriptorPath).ConfigureAwait(false), JsonOptions);
                if (StringComparer.Ordinal.Equals(descriptor?.Generation, _generation)) File.Delete(_descriptorPath);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        _lifetime?.Dispose();
        _stop.Dispose();
    }
}

public sealed class SessionCoordinatorClient(string descriptorPath, string expectedServerPath)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 16
    };
    private readonly string _descriptorPath = Path.GetFullPath(descriptorPath);
    private readonly string _expectedServerPath = Path.GetFullPath(expectedServerPath);

    public async Task<SessionCoordinatorResponse> RequestAsync(string operation, string? sessionId = null,
        long? expectedRevision = null, JsonElement data = default, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(12));
        // Allow the running server to atomically replace its discovery file
        // while this client reads the previous complete version.
        await using var descriptorFile = new FileStream(_descriptorPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        if (descriptorFile.Length is <= 0 or > 16 * 1024) throw new InvalidDataException("Session coordinator descriptor is invalid.");
        var descriptorBytes = new byte[(int)descriptorFile.Length];
        await descriptorFile.ReadExactlyAsync(descriptorBytes, deadline.Token).ConfigureAwait(false);
        if (descriptorBytes.Length is <= 0 or > 16 * 1024) throw new InvalidDataException("Session coordinator descriptor is invalid.");
        var descriptor = JsonSerializer.Deserialize<SessionCoordinatorDiscovery>(descriptorBytes, JsonOptions)
            ?? throw new InvalidDataException("Session coordinator descriptor is empty.");
        if (!SessionCoordinatorProtocol.ValidateDiscovery(descriptor, _expectedServerPath, DateTimeOffset.UtcNow, out var reason))
            throw new InvalidDataException("Session coordinator discovery failed: " + reason);

        using var pipe = new NamedPipeClientStream(".", descriptor.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
        if (!BrowserControlPipeIdentity.IsExpectedServer(pipe, descriptor.ServerProcessId,
                descriptor.ServerCreatedFileTimeUtc, descriptor.ServerExecutablePath))
            throw new InvalidDataException("Session coordinator server process identity did not match discovery.");

        var process = Process.GetCurrentProcess();
        var request = new SessionCoordinatorRequest(SessionCoordinatorProtocol.CreateRequestId(), descriptor.Generation,
            operation, sessionId, expectedRevision, data);
        SessionCoordinatorProtocol.ValidateRequest(request, descriptor.Generation);
        var call = new SessionCoordinatorCall(descriptor.Nonce, process.Id,
            process.StartTime.ToUniversalTime().ToFileTimeUtc(), Path.GetFullPath(Environment.ProcessPath!), request);
        await SessionCoordinatorProtocol.WriteFrameAsync(pipe, call, deadline.Token).ConfigureAwait(false);
        var response = await SessionCoordinatorProtocol.ReadFrameAsync<SessionCoordinatorResponse>(pipe, deadline.Token).ConfigureAwait(false);
        if (!StringComparer.Ordinal.Equals(response.Generation, descriptor.Generation) ||
            !StringComparer.Ordinal.Equals(response.RequestId, request.RequestId) ||
            !StringComparer.Ordinal.Equals(response.Snapshot.Generation, descriptor.Generation))
            throw new InvalidDataException("Session coordinator response is stale or belongs to another runtime.");
        return response;
    }
}

/// <summary>In-memory session ledger owned by the WPF runtime and exposed through its authenticated IPC server.</summary>
public sealed class SessionCoordinatorLedger
{
    private static readonly HashSet<string> SourceKinds = new(StringComparer.Ordinal)
    {
        "browser-tab", "system", "application", "microphone"
    };
    private readonly object _gate = new();
    private SessionCoordinatorSnapshot _snapshot;

    public SessionCoordinatorLedger(string? generation = null)
    {
        generation ??= SessionCoordinatorProtocol.CreateGeneration();
        if (!SessionCoordinatorProtocol.IsValidGeneration(generation))
            throw new ArgumentException("Generation must be a 128-bit lower-case hexadecimal value.", nameof(generation));
        _snapshot = new(generation, "00000000000000000000000000000000", 0,
            SessionCoordinatorStates.Idle, "", "", false, "", "", "", null,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public SessionCoordinatorSnapshot Snapshot { get { lock (_gate) return _snapshot; } }

    public bool TryBegin(string generation, string sessionId, string sourceKind, string sourceLabel,
        out SessionCoordinatorSnapshot snapshot)
    {
        lock (_gate)
        {
            snapshot = _snapshot;
            if (!OwnsGeneration(generation) || !Guid.TryParseExact(sessionId, "N", out _) ||
                !SourceKinds.Contains(sourceKind) || string.IsNullOrWhiteSpace(sourceLabel) || sourceLabel.Length > 256 ||
                _snapshot.State is not (SessionCoordinatorStates.Idle or SessionCoordinatorStates.Saved)) return false;
            Set(sessionId, SessionCoordinatorStates.Starting, sourceKind, sourceLabel, false, "", "", "正在启动。", null);
            snapshot = _snapshot;
            return true;
        }
    }

    public bool TryMarkRunning(string generation, string sessionId, out SessionCoordinatorSnapshot snapshot) =>
        TryTransition(generation, sessionId, SessionCoordinatorStates.Starting,
            SessionCoordinatorStates.Running, "正在收听。", out snapshot);

    public bool TrySetPaused(string generation, string sessionId, long expectedRevision, bool paused,
        out SessionCoordinatorSnapshot snapshot)
    {
        lock (_gate)
        {
            snapshot = _snapshot;
            if (!OwnsSession(generation, sessionId) || _snapshot.State is not
                (SessionCoordinatorStates.Running or SessionCoordinatorStates.Paused)) return false;
            var desiredState = paused ? SessionCoordinatorStates.Paused : SessionCoordinatorStates.Running;
            if (_snapshot.State == desiredState) return true; // retry after a lost acknowledgement
            if (expectedRevision != _snapshot.Revision) return false;
            Set(sessionId, desiredState, _snapshot.SourceKind, _snapshot.SourceLabel, paused,
                _snapshot.SourceText, _snapshot.TranslationText, paused ? "已暂停。" : "正在收听。", null);
            snapshot = _snapshot;
            return true;
        }
    }

    public bool TryBeginStop(string generation, string sessionId, out SessionCoordinatorSnapshot snapshot)
    {
        lock (_gate)
        {
            snapshot = _snapshot;
            if (!OwnsSession(generation, sessionId)) return false;
            if (_snapshot.State is SessionCoordinatorStates.Stopping or SessionCoordinatorStates.Saved) return true;
            if (_snapshot.State is not (SessionCoordinatorStates.Starting or SessionCoordinatorStates.Running or
                SessionCoordinatorStates.Paused or SessionCoordinatorStates.RecoveryRequired)) return false;
            Set(sessionId, SessionCoordinatorStates.Stopping, _snapshot.SourceKind, _snapshot.SourceLabel,
                _snapshot.Paused, _snapshot.SourceText, _snapshot.TranslationText, "正在停止并保存。", null);
            snapshot = _snapshot;
            return true;
        }
    }

    public bool TryMarkSaved(string generation, string sessionId, out SessionCoordinatorSnapshot snapshot, string? terminalReason = null)
    {
        lock (_gate)
        {
            snapshot = _snapshot;
            if (!OwnsSession(generation, sessionId)) return false;
            if (_snapshot.State == SessionCoordinatorStates.Saved) return true;
            if (_snapshot.State != SessionCoordinatorStates.Stopping) return false;
            Set(sessionId, SessionCoordinatorStates.Saved, _snapshot.SourceKind, _snapshot.SourceLabel,
                false, _snapshot.SourceText, _snapshot.TranslationText, "已保存。", terminalReason is null ? null : Limit(terminalReason, 512));
            snapshot = _snapshot;
            return true;
        }
    }

    public bool TryMarkRecoveryRequired(string generation, string sessionId, string reason,
        out SessionCoordinatorSnapshot snapshot)
    {
        lock (_gate)
        {
            snapshot = _snapshot;
            if (!OwnsSession(generation, sessionId) || _snapshot.State is SessionCoordinatorStates.Idle or SessionCoordinatorStates.Saved)
                return false;
            reason = string.IsNullOrWhiteSpace(reason) ? "需要检查音频恢复或记录保存状态。" : reason.Trim();
            if (reason.Length > 512) reason = reason[..512];
            Set(sessionId, SessionCoordinatorStates.RecoveryRequired, _snapshot.SourceKind, _snapshot.SourceLabel,
                _snapshot.Paused, _snapshot.SourceText, _snapshot.TranslationText, reason, reason);
            snapshot = _snapshot;
            return true;
        }
    }

    public bool TryUpdateText(string generation, string sessionId, string sourceText, string translationText,
        string status, int total, IReadOnlyList<SessionCoordinatorCaption> records, out SessionCoordinatorSnapshot snapshot)
    {
        lock (_gate)
        {
            snapshot = _snapshot;
            if (!OwnsSession(generation, sessionId) || _snapshot.State is not
                (SessionCoordinatorStates.Running or SessionCoordinatorStates.Paused or SessionCoordinatorStates.Stopping)) return false;
            Set(sessionId, _snapshot.State, _snapshot.SourceKind, _snapshot.SourceLabel, _snapshot.Paused,
                Limit(sourceText, 4000), Limit(translationText, 4000), Limit(status, 512), _snapshot.TerminalReason);
            var boundedRecords = records.TakeLast(10).Select(record => new SessionCoordinatorCaption(
                Limit(record.Source, 250), Limit(record.Chinese, 250))).ToArray();
            _snapshot = _snapshot with { Total = Math.Clamp(total, 0, 100_000), Records = boundedRecords };
            snapshot = _snapshot;
            return true;
        }
    }

    private bool TryTransition(string generation, string sessionId, string expectedState, string nextState,
        string status, out SessionCoordinatorSnapshot snapshot)
    {
        lock (_gate)
        {
            snapshot = _snapshot;
            if (!OwnsSession(generation, sessionId)) return false;
            if (_snapshot.State == nextState) return true;
            if (_snapshot.State != expectedState) return false;
            Set(sessionId, nextState, _snapshot.SourceKind, _snapshot.SourceLabel, false,
                _snapshot.SourceText, _snapshot.TranslationText, status, null);
            snapshot = _snapshot;
            return true;
        }
    }

    private bool OwnsGeneration(string generation) => StringComparer.Ordinal.Equals(_snapshot.Generation, generation);
    private bool OwnsSession(string generation, string sessionId) => OwnsGeneration(generation) &&
        StringComparer.Ordinal.Equals(_snapshot.SessionId, sessionId) && Guid.TryParseExact(sessionId, "N", out _);

    private void Set(string sessionId, string state, string sourceKind, string sourceLabel, bool paused,
        string sourceText, string translationText, string status, string? terminalReason)
    {
        var previous = _snapshot;
        _snapshot = new SessionCoordinatorSnapshot(previous.Generation, sessionId, checked(previous.Revision + 1), state,
            sourceKind, sourceLabel, paused, sourceText, translationText, status, terminalReason,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        {
            Total = StringComparer.Ordinal.Equals(previous.SessionId, sessionId) ? previous.Total : 0,
            Records = StringComparer.Ordinal.Equals(previous.SessionId, sessionId) ? previous.Records : Array.Empty<SessionCoordinatorCaption>()
        };
    }

    private static string Limit(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];
}
