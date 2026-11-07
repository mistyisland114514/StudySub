using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace StudySub.Captions.Core;

public sealed record BrowserControlDiscovery(
    int ProtocolVersion,
    string PipeName,
    int ServerProcessId,
    long ServerCreatedFileTimeUtc,
    string ServerExecutablePath,
    string Nonce,
    string Generation,
    long ExpiresAtUnixMilliseconds);

public sealed record BrowserControlRequest(
    string RequestId,
    string Generation,
    string Operation,
    string? SessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Data = default);

public sealed record BrowserControlResponse(
    string RequestId,
    string Generation,
    bool Ok,
    string State,
    string? SessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Data = default,
    string? Error = null);

public sealed record BrowserControlHandshake(string Nonce, string Generation, int ClientProcessId,
    long ClientCreatedFileTimeUtc, string ClientExecutablePath);
public sealed record BrowserControlPipeCall(string Nonce, BrowserControlRequest Request);

public static class BrowserControlProtocol
{
    public const int CurrentVersion = 1;
    public const int MaximumFrameBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 16
    };
    private static readonly HashSet<string> Operations = new(StringComparer.Ordinal)
    {
        "list_tabs", "prepare_start", "get_state", "set_paused", "stop_save",
        "cancel_pending", "focus_controls"
    };

    public static bool IsAllowedOperation(string? operation) => operation is not null && Operations.Contains(operation);

    public static BrowserControlRequest ValidateCall(BrowserControlPipeCall? call, string expectedNonce, string expectedGeneration)
    {
        if (call?.Request is null) throw new InvalidDataException("Browser control request is missing.");
        if (!StringComparer.Ordinal.Equals(call.Nonce, expectedNonce) ||
            !StringComparer.Ordinal.Equals(call.Request.Generation, expectedGeneration) ||
            !IsValidRequestId(call.Request.RequestId) || !IsAllowedOperation(call.Request.Operation))
            throw new InvalidDataException("Invalid browser control request.");
        return call.Request;
    }

    public static string CreateRequestId() => Guid.NewGuid().ToString("N");

    public static bool IsValidRequestId(string? requestId) => requestId is { Length: 32 } &&
        requestId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static byte[] Serialize<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (bytes.Length is <= 0 or > MaximumFrameBytes) throw new InvalidDataException("Browser control frame exceeds its size limit.");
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
        if (length is <= 0 or > MaximumFrameBytes) throw new InvalidDataException("Invalid browser control frame length.");
        var bytes = new byte[length];
        await ReadExactlyAsync(stream, bytes, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes, JsonOptions) ?? throw new InvalidDataException("Empty browser control frame.");
    }

    public static bool ValidateDiscovery(BrowserControlDiscovery? discovery, string approvedHostPath,
        DateTimeOffset now, out string error)
    {
        error = "invalid-discovery";
        if (discovery is null || discovery.ProtocolVersion != CurrentVersion) return false;
        if (string.IsNullOrWhiteSpace(discovery.PipeName) || discovery.PipeName.Length > 128 ||
            !discovery.PipeName.StartsWith("StudySub.Control.", StringComparison.Ordinal) ||
            discovery.PipeName.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '.'))) return false;
        if (discovery.ServerProcessId <= 0 || discovery.ServerCreatedFileTimeUtc <= 0) return false;
        if (!IsHex(discovery.Nonce, 64) || !IsHex(discovery.Generation, 32)) return false;
        DateTimeOffset expires;
        try { expires = DateTimeOffset.FromUnixTimeMilliseconds(discovery.ExpiresAtUnixMilliseconds); }
        catch (ArgumentOutOfRangeException) { error = "discovery-expiry-invalid"; return false; }
        if (expires <= now || expires > now.AddMinutes(2)) { error = "discovery-expired"; return false; }
        try
        {
            var expected = Path.GetFullPath(approvedHostPath);
            var actual = Path.GetFullPath(discovery.ServerExecutablePath);
            if (!StringComparer.OrdinalIgnoreCase.Equals(expected, actual)) { error = "host-path-mismatch"; return false; }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        { error = "host-path-invalid"; return false; }
        error = "";
        return true;
    }

    public static string CreateSecret(int byteCount = 32) => Convert.ToHexString(RandomNumberGenerator.GetBytes(byteCount)).ToLowerInvariant();
    public static bool IsHexSecret(string? value) => IsHex(value, 32);

    private static bool IsHex(string? value, int length) => value is { Length: var actual } && actual == length &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> target, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < target.Length)
        {
            var read = await stream.ReadAsync(target[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("Browser control connection closed mid-frame.");
            offset += read;
        }
    }
}

public static class BrowserControlPipeIdentity
{
    public static bool IsExpectedServer(NamedPipeClientStream pipe, BrowserControlDiscovery discovery)
    {
        return IsExpectedServer(pipe, discovery.ServerProcessId, discovery.ServerCreatedFileTimeUtc, discovery.ServerExecutablePath);
    }

    public static bool IsExpectedServer(NamedPipeClientStream pipe, int expectedProcessId,
        long expectedCreatedFileTimeUtc, string expectedExecutablePath)
    {
        if (!OperatingSystem.IsWindows() || !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var processId)) return false;
        return processId == (uint)expectedProcessId &&
            MatchesProcess((int)processId, expectedCreatedFileTimeUtc, expectedExecutablePath);
    }

    public static bool IsExpectedClient(NamedPipeServerStream pipe, int expectedProcessId,
        long expectedCreatedFileTimeUtc, string expectedExecutablePath)
    {
        if (!OperatingSystem.IsWindows() || !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var processId)) return false;
        return (int)processId == expectedProcessId && MatchesProcess((int)processId, expectedCreatedFileTimeUtc, expectedExecutablePath);
    }

    public static bool MatchesProcess(int processId, long expectedCreatedFileTimeUtc, string expectedExecutablePath)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited || process.StartTime.ToUniversalTime().ToFileTimeUtc() != expectedCreatedFileTimeUtc) return false;
            var path = process.MainModule?.FileName;
            return !string.IsNullOrWhiteSpace(path) && StringComparer.OrdinalIgnoreCase.Equals(
                Path.GetFullPath(path), Path.GetFullPath(expectedExecutablePath));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or NotSupportedException)
        { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
