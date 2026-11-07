using System.Text.RegularExpressions;

namespace StudySub.Captions.Core;

public sealed record PreviewSnapshot(long Sequence, int Start, string Source);

public sealed class PreviewPlanner
{
    private static readonly Regex Tokens = new(@"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]|[\p{L}\p{M}\p{N}]+(?:['’][\p{L}\p{M}\p{N}]+)*");
    private string _text = "";
    private PreviewSnapshot? _last;
    private long _sequence;
    private TimeSpan _issuedAt;
    public string Candidate { get; private set; } = "";
    public void Observe(string text) => _text = text;
    public PreviewSnapshot? Take(TimeSpan now)
    {
        var parts = CaptionAccumulator.SplitSentences(_text);
        if (parts.Count == 0) { Candidate = ""; return null; }
        var offset = 0; var contextStart = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            var start = _text.IndexOf(parts[i], offset, StringComparison.Ordinal);
            if (start < 0) continue;
            if (i == Math.Max(0, parts.Count - 2)) contextStart = start;
            offset = start + parts[i].Length;
        }
        var context = _text[contextStart..].TrimEnd();
        var tokens = Tokens.Matches(context);
        if (tokens.Count > 64)
        {
            contextStart += tokens[tokens.Count - 64].Index;
            context = _text[contextStart..].TrimEnd();
            tokens = Tokens.Matches(context);
        }
        if (tokens.Count < 3 && !CaptionAccumulator.HasSentenceEnding(context)) { Candidate = ""; return null; }
        var item = (Start: contextStart, Source: context, Words: tokens.Count);
        Candidate = item.Source;
        if (_last is { } last)
        {
            if (last.Start == item.Start && last.Source == item.Source) return null;
            var elapsed = now - _issuedAt;
            if (elapsed < TimeSpan.FromMilliseconds(800)) return null;
            var added = item.Words - Tokens.Matches(last.Source).Count;
            if (last.Start == item.Start && added < 3 && !CaptionAccumulator.HasSentenceEnding(item.Source) && elapsed < TimeSpan.FromMilliseconds(1200)) return null;
        }
        _issuedAt = now;
        return _last = new PreviewSnapshot(++_sequence, item.Start, item.Source);
    }
    public bool IsValid(PreviewSnapshot snapshot) => snapshot.Start >= 0 && snapshot.Start + snapshot.Source.Length <= _text.Length &&
        _text.AsSpan(snapshot.Start, snapshot.Source.Length).SequenceEqual(snapshot.Source.AsSpan());
    public void Retry() => _last = null;
    public void Reset() { _text = Candidate = ""; _last = null; _sequence = 0; _issuedAt = TimeSpan.Zero; }
}

// The live preview never writes a CaptionSession. Final history has a separate queue.
public sealed class PreviewTranslation
{
    private readonly Func<string, CancellationToken, Task<string>> _translate;
    private readonly TimeSpan _interval;
    private readonly PreviewPlanner _planner = new();
    private CancellationTokenSource _cancel = new();
    private PreviewSnapshot? _pending, _displayed;
    private string _chinese = "";
    private long _generation, _displaySequence;
    private TimeSpan _now, _retryAfter;
    private DateTimeOffset _lastRequest;
    private bool _enabled;
    public bool IsBusy { get; private set; }
    public bool HasPending => _pending != null;
    public string Source => _displayed?.Source ?? _planner.Candidate;
    public string Chinese => _displayed == null ? "" : _chinese;
    public Task Completion { get; private set; } = Task.CompletedTask;
    public event Action? Changed;
    public event Action<string>? Failed;
    public PreviewTranslation(Func<string, CancellationToken, Task<string>> translate, TimeSpan? interval = null)
    { _translate = translate; _interval = interval ?? TimeSpan.FromMilliseconds(800); }
    public void Reset()
    {
        Stop(); _cancel.Dispose(); _cancel = new(); _planner.Reset();
        _displayed = null; _chinese = ""; _displaySequence = 0; _retryAfter = TimeSpan.Zero;
        _lastRequest = DateTimeOffset.MinValue; _enabled = true;
    }
    public void Tick(string text, TimeSpan now)
    {
        if (!_enabled) return;
        _now = now; _planner.Observe(text);
        // Keep the last complete bilingual snapshot until a replacement is ready.
        // Its own English stays visible with it; stale NEW replies are still rejected.
        if (now < _retryAfter) return;
        var snapshot = _planner.Take(now);
        if (snapshot != null) { _pending = snapshot; if (_displayed == null) Changed?.Invoke(); }
        if (!IsBusy && _pending != null) Completion = PumpAsync(_generation, _cancel.Token);
    }
    private async Task PumpAsync(long generation, CancellationToken token)
    {
        IsBusy = true;
        try
        {
            while (_pending != null && generation == _generation && !token.IsCancellationRequested)
            {
                var delay = _interval - (DateTimeOffset.UtcNow - _lastRequest);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
                if (generation != _generation || _pending == null) return;
                var job = _pending; _pending = null;
                if (!_planner.IsValid(job)) continue;
                _lastRequest = DateTimeOffset.UtcNow;
                var translated = await _translate(job.Source, token);
                if (generation == _generation && _planner.IsValid(job) && job.Sequence > _displaySequence)
                {
                    _displaySequence = job.Sequence; _displayed = job; _chinese = translated; Changed?.Invoke();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (generation == _generation)
            { _pending = null; _planner.Retry(); _retryAfter = _now + TimeSpan.FromSeconds(3); Failed?.Invoke(ex.Message); }
        }
        finally { if (generation == _generation) IsBusy = false; }
    }
    public void Stop() { _enabled = false; _generation++; _pending = null; _cancel.Cancel(); IsBusy = false; }
}
