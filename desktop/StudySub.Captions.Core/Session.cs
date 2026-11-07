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
    public SessionStore(string path) { DirectoryPath = path; Directory.CreateDirectory(path); }
    public IEnumerable<CaptionSession> Load(Action<string>? onError = null)
    {
        foreach (var file in Directory.EnumerateFiles(DirectoryPath, "*.session.json").OrderDescending())
        {
            CaptionSession? value = null;
            try { value = JsonSerializer.Deserialize<CaptionSession>(File.ReadAllText(file), JsonOptions); }
            catch (Exception ex) when (ex is IOException or JsonException) { onError?.Invoke($"保留但无法读取 {Path.GetFileName(file)}：{ex.Message}"); }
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
        var path = FilePath(session);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(session, JsonOptions), new System.Text.UTF8Encoding(false));
        File.Move(temporary, path, true);
    }
}
