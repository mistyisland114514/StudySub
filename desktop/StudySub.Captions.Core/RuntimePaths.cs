namespace StudySub.Captions.Core;

/// <summary>Resolves mutable user data independently from shipped binaries.</summary>
public sealed class RuntimePaths
{
    public const string InstalledModeMarker = "installed-mode.flag";
    public const string DataLocationFileName = "data-location.json";
    public string ProgramDirectory { get; }
    public string DataDirectory { get; }
    public string DataLocationFile { get; }
    public string ConfigDirectory => Path.Combine(DataDirectory, "config");
    public string ExtensionDirectory => Path.Combine(DataDirectory, "extension");
    public string AudioRouteDirectory => Path.Combine(DataDirectory, "audio-route");
    public string OverlaySettingsPath => Path.Combine(DataDirectory, "overlay-settings.json");
    public bool IsInstalledMode { get; }
    private RuntimePaths(string programDirectory, string dataDirectory, string dataLocationFile, bool installedMode)
    { ProgramDirectory = programDirectory; DataDirectory = dataDirectory; DataLocationFile = dataLocationFile; IsInstalledMode = installedMode; }

    public static RuntimePaths Resolve(string programDirectory, string? localApplicationDataDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(programDirectory);
        var program = Path.GetFullPath(programDirectory);
        var installed = File.Exists(Path.Combine(program, InstalledModeMarker));
        var localData = localApplicationDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (installed) ArgumentException.ThrowIfNullOrWhiteSpace(localData);
        var root = installed
            ? Path.Combine(Path.GetFullPath(localData), "StudySub")
            : program;
        var defaultData = Path.Combine(root, "data");
        var locationFile = Path.Combine(root, DataLocationFileName);
        var dataDirectory = ReadConfiguredDataDirectory(locationFile) ?? defaultData;
        return new RuntimePaths(program, dataDirectory, locationFile, installed);
    }

    public static void SetConfiguredDataDirectory(string programDirectory, string dataDirectory, string? localApplicationDataDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        var paths = Resolve(programDirectory, localApplicationDataDirectory);
        var selected = Path.GetFullPath(dataDirectory.Trim());
        var root = Path.GetPathRoot(selected);
        if (string.IsNullOrWhiteSpace(root) || string.Equals(selected.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择一个普通文件夹，不能选择磁盘根目录。", nameof(dataDirectory));
        if (IsWithin(selected, paths.ProgramDirectory))
            throw new ArgumentException("用户数据位置不能放在程序安装目录中，以免卸载程序时误删。", nameof(dataDirectory));
        Directory.CreateDirectory(selected);
        var temporary = paths.DataLocationFile + ".tmp-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.GetDirectoryName(paths.DataLocationFile)!);
        try
        {
            File.WriteAllText(temporary, System.Text.Json.JsonSerializer.Serialize(new { schemaVersion = 1, dataDirectory = selected }), new System.Text.UTF8Encoding(false));
            File.Move(temporary, paths.DataLocationFile, true);
        }
        finally { try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    public static void ClearConfiguredDataDirectory(RuntimePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        try { File.Delete(paths.DataLocationFile); } catch (FileNotFoundException) { }
        if (!paths.IsInstalledMode) return;

        // The installed-mode pointer lives in %LOCALAPPDATA%\StudySub. Remove
        // that product-owned container only when it is an ordinary empty folder.
        var container = Path.GetDirectoryName(paths.DataLocationFile);
        if (string.IsNullOrWhiteSpace(container) || !string.Equals(Path.GetFileName(container), "StudySub", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var attributes = File.GetAttributes(container);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) return;
            if (!Directory.EnumerateFileSystemEntries(container, "*", SearchOption.TopDirectoryOnly).Any()) Directory.Delete(container, false);
        }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string? ReadConfiguredDataDirectory(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 0 or > 4096) return null;
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            if (!json.RootElement.TryGetProperty("schemaVersion", out var version) || version.GetInt32() != 1 ||
                !json.RootElement.TryGetProperty("dataDirectory", out var value) || value.ValueKind != System.Text.Json.JsonValueKind.String) return null;
            var directory = value.GetString();
            return string.IsNullOrWhiteSpace(directory) ? null : Path.GetFullPath(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or System.Security.SecurityException) { return null; }
    }

    private static bool IsWithin(string candidate, string directory)
    {
        var normalizedDirectory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var normalizedCandidate = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(normalizedDirectory, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }
}
