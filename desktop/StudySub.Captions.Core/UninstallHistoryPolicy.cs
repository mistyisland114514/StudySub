namespace StudySub.Captions.Core;

public sealed record UninstallHistoryInspection(
    string DirectoryPath,
    bool SafeToInspect,
    bool DirectoryExists,
    int RecognizedFiles,
    long RecognizedBytes,
    int UnrecognizedEntries,
    string? Failure);

/// <summary>
/// Restricts uninstall history cleanup to the exact filenames StudySub creates.
/// It never opens session contents, follows links, or removes directories.
/// </summary>
public static class UninstallHistoryPolicy
{
    private static readonly System.Text.RegularExpressions.Regex ActiveName = new(
        "^[0-9a-fA-F]{32}\\.session\\.json(?:\\.journal)?$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex DeletedName = new(
        "^[0-9]{19}-[0-9a-fA-F]{32}-[0-9a-fA-F]{32}\\.session\\.json$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    public static UninstallHistoryInspection Inspect(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string root;
        try { root = Path.GetFullPath(directory); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { return new(directory, false, false, 0, 0, 0, "The history path is invalid."); }

        try
        {
            var rootAttributes = TryGetAttributes(root);
            if (rootAttributes is null) return new(root, true, false, 0, 0, 0, null);
            if ((rootAttributes.Value & FileAttributes.Directory) == 0)
                return new(root, false, false, 0, 0, 0, "The history path is not a directory.");
            if (HasReparseComponent(root)) return new(root, false, true, 0, 0, 0, "The history path contains a link or reparse point.");
            var files = new List<string>();
            var unknown = 0;
            if (!Scan(root, ActiveName, files, ref unknown, out var failure) ||
                !Scan(Path.Combine(root, "已删除"), DeletedName, files, ref unknown, out failure))
                return new(root, false, true, 0, 0, unknown, failure);

            long bytes = 0;
            foreach (var file in files)
            {
                if (IsReparsePoint(file)) return new(root, false, true, 0, 0, unknown, "A recognized history item is a link or reparse point.");
                bytes = checked(bytes + new FileInfo(file).Length);
            }
            return new(root, true, true, files.Count, bytes, unknown, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or OverflowException)
        { return new(root, false, false, 0, 0, 0, error.GetType().Name); }
    }

    /// <summary>Deletes only recognized direct-child session files. Parent directories remain.</summary>
    public static int DeleteRecognizedFiles(string directory)
    {
        var inspection = Inspect(directory);
        if (!inspection.SafeToInspect) throw new IOException("History cleanup is unsafe: " + inspection.Failure);
        if (!inspection.DirectoryExists || inspection.RecognizedFiles == 0) return 0;

        var root = inspection.DirectoryPath;
        var targets = new List<string>();
        Collect(root, ActiveName, targets);
        Collect(Path.Combine(root, "已删除"), DeletedName, targets);
        var deleted = 0;
        foreach (var target in targets)
        {
            // Revalidate immediately before each exact-path deletion. Never recurse or remove folders.
            if (HasReparseComponent(root) || (Directory.Exists(Path.Combine(root, "已删除")) && IsReparsePoint(Path.Combine(root, "已删除"))) || IsReparsePoint(target))
                throw new IOException("History cleanup stopped because a path became a link or reparse point.");
            var parent = Path.GetDirectoryName(target)!;
            var name = Path.GetFileName(target);
            if (!(StringComparer.OrdinalIgnoreCase.Equals(parent, root) && ActiveName.IsMatch(name)) &&
                !(StringComparer.OrdinalIgnoreCase.Equals(parent, Path.Combine(root, "已删除")) && DeletedName.IsMatch(name)))
                throw new IOException("History cleanup path no longer matches the recognized filename policy.");
            File.Delete(target);
            deleted++;
        }
        return deleted;
    }

    private static bool Scan(string directory, System.Text.RegularExpressions.Regex allowedName,
        List<string> recognized, ref int unknown, out string? failure)
    {
        failure = null;
        var attributes = TryGetAttributes(directory);
        if (attributes is null) return true;
        if ((attributes.Value & FileAttributes.Directory) == 0) { failure = "The deleted-history path is not a directory."; return false; }
        if (IsReparsePoint(directory)) { failure = "A history subdirectory is a link or reparse point."; return false; }
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly))
        {
            if (IsReparsePoint(entry)) { failure = "A history entry is a link or reparse point."; return false; }
            var entryAttributes = File.GetAttributes(entry);
            var isDirectory = (entryAttributes & FileAttributes.Directory) != 0;
            if (!isDirectory && allowedName.IsMatch(Path.GetFileName(entry))) recognized.Add(entry);
            else unknown++;
        }
        return true;
    }

    private static void Collect(string directory, System.Text.RegularExpressions.Regex allowedName, List<string> targets)
    {
        if (TryGetAttributes(directory) is null) return;
        foreach (var entry in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            if (allowedName.IsMatch(Path.GetFileName(entry))) targets.Add(entry);
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool HasReparseComponent(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (TryGetAttributes(current) is { } attributes && (attributes & FileAttributes.ReparsePoint) != 0) return true;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || StringComparer.OrdinalIgnoreCase.Equals(parent, current)) break;
            current = parent;
        }
        return false;
    }

    private static FileAttributes? TryGetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
