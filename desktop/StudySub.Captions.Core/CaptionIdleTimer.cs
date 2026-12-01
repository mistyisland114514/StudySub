namespace StudySub.Captions.Core;

/// <summary>Tracks elapsed time since newly observed captions, excluding pauses.</summary>
public sealed class CaptionIdleTimer
{
    private TimeSpan _lastActivity;
    public void Start(TimeSpan now) => _lastActivity = now;
    public void ObserveNewText(TimeSpan now) => _lastActivity = now;
    public void Resume(TimeSpan now) => _lastActivity = now;
    public bool IsExpired(TimeSpan now, int minutes, bool paused) =>
        !paused && minutes > 0 && now >= _lastActivity && now - _lastActivity >= TimeSpan.FromMinutes(minutes);
}
