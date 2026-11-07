using System.IO;

namespace StudySub.Captions.Core;

public sealed record DependencyProbeResult(
    DependencyCheckResult Check,
    bool AudioHelperPresent,
    bool DataWritable,
    bool? CableFound,
    string InventoryMessage);

/// <summary>Collects the same bounded, no-capture dependency facts for desktop and native-host entry points.</summary>
public static class DependencyProbe
{
    public static async Task<DependencyProbeResult> CheckAsync(
        AudioSourceKind source,
        string programDirectory,
        RuntimePaths paths,
        Func<CancellationToken, Task<IReadOnlyCollection<string>>> enumeratePlaybackDevices,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(programDirectory);
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(enumeratePlaybackDevices);

        var helperDirectory = Path.Combine(programDirectory, "audio-helper");
        var helperPresent = File.Exists(Path.Combine(helperDirectory, "StudySub.AudioRelay.exe")) &&
            File.Exists(Path.Combine(programDirectory, "StudySub.AudioRoute.exe"));
        bool? cable = null;
        var inventoryMessage = "当前声音来源不需要 VB-CABLE。";
        if (DependencyRequirements.RequiresCable(source))
        {
            if (!helperPresent) inventoryMessage = "音源 helper/controller 缺失，无法枚举 VB-CABLE 播放设备。";
            else
            {
                try
                {
                    var devices = await enumeratePlaybackDevices(cancellationToken).ConfigureAwait(false);
                    cable = devices.Any(name => name.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase));
                    inventoryMessage = cable.Value
                        ? "播放设备列表中已发现 CABLE Input；仅枚举，没有打开或读取声音。"
                        : "播放设备列表中未发现 CABLE Input；仅枚举，没有打开或读取声音。";
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception error)
                { inventoryMessage = "VB-CABLE 设备检查未知：" + error.GetBaseException().Message; }
            }
        }

        bool? writable;
        string? writeProbe = null;
        try
        {
            Directory.CreateDirectory(paths.DataDirectory);
            writeProbe = Path.Combine(paths.DataDirectory, ".dependency-write-check-" + Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(writeProbe, "check", cancellationToken).ConfigureAwait(false);
            writable = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { writable = false; }
        finally { if (writeProbe is not null) try { File.Delete(writeProbe); } catch { writable = false; } }

        var liveCaptionsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "LiveCaptions.exe");
        var check = DependencyRequirements.Evaluate(source,
            new DependencyObservation(Environment.OSVersion.Version.Build, File.Exists(liveCaptionsPath), writable, helperPresent, cable));
        return new DependencyProbeResult(check, helperPresent, writable ?? false, cable, inventoryMessage);
    }
}
