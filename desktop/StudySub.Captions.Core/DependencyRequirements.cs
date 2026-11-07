namespace StudySub.Captions.Core;

public enum AudioSourceKind
{
    SystemPlayback,
    Application,
    Microphone,
    BrowserTab
}

public enum DependencyReadiness
{
    Ready,
    NeedsSetup,
    Unknown
}

/// <summary>Only facts the application can check without capturing audio.</summary>
public sealed record DependencyObservation(
    int? WindowsBuild,
    bool? LiveCaptionsPresent,
    bool? DataWritable,
    bool? AudioHelperPresent,
    bool? CablePlaybackPresent);

public sealed record MissingDependency(string Code, string Message);

public sealed record DependencyCheckResult(
    DependencyReadiness Readiness,
    IReadOnlyList<MissingDependency> Missing,
    IReadOnlyList<string> Unknown,
    string LanguageReadiness = "需用户确认；不会仅凭语言包文件存在判断就绪。");

public static class DependencyRequirements
{
    public static bool RequiresCable(AudioSourceKind source) => source is
        AudioSourceKind.Application or AudioSourceKind.Microphone or AudioSourceKind.BrowserTab;

    public static DependencyCheckResult Evaluate(AudioSourceKind source, DependencyObservation observed)
    {
        ArgumentNullException.ThrowIfNull(observed);
        var missing = new List<MissingDependency>();
        var unknown = new List<string>();

        if (observed.WindowsBuild is null) unknown.Add("windows-build");
        else if (observed.WindowsBuild < 22621)
            missing.Add(new("windows-version", "需要 Windows 11 22H2/build 22621 或更高版本。"));

        AddObservedRequirement(observed.LiveCaptionsPresent, "live-captions", "未找到 Windows 实时字幕程序。", missing, unknown);
        AddObservedRequirement(observed.DataWritable, "data-writable", "本次数据位置不可写。", missing, unknown);

        if (RequiresCable(source))
        {
            if (observed.AudioHelperPresent is null) unknown.Add("audio-helper");
            else if (!observed.AudioHelperPresent.Value)
                missing.Add(new("audio-helper", "应用、麦克风和浏览器标签页音源需要完整的音源 helper/controller。"));
            else
                AddObservedRequirement(observed.CablePlaybackPresent, "vb-cable-playback", "播放设备列表中未找到 VB-CABLE 的 CABLE Input。", missing, unknown);
        }

        var readiness = missing.Count > 0 ? DependencyReadiness.NeedsSetup :
            unknown.Count > 0 ? DependencyReadiness.Unknown : DependencyReadiness.Ready;
        return new(readiness, missing, unknown);
    }

    public static string UnknownMessage(string code) => code switch
    {
        "windows-build" => "无法确认 Windows 版本。",
        "live-captions" => "无法确认 Windows 实时字幕程序是否存在。",
        "data-writable" => "无法确认本次数据目录是否可写。",
        "audio-helper" => "无法确认音源 helper/controller 是否完整。",
        "vb-cable-playback" => "无法枚举 VB-CABLE 播放设备。",
        _ => "无法确认依赖状态。"
    };

    private static void AddObservedRequirement(bool? observed, string code, string message,
        ICollection<MissingDependency> missing, ICollection<string> unknown)
    {
        if (observed is null) unknown.Add(code);
        else if (!observed.Value) missing.Add(new(code, message));
    }
}
