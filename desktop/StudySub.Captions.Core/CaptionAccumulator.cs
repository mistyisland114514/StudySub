using System.Text;
using System.Text.RegularExpressions;

namespace StudySub.Captions.Core;

/// <summary>
/// Merges full-text caption snapshots while allowing the visible tail to be corrected.
/// </summary>
public sealed class CaptionAccumulator
{
    private const int MaxSnapshotLength = 256 * 1024;
    private const int MaxOverlapTailLength = 16 * 1024;
    private const int MaxSessionLength = 8 * 1024 * 1024;

    private static readonly Regex WordTokenRegex = new(
        @"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]|[\p{L}\p{M}\p{N}]+(?:['’][\p{L}\p{M}\p{N}]+)*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private string _text = string.Empty;
    private string _baseline = string.Empty;
    private string _lastSnapshot = string.Empty;
    private int _lastStart;
    private bool _afterEmptySnapshot;
    public string Text => _text;

    public bool Observe(string snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        snapshot = NormalizeSnapshot(snapshot);
        if (snapshot.Length == 0)
        {
            _afterEmptySnapshot = true;
            _baseline = string.Empty;
            return false;
        }
        if (_baseline.Length > 0)
        {
            if (snapshot == _baseline) return false;
            var old = WordTokenRegex.Matches(_baseline);
            var next = WordTokenRegex.Matches(snapshot);
            var count = 0;
            while (count < Math.Min(old.Count, next.Count) &&
                old[count].Value.Equals(next[count].Value, StringComparison.OrdinalIgnoreCase)) count++;
            if (count == old.Count && count > 0)
            {
                var end = next[count - 1].Index + next[count - 1].Length;
                while (end < snapshot.Length && (char.IsWhiteSpace(snapshot[end]) || IsTerminator(snapshot[end]))) end++;
                snapshot = snapshot[end..];
            }
            else
            {
                // Windows can revise an earlier token (e.g. "forty two" -> "42")
                // after resuming. Anchor at the old viewport's stable tail so
                // those corrections do not re-import speech from the pause.
                var boundary = -1;
                for (var length = Math.Min(8, old.Count); length >= Math.Min(3, old.Count) && length > 0 && boundary < 0; length--)
                {
                    for (var start = 0; start + length <= next.Count; start++)
                    {
                        var matches = true;
                        for (var j = 0; j < length; j++)
                            if (!old[old.Count - length + j].Value.Equals(next[start + j].Value, StringComparison.OrdinalIgnoreCase)) { matches = false; break; }
                        if (!matches) continue;
                        boundary = next[start + length - 1].Index + next[start + length - 1].Length;
                        break;
                    }
                }
                if (boundary >= 0)
                {
                    while (boundary < snapshot.Length && (char.IsWhiteSpace(snapshot[boundary]) || IsTerminator(snapshot[boundary]))) boundary++;
                    snapshot = snapshot[boundary..];
                }
                else if (count >= 2)
                {
                    // An uncertain revision of the old viewport is a new baseline,
                    // not new speech. Prefer skipping this frame to saving paused text.
                    _baseline = snapshot; return false;
                }
                else _baseline = string.Empty;
            }
            if (snapshot.Length == 0) return false;
        }
        if (_text.Length == 0 || _afterEmptySnapshot)
        {
            _afterEmptySnapshot = false;
            var merged = JoinSnapshots(_text, snapshot);
            _lastStart = merged.Length - snapshot.Length;
            SetText(merged);
            _lastSnapshot = snapshot;
            return true;
        }
        if (snapshot == _lastSnapshot) return false;
        var previousTokens = WordTokenRegex.Matches(_lastSnapshot);
        var newTokens = WordTokenRegex.Matches(snapshot);
        var prefix = 0;
        while (prefix < Math.Min(previousTokens.Count, newTokens.Count) &&
            previousTokens[prefix].Value.Equals(newTokens[prefix].Value, StringComparison.OrdinalIgnoreCase)) prefix++;
        string result;
        // Same viewport: revise hypotheses in place, including temporary punctuation.
        var growingWord = prefix > 0 && prefix < previousTokens.Count && prefix < newTokens.Count &&
            previousTokens[prefix].Value.Length >= 2 &&
            newTokens[prefix].Value.StartsWith(previousTokens[prefix].Value, StringComparison.OrdinalIgnoreCase);
        if (previousTokens.Count > 0 && (prefix >= Math.Min(2, previousTokens.Count) || growingWord))
            result = _text[.._lastStart] + snapshot;
        else
        {
            var overlap = FindSuffixPrefixOverlap(_text, snapshot);
            if (overlap > 0)
            {
                _lastStart = _text.Length - overlap;
                result = _text[.._lastStart] + snapshot;
            }
            else
            {
                result = JoinSnapshots(_text, snapshot);
                _lastStart = result.Length - snapshot.Length;
            }
        }
        var changed = result != _text;
        SetText(result);
        _lastSnapshot = snapshot;
        return changed;
    }

    public void Reset(string baseline = "")
    {
        _text = string.Empty;
        _baseline = NormalizeSnapshot(baseline ?? string.Empty);
        _lastSnapshot = string.Empty;
        _lastStart = 0;
        _afterEmptySnapshot = false;
    }

    public void ResumeFrom(string baseline)
    {
        _baseline = NormalizeSnapshot(baseline);
        _lastSnapshot = string.Empty;
        _lastStart = _text.Length;
        _afterEmptySnapshot = true;
    }

    public static bool HasSentenceEnding(string sentence)
    {
        var text = sentence.TrimEnd();
        var end = text.Length - 1;
        while (end >= 0 && IsClosingQuote(text[end])) end--;
        if (end < 0 || !IsTerminator(text[end])) return false;
        if (text[end] != '.') return true;
        if (end >= 2 && text[(end - 2)..(end + 1)] == "...") return false;
        return !IsNonBoundaryPeriod(text, 0, end);
    }

    /// <summary>Splits at sentence terminators, leaving any unfinished tail intact.</summary>
    public static IReadOnlyList<string> SplitSentences(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sentences = new List<string>();
        var start = 0;

        for (var i = 0; i < text.Length; i++)
        {
            if (!IsTerminator(text[i]))
                continue;

            if (text[i] == '.' && IsNonBoundaryPeriod(text, start, i))
                continue;

            var end = i + 1;
            while (end < text.Length && IsTerminator(text[end]))
                end++;
            while (end < text.Length && IsClosingQuote(text[end]))
                end++;

            if (end < text.Length && !char.IsWhiteSpace(text[end]) && text[i] is '.' or '!' or '?')
            {
                i = end - 1;
                continue;
            }

            AddTrimmed(sentences, text, start, end - start);
            start = end;
            while (start < text.Length && char.IsWhiteSpace(text[start]))
                start++;
            i = start - 1;
        }

        AddTrimmed(sentences, text, start, text.Length - start);
        return sentences;
    }

    private static string NormalizeSnapshot(string value)
    {
        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n').Trim();
        if (normalized.Length > MaxSnapshotLength)
            throw new InvalidOperationException("字幕快照过长，请停止并重新开始；不会截断保存的历史。");
        return normalized;
    }

    private void SetText(string value)
    {
        if (value.Length > MaxSessionLength)
            throw new InvalidOperationException($"Caption session exceeded the {MaxSessionLength}-character in-memory limit.");
        _text = value;
    }

    private static int FindLastSentenceStart(string text)
    {
        var sentences = SplitSentences(text);
        if (sentences.Count == 0)
            return 0;
        var start = text.LastIndexOf(sentences[^1], StringComparison.Ordinal);
        return start < 0 ? 0 : start;
    }

    private static bool HasOpeningWordOverlap(string oldTail, string snapshot)
    {
        var oldToken = WordTokenRegex.Match(oldTail);
        var newToken = WordTokenRegex.Match(snapshot);
        return oldToken.Success && newToken.Success &&
               oldToken.Index == 0 && newToken.Index == 0 &&
               string.Equals(oldToken.Value, newToken.Value, StringComparison.OrdinalIgnoreCase);
    }

    private static int FindSuffixPrefixOverlap(string accumulated, string snapshot)
    {
        var tailStart = Math.Max(0, accumulated.Length - MaxOverlapTailLength);
        var tail = accumulated[tailStart..];
        var oldTokens = WordTokenRegex.Matches(tail);
        var newTokens = WordTokenRegex.Matches(snapshot);
        if (oldTokens.Count == 0 || newTokens.Count == 0)
            return 0;

        var max = Math.Min(oldTokens.Count, newTokens.Count);
        for (var count = max; count >= 1; count--)
        {
            var oldIndex = oldTokens.Count - count;
            var matches = true;
            for (var j = 0; j < count; j++)
            {
                if (!string.Equals(oldTokens[oldIndex + j].Value, newTokens[j].Value,
                        StringComparison.OrdinalIgnoreCase))
                {
                    matches = false;
                    break;
                }
            }

            if (!matches)
                continue;

            // Extend over an adjacent terminator so sentence punctuation can also be corrected.
            var overlapStart = tailStart + oldTokens[oldIndex].Index;
            return accumulated.Length - overlapStart;
        }

        return 0;
    }

    private static string JoinSnapshots(string prior, string next)
    {
        if (prior.Length == 0)
            return next;
        if (char.IsWhiteSpace(prior[^1]) || char.IsWhiteSpace(next[0]) || IsOpeningPunctuation(next[0]))
            return prior + next;
        return prior + " " + next;
    }

    private static bool IsOpeningPunctuation(char c) => c is ',' or '.' or '!' or '?' or ';' or ':' or '。' or '！' or '？' or '、' or '，' or '；' or '：';
    private static bool IsTerminator(char c) => c is '.' or '!' or '?' or '。' or '！' or '？';
    private static bool IsClosingQuote(char c) => c is '\'' or '"' or '”' or '’' or '」' or '』' or ')' or '）' or ']';

    private static bool IsNonBoundaryPeriod(string text, int sentenceStart, int periodIndex)
    {
        if (periodIndex > 0 && periodIndex + 1 < text.Length &&
            char.IsDigit(text[periodIndex - 1]) && char.IsDigit(text[periodIndex + 1]))
            return true;

        var before = text[sentenceStart..periodIndex].TrimEnd();
        var wordStart = before.Length - 1;
        while (wordStart >= 0 && (char.IsLetter(before[wordStart]) || before[wordStart] == '.'))
            wordStart--;
        var token = before[(wordStart + 1)..];
        if (token.Length == 0)
            return false;

        var common = token.TrimEnd('.');
        if (common.Equals("e.g", StringComparison.OrdinalIgnoreCase) ||
            common.Equals("i.e", StringComparison.OrdinalIgnoreCase) ||
            common.Equals("Dr", StringComparison.OrdinalIgnoreCase) ||
            common.Equals("Mr", StringComparison.OrdinalIgnoreCase) ||
            common.Equals("Mrs", StringComparison.OrdinalIgnoreCase) ||
            common.Equals("Ms", StringComparison.OrdinalIgnoreCase) ||
            common.Equals("Prof", StringComparison.OrdinalIgnoreCase) ||
            common.Equals("Sr", StringComparison.OrdinalIgnoreCase) ||
            common.Equals("Jr", StringComparison.OrdinalIgnoreCase) ||
            common.Equals("St", StringComparison.OrdinalIgnoreCase) ||
            common.Equals("vs", StringComparison.OrdinalIgnoreCase) ||
            common.Equals("etc", StringComparison.OrdinalIgnoreCase))
            return true;

        // Acronyms such as U.S. are usually not sentence ends when followed by another word.
        var next = periodIndex + 1;
        while (next < text.Length && char.IsWhiteSpace(text[next]))
            next++;
        if (Regex.IsMatch(token, @"^(?:[A-Za-z]\.)+[A-Za-z]?$", RegexOptions.CultureInvariant) &&
            next < text.Length && char.IsLetter(text[next]))
            return true;

        return false;
    }

    private static void AddTrimmed(List<string> target, string text, int start, int length)
    {
        if (length <= 0)
            return;
        var item = text.Substring(start, length).Trim();
        if (item.Length > 0)
            target.Add(item);
    }
}
