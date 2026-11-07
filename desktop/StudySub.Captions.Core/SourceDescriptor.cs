using System.Security.Cryptography;

namespace StudySub.Captions.Core;

/// <summary>A short-lived, opaque choice backed by a host-observed process or device identity.</summary>
public sealed record SourceDescriptor(
    string Token,
    AudioSourceKind Kind,
    string Label,
    int? ProcessId,
    long? ProcessCreatedFileTimeUtc,
    string? DeviceId,
    DateTimeOffset ExpiresAt)
{
    public static SourceDescriptor Create(AudioSourceKind kind, string label, DateTimeOffset expiresAt,
        int? processId = null, long? processCreatedFileTimeUtc = null, string? deviceId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        if (kind == AudioSourceKind.Application && (processId is null or <= 0 || processCreatedFileTimeUtc is null || !string.IsNullOrEmpty(deviceId)))
            throw new ArgumentException("Application sources need a process ID and creation time only.");
        if (kind == AudioSourceKind.Microphone && (string.IsNullOrWhiteSpace(deviceId) || processId is not null || processCreatedFileTimeUtc is not null))
            throw new ArgumentException("Microphone sources need a device ID only.");
        if (kind is AudioSourceKind.SystemPlayback or AudioSourceKind.BrowserTab &&
            (processId is not null || processCreatedFileTimeUtc is not null || deviceId is not null))
            throw new ArgumentException("System and tab sources do not carry a process or device identity.");
        return new SourceDescriptor(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
            kind, label, processId, processCreatedFileTimeUtc, deviceId, expiresAt);
    }

    public bool IsValidAt(DateTimeOffset now) => ExpiresAt > now;

    public bool MatchesProcess(int processId, long createdFileTimeUtc, bool alive) =>
        Kind == AudioSourceKind.Application && alive && ProcessId == processId &&
        ProcessCreatedFileTimeUtc == createdFileTimeUtc;

    public static bool AcceptsBrowserPcm(AudioSourceKind kind) => kind == AudioSourceKind.BrowserTab;

    public static string ToWireKind(AudioSourceKind kind) => kind switch
    {
        AudioSourceKind.BrowserTab => "browser-tab",
        AudioSourceKind.SystemPlayback => "system",
        AudioSourceKind.Application => "application",
        AudioSourceKind.Microphone => "microphone",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static bool TryParseWireKind(string? value, out AudioSourceKind kind)
    {
        kind = value switch
        {
            "browser-tab" => AudioSourceKind.BrowserTab,
            "system" => AudioSourceKind.SystemPlayback,
            "application" => AudioSourceKind.Application,
            "microphone" => AudioSourceKind.Microphone,
            _ => (AudioSourceKind)(-1)
        };
        return Enum.IsDefined(kind);
    }
}

public sealed class SourceTokenRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SourceDescriptor> _sources = new(StringComparer.Ordinal);

    public IReadOnlyList<SourceDescriptor> Replace(IEnumerable<SourceDescriptor> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var list = sources.ToArray();
        if (list.Any(item => string.IsNullOrWhiteSpace(item.Token) || item.Token.Length != 64) ||
            list.Select(item => item.Token).Distinct(StringComparer.Ordinal).Count() != list.Length)
            throw new ArgumentException("Source tokens must be unique 256-bit opaque values.", nameof(sources));
        lock (_gate)
        {
            _sources.Clear();
            foreach (var item in list) _sources.Add(item.Token, item);
        }
        return list;
    }

    public bool TryResolve(string token, AudioSourceKind expectedKind, DateTimeOffset now,
        out SourceDescriptor? source, out string failure, bool consume = false)
    {
        lock (_gate)
        {
            if (!_sources.TryGetValue(token, out source))
            { failure = "unknown-source-token"; return false; }
            if (!source.IsValidAt(now))
            { _sources.Remove(token); source = null; failure = "expired-source-token"; return false; }
            if (source.Kind != expectedKind)
            { source = null; failure = "source-kind-mismatch"; return false; }
            if (consume) _sources.Remove(token);
            failure = "";
            return true;
        }
    }

    public void Clear() { lock (_gate) _sources.Clear(); }
}

/// <summary>One cross-process local session owner. Dispose on the acquiring UI thread.</summary>
public sealed class UserSessionLease : IDisposable
{
    private static readonly object ProcessGate = new();
    private static readonly HashSet<string> ProcessOwners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Mutex _mutex;
    private readonly string _name;
    private readonly int _ownerThreadId;
    private bool _disposed;
    private UserSessionLease(Mutex mutex, string name) { _mutex = mutex; _name = name; _ownerThreadId = Environment.CurrentManagedThreadId; }

    public static bool TryAcquire(string name, out UserSessionLease? lease)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();
        if (name.Length == 0 || name.IndexOf('\0') >= 0) throw new ArgumentException("Mutex name is invalid.", nameof(name));
        lock (ProcessGate)
        {
            if (!ProcessOwners.Add(name)) { lease = null; return false; }
        }
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(false, name);
            try
            {
                if (!mutex.WaitOne(0))
                {
                    mutex.Dispose();
                    lock (ProcessGate) ProcessOwners.Remove(name);
                    lease = null; return false;
                }
            }
            catch (AbandonedMutexException) { }
            lease = new UserSessionLease(mutex, name);
            return true;
        }
        catch
        {
            mutex?.Dispose();
            lock (ProcessGate) ProcessOwners.Remove(name);
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (Environment.CurrentManagedThreadId != _ownerThreadId)
            throw new InvalidOperationException("The session lease must be released on the acquiring UI thread.");
        _mutex.ReleaseMutex();
        lock (ProcessGate) ProcessOwners.Remove(_name);
        _disposed = true;
        _mutex.Dispose();
    }
}
