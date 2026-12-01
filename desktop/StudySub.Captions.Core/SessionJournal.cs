using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace StudySub.Captions.Core;

// A live session starts with a compatible JSON snapshot. Each completed line
// records only changes since that snapshot; no audio is stored here.
internal static class SessionJournal
{
    private const int MaxTransactionBytes = 64 * 1024 * 1024;
    private sealed record RecordChange(int Index, CaptionRecord Record);
    private sealed record Metadata(string Title, DateTimeOffset StartedAt, DateTimeOffset? EndedAt,
        string SourceLabel, string Engine, string TargetLanguage);
    private sealed record Transaction(int Version, string SessionId, long Sequence,
        int SourcePrefixLength, string SourceTail, int RecordCount, RecordChange[] Upserts, Metadata Metadata);

    private static Metadata Meta(CaptionSession session) => new(session.Title, session.StartedAt,
        session.EndedAt, session.SourceLabel, session.Engine, session.TargetLanguage);

    internal sealed class Writer : IDisposable
    {
        private string _source;
        private string[] _records;
        private Metadata _metadata;
        private long _length;
        private readonly FileStream _file;
        public long Sequence { get; private set; }

        public Writer(string path, CaptionSession session)
        {
            _source = session.FullSource;
            _records = session.Records.Select(record => Fingerprint(JsonSerializer.Serialize(record, SessionStore.JsonOptions))).ToArray();
            _metadata = Meta(session);
            Sequence = session.AppliedJournalSequence;
            _file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.WriteThrough);
        }

        public void Append(CaptionSession session)
        {
            var records = new string[session.Records.Count];
            var metadata = Meta(session);
            var prefix = 0;
            while (prefix < Math.Min(_source.Length, session.FullSource.Length) && _source[prefix] == session.FullSource[prefix]) prefix++;
            if (prefix > 0 && prefix < session.FullSource.Length && char.IsHighSurrogate(session.FullSource[prefix - 1]) && char.IsLowSurrogate(session.FullSource[prefix])) prefix--;
            var changed = new List<RecordChange>();
            for (var i = 0; i < records.Length; i++)
            {
                var serialized = JsonSerializer.Serialize(session.Records[i], SessionStore.JsonOptions);
                records[i] = Fingerprint(serialized);
                if (i >= _records.Length || records[i] != _records[i])
                    changed.Add(new RecordChange(i, JsonSerializer.Deserialize<CaptionRecord>(serialized, SessionStore.JsonOptions)!));
            }
            if (prefix == _source.Length && prefix == session.FullSource.Length && changed.Count == 0 && records.Length == _records.Length && metadata == _metadata) return;
            var transaction = new Transaction(1, session.Id, checked(Sequence + 1), prefix,
                session.FullSource[prefix..], records.Length, changed.ToArray(), metadata);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(transaction);
            if (bytes.Length > MaxTransactionBytes) throw new InvalidDataException("本次历史变更过大，未写入增量记录。");
            if (_file.Length < _length) throw new IOException("增量记录文件意外缩短，未覆盖现有数据。");
            if (_file.Length > _length)
            {
                // A previous failed append may have left a partial tail. This
                // writer owns the file exclusively for writes and knows the
                // exact last committed length, so retry can safely remove it.
                _file.SetLength(_length); _file.Flush(true);
            }
            _file.Position = _length;
            try { _file.Write(bytes); _file.WriteByte((byte)'\n'); _file.Flush(true); }
            catch { try { _file.SetLength(_length); _file.Flush(true); } catch (IOException) { } throw; }
            _length = _file.Position;
            Sequence = transaction.Sequence; _source = session.FullSource; _records = records; _metadata = metadata;
        }

        public void Dispose() => _file.Dispose();

        private static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    internal static bool Replay(string path, CaptionSession session)
    {
        if (!File.Exists(path)) return false;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Replay(file, session);
    }

    internal static bool Replay(FileStream file, CaptionSession session)
    {
        file.Position = 0;
        var remaining = file.Length;
        using var line = new MemoryStream();
        var buffer = new byte[65536];
        var watermark = session.AppliedJournalSequence;
        var expected = watermark + 1;
        while (remaining > 0)
        {
            var read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0) throw new EndOfStreamException("读取增量历史时文件提前结束。");
            remaining -= read;
            var offset = 0;
            while (offset < read)
            {
                var end = Array.IndexOf(buffer, (byte)'\n', offset, read - offset);
                var count = (end < 0 ? read : end) - offset;
                if (line.Length + count > MaxTransactionBytes) throw new InvalidDataException("增量历史单条记录过大。");
                line.Write(buffer, offset, count);
                if (end < 0) break;
                var transaction = JsonSerializer.Deserialize<Transaction>(line.ToArray()) ?? throw new InvalidDataException("增量历史为空。");
                line.SetLength(0); offset = end + 1;
                if (transaction.SessionId != session.Id || transaction.Version != 1) throw new InvalidDataException("增量历史身份或版本不匹配。");
                if (transaction.Sequence <= watermark) continue;
                if (transaction.Sequence != expected) throw new InvalidDataException("增量历史序号不连续。");
                Apply(session, transaction); expected++;
            }
        }
        // A final line without its newline is an interrupted append, not a commit.
        return line.Length != 0;
    }

    private static void Apply(CaptionSession session, Transaction transaction)
    {
        if (transaction.SourceTail is null || transaction.Metadata is null || transaction.Upserts is null ||
            transaction.SourcePrefixLength < 0 || transaction.SourcePrefixLength > session.FullSource.Length ||
            transaction.RecordCount < 0 || transaction.RecordCount > 1_000_000)
            throw new InvalidDataException("增量历史格式无效。");
        var count = session.Records.Count;
        var last = -1;
        foreach (var item in transaction.Upserts)
        {
            if (item is null || item.Record is null || item.Index <= last || item.Index < 0 ||
                item.Index >= transaction.RecordCount || item.Index > count) throw new InvalidDataException("增量历史的记录顺序无效。");
            if (item.Index == count) count++;
            last = item.Index;
        }
        if (count < transaction.RecordCount) throw new InvalidDataException("增量历史缺少记录。");
        session.FullSource = session.FullSource[..transaction.SourcePrefixLength] + transaction.SourceTail;
        foreach (var item in transaction.Upserts)
        {
            if (item.Index == session.Records.Count) session.Records.Add(item.Record);
            else session.Records[item.Index] = item.Record;
        }
        while (session.Records.Count > transaction.RecordCount) session.Records.RemoveAt(session.Records.Count - 1);
        var meta = transaction.Metadata;
        session.Title = meta.Title; session.StartedAt = meta.StartedAt; session.EndedAt = meta.EndedAt;
        session.SourceLabel = meta.SourceLabel; session.Engine = meta.Engine; session.TargetLanguage = meta.TargetLanguage;
        session.AppliedJournalSequence = transaction.Sequence;
    }
}
