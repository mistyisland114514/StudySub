using System.IO;

namespace StudySub.Captions;

internal enum CaptionReadDisposition
{
    TextAvailable,
    WaitingForFirstText,
    TemporarilyUnreadable
}

internal sealed record CaptionReadResult(CaptionReadDisposition Disposition, string Text)
{
    internal static CaptionReadResult Available(string text) => new(CaptionReadDisposition.TextAvailable, text);
    internal static CaptionReadResult Waiting() => new(CaptionReadDisposition.WaitingForFirstText, "");
    internal static CaptionReadResult Temporary() => new(CaptionReadDisposition.TemporarilyUnreadable, "");
}

internal sealed class CaptionBridgeException(string code, string safeDescription, Exception? inner = null)
    : InvalidOperationException(safeDescription, inner)
{
    internal string Code { get; } = code;
}

internal sealed class CaptionRecoveryWindow
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(12);
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _timeout;
    private DateTimeOffset? _unreadableSince;

    internal CaptionRecoveryWindow(Func<DateTimeOffset>? utcNow = null, TimeSpan? timeout = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _timeout = timeout ?? DefaultTimeout;
        if (_timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    internal bool IsRecovering => _unreadableSince is not null;
    internal TimeSpan? Elapsed => _unreadableSince is { } started ? _utcNow() - started : null;

    internal bool MarkUnreadable()
    {
        _unreadableSince ??= _utcNow();
        return _utcNow() - _unreadableSince.Value >= _timeout;
    }

    internal void MarkReadable() => _unreadableSince = null;
}

internal sealed record CaptionTerminalReason(
    string Source,
    string Phase,
    string? ExceptionType,
    int? HResult,
    string SafeDescription,
    DateTimeOffset TimestampUtc)
{
    internal static CaptionTerminalReason Create(string source, string phase, string safeDescription, Exception? error = null) =>
        new(source, phase, error?.GetType().FullName, error?.HResult, safeDescription, DateTimeOffset.UtcNow);

    internal static CaptionTerminalReason FromBrowserStopCode(string? code) => code switch
    {
        null or "user-stop" => Create("user-stop", "browser-stop", "本次翻译已由连接面板停止。"),
        "track-ended" => Create("browser-stop", "track-ended", "目标网页音轨已结束，翻译已停止。"),
        "audio-backlog" => Create("browser-stop", "audio-backlog", "本机音频通道持续积压，翻译已停止。"),
        "audio-error" => Create("browser-stop", "audio-error", "浏览器音频通道发生错误，翻译已停止。"),
        "idle-timeout" => Create("idle-timeout", "no-new-caption", "长时间没有新字幕，翻译已自动停止。"),
        _ => throw new InvalidDataException("不支持的浏览器停止原因。")
    };

    internal CaptionTerminalReasonWire ToWire() => new(
        Source, Phase, ExceptionType, HResult, SafeDescription, TimestampUtc);
}

// Extension IPC uses camelCase without changing the app's shared session JSON
// options, which intentionally preserve their existing property naming.
internal sealed record CaptionTerminalReasonWire(
    string source,
    string phase,
    string? exceptionType,
    int? hResult,
    string safeDescription,
    DateTimeOffset timestampUtc);

internal sealed class CaptionTerminalReasonState
{
    internal CaptionTerminalReason? First { get; private set; }

    internal bool TrySet(CaptionTerminalReason reason)
    {
        if (First is not null) return false;
        First = reason;
        return true;
    }

    internal void Reset() => First = null;
}

internal sealed record CaptionBridgeSnapshot(
    int? ProcessId,
    long? ProcessCreatedFileTimeUtc,
    long WindowHandle,
    bool CaptionTextNodeFound,
    bool IsBackground,
    bool WaitingForCaptionText)
{
    internal static readonly CaptionBridgeSnapshot Empty = new(null, null, 0, false, false, true);
}
