using System.Diagnostics;
using System.IO;
using System.Text.Json;
using StudySub.Captions.Core;

namespace StudySub.Captions;

internal sealed record AudioApplication(int Pid, long Created, string Name, string? MicrophoneId = null, string? PipeName = null, int SampleRate = 48000)
{
    public string Label => MicrophoneId is null && PipeName is null ? $"{Name} · PID {Pid}" : Name;
}
internal sealed class AudioRouteClient : IAsyncDisposable
{
    internal static string DirectoryPath => RuntimePaths.Resolve(AppContext.BaseDirectory).AudioRouteDirectory;
    static string Service => Path.Combine(AppContext.BaseDirectory, "StudySub.AudioRoute.exe");
    static string Helper => Path.Combine(AppContext.BaseDirectory, "audio-helper", "StudySub.AudioRelay.exe");
    Process? _service;
    CaptionProcessIdentity? _captionIdentity;
    public string RunId { get; private set; } = Guid.NewGuid().ToString("N");
    public CaptionProcessIdentity? CaptionIdentity => _captionIdentity;
    public bool HasExited => _service?.HasExited == true;
    public static bool RecoveryPending => File.Exists(Path.Combine(DirectoryPath, "pending.json"));
    public static IReadOnlyList<AudioApplication> Applications()
    {
        return AudioSessionInventory.Read().Select(p => new AudioApplication(p.Pid, p.Created,
            p.Name + (p.Active ? "（音频会话活动）" : "（音频会话待机）"))).ToArray();
    }    static Process Start(string image, params string[] args)
    {
        if (!File.Exists(image)) throw new FileNotFoundException("缺少应用音源组件，请使用包含 audio-helper 的完整目录。", image);
        var info = new ProcessStartInfo(image) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("声音组件启动失败");
    }
    public static async Task<IReadOnlyList<AudioApplication>> MicrophonesAsync()
    {
        using var inventory = Start(Helper, "inputs");
        var text = inventory.StandardOutput.ReadToEndAsync(); var error = inventory.StandardError.ReadToEndAsync();
        await inventory.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        if (inventory.ExitCode != 0) throw new InvalidOperationException("录音设备列表读取失败：" + await error);
        using var json = JsonDocument.Parse(await text);
        var preferred = json.RootElement.GetProperty("defaultInputId").GetString();
        return json.RootElement.GetProperty("inputs").EnumerateArray()
            .OrderByDescending(item => item.GetProperty("id").GetString() == preferred)
            .Select(item => new AudioApplication(0, 0, item.GetProperty("name").GetString()!, item.GetProperty("id").GetString())).ToArray();
    }
    public static async Task RecoverAsync()
    {
        if (!RecoveryPending) return;
        // The independent controller may still be finishing restoration after
        // the previous UI exited. Give it a short grace period before recovery.
        for (var attempt = 0; attempt < 5 && RecoveryPending; attempt++) await Task.Delay(200);
        if (!RecoveryPending) return;
        using var recovery = Start(Service, "recover", DirectoryPath);
        var error = recovery.StandardError.ReadToEndAsync();
        await recovery.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        if (recovery.ExitCode != 0 || RecoveryPending) throw new InvalidOperationException("上次字幕声音设置尚未恢复：" + await error);
    }
    public async Task StartAsync(AudioApplication target)
    {
        RunId = Guid.NewGuid().ToString("N");
        _captionIdentity = null;
        CaptionRunTrace.Write(DirectoryPath, RunId, "client", "route-start-requested", new
        { sourceKind = target.PipeName is not null ? "browser-tab" : target.MicrophoneId is null ? "application" : "microphone" });
        await RecoverAsync();
        using var inventory = Start(Helper, "inventory");
        var text = inventory.StandardOutput.ReadToEndAsync(); var error = inventory.StandardError.ReadToEndAsync();
        await inventory.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        if (inventory.ExitCode != 0) throw new InvalidOperationException("声音设备检查失败：" + await error);
        using var document = JsonDocument.Parse(await text);
        var physical = document.RootElement.GetProperty("defaultId").GetString()!;
        var devices = document.RootElement.GetProperty("devices").EnumerateArray().ToArray();
        var cable = devices.FirstOrDefault(d => d.GetProperty("name").GetString()!.StartsWith("CABLE Input", StringComparison.OrdinalIgnoreCase));
        if (cable.ValueKind == JsonValueKind.Undefined) throw new InvalidOperationException("应用音源需要已安装的 VB-CABLE。不会自动安装驱动；系统声音模式仍可使用。");
        if (devices.First(d => d.GetProperty("id").GetString() == physical).GetProperty("name").GetString()!.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请把系统默认输出调回扬声器或耳机后再开始。");
        Directory.CreateDirectory(DirectoryPath);
        foreach (var file in new[] { "stop.signal", "state.json", "error.json" }) File.Delete(Path.Combine(DirectoryPath, file));
        File.WriteAllText(Path.Combine(DirectoryPath, "request.json"), JsonSerializer.Serialize(new
        {
            ParentPid = Environment.ProcessId, ParentCreated = Process.GetCurrentProcess().StartTime.ToUniversalTime().ToFileTimeUtc(),
            TargetPid = target.Pid, TargetCreated = target.Created, PhysicalId = physical, CableId = cable.GetProperty("id").GetString(),
            MicrophoneId = target.MicrophoneId, PipeName = target.PipeName, SampleRate = target.SampleRate,
            RunId
        }));
        _service = Start(Service, "run", DirectoryPath);
        _ = _service.StandardError.ReadToEndAsync(); _ = _service.StandardOutput.ReadToEndAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (_service.HasExited) throw new InvalidOperationException(Failure());
            var state = Path.Combine(DirectoryPath, "state.json");
            if (File.Exists(state))
            {
                using var json = JsonDocument.Parse(File.ReadAllText(state));
                if (json.RootElement.GetProperty("state").GetString() == "running")
                {
                    var stateRunId = json.RootElement.GetProperty("runId").GetString();
                    var pid = json.RootElement.GetProperty("captionPid").GetInt32();
                    var created = json.RootElement.GetProperty("captionCreated").GetInt64();
                    if (stateRunId != RunId) throw new InvalidOperationException("控制器返回了另一轮字幕实例身份。");
                    _captionIdentity = new CaptionProcessIdentity(pid, created, RunId);
                    using var caption = Process.GetProcessById(pid);
                    var observedCreated = CaptionProcessIdentity.CreationTimeUtc(caption);
                    if (!_captionIdentity.Matches(caption.Id, observedCreated, !caption.HasExited))
                        throw new InvalidOperationException($"字幕实例身份校验失败：PID {pid} 在绑定前已退出或被复用。");
                    var expectedPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "LiveCaptions.exe");
                    if (!string.Equals(caption.MainModule?.FileName, expectedPath, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"字幕实例 PID {pid} 路径与系统 LiveCaptions.exe 不符。");
                    CaptionRunTrace.Write(DirectoryPath, RunId, "client", "route-running", new { captionPid = pid, captionCreated = created, helperReady = true });
                    return;
                }
            }
            await Task.Delay(150);
        }
        throw new TimeoutException("应用音源启动超时，已请求停止并恢复。");
    }
    public string Failure()
    {
        var path = Path.Combine(DirectoryPath, "error.json");
        if (File.Exists(path))
        {
            using var data = JsonDocument.Parse(File.ReadAllText(path));
            return data.RootElement.GetProperty("error").GetString() ?? "应用音源已停止";
        }
        return "应用音源已停止。请确认所选程序仍在运行。";
    }
    public async ValueTask DisposeAsync()
    {
        if (_service is null) return;
        try
        {
            CaptionRunTrace.Write(DirectoryPath, RunId, "client", "route-stop-requested", new { captionPid = _captionIdentity?.ProcessId, captionCreated = _captionIdentity?.CreatedFileTimeUtc });
            if (!_service.HasExited)
            {
                File.WriteAllText(Path.Combine(DirectoryPath, "stop.signal"), "stop-and-restore");
                await _service.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            }
            if (RecoveryPending) throw new InvalidOperationException("字幕音源尚未恢复，恢复记录已保留，请重新打开程序恢复。");
            if (_captionIdentity is { } identity)
            {
                var statePath = Path.Combine(DirectoryPath, "state.json");
                if (!File.Exists(statePath)) throw new InvalidOperationException("控制器退出但没有字幕停止确认状态。");
                using var state = JsonDocument.Parse(File.ReadAllText(statePath));
                if (state.RootElement.GetProperty("runId").GetString() != identity.RunId ||
                    state.RootElement.GetProperty("captionExitConfirmed").GetBoolean() != true)
                    throw new InvalidOperationException($"控制器未确认本次字幕实例 PID {identity.ProcessId} 已退出。");
                var pidReused = false;
                try
                {
                    using var process = Process.GetProcessById(identity.ProcessId);
                    var created = CaptionProcessIdentity.CreationTimeUtc(process);
                    if (identity.Matches(process.Id, created, !process.HasExited))
                        throw new InvalidOperationException($"本次字幕实例 PID {identity.ProcessId} 在路由停止后仍存活。");
                    pidReused = created != identity.CreatedFileTimeUtc;
                }
                catch (ArgumentException) { }
                CaptionRunTrace.Write(DirectoryPath, RunId, "client", "route-stop-confirmed", new { captionPid = identity.ProcessId, captionCreated = identity.CreatedFileTimeUtc, captionExited = true, pidReused });
            }
        }
        finally { _service.Dispose(); _service = null; }
    }
}
