using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StudySub.Captions.Core;

public sealed class CaptionRecord : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public int Revision { get; set; }
    public DateTimeOffset ObservedAt { get; set; } = DateTimeOffset.Now;
    public string SourceOriginal { get; set; } = "";
    public string TranslationOriginal { get; set; } = "";
    public string? SourceCorrection { get; set; }
    public string? TranslationCorrection { get; set; }
    public string TranslationSource { get; set; } = "";
    public string Status { get; set; } = "等待翻译";
    [JsonIgnore] public string TimeLabel => ObservedAt.ToLocalTime().ToString("HH:mm:ss");
    [JsonIgnore] public string SourceText { get => SourceCorrection ?? SourceOriginal; set { SourceCorrection = value; TranslationCorrection = null; TranslationOriginal = ""; TranslationSource = ""; Status = "原文已改，请重译"; Notify(); } }
    [JsonIgnore] public string TranslationText { get => TranslationCorrection ?? (TranslationSource == SourceText ? TranslationOriginal : ""); set { TranslationCorrection = value; Notify(); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Notify([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        foreach (var key in new[] { nameof(SourceText), nameof(TranslationText), nameof(Status) })
            if (key != name) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(key));
    }
}

public sealed class CaptionSession
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "未命名翻译";
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? EndedAt { get; set; }
    public string SourceLabel { get; set; } = "Windows 实时字幕（系统播放声音）";
    public string Engine { get; set; } = "Google 免费网页端点";
    public string TargetLanguage { get; set; } = "zh-CN";
    public string FullSource { get; set; } = "";
    public long AppliedJournalSequence { get; set; }
    public long SnapshotRevision { get; set; }
    public ObservableCollection<CaptionRecord> Records { get; set; } = new();
    public List<string> RecentSnapshots { get; set; } = new();
    [JsonIgnore] public string DisplayTitle => $"{StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {Title} · {Records.Count}条";
    public void Reconcile(string text)
    {
        FullSource = text;
        var parts = CaptionAccumulator.SplitSentences(text);
        for (var i = 0; i < parts.Count; i++)
        {
            if (i >= Records.Count) Records.Add(new CaptionRecord { SourceOriginal = parts[i] });
            else if (Records[i].SourceOriginal != parts[i])
            {
                var item = Records[i];
                item.SourceOriginal = parts[i]; item.Revision++;
                item.SourceCorrection = null; item.TranslationCorrection = null;
                item.TranslationOriginal = ""; item.TranslationSource = ""; item.Status = "等待翻译";
                item.Notify();
            }
        }
        while (Records.Count > parts.Count) Records.RemoveAt(Records.Count - 1);
    }
}

public sealed class SessionStore
{
    public static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public string DirectoryPath { get; }
    private readonly Dictionary<string, SessionJournal.Writer> _liveJournals = new(StringComparer.Ordinal);
    public SessionStore(string path) { DirectoryPath = path; Directory.CreateDirectory(path); }
    public IEnumerable<CaptionSession> Load(Action<string>? onError = null)
    {
        foreach (var file in Directory.EnumerateFiles(DirectoryPath, "*.session.json").OrderDescending())
        {
            CaptionSession? value = null;
            try
            {
                var id = Path.GetFileName(file).Split('.')[0];
                using var guard = LockSession(id);
                value = JsonSerializer.Deserialize<CaptionSession>(File.ReadAllText(file), JsonOptions);
                if (value is not null && SessionJournal.Replay(file + ".journal", value))
                    onError?.Invoke("发现未完成的历史写入；已恢复完整事务，最后一段可能未保存。");
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
            { value = null; onError?.Invoke($"保留但无法读取 {Path.GetFileName(file)}：{ex.Message}"); }
            if (value is not null) yield return value;
        }
    }
    public string FilePath(CaptionSession session)
    {
        if (session.Id.Length != 32 || !session.Id.All(Uri.IsHexDigit)) throw new InvalidDataException("翻译标识无效");
        return Path.Combine(DirectoryPath, session.Id + ".session.json");
    }
    public string DeletedDirectory => Path.Combine(DirectoryPath, "已删除");
    public void Archive(CaptionSession session)
    {
        using var guard = LockSession(session.Id);
        if (_liveJournals.ContainsKey(session.Id)) throw new InvalidOperationException("正在记录的会话不能删除。");
        Save(session); // Compact any recovered journal before moving the snapshot.
        Directory.CreateDirectory(DeletedDirectory);
        File.Move(FilePath(session), Path.Combine(DeletedDirectory, DateTime.UtcNow.Ticks.ToString("D19") + "-" + session.Id + "-" + Guid.NewGuid().ToString("N") + ".session.json"));
    }
    public CaptionSession RestoreLatest()
    {
        if (!Directory.Exists(DeletedDirectory)) throw new InvalidOperationException("没有可恢复的记录。");
        var file = Directory.EnumerateFiles(DeletedDirectory, "*.session.json").OrderByDescending(Path.GetFileName, StringComparer.Ordinal).FirstOrDefault()
            ?? throw new InvalidOperationException("没有可恢复的记录。");
        var session = JsonSerializer.Deserialize<CaptionSession>(File.ReadAllText(file), JsonOptions) ?? throw new InvalidDataException("记录无效。");
        File.Move(file, FilePath(session), false); // A conflict must never overwrite active history.
        return session;
    }
    public int CopyTo(SessionStore destination)
    {
        if (_liveJournals.Count != 0) throw new InvalidOperationException("请先停止并保存，再切换历史目录。");
        var errors = new List<string>();
        var recovered = Load(errors.Add).ToArray();
        if (errors.Count != 0) throw new InvalidDataException("存在无法恢复的历史记录；未切换目录。" + errors[0]);
        foreach (var session in recovered)
            if (File.Exists(FilePath(session) + ".journal")) Save(session);
        var files = Directory.EnumerateFiles(DirectoryPath, "*.session.json").ToArray();
        bool Same(string a, string b) => System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(a))
            .SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(b)));
        // Check every collision before copying anything. Never delete source data.
        foreach (var file in files)
        {
            var target = Path.Combine(destination.DirectoryPath, Path.GetFileName(file));
            if (File.Exists(target) && !Same(file, target)) throw new IOException("新目录中存在内容不同的同名记录；未覆盖，请选择其他目录。");
        }
        var copied = 0;
        foreach (var file in files)
        {
            var target = Path.Combine(destination.DirectoryPath, Path.GetFileName(file));
            if (File.Exists(target)) continue;
            var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.Copy(file, temporary, false); File.Move(temporary, target, false); copied++; }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return copied;
    }
    public void Save(CaptionSession session)
    {
        using var guard = LockSession(session.Id);
        if (_liveJournals.TryGetValue(session.Id, out var journal)) { journal.Append(session); return; }
        var journalPath = FilePath(session) + ".journal";
        if (File.Exists(journalPath))
        {
            // An active writer keeps the journal open for reading only. Never
            // overwrite its snapshot from another history window.
            using var exclusive = new FileStream(journalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var disk = JsonSerializer.Deserialize<CaptionSession>(File.ReadAllText(FilePath(session)), JsonOptions)
                ?? throw new InvalidDataException("历史快照无效。");
            SessionJournal.Replay(exclusive, disk);
            if (disk.AppliedJournalSequence != session.AppliedJournalSequence || disk.SnapshotRevision != session.SnapshotRevision)
                throw new IOException("历史已更新，请刷新后再保存。");
            SaveSnapshot(session);
        }
        else
        {
            var path = FilePath(session);
            if (File.Exists(path))
            {
                var disk = JsonSerializer.Deserialize<CaptionSession>(File.ReadAllText(path), JsonOptions)
                    ?? throw new InvalidDataException("历史快照无效。");
                if (disk.AppliedJournalSequence != session.AppliedJournalSequence || disk.SnapshotRevision != session.SnapshotRevision)
                    throw new IOException("历史已更新，请刷新后再保存。");
            }
            SaveSnapshot(session);
        }
        try { File.Delete(journalPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void BeginLive(CaptionSession session)
    {
        using var guard = LockSession(session.Id);
        if (_liveJournals.ContainsKey(session.Id)) throw new InvalidOperationException("该会话已开始增量保存。");
        Save(session);
        var path = FilePath(session) + ".journal";
        if (File.Exists(path)) throw new IOException("无法清理先前的会话日志，未启用增量保存。");
        _liveJournals.Add(session.Id, new SessionJournal.Writer(path, session));
    }

    public void CompleteLive(CaptionSession session)
    {
        using var guard = LockSession(session.Id);
        if (!_liveJournals.TryGetValue(session.Id, out var journal)) { Save(session); return; }
        journal.Append(session);
        var prior = session.AppliedJournalSequence;
        session.AppliedJournalSequence = journal.Sequence;
        try { SaveSnapshot(session); }
        catch { session.AppliedJournalSequence = prior; throw; }
        journal.Dispose();
        _liveJournals.Remove(session.Id);
        try { File.Delete(FilePath(session) + ".journal"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void AbandonLive(CaptionSession session)
    {
        if (_liveJournals.Remove(session.Id, out var journal)) journal.Dispose();
        // The snapshot and any committed journal lines remain for recovery.
    }

    private void SaveSnapshot(CaptionSession session)
    {
        var path = FilePath(session);
        var temporary = path + ".tmp";
        var previousRevision = session.SnapshotRevision;
        session.SnapshotRevision = checked(previousRevision + 1);
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(session, JsonOptions);
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { stream.Write(bytes); stream.Flush(true); }
            File.Move(temporary, path, true);
        }
        catch { session.SnapshotRevision = previousRevision; throw; }
    }

    private static IDisposable LockSession(string id)
    {
        if (id.Length != 32 || !id.All(Uri.IsHexDigit)) throw new InvalidDataException("翻译标识无效。");
        var mutex = new Mutex(false, "StudySub.History." + id.ToLowerInvariant());
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("历史记录正被其他窗口使用，请稍后重试。");
            return new HistoryLock(mutex);
        }
        catch { mutex.Dispose(); throw; }
    }

    private sealed class HistoryLock(Mutex mutex) : IDisposable
    {
        public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
    }
}
