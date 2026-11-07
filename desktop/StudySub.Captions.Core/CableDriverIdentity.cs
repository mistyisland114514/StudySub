using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace StudySub.Captions.Core;

public enum CableDriverIdentityState { Verified, Absent, Ambiguous, Mismatch, Unavailable }

public sealed record PnpDriverDevice(
    string InstanceId,
    string Description,
    string DriverInfPath,
    string DriverVersion,
    string DriverProvider,
    string MatchingDeviceId,
    string ConfigurationId,
    IReadOnlyList<string> HardwareIds);

public sealed record CableDriverIdentityResult(
    CableDriverIdentityState State,
    string Message,
    IReadOnlyList<PnpDriverDevice> Devices)
{
    public bool CanOpenOfficialPack45 => State == CableDriverIdentityState.Verified;
}

/// <summary>Matches a live PnP binding to the exact standard VB-CABLE INF pinned in Pack45.</summary>
public static class CableDriverIdentityPolicy
{
    private const string TargetHardwareId = "VBAudioVACWDM";
    private const string ExpectedVersion = "3.3.1.7";
    private const string ExpectedProvider = "VB-Audio Software";
    private const string ExpectedInf = "vbMmeCable64_win10.inf";
    private static readonly Regex PropertyLine = new(
        @"^\s*DEVPKEY_Device_(?<key>[A-Za-z0-9_]+)\s+\[[^\]]+\]:\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PublishedInfName = new(@"^oem[0-9]+\.inf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static IReadOnlyList<PnpDriverDevice> ParsePnputilMediaProperties(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var lines = output.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var records = new List<PnpDriverDevice>();
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hardwareIds = new List<string>();

        void FinishRecord()
        {
            if (!values.TryGetValue("InstanceId", out var instanceId) || string.IsNullOrWhiteSpace(instanceId))
            { values.Clear(); hardwareIds.Clear(); return; }
            values.TryGetValue("DeviceDesc", out var description);
            values.TryGetValue("DriverInfPath", out var inf);
            values.TryGetValue("DriverVersion", out var version);
            values.TryGetValue("DriverProvider", out var provider);
            values.TryGetValue("MatchingDeviceId", out var matchingId);
            values.TryGetValue("ConfigurationId", out var configId);
            records.Add(new PnpDriverDevice(instanceId, description ?? "", inf ?? "", version ?? "", provider ?? "",
                matchingId ?? "", configId ?? "", hardwareIds.ToArray()));
            values.Clear(); hardwareIds.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var match = PropertyLine.Match(lines[i]);
            if (!match.Success) continue;
            var key = match.Groups["key"].Value;
            if (key.Equals("DeviceDesc", StringComparison.OrdinalIgnoreCase) && values.ContainsKey("InstanceId"))
                FinishRecord();

            if (key.Equals("HardwareIds", StringComparison.OrdinalIgnoreCase))
            {
                while (i + 1 < lines.Length && !PropertyLine.IsMatch(lines[i + 1]))
                {
                    var item = lines[++i].Trim();
                    if (item.Length == 0) break;
                    hardwareIds.Add(item);
                }
                continue;
            }

            if (i + 1 < lines.Length && !PropertyLine.IsMatch(lines[i + 1]))
                values[key] = lines[++i].Trim();
            else
                values[key] = "";
        }
        FinishRecord();
        return records;
    }

    public static CableDriverIdentityResult Evaluate(
        IReadOnlyList<PnpDriverDevice> devices,
        string windowsInfDirectory,
        CablePackageManifest manifest,
        Func<string, string>? sha256Reader = null)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentException.ThrowIfNullOrWhiteSpace(windowsInfDirectory);
        ArgumentNullException.ThrowIfNull(manifest);
        if (devices.Count == 0)
            return new(CableDriverIdentityState.Unavailable, "Windows 未返回可核验的媒体设备信息。", Array.Empty<PnpDriverDevice>());

        var candidates = devices.Where(device =>
            string.Equals(device.MatchingDeviceId, TargetHardwareId, StringComparison.OrdinalIgnoreCase) ||
            device.HardwareIds.Any(id => string.Equals(id, TargetHardwareId, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (candidates.Length == 0)
            return new(CableDriverIdentityState.Absent, "未发现与标准 VB-CABLE 驱动硬件 ID 匹配的设备。", Array.Empty<PnpDriverDevice>());

        var expectedInf = manifest.Files.SingleOrDefault(file =>
            string.Equals(file.Path, ExpectedInf, StringComparison.OrdinalIgnoreCase));
        if (expectedInf is null || !IsSha256(expectedInf.Sha256))
            return new(CableDriverIdentityState.Unavailable, "内置 Pack45 驱动清单缺少可用的 INF 校验值。", candidates);

        sha256Reader ??= path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        var observedInfHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var observedInfNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var metadataMismatch = false;
        foreach (var device in candidates)
        {
            if (!string.Equals(device.MatchingDeviceId, TargetHardwareId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(device.DriverProvider, ExpectedProvider, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(device.DriverVersion, ExpectedVersion, StringComparison.Ordinal) ||
                !PublishedInfName.IsMatch(device.DriverInfPath) ||
                !device.ConfigurationId.StartsWith(device.DriverInfPath + ":", StringComparison.OrdinalIgnoreCase) ||
                !device.ConfigurationId.Contains("VBCableInst.NT", StringComparison.OrdinalIgnoreCase))
                return new(CableDriverIdentityState.Mismatch,
                    "检测到标准 VB-CABLE 硬件 ID，但驱动提供者、版本或绑定信息与固定 Pack45 不一致。", candidates);

            var infPath = Path.GetFullPath(Path.Combine(windowsInfDirectory, device.DriverInfPath));
            var infRoot = Path.GetFullPath(windowsInfDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!infPath.StartsWith(infRoot, StringComparison.OrdinalIgnoreCase))
                return new(CableDriverIdentityState.Mismatch, "Windows 返回的 INF 路径越出了 Windows INF 目录。", candidates);
            string observedHash;
            try { observedHash = sha256Reader(infPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
            { return new(CableDriverIdentityState.Unavailable, "无法读取 Windows 当前绑定的驱动 INF（" + error.GetType().Name + "）。", candidates); }
            if (!IsSha256(observedHash))
                return new(CableDriverIdentityState.Unavailable, "Windows 返回的 INF 内容无法计算有效 SHA-256。", candidates);
            observedInfHashes.Add(observedHash);
            observedInfNames.Add(device.DriverInfPath);
            if (!observedHash.Equals(expectedInf.Sha256, StringComparison.OrdinalIgnoreCase)) metadataMismatch = true;
        }

        if (observedInfHashes.Count > 1)
            return new(CableDriverIdentityState.Ambiguous, "发现多个不同的驱动 INF 绑定，无法确认官方移除程序的作用范围。", candidates);
        if (metadataMismatch)
            return new(CableDriverIdentityState.Mismatch, "Windows 当前绑定的 INF 内容与已校验 Pack45 不一致。", candidates);
        var distinctInfNames = observedInfNames.Count;
        var deviceSummary = $"{candidates.Length} 个设备实例";
        var duplicateInfNote = distinctInfNames > 1 ? "（多个已验证的 Windows INF 副本）" : "";
        return new(CableDriverIdentityState.Verified,
            $"已核实 {deviceSummary} 使用 VB-Audio Pack45 标准驱动 {ExpectedVersion}{duplicateInfNote}。", candidates);
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
}
