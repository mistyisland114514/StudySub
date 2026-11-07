using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace StudySub.Captions.Core;

public static class SessionExporter
{
    public static void Write(CaptionSession session, string file, string format)
    {
        File.WriteAllBytes(file, ToBytes(session, format));
    }
    public static byte[] ToBytes(CaptionSession session, string format)
    {
        if (format != "docx") return new UTF8Encoding(format == "csv").GetBytes(Format(session, format));
        using var output = new MemoryStream();
        WriteWord(session, output);
        return output.ToArray();
    }
    public static string Format(CaptionSession session, string format)
    {
        if (format == "json") return JsonSerializer.Serialize(session, SessionStore.JsonOptions);
        if (format == "csv")
        {
            static string Cell(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";
            var rows = new List<string> { "时间,识别原文,修正原文,生成译文,修正译文,当前原文,当前译文,状态" };
            rows.AddRange(session.Records.Select(r => string.Join(",", new[] { r.ObservedAt.ToString("O"), r.SourceOriginal, r.SourceCorrection ?? "", r.TranslationOriginal, r.TranslationCorrection ?? "", r.SourceText, r.TranslationText, r.Status }.Select(Cell))));
            return string.Join("\r\n", rows) + "\r\n";
        }
        if (format is not ("txt" or "md")) throw new ArgumentException("不支持的导出格式");
        var builder = new StringBuilder();
        builder.AppendLine(format == "md" ? "# " + session.Title.Replace("\n", " ") : session.Title);
        builder.AppendLine().AppendLine($"开始：{session.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        builder.AppendLine($"来源：{session.SourceLabel}");
        builder.AppendLine("时间为字幕观察时间，并非视频播放时间；在线译文可能有误。").AppendLine();
        foreach (var record in session.Records)
        {
            builder.AppendLine($"[{record.TimeLabel}] {record.SourceText}");
            builder.AppendLine(string.IsNullOrWhiteSpace(record.TranslationText) ? $"（{record.Status}）" : record.TranslationText).AppendLine();
        }
        return builder.ToString();
    }
    private static void WriteWord(CaptionSession session, string path)
    {
        using var output = File.Create(path);
        WriteWord(session, output);
    }
    private static void WriteWord(CaptionSession session, Stream output)
    {
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        XElement Paragraph(string text, string? style = null) => new(w + "p",
            style == null ? null : new XElement(w + "pPr", new XElement(w + "pStyle", new XAttribute(w + "val", style))),
            new XElement(w + "r", new XElement(w + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text)));
        var body = new XElement(w + "body", Paragraph(session.Title, "Title"),
            Paragraph($"开始 {session.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}"),
            Paragraph("本文件为翻译双语字幕记录。时间为观察时间，并非视频播放位置；请核对识别及翻译内容。"));
        foreach (var record in session.Records)
        {
            body.Add(Paragraph(record.TimeLabel, "Heading1"), Paragraph(record.SourceText),
                Paragraph(string.IsNullOrWhiteSpace(record.TranslationText) ? $"（{record.Status}）" : record.TranslationText));
        }
        body.Add(new XElement(w + "sectPr", new XElement(w + "pgSz", new XAttribute(w + "w", "12240"), new XAttribute(w + "h", "15840")),
            new XElement(w + "pgMar", new XAttribute(w + "top", "1080"), new XAttribute(w + "bottom", "1080"), new XAttribute(w + "left", "1080"), new XAttribute(w + "right", "1080"))));
        var document = new XDocument(new XElement(w + "document", new XAttribute(XNamespace.Xmlns + "w", w), body));
        var styles = new XDocument(new XElement(w + "styles",
            new XElement(w + "docDefaults", new XElement(w + "rPrDefault", new XElement(w + "rPr",
                new XElement(w + "rFonts", new XAttribute(w + "ascii", "Calibri"), new XAttribute(w + "eastAsia", "Microsoft YaHei")),
                new XElement(w + "sz", new XAttribute(w + "val", "24")), new XElement(w + "color", new XAttribute(w + "val", "000000")))),
                new XElement(w + "pPrDefault", new XElement(w + "pPr", new XElement(w + "spacing", new XAttribute(w + "after", "140"))))),
            Style("Title", "翻译标题", 36), Style("Heading1", "字幕时间", 24)));
        XElement Style(string id, string name, int size) => new(w + "style", new XAttribute(w + "type", "paragraph"), new XAttribute(w + "styleId", id),
            new XElement(w + "name", new XAttribute(w + "val", name)),
            new XElement(w + "pPr", new XElement(w + "keepNext")),
            new XElement(w + "rPr", new XElement(w + "b"), new XElement(w + "sz", new XAttribute(w + "val", size)), new XElement(w + "color", new XAttribute(w + "val", "000000"))));
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        Add("[Content_Types].xml", """<?xml version="1.0" encoding="utf-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/><Override PartName="/word/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml"/></Types>""");
        Add("_rels/.rels", """<?xml version="1.0" encoding="utf-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>""");
        Add("word/_rels/document.xml.rels", """<?xml version="1.0" encoding="utf-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
        Add("word/document.xml", document.ToString()); Add("word/styles.xml", styles.ToString());
        void Add(string name, string xml) { using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)); writer.Write(xml); }
    }
}
