using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StudySub.Captions.Core;

public static class BrowserControlPendingStates
{
    public const string Unclaimed = "unclaimed";
    public const string Claimed = "claimed";
    public const string Starting = "starting";
    public const string Running = "running";
    public const string Paused = "paused";
    public const string Saved = "saved";
    public const string Cancelled = "cancelled";
    public const string ExpiredUnclaimed = "expired_unclaimed";
    public const string FailedBeforeStart = "failed_before_start";
    public const string Unknown = "unknown";
}

public sealed record BrowserControlPendingBinding(string RequestId, string BindingId, int ProcessId,
    long CreatedFileTimeUtc, string ExecutablePath, long ExpiresAtUnixMilliseconds, bool Claimed,
    string? TargetContextId = null, string State = BrowserControlPendingStates.Unclaimed,
    string? SessionId = null, long TerminalAtUnixMilliseconds = 0);

public sealed record BrowserControlPendingCancelResult(bool Owned, string State, string? SessionId = null);

/// <summary>Small same-user, cross-process store for a pending desktop-to-tab start.</summary>
public sealed class BrowserControlPendingStore
{
    private const int MaximumEntries = 256;
    private static readonly TimeSpan TerminalRetention = TimeSpan.FromMinutes(10);
    private readonly string _directory;
    private readonly string _mutexName;
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    public BrowserControlPendingStore(string directory)
    {
        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var lockPath = OperatingSystem.IsWindows() ? _directory.ToUpperInvariant() : _directory;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lockPath))).ToLowerInvariant()[..24];
        _mutexName = "Local\\StudySub.Pending." + digest;
    }

    public BrowserControlPendingBinding Prepare(BrowserControlPendingBinding binding)
    {
        if (!BrowserControlProtocol.IsValidRequestId(binding.RequestId) || !BrowserControlProtocol.IsHexSecret(binding.BindingId) ||
            binding.ProcessId <= 0 || binding.CreatedFileTimeUtc <= 0 || binding.ExpiresAtUnixMilliseconds <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ||
            string.IsNullOrWhiteSpace(binding.ExecutablePath)) throw new ArgumentException("Pending binding is invalid.", nameof(binding));
        return WithLock(() =>
        {
            Directory.CreateDirectory(_directory);
            PruneLocked(DateTimeOffset.UtcNow, out _);
            var files = Directory.EnumerateFiles(_directory, "pending-*.json").ToArray();
            if (files.Length >= MaximumEntries) throw new InvalidOperationException("Too many live browser control requests are pending.");
            var path = GetPath(binding.BindingId);
            var normalized = binding with { Claimed = false, State = BrowserControlPendingStates.Unclaimed, SessionId = null, TerminalAtUnixMilliseconds = 0 };
            WriteAtomic(path, normalized);
            return normalized;
        });
    }

    public bool TryClaim(string bindingId, DateTimeOffset now, out BrowserControlPendingBinding? binding)
    {
        binding = null;
        if (!BrowserControlProtocol.IsHexSecret(bindingId)) return false;
        BrowserControlPendingBinding? found = null;
        var claimed = WithLock(() =>
        {
            var path = GetPath(bindingId);
            var value = Read(path);
            if (value is null) return false;
            var state = EffectiveState(value);
            if (state != BrowserControlPendingStates.Unclaimed) return false;
            if (value.ExpiresAtUnixMilliseconds <= now.ToUnixTimeMilliseconds() || !OwnerAlive(value))
            {
                found = ChangeState(path, value, BrowserControlPendingStates.ExpiredUnclaimed, null, now);
                return false;
            }
            found = ChangeState(path, value, BrowserControlPendingStates.Claimed, null, now);
            return true;
        });
        binding = found;
        return claimed;
    }

    public BrowserControlPendingCancelResult CancelPending(string requestId, int processId,
        long createdFileTimeUtc, string executablePath, DateTimeOffset now)
    {
        if (!BrowserControlProtocol.IsValidRequestId(requestId) || processId <= 0 || createdFileTimeUtc <= 0)
            return new BrowserControlPendingCancelResult(false, "unknown");
        return WithLock(() =>
        {
            foreach (var path in EnumeratePending())
            {
                var value = Read(path);
                if (value is null || !StringComparer.Ordinal.Equals(value.RequestId, requestId)) continue;
                if (!SameOwner(value, processId, createdFileTimeUtc, executablePath)) return new BrowserControlPendingCancelResult(false, "not_owned");
                var state = EffectiveState(value);
                if (state == BrowserControlPendingStates.Unclaimed)
                {
                    if (value.ExpiresAtUnixMilliseconds <= now.ToUnixTimeMilliseconds() || !OwnerAlive(value))
                        value = ChangeState(path, value, BrowserControlPendingStates.ExpiredUnclaimed, null, now);
                    else value = ChangeState(path, value, BrowserControlPendingStates.Cancelled, null, now);
                    return new BrowserControlPendingCancelResult(true, value.State, value.SessionId);
                }
                return new BrowserControlPendingCancelResult(true, state, value.SessionId);
            }
            return new BrowserControlPendingCancelResult(false, "unknown");
        });
    }

    public bool TryCancel(string requestId, int processId, long createdFileTimeUtc, string executablePath) =>
        CancelPending(requestId, processId, createdFileTimeUtc, executablePath, DateTimeOffset.UtcNow).State == BrowserControlPendingStates.Cancelled;

    public BrowserControlPendingBinding? FindOwned(string requestId, int processId, long createdFileTimeUtc,
        string executablePath, DateTimeOffset now)
    {
        if (!BrowserControlProtocol.IsValidRequestId(requestId)) return null;
        return WithLock(() => EnumeratePending().Select(Read).FirstOrDefault(value => value is not null &&
            StringComparer.Ordinal.Equals(value.RequestId, requestId) && EffectiveState(value) == BrowserControlPendingStates.Unclaimed &&
            value.ExpiresAtUnixMilliseconds > now.ToUnixTimeMilliseconds() &&
            SameOwner(value, processId, createdFileTimeUtc, executablePath)));
    }

    public BrowserControlPendingBinding? FindRequestOwned(string requestId, int processId, long createdFileTimeUtc,
        string executablePath)
    {
        if (!BrowserControlProtocol.IsValidRequestId(requestId)) return null;
        return WithLock(() => EnumeratePending().Select(Read).FirstOrDefault(value => value is not null &&
            StringComparer.Ordinal.Equals(value.RequestId, requestId) && SameOwner(value, processId, createdFileTimeUtc, executablePath)));
    }

    public bool TrySetBindingState(string bindingId, string state, string? sessionId = null)
    {
        if (!BrowserControlProtocol.IsHexSecret(bindingId) || !IsAllowedState(state)) return false;
        return WithLock(() =>
        {
            var path = GetPath(bindingId);
            var value = Read(path);
            if (value is null) return false;
            if (!CanTransition(EffectiveState(value), state)) return false;
            ChangeState(path, value, state, sessionId, DateTimeOffset.UtcNow);
            return true;
        });
    }

    public bool TrySetRequestState(string requestId, int processId, long createdFileTimeUtc,
        string executablePath, string state, string? sessionId = null)
    {
        if (!BrowserControlProtocol.IsValidRequestId(requestId) || !IsAllowedState(state)) return false;
        return WithLock(() =>
        {
            foreach (var path in EnumeratePending())
            {
                var value = Read(path);
                if (value is null || !StringComparer.Ordinal.Equals(value.RequestId, requestId) ||
                    !SameOwner(value, processId, createdFileTimeUtc, executablePath)) continue;
                if (!CanTransition(EffectiveState(value), state)) return false;
                ChangeState(path, value, state, sessionId, DateTimeOffset.UtcNow);
                return true;
            }
            return false;
        });
    }

    /// <summary>Marks expired unclaimed bindings as queryable terminal records; claimed work never expires by its prepare TTL.</summary>
    public IReadOnlyList<BrowserControlPendingBinding> Prune(DateTimeOffset now) => WithLock(() =>
    {
        PruneLocked(now, out var transitioned);
        return (IReadOnlyList<BrowserControlPendingBinding>)transitioned;
    });

    public void SetTargetContext(string bindingId, string? contextId)
    {
        if (!BrowserControlProtocol.IsHexSecret(bindingId)) return;
        WithLock(() =>
        {
            var path = GetPath(bindingId); var value = Read(path);
            if (value is not null && EffectiveState(value) == BrowserControlPendingStates.Unclaimed)
                WriteAtomic(path, value with { TargetContextId = contextId });
            return 0;
        });
    }

    private IReadOnlyList<BrowserControlPendingBinding> PruneLocked(DateTimeOffset now, out List<BrowserControlPendingBinding> transitioned)
    {
        transitioned = new List<BrowserControlPendingBinding>();
        var nowMs = now.ToUnixTimeMilliseconds();
        var files = EnumeratePending().ToArray();
        foreach (var path in files)
        {
            var value = Read(path);
            if (value is null) { TryDelete(path); continue; }
            var state = EffectiveState(value);
            if (state == BrowserControlPendingStates.Unclaimed &&
                (value.ExpiresAtUnixMilliseconds <= nowMs || !OwnerAlive(value)))
                transitioned.Add(ChangeState(path, value, BrowserControlPendingStates.ExpiredUnclaimed, null, now));
            else if (IsTerminal(state) && value.TerminalAtUnixMilliseconds > 0 &&
                value.TerminalAtUnixMilliseconds + (long)TerminalRetention.TotalMilliseconds <= nowMs)
                TryDelete(path);
        }
        var remaining = EnumeratePending().Select(path => (Path: path, Value: Read(path)))
            .Where(item => item.Value is not null).ToList();
        var terminal = remaining.Where(item => IsTerminal(EffectiveState(item.Value!)))
            .OrderBy(item => item.Value!.TerminalAtUnixMilliseconds).ToList();
        while (remaining.Count > MaximumEntries && terminal.Count > 0)
        {
            var oldest = terminal[0]; terminal.RemoveAt(0); remaining.Remove(oldest); TryDelete(oldest.Path);
        }
        return transitioned;
    }

    private static BrowserControlPendingBinding ChangeState(string path, BrowserControlPendingBinding value,
        string state, string? sessionId, DateTimeOffset now)
    {
        var terminal = IsTerminal(state);
        var updated = value with
        {
            Claimed = state != BrowserControlPendingStates.Unclaimed && state != BrowserControlPendingStates.Cancelled && state != BrowserControlPendingStates.ExpiredUnclaimed,
            State = state,
            SessionId = sessionId ?? value.SessionId,
            TerminalAtUnixMilliseconds = terminal ? (value.TerminalAtUnixMilliseconds > 0 ? value.TerminalAtUnixMilliseconds : now.ToUnixTimeMilliseconds()) : 0
        };
        WriteAtomic(path, updated);
        return updated;
    }

    private static string EffectiveState(BrowserControlPendingBinding value) =>
        string.IsNullOrWhiteSpace(value.State) || value.State == BrowserControlPendingStates.Unclaimed && value.Claimed
            ? value.Claimed ? BrowserControlPendingStates.Claimed : BrowserControlPendingStates.Unclaimed
            : value.State;

    private static bool IsAllowedState(string state) => state is
        BrowserControlPendingStates.Unclaimed or BrowserControlPendingStates.Claimed or BrowserControlPendingStates.Starting or
        BrowserControlPendingStates.Running or BrowserControlPendingStates.Paused or BrowserControlPendingStates.Saved or
        BrowserControlPendingStates.Cancelled or BrowserControlPendingStates.ExpiredUnclaimed or
        BrowserControlPendingStates.FailedBeforeStart or BrowserControlPendingStates.Unknown;

    private static bool CanTransition(string from, string to)
    {
        if (from == to) return true;
        return from switch
        {
            BrowserControlPendingStates.Unclaimed => to is BrowserControlPendingStates.Claimed or BrowserControlPendingStates.Cancelled or BrowserControlPendingStates.ExpiredUnclaimed,
            BrowserControlPendingStates.Claimed => to is BrowserControlPendingStates.Starting or BrowserControlPendingStates.Running or BrowserControlPendingStates.Paused or BrowserControlPendingStates.Saved or BrowserControlPendingStates.FailedBeforeStart or BrowserControlPendingStates.Unknown,
            BrowserControlPendingStates.Starting => to is BrowserControlPendingStates.Running or BrowserControlPendingStates.Paused or BrowserControlPendingStates.Saved or BrowserControlPendingStates.FailedBeforeStart or BrowserControlPendingStates.Unknown,
            BrowserControlPendingStates.Running or BrowserControlPendingStates.Paused => to is BrowserControlPendingStates.Running or BrowserControlPendingStates.Paused or BrowserControlPendingStates.Saved or BrowserControlPendingStates.Unknown,
            BrowserControlPendingStates.Unknown => to is BrowserControlPendingStates.Running or BrowserControlPendingStates.Paused or BrowserControlPendingStates.Saved,
            _ => false
        };
    }

    private static bool IsTerminal(string state) => state is BrowserControlPendingStates.Saved or
        BrowserControlPendingStates.Cancelled or BrowserControlPendingStates.ExpiredUnclaimed or BrowserControlPendingStates.FailedBeforeStart;

    private IEnumerable<string> EnumeratePending() => Directory.Exists(_directory)
        ? Directory.EnumerateFiles(_directory, "pending-*.json") : Array.Empty<string>();

    private bool OwnerAlive(BrowserControlPendingBinding value) =>
        BrowserControlPipeIdentity.MatchesProcess(value.ProcessId, value.CreatedFileTimeUtc, value.ExecutablePath);

    private static bool SameOwner(BrowserControlPendingBinding value, int pid, long created, string path)
    {
        try { return value.ProcessId == pid && value.CreatedFileTimeUtc == created &&
            StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(value.ExecutablePath), Path.GetFullPath(path)); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    private string GetPath(string bindingId) => Path.Combine(_directory, "pending-" + bindingId + ".json");
    private static BrowserControlPendingBinding? Read(string path)
    {
        try
        {
            var info = new FileInfo(path); if (info.Length is <= 0 or > BrowserControlProtocol.MaximumFrameBytes) return null;
            return JsonSerializer.Deserialize<BrowserControlPendingBinding>(File.ReadAllBytes(path), Options);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    private static void WriteAtomic(string path, BrowserControlPendingBinding value)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value, Options));
        File.Move(temp, path, true);
    }
    private static void TryDelete(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    private T WithLock<T>(Func<T> action)
    {
        using var mutex = new Mutex(false, _mutexName);
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(3)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new TimeoutException("Pending desktop binding store is busy.");
            return action();
        }
        finally { if (acquired) mutex.ReleaseMutex(); }
    }
}
