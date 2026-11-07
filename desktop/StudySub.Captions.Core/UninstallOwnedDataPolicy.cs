namespace StudySub.Captions.Core;

public sealed record OwnedCacheCleanupResult(int RemovedCacheDirectories, int PreservedUnknownOrIncompleteDirectories);

/// <summary>Exact-name, ownership-marked cleanup for StudySub configuration and verified setup caches.</summary>
public static class UninstallOwnedDataPolicy
{
    public const string CacheMarkerName = ".studysub-cache-owner.json";
    public const string CacheMarkerContents = "{\"owner\":\"studysub-vb-cable-onboarding\",\"version\":1}";
    private static readonly string[] OwnedConfigurationFiles =
    [
        "translation.json", "translation.json.tmp", "ui-preferences.json", "ui-preferences.json.tmp",
        "history-location.json", "history-location.json.tmp", "first-run-guide-dismissed"
    ];

    public static int DeleteOwnedConfigurationFiles(string configDirectory, bool removeHistoryLocation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        var root = Path.GetFullPath(configDirectory);
        var rootAttributes = TryAttributes(root);
        if (rootAttributes is null) return 0;
        if ((rootAttributes.Value & FileAttributes.Directory) == 0 || HasReparseComponent(root))
            throw new IOException("StudySub configuration path is a reparse point or not a directory.");
        var deleted = 0;
        foreach (var name in OwnedConfigurationFiles)
        {
            if (!removeHistoryLocation && name.StartsWith("history-location.json", StringComparison.Ordinal)) continue;
            var target = Path.Combine(root, name);
            var attributes = TryAttributes(target);
            if (attributes is null) continue;
            if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("A StudySub configuration item is not a regular file.");
            File.Delete(target);
            deleted++;
        }
        return deleted;
    }

    /// <summary>Remove only empty, ordinary directories beneath an owned data root. Unknown files and reparse points are preserved.</summary>
    public static int DeleteEmptyDirectories(string dataDirectory, bool includeRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var root = Path.GetFullPath(dataDirectory);
        var attributes = TryAttributes(root);
        if (attributes is null) return 0;
        if ((attributes.Value & FileAttributes.Directory) == 0 || HasReparseComponent(root))
            throw new IOException("StudySub data path is a reparse point or not a directory.");
        var directories = new List<string>();
        var stack = new Stack<string>(); stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop(); directories.Add(current);
            foreach (var entry in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
            {
                if (TryAttributes(entry) is not { } childAttributes || (childAttributes & FileAttributes.ReparsePoint) != 0) continue;
                stack.Push(entry);
            }
        }
        var removed = 0;
        foreach (var directory in directories.OrderByDescending(path => path.Length))
        {
            if (!includeRoot && string.Equals(directory, root, StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly).Any()) continue;
            Directory.Delete(directory, false); removed++;
        }
        return removed;
    }

    public static OwnedCacheCleanupResult DeleteOwnedCableCaches(string dataDirectory, CablePackageManifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentNullException.ThrowIfNull(manifest);
        var ownerRoot = Path.GetFullPath(Path.Combine(dataDirectory, "setup-cache", manifest.PackageId));
        var ownerAttributes = TryAttributes(ownerRoot);
        if (ownerAttributes is null) return new(0, 0);
        if ((ownerAttributes.Value & FileAttributes.Directory) == 0 || HasReparseComponent(ownerRoot))
            return new(0, 1);
        var removed = 0;
        var preserved = 0;
        foreach (var cacheRoot in Directory.EnumerateDirectories(ownerRoot, "*", SearchOption.TopDirectoryOnly))
        {
            if (!Guid.TryParseExact(Path.GetFileName(cacheRoot), "N", out _) || !DeleteOne(cacheRoot, manifest))
            { preserved++; continue; }
            removed++;
        }
        return new(removed, preserved);
    }

    private static bool DeleteOne(string cacheRoot, CablePackageManifest manifest)
    {
        if (HasReparseComponent(cacheRoot)) return false;
        var marker = Path.Combine(cacheRoot, CacheMarkerName);
        if (TryAttributes(marker) is not { } markerAttributes ||
            (markerAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            !StringComparer.Ordinal.Equals(File.ReadAllText(marker), CacheMarkerContents)) return false;

        var expectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CacheMarkerName, "VBCABLE_Driver_Pack45.zip" };
        var expectedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            var relativeFile = Path.Combine("package", file.Path.Replace('/', Path.DirectorySeparatorChar));
            expectedFiles.Add(relativeFile);
            var relativeDirectory = Path.GetDirectoryName(relativeFile);
            while (!string.IsNullOrEmpty(relativeDirectory))
            {
                expectedDirectories.Add(relativeDirectory);
                relativeDirectory = Path.GetDirectoryName(relativeDirectory);
            }
        }
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var foundDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new List<string>();
        var stack = new Stack<string>(); stack.Push(cacheRoot);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current, "*", SearchOption.TopDirectoryOnly))
            {
                if (TryAttributes(entry) is not { } attributes || (attributes & FileAttributes.ReparsePoint) != 0) return false;
                var relative = Path.GetRelativePath(cacheRoot, entry);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!expectedDirectories.Contains(relative) || !foundDirectories.Add(relative)) return false;
                    directories.Add(entry); stack.Push(entry); continue;
                }
                if (!expectedFiles.Contains(relative) || !found.Add(relative)) return false;
            }
        }
        if (!found.SetEquals(expectedFiles) || !foundDirectories.SetEquals(expectedDirectories)) return false;
        foreach (var file in found)
        {
            var target = Path.Combine(cacheRoot, file);
            if (TryAttributes(target) is not { } attributes || (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
        }
        foreach (var file in found) File.Delete(Path.Combine(cacheRoot, file));
        foreach (var directory in directories.OrderByDescending(path => path.Length)) Directory.Delete(directory, false);
        Directory.Delete(cacheRoot, false);
        return true;
    }

    private static bool HasReparseComponent(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if (TryAttributes(current) is { } attributes && (attributes & FileAttributes.ReparsePoint) != 0) return true;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || StringComparer.OrdinalIgnoreCase.Equals(parent, current)) break;
            current = parent;
        }
        return false;
    }

    private static FileAttributes? TryAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
