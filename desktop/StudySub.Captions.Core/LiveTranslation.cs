namespace StudySub.Captions.Core;

// Each sentence has its own stability clock: a growing next sentence must not
// keep postponing the preceding complete one. Punctuation is a heuristic, not
// proof of semantic completeness; later ASR revisions still invalidate results.
public sealed class SentenceTranslationGate
{
    private readonly List<(string Source, TimeSpan Since)> _sentences = new();
    public void Observe(string text, TimeSpan now)
    {
        var parts = CaptionAccumulator.SplitSentences(text);
        for (var i = 0; i < parts.Count; i++)
        {
            if (i >= _sentences.Count) _sentences.Add((parts[i], now));
            else if (_sentences[i].Source != parts[i]) _sentences[i] = (parts[i], now);
        }
        if (_sentences.Count > parts.Count) _sentences.RemoveRange(parts.Count, _sentences.Count - parts.Count);
    }
    public bool IsReady(int position, string source, TimeSpan now, bool flush = false) =>
        position >= 0 && position < _sentences.Count && _sentences[position].Source == source &&
        (flush || (CaptionAccumulator.HasSentenceEnding(source) && now - _sentences[position].Since >= TimeSpan.FromMilliseconds(600)));
    public void Reset() => _sentences.Clear();
}

// Display snapshots are independent of the editable, revision-checked history.
// A previous translation may remain visible only with its own source.
public sealed class LiveTranslation
{
    private int _position = -1, _revision = -1;
    public string Source { get; private set; } = "";
    public string Chinese { get; private set; } = "";
    public bool Accept(int position, int revision, string source, string chinese)
    {
        if (position < 0 || string.IsNullOrWhiteSpace(chinese) || position < _position ||
            (position == _position && revision < _revision)) return false;
        _position = position; _revision = revision; Source = source; Chinese = chinese;
        return true;
    }
    public void Reset() { _position = _revision = -1; Source = Chinese = ""; }
}
