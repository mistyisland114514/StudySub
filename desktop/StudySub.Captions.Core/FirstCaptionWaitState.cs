namespace StudySub.Captions.Core;

public enum FirstCaptionWaitDisplay
{
    Active,
    Waiting,
    Prompt
}

/// <summary>Tracks the first newly observed caption without stopping a live session.</summary>
public sealed class FirstCaptionWaitState
{
    public static readonly TimeSpan PromptAfter = TimeSpan.FromSeconds(15);
    private TimeSpan? _startedAt;
    private bool _paused;
    private bool _observedFirstText;

    public bool IsWaiting => _startedAt.HasValue && !_paused && !_observedFirstText;
    public bool HasObservedFirstText => _observedFirstText;
    public bool PromptWasShown { get; private set; }
    public FirstCaptionWaitDisplay Display => !IsWaiting ? FirstCaptionWaitDisplay.Active :
        PromptWasShown ? FirstCaptionWaitDisplay.Prompt : FirstCaptionWaitDisplay.Waiting;

    public void Start(TimeSpan now)
    {
        _startedAt = now;
        _paused = false;
        _observedFirstText = false;
        PromptWasShown = false;
    }

    public void Pause() => _paused = true;

    public void Resume(TimeSpan now)
    {
        _paused = false;
        if (!_observedFirstText)
        {
            _startedAt = now;
            PromptWasShown = false;
        }
    }

    public bool ObserveFirstText()
    {
        if (!_startedAt.HasValue || _observedFirstText) return false;
        _observedFirstText = true;
        var shouldClearPrompt = PromptWasShown;
        PromptWasShown = false;
        return shouldClearPrompt;
    }

    public bool TryShowPrompt(TimeSpan now, bool allowed)
    {
        if (!allowed || !IsWaiting || PromptWasShown || now - _startedAt!.Value < PromptAfter)
            return false;
        PromptWasShown = true;
        return true;
    }

    public void Reset()
    {
        _startedAt = null;
        _paused = false;
        _observedFirstText = false;
        PromptWasShown = false;
    }
}
