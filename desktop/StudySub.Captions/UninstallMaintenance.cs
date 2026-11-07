using System.Diagnostics;
using System.IO;
using System.Text.Json;
using StudySub.Captions.Core;

namespace StudySub.Captions;

internal sealed record UninstallHistoryPreview(string Path, UninstallHistoryInspection Inspection);

internal static class UninstallMaintenance
{
    public static CableDriverIdentityResult InspectCableDriverIdentity()
    {
        try
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrWhiteSpace(windows))
                return new(CableDriverIdentityState.Unavailable, "无法确认 Windows 系统目录。", Array.Empty<PnpDriverDevice>());
            var pnputil = Path.Combine(windows, "System32", "pnputil.exe");
            if (!File.Exists(pnputil))
                return new(CableDriverIdentityState.Unavailable, "找不到 Windows 设备清单工具。", Array.Empty<PnpDriverDevice>());
            var start = new ProcessStartInfo(pnputil, "/enum-devices /class MEDIA /properties")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            using var process = Process.Start(start);
            if (process is null)
                return new(CableDriverIdentityState.Unavailable, "无法启动 Windows 设备清单工具。", Array.Empty<PnpDriverDevice>());
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            try { process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult(); }
            catch (TimeoutException)
            {
                try { if (!process.HasExited) process.Kill(); } catch { }
                return new(CableDriverIdentityState.Unavailable, "Windows 设备清单查询超时。", Array.Empty<PnpDriverDevice>());
            }
            if (process.ExitCode != 0)
            {
                _ = errorTask.GetAwaiter().GetResult();
                return new(CableDriverIdentityState.Unavailable, "Windows 设备清单查询失败。", Array.Empty<PnpDriverDevice>());
            }
            var devices = CableDriverIdentityPolicy.ParsePnputilMediaProperties(outputTask.GetAwaiter().GetResult());
            _ = errorTask.GetAwaiter().GetResult();
            return CableDriverIdentityPolicy.Evaluate(devices, Path.Combine(windows, "INF"),
                CablePackageManifest.LoadPinned());
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Security.SecurityException)
        {
            return new(CableDriverIdentityState.Unavailable, "无法安全核实 VB-CABLE 驱动（" + error.GetType().Name + "）。", Array.Empty<PnpDriverDevice>());
        }
    }

    public static string? CheckNoActivity(RuntimePaths paths, int currentProcessId)
    {
        if (!paths.IsInstalledMode) return "便携版数据位置没有安装模式标记；为避免误删数据，卸载维护已停止。";
        try
        {
            if (AudioRouteClient.RecoveryPending)
                return "发现尚未完成的声音设置恢复记录。请重新打开 StudySub 完成恢复后，再关闭并重试卸载。";
        }
        catch (Exception error)
        { return "无法确认声音设置是否已经恢复（" + error.GetType().Name + "）。为保护系统声音设置，已停止卸载。"; }
        try
        {
            using var lease = TryAcquireCheckLease();
            if (lease is null) return "StudySub 当前有捕获或恢复中的声音会话。请先停止并保存字幕，再关闭 StudySub。";
        }
        catch (Exception error)
        { return "无法确认声音会话是否空闲（" + error.GetType().Name + "）。为保护声音设置，已停止卸载。"; }

        var names = new[] { "StudySub.Captions", "StudySub.ExtensionHost", "StudySub.Companion", "StudySub.AudioRoute", "StudySub.AudioRelay" };
        foreach (var name in names)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    if (process.Id == currentProcessId) continue;
                    try
                    {
                        if (process.HasExited) continue;
                        var path = process.MainModule?.FileName;
                        if (string.IsNullOrWhiteSpace(path))
                            return $"无法核实 {name} 进程属于哪个安装。请关闭 StudySub/浏览器扩展连接后重试。";
                        var expected = Path.Combine(paths.ProgramDirectory, name + ".exe");
                        if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(path), Path.GetFullPath(expected)))
                            return $"检测到此安装仍有 {name} 进程。请正常关闭 StudySub 和浏览器扩展连接后重试；程序不会结束该进程。";
                    }
                    catch (Exception error)
                    { return $"无法核实 {name} 进程状态（{error.GetType().Name}）。为保护当前会话，已停止卸载。"; }
                }
            }
        }
        return null;
    }

    private static UserSessionLease? TryAcquireCheckLease()
    {
        if (!UserSessionLease.TryAcquire("Local\\StudySub.CaptionSession", out var lease)) return null;
        return lease;
    }

    public static IReadOnlyList<UninstallHistoryPreview> PreviewHistories(RuntimePaths paths)
    {
        var directory = ResolveHistoryDirectory(paths);
        var roots = new[] { directory, paths.DataDirectory }.Distinct(StringComparer.OrdinalIgnoreCase);
        return roots.Select(path => new UninstallHistoryPreview(path, UninstallHistoryPolicy.Inspect(path))).ToArray();
    }

    public static bool TryGetHistoryDirectory(RuntimePaths paths, out string directory, out string? error)
    {
        try { directory = ResolveHistoryDirectory(paths); error = null; return true; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        { directory = paths.DataDirectory; error = exception.GetType().Name; return false; }
    }

    private static string ResolveHistoryDirectory(RuntimePaths paths)
    {
        var config = paths.ConfigDirectory;
        if (!Directory.Exists(config)) return Path.GetFullPath(paths.DataDirectory);
        if ((File.GetAttributes(config) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("History configuration directory is a reparse point.");
        var preference = Path.Combine(config, "history-location.json");
        if (!File.Exists(preference)) return Path.GetFullPath(paths.DataDirectory);
        var info = new FileInfo(preference);
        if (info.Length is <= 0 or > 16 * 1024 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("History location preference is unsafe.");
        using var document = JsonDocument.Parse(File.ReadAllBytes(preference));
        var value = document.RootElement.GetProperty("Directory").GetString();
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value))
            throw new InvalidDataException("History location must be an absolute path.");
        return Path.GetFullPath(value);
    }

    public static void Commit(RuntimePaths paths, bool clearRecognizedHistory)
    {
        var blocker = CheckNoActivity(paths, Environment.ProcessId);
        if (blocker is not null) throw new InvalidOperationException(blocker);
        var historyLocationKnown = TryGetHistoryDirectory(paths, out var historyDirectory, out _);
        if (clearRecognizedHistory && !historyLocationKnown)
            throw new IOException("历史位置设置无法安全读取；为避免误删，未清除历史。");
        var previews = historyLocationKnown
            ? PreviewHistories(paths)
            : new[] { new UninstallHistoryPreview(paths.DataDirectory, UninstallHistoryPolicy.Inspect(paths.DataDirectory)) };
        if (clearRecognizedHistory && previews.Any(item => !item.Inspection.SafeToInspect))
            throw new IOException("无法安全核实全部历史目录；为避免误删，未清除历史。");

        var retainExternalHistoryLocation = false;
        if (clearRecognizedHistory)
        {
            foreach (var item in previews) UninstallHistoryPolicy.DeleteRecognizedFiles(item.Path);
            var historyPathIsExternal = historyLocationKnown && !string.Equals(Path.GetFullPath(historyDirectory), Path.GetFullPath(paths.DataDirectory), StringComparison.OrdinalIgnoreCase);
            retainExternalHistoryLocation = historyPathIsExternal && Directory.Exists(historyDirectory) && Directory.EnumerateFileSystemEntries(historyDirectory).Any();
        }
        else if (historyLocationKnown)
        {
            Directory.CreateDirectory(paths.DataDirectory);
            var pointer = Path.Combine(paths.DataDirectory, "history-retained-location.txt");
            File.WriteAllText(pointer, "StudySub 卸载时保留的翻译历史目录：" + historyDirectory + Environment.NewLine,
                new System.Text.UTF8Encoding(false));
        }

        if (retainExternalHistoryLocation)
        {
            Directory.CreateDirectory(paths.DataDirectory);
            var pointer = Path.Combine(paths.DataDirectory, "history-retained-location.txt");
            File.WriteAllText(pointer, "StudySub 卸载时仍有其他文件的翻译历史目录：" + historyDirectory + Environment.NewLine,
                new System.Text.UTF8Encoding(false));
        }

        UninstallOwnedDataPolicy.DeleteOwnedConfigurationFiles(paths.ConfigDirectory, removeHistoryLocation: historyLocationKnown && !retainExternalHistoryLocation);
        UninstallOwnedDataPolicy.DeleteOwnedCableCaches(paths.DataDirectory, CablePackageManifest.LoadPinned());
        if (clearRecognizedHistory)
        {
            UninstallOwnedDataPolicy.DeleteEmptyDirectories(paths.DataDirectory, includeRoot: true);
            if (!Directory.Exists(paths.DataDirectory)) RuntimePaths.ClearConfiguredDataDirectory(paths);
        }
    }

}
