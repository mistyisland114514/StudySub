using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using StudySub.Captions.Core;

internal static class Program
{
    private const int MaxNativeFrame = 1024 * 1024;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--claim")
            return ClaimChild(args[1]);
        if (args.Length != 2 || args[0] != "--run")
        {
            Console.Error.WriteLine("usage: StudySub.Captions.exe --run <result-json>");
            return 2;
        }

        var resultPath = Path.GetFullPath(args[1]);
        var resultDirectory = Path.GetDirectoryName(resultPath)!;
        Directory.CreateDirectory(resultDirectory);
        var appDirectory = AppContext.BaseDirectory;
        var controlDirectory = Path.Combine(appDirectory, "data", "control");
        var hostPath = Path.Combine(appDirectory, "StudySub.ExtensionHost.exe");
        var clientPath = Environment.ProcessPath ?? Path.Combine(appDirectory, "StudySub.Captions.exe");
        var checks = new Dictionary<string, bool>(StringComparer.Ordinal);
        var failures = new List<string>();
        var phase = "host-start";
        using var host = StartHost(hostPath, appDirectory);
        var stderrDrain = host.StandardError.ReadToEndAsync();

        try
        {
            phase = "control-hello";
            await WriteNativeFrameAsync(host.StandardInput.BaseStream, new { type = "control_hello", protocol = 1 });
            using var ready = await ReadNativeFrameAsync(host.StandardOutput.BaseStream, TimeSpan.FromSeconds(5));
            phase = "control-ready-parse";
            var responseType = ready.RootElement.TryGetProperty("type", out var responseTypeElement) && responseTypeElement.ValueKind == JsonValueKind.String
                ? responseTypeElement.GetString() : null;
            var hasGeneration = ready.RootElement.TryGetProperty("generation", out var generationElement) && generationElement.ValueKind == JsonValueKind.String;
            var hasError = ready.RootElement.TryGetProperty("error", out _);
            checks["controlHelloReady"] = responseType == "control_ready" && hasGeneration;
            if (!checks["controlHelloReady"])
                throw new FirstResponseException(responseType switch
                {
                    "control_ready" => "control-ready-missing-generation",
                    "error" => "host-reported-error",
                    null => "response-type-missing",
                    _ => "unexpected-response-type"
                }, responseType, hasError);
            var generation = generationElement.GetString()!;
            var descriptorPath = Path.Combine(controlDirectory, "browser-control-" + generation + ".json");
            phase = "discovery-descriptor";
            var descriptor = await ReadDescriptorAsync(descriptorPath, TimeSpan.FromSeconds(5));
            checks["discoveryDescriptorValid"] = BrowserControlProtocol.ValidateDiscovery(descriptor, hostPath, DateTimeOffset.UtcNow, out _);
            checks["descriptorGenerationMatches"] = StringComparer.Ordinal.Equals(descriptor.Generation, generation);
            checks["hostProcessIdentityMatches"] = descriptor.ServerProcessId == host.Id &&
                descriptor.ServerCreatedFileTimeUtc == host.StartTime.ToUniversalTime().ToFileTimeUtc();
            if (!checks["discoveryDescriptorValid"] || !checks["descriptorGenerationMatches"] || !checks["hostProcessIdentityMatches"])
                throw new InvalidDataException("discovery-descriptor-validation-failed");

            var initialDescriptorExpiry = descriptor.ExpiresAtUnixMilliseconds;
            await Task.Delay(TimeSpan.FromMilliseconds(2200));
            descriptor = await ReadDescriptorAsync(descriptorPath, TimeSpan.FromSeconds(3));
            checks["idleDescriptorRenewed"] = descriptor.ExpiresAtUnixMilliseconds > initialDescriptorExpiry;
            if (!checks["idleDescriptorRenewed"])
                throw new InvalidDataException("idle-descriptor-renewal-not-observed");

            phase = "bad-nonce-rpc";
            checks["badNonceRejected"] = await RejectedHandshakeAsync(descriptor, "bad-nonce");
            checks["recoveredAfterBadNonce"] = await SuccessfulRpcAsync(host, descriptor, clientPath, "list_tabs", null, TimeSpan.Zero, controlDirectory);

            checks["badPidRejected"] = await RejectedHandshakeAsync(descriptor, "bad-pid");
            checks["recoveredAfterBadPid"] = await SuccessfulRpcAsync(host, descriptor, clientPath, "list_tabs", null, TimeSpan.Zero, controlDirectory);

            checks["badPathRejected"] = await RejectedHandshakeAsync(descriptor, "bad-path");
            checks["recoveredAfterBadPath"] = await SuccessfulRpcAsync(host, descriptor, clientPath, "list_tabs", null, TimeSpan.Zero, controlDirectory);

            checks["nullRequestRejected"] = await NullRequestRejectedAsync(descriptor, clientPath);
            checks["recoveredAfterNullRequest"] = await SuccessfulRpcAsync(host, descriptor, clientPath, "list_tabs", null, TimeSpan.Zero, controlDirectory);

            var prepareRequestId = BrowserControlProtocol.CreateRequestId();
            var prepareResponse = await SendRpcAsync(host, descriptor, clientPath, prepareRequestId, "prepare_start", null,
                JsonSerializer.SerializeToElement(new { tabToken = "synthetic-tab-token" }), TimeSpan.Zero, controlDirectory);
            checks["prepareStartForwarded"] = prepareResponse.Ok && prepareResponse.State == "awaiting_browser_confirmation";
            var pendingFile = Directory.EnumerateFiles(controlDirectory, "pending-*.json").SingleOrDefault();
            if (pendingFile is not null)
            {
                using var pendingJson = JsonDocument.Parse(await File.ReadAllBytesAsync(pendingFile));
                var pending = pendingJson.RootElement.Deserialize<BrowserControlPendingBinding>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                checks["pendingOwnerIsProbeProcess"] = pending is not null && pending.ProcessId == Environment.ProcessId &&
                    pending.CreatedFileTimeUtc == Process.GetCurrentProcess().StartTime.ToUniversalTime().ToFileTimeUtc() &&
                    StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(pending.ExecutablePath), Path.GetFullPath(clientPath));
                if (pending is not null)
                {
                    var claims = await Task.WhenAll(ClaimChildAsync(pendingFile, pending.BindingId), ClaimChildAsync(pendingFile, pending.BindingId));
                    checks["crossProcessClaimExactlyOnce"] = claims.Count(value => value) == 1;
                    checks["crossProcessClaimOneDenied"] = claims.Count(value => !value) == 1;
                }
            }
            else
            {
                checks["pendingOwnerIsProbeProcess"] = false;
                checks["crossProcessClaimExactlyOnce"] = false;
                checks["crossProcessClaimOneDenied"] = false;
            }

            var descriptorRenewedDuringSlowStop = false;
            var slowStopResponse = await SendRpcAsync(host, descriptor, clientPath, BrowserControlProtocol.CreateRequestId(),
                "stop_save", "synthetic-session", default, TimeSpan.FromSeconds(9), controlDirectory,
                renewed => descriptorRenewedDuringSlowStop = renewed);
            checks["stopSaveOverEightSecondsCompleted"] = slowStopResponse.Ok && slowStopResponse.State == "saved";
            checks["descriptorRenewedDuringSlowStopSave"] = descriptorRenewedDuringSlowStop;

            var summary = new
            {
                schema = 1,
                test = "real-self-contained-host-control-pipe",
                syntheticOnly = true,
                browserStarted = false,
                audioStarted = false,
                userDataRead = false,
                nonceOrBindingTextRecorded = false,
                firstResponseType = SafeResponseType(responseType),
                firstResponseHasError = hasError,
                hostSha256 = HashFile(hostPath),
                clientSha256 = HashFile(clientPath),
                checks,
                passed = checks.Values.Count(value => value),
                failed = checks.Where(pair => !pair.Value).Select(pair => pair.Key).ToArray(),
                notCovered = new[] { "ttl-and-cancel-late-claim", "production-wpf-client-end-to-end" }
            };
            await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine(JsonSerializer.Serialize(summary));
            return checks.Values.All(value => value) ? 0 : 1;
        }
        catch (Exception error)
        {
            var safeFailure = error is FirstResponseException firstResponse
                ? firstResponse.SafeCode
                : error.GetType().Name;
            failures.Add(phase + ": " + safeFailure);
            var summary = new
            {
                schema = 1,
                test = "real-self-contained-host-control-pipe",
                syntheticOnly = true,
                browserStarted = false,
                audioStarted = false,
                userDataRead = false,
                nonceOrBindingTextRecorded = false,
                firstResponseType = error is FirstResponseException responseFailure ? SafeResponseType(responseFailure.ResponseType) : "not-recorded",
                firstResponseHasError = error is FirstResponseException withError && withError.HasError,
                failureHResult = error.HResult,
                checks,
                passed = checks.Values.Count(value => value),
                failed = failures.ToArray(),
                notCovered = new[] { "ttl-and-cancel-late-claim", "production-wpf-client-end-to-end" }
            };
            await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
            Console.Error.WriteLine(JsonSerializer.Serialize(summary));
            return 1;
        }
        finally
        {
            try { host.StandardInput.Close(); } catch { }
            var exited = false;
            try { await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch
            {
                try { if (!host.HasExited) host.Kill(entireProcessTree: true); } catch { }
                try { await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
            try { exited = host.HasExited; } catch { }
            try { _ = await stderrDrain.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            var descriptorCount = -1;
            try { descriptorCount = Directory.Exists(controlDirectory) ? Directory.EnumerateFiles(controlDirectory, "browser-control-*.json").Count() : 0; } catch { }
            try
            {
                await File.WriteAllTextAsync(resultPath + ".cleanup.json", JsonSerializer.Serialize(new
                {
                    schema = 1,
                    hostExited = exited,
                    descriptorCountAfterHostExit = exited ? descriptorCount : (int?)null,
                    descriptorCheck = exited ? "isolated-program-data-only" : "unknown-host-not-exited"
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
    }

    private static Process StartHost(string hostPath, string workingDirectory)
    {
        var start = new ProcessStartInfo(hostPath, "--stdio-test")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the isolated Host process.");
    }

    private static string SafeResponseType(string? type) => type switch
    {
        "control_ready" => "control_ready",
        "error" => "error",
        null => "missing",
        _ => "other"
    };

    private sealed class FirstResponseException(string safeCode, string? responseType, bool hasError) : Exception(safeCode)
    {
        public string SafeCode { get; } = safeCode;
        public string? ResponseType { get; } = responseType;
        public bool HasError { get; } = hasError;
    }

    private static async Task<BrowserControlDiscovery> ReadDescriptorAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                if (info.Length is > 0 and <= BrowserControlProtocol.MaximumFrameBytes)
                {
                    try
                    {
                        var value = JsonSerializer.Deserialize<BrowserControlDiscovery>(await File.ReadAllBytesAsync(path),
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        if (value is not null) return value;
                    }
                    catch (IOException) { }
                }
            }
            await Task.Delay(50);
        }
        throw new TimeoutException("Host discovery descriptor did not become available.");
    }

    private static async Task<bool> RejectedHandshakeAsync(BrowserControlDiscovery discovery, string variant)
    {
        await using var pipe = new NamedPipeClientStream(".", discovery.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        var process = Process.GetCurrentProcess();
        var created = process.StartTime.ToUniversalTime().ToFileTimeUtc();
        var path = Environment.ProcessPath!;
        var handshake = variant switch
        {
            "bad-nonce" => new BrowserControlHandshake(new string('f', 64), discovery.Generation, process.Id, created, path),
            "bad-pid" => new BrowserControlHandshake(discovery.Nonce, discovery.Generation, process.Id + 12345, created, path),
            "bad-path" => new BrowserControlHandshake(discovery.Nonce, discovery.Generation, process.Id, created, Path.Combine(Path.GetTempPath(), "wrong-client.exe")),
            _ => throw new ArgumentOutOfRangeException(nameof(variant))
        };
        try { await BrowserControlProtocol.WriteFrameAsync(pipe, handshake); }
        catch (IOException) { return true; }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            _ = await BrowserControlProtocol.ReadFrameAsync<BrowserControlResponse>(pipe, timeout.Token);
            return false;
        }
        catch (Exception error) when (error is EndOfStreamException or IOException or OperationCanceledException)
        { return true; }
    }

    private static async Task<bool> NullRequestRejectedAsync(BrowserControlDiscovery discovery, string clientPath)
    {
        await using var pipe = await ConnectAsync(discovery, clientPath);
        var malformed = JsonSerializer.SerializeToUtf8Bytes(new { nonce = discovery.Nonce, request = (object?)null });
        await WriteRawFrameAsync(pipe, malformed);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            _ = await BrowserControlProtocol.ReadFrameAsync<BrowserControlResponse>(pipe, timeout.Token);
            return false;
        }
        catch (Exception error) when (error is EndOfStreamException or IOException or OperationCanceledException)
        { return true; }
    }

    private static async Task<bool> SuccessfulRpcAsync(Process host, BrowserControlDiscovery discovery, string clientPath,
        string operation, string? sessionId, TimeSpan responseDelay, string pendingDirectory)
    {
        var response = await SendRpcAsync(host, discovery, clientPath, BrowserControlProtocol.CreateRequestId(), operation,
            sessionId, default, responseDelay, pendingDirectory);
        return response.Ok && response.State == "ready";
    }

    private static async Task<BrowserControlResponse> SendRpcAsync(Process host, BrowserControlDiscovery discovery, string clientPath,
        string requestId, string operation, string? sessionId, JsonElement data, TimeSpan responseDelay, string pendingDirectory,
        Action<bool>? renewalObserved = null)
    {
        await using var pipe = await ConnectAsync(discovery, clientPath);
        var request = new BrowserControlRequest(requestId, discovery.Generation, operation, sessionId, data);
        await BrowserControlProtocol.WriteFrameAsync(pipe, new BrowserControlPipeCall(discovery.Nonce, request));
        using var nativeRequest = await ReadNativeFrameAsync(host.StandardOutput.BaseStream, TimeSpan.FromSeconds(10));
        var root = nativeRequest.RootElement;
        if (root.GetProperty("type").GetString() != "control_request")
            throw new InvalidDataException("Host did not forward the expected control request.");
        var forwarded = root.GetProperty("requestId").GetString();
        if (!StringComparer.Ordinal.Equals(forwarded, requestId) || root.GetProperty("operation").GetString() != operation)
            throw new InvalidDataException("Host forwarded a different request identity or operation.");
        if (responseDelay > TimeSpan.Zero)
        {
            await Task.Delay(responseDelay);
            var descriptorNow = await ReadDescriptorAsync(Path.Combine(pendingDirectory, $"browser-control-{discovery.Generation}.json"), TimeSpan.FromSeconds(3));
            renewalObserved?.Invoke(descriptorNow.ExpiresAtUnixMilliseconds > discovery.ExpiresAtUnixMilliseconds);
        }
        object responseData = operation switch
        {
            "prepare_start" => new { targetContextId = "synthetic-context" },
            "stop_save" => new { saved = true },
            _ => new { accepted = true }
        };
        var responseState = operation switch
        {
            "prepare_start" => "awaiting_browser_confirmation",
            "stop_save" => "saved",
            _ => "ready"
        };
        await WriteNativeFrameAsync(host.StandardInput.BaseStream, new
        {
            type = "control_response",
            response = new { requestId, generation = discovery.Generation, ok = true, state = responseState, sessionId, data = responseData }
        });
        using var replyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        return await BrowserControlProtocol.ReadFrameAsync<BrowserControlResponse>(pipe, replyTimeout.Token);
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(BrowserControlDiscovery discovery, string clientPath)
    {
        var pipe = new NamedPipeClientStream(".", discovery.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(5000);
        var process = Process.GetCurrentProcess();
        var created = process.StartTime.ToUniversalTime().ToFileTimeUtc();
        var actualPath = Environment.ProcessPath ?? clientPath;
        if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(actualPath), Path.GetFullPath(clientPath)))
            throw new InvalidOperationException("Probe client is not running at the approved isolated executable path.");
        if (!BrowserControlProtocol.ValidateDiscovery(discovery, Path.Combine(AppContext.BaseDirectory, "StudySub.ExtensionHost.exe"), DateTimeOffset.UtcNow, out _) ||
            !BrowserControlPipeIdentity.IsExpectedServer(pipe, discovery))
            throw new UnauthorizedAccessException("Real Host pipe server identity did not match discovery.");
        await BrowserControlProtocol.WriteFrameAsync(pipe, new BrowserControlHandshake(discovery.Nonce, discovery.Generation,
            process.Id, created, actualPath));
        return pipe;
    }

    private static async Task<bool> ClaimChildAsync(string pendingFile, string bindingId)
    {
        var directory = Path.GetDirectoryName(pendingFile)!;
        var start = new ProcessStartInfo(Environment.ProcessPath!, "--claim " + Quote(directory))
        { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start isolated claim child.");
        await child.StandardInput.WriteLineAsync(bindingId);
        child.StandardInput.Close();
        var output = await child.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var stderr = await child.StandardError.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(2));
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        if (child.ExitCode != 0) throw new InvalidOperationException("Claim child failed: " + stderr);
        return StringComparer.Ordinal.Equals(output.Trim(), "claimed");
    }

    private static int ClaimChild(string directory)
    {
        var bindingId = Console.ReadLine();
        if (bindingId is null) return 2;
        var claimed = new BrowserControlPendingStore(directory).TryClaim(bindingId, DateTimeOffset.UtcNow, out _);
        Console.WriteLine(claimed ? "claimed" : "denied");
        return 0;
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";
    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static async Task WriteNativeFrameAsync<T>(Stream stream, T value)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value);
        if (body.Length is <= 0 or > MaxNativeFrame) throw new InvalidDataException("Invalid native frame size.");
        var header = BitConverter.GetBytes(body.Length);
        await stream.WriteAsync(header);
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private static async Task WriteRawFrameAsync(Stream stream, byte[] body)
    {
        var header = BitConverter.GetBytes(body.Length);
        await stream.WriteAsync(header);
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private static async Task<JsonDocument> ReadNativeFrameAsync(Stream stream, TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellation.Token);
        var length = BitConverter.ToInt32(header);
        if (length is <= 0 or > MaxNativeFrame) throw new InvalidDataException("Invalid native host frame length.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellation.Token);
        return JsonDocument.Parse(body);
    }
}
