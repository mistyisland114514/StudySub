using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudySub.AudioProbe;

// Independent controller: the UI can die without taking the restore operation with it.
internal static class Program
{
    internal sealed record Request(int ParentPid, long ParentCreated, int TargetPid, long TargetCreated,
        string PhysicalId, string CableId, string? MicrophoneId = null, string? PipeName = null, int SampleRate = 48000,
        string RunId = "");
    internal sealed record Journal(int OwnerPid, long OwnerCreated, int CaptionPid, long CaptionCreated,
        string CablePath, string?[] Before, string RunId = "");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    static string CaptionImage => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "LiveCaptions.exe");
    static long Created(Process p) => p.StartTime.ToUniversalTime().ToFileTimeUtc();
    static bool TraceEnabled => Environment.GetEnvironmentVariable("STUDYSUB_AUDIO_TRACE") == "synthetic";
    static RenderPreparationSelection ResolveRenderPreparation(Request request) =>
        RenderPreparationPolicy.Resolve(request.PipeName is not null, TraceEnabled,
            Environment.GetEnvironmentVariable("STUDYSUB_AUDIO_RENDER_EXPERIMENT"),
            Environment.GetEnvironmentVariable("STUDYSUB_AUDIO_RENDER_DELAY_MS"));
    static void Trace(string directory, string runId, string eventName, object details)
    {
        if (!TraceEnabled || !Guid.TryParseExact(runId, "N", out _)) return;
        var traceDirectory = Environment.GetEnvironmentVariable("STUDYSUB_AUDIO_TRACE_DIR");
        if (string.IsNullOrWhiteSpace(traceDirectory)) traceDirectory = directory;
        try
        {
            Directory.CreateDirectory(traceDirectory);
            var line = JsonSerializer.Serialize(new { timestampUtc = DateTimeOffset.UtcNow, runId, component = "controller", eventName, details });
            File.AppendAllText(Path.Combine(traceDirectory, runId + "-controller.jsonl"), line + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { Console.Error.WriteLine("Optional synthetic audio trace could not be written: " + error.Message); }
    }
    static string?[] PreferenceFingerprints(string?[] values) => values.Select(value => value is null ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..16]).ToArray();
    static Process? Find(int pid, long created)
    {
        try { var p = Process.GetProcessById(pid); if (!p.HasExited && Created(p) == created) return p; p.Dispose(); }
        catch (ArgumentException) { }
        return null;
    }
    static void Write(string path, object value)
    {
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        { JsonSerializer.Serialize(file, value, Json); file.Flush(true); }
        File.Move(temporary, path, true);
    }
    static bool ContainsHelperExitSummary(string stderr)
    {
        foreach (var line in stderr.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
            try
            {
                using var json = JsonDocument.Parse(line);
                if (json.RootElement.TryGetProperty("component", out var component) && component.GetString() == "audio-helper" &&
                    json.RootElement.TryGetProperty("event", out var eventName) && eventName.GetString() == "exit-summary") return true;
            }
            catch (JsonException) { }
        return false;
    }
    static void SaveRelayDiagnostics(string directory, Process? relay, Task<string>? relayErrors, string runId)
    {
        object diagnostic;
        try
        {
            if (relayErrors is null)
                diagnostic = new { received = false, exitSummaryReceived = false, missingReason = "stderr reader was not started", relayExitCode = (int?)null };
            else
            {
                var stderr = relayErrors.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                var summaryReceived = ContainsHelperExitSummary(stderr);
                diagnostic = new
                {
                    received = true,
                    exitSummaryReceived = summaryReceived,
                    missingReason = summaryReceived ? null : "stderr reached EOF without a structured audio-helper exit-summary",
                    relayExitCode = relay is { HasExited: true } ? relay.ExitCode : (int?)null,
                    diagnostics = stderr
                };
            }
        }
        catch (Exception error)
        {
            diagnostic = new
            {
                received = false,
                exitSummaryReceived = false,
                missingReason = error is TimeoutException ? "stderr drain exceeded 2000 ms" : "stderr drain failed",
                failureType = error.GetType().FullName ?? error.GetType().Name,
                failureHresult = error.HResult,
                relayExitCode = relay is { HasExited: true } ? relay.ExitCode : (int?)null
            };
        }

        try { Write(Path.Combine(directory, "relay-diagnostics.json"), diagnostic); }
        catch (Exception error)
        {
            Trace(directory, runId, "helper-stderr-diagnostics-write-failed", new
            { exceptionType = error.GetType().FullName ?? error.GetType().Name, hresult = error.HResult });
            Console.Error.WriteLine("Could not persist helper stderr diagnostics; original route outcome is preserved.");
        }
        if (diagnostic is not null)
        {
            try
            {
                var serialized = JsonSerializer.Serialize(diagnostic);
                using var json = JsonDocument.Parse(serialized);
                if (json.RootElement.TryGetProperty("exitSummaryReceived", out var received) && received.ValueKind == JsonValueKind.False)
                    Trace(directory, runId, "helper-exit-summary-missing", new { missingReason = json.RootElement.GetProperty("missingReason").GetString() });
            }
            catch (Exception) { }
        }
    }
    static bool Restore(string pending)
    {
        if (!File.Exists(pending)) return true;
        var record = JsonSerializer.Deserialize<Journal>(File.ReadAllText(pending)) ?? throw new InvalidDataException("Empty route recovery record");
        Trace(Path.GetDirectoryName(pending)!, record.RunId, "restore-begin", new { captionPid = record.CaptionPid, captionCreated = record.CaptionCreated });
        using var owner = Find(record.OwnerPid, record.OwnerCreated);
        if (owner is not null && owner.Id != Environment.ProcessId)
            throw new InvalidOperationException("已有声音路由控制器在运行，请先停止课程。");
        if (record.Before.Length != 3 || !record.CablePath.StartsWith(@"\\?\SWD#MMDEVAPI#", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid route recovery record");
        using var policy = new AppPolicy();
        var caption = Find(record.CaptionPid, record.CaptionCreated);
        var restoredOriginalCaption = caption is not null;
        if (caption is null)
        {
            if (Process.GetProcessesByName("LiveCaptions").Length != 0)
                throw new InvalidOperationException("存在另一个系统字幕实例；请关闭后重试声音恢复。");
            caption = Process.Start(new ProcessStartInfo(CaptionImage) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized })
                ?? throw new InvalidOperationException("无法启动字幕以恢复上次音源设置。");
            Thread.Sleep(2000);
        }
        using (caption)
        {
            if (!string.Equals(caption.MainModule?.FileName, CaptionImage, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Caption recovery identity mismatch");
            var errors = new List<Exception>();
            for (int role = 0; role < 3; role++)
                try
                {
                    var current = policy.Get((uint)caption.Id, role);
                    if (current == record.CablePath && current != record.Before[role]) policy.Set(caption, role, record.Before[role]);
                }
                catch (Exception e) { errors.Add(e); }
            if (errors.Count != 0 || !policy.Snapshot((uint)caption.Id).SequenceEqual(record.Before))
                throw new InvalidOperationException("字幕音源设置未完全恢复，恢复记录已保留。", errors.FirstOrDefault());
            // Flush verification to disk before deleting the pending recovery instruction.
            Write(Path.Combine(Path.GetDirectoryName(pending)!, "last-restoration.json"),
                new { restored = true, before = record.Before, after = policy.Snapshot((uint)caption.Id), defaults = EndpointReader.Snapshot() });
            if (!caption.HasExited)
            {
                Trace(Path.GetDirectoryName(pending)!, record.RunId, "caption-close-requested", new { captionPid = caption.Id, captionCreated = Created(caption) });
                caption.Kill();
                if (!caption.WaitForExit(3000)) throw new InvalidOperationException($"系统字幕实例 PID {caption.Id} 未在停止后退出；未确认收尾完成。");
            }
            if (!caption.HasExited)
                throw new InvalidOperationException("恢复用字幕实例未确认退出。");
            File.Delete(pending);
            Trace(Path.GetDirectoryName(pending)!, record.RunId, "restore-caption-exit-confirmed", new { restorationPid = caption.Id, restoredOriginalCaption, exited = caption.HasExited });
        }
        return true;
    }
    static int Run(string directory)
    {
        var request = JsonSerializer.Deserialize<Request>(File.ReadAllText(Path.Combine(directory, "request.json")))
            ?? throw new InvalidDataException("No audio route request");
        if (!Guid.TryParseExact(request.RunId, "N", out _)) throw new InvalidDataException("Invalid per-start run ID");
        Trace(directory, request.RunId, "controller-start", new { sourceKind = request.PipeName is not null ? "browser-tab" : request.MicrophoneId is null ? "application" : "microphone" });
        var renderPreparation = ResolveRenderPreparation(request);
        if (renderPreparation.Mode is not null)
            Trace(directory, request.RunId,
                renderPreparation.Mode is "prime-render" or "delay-only" ? "render-experiment-selected" : "render-initialization-selected",
                new { mode = renderPreparation.Mode, delayMs = renderPreparation.DelayMs });
        using var parent = Find(request.ParentPid, request.ParentCreated) ?? throw new InvalidOperationException("Parent exited");
        using var target = request.MicrophoneId is null && request.PipeName is null ?
            Find(request.TargetPid, request.TargetCreated) ?? throw new InvalidOperationException("所选应用已退出，请刷新列表。") : null;
        if (request.MicrophoneId is not null && string.IsNullOrWhiteSpace(request.MicrophoneId))
            throw new InvalidDataException("No microphone selected");
        if (request.PipeName is not null && (!System.Text.RegularExpressions.Regex.IsMatch(request.PipeName, "^studysub-tab-[a-f0-9]{32}$") || request.SampleRate is < 8000 or > 96000 || request.MicrophoneId is not null))
            throw new InvalidDataException("Invalid extension audio pipe");
        _ = AppPolicy.DevicePath(request.PhysicalId);
        var cable = AppPolicy.DevicePath(request.CableId);
        if (request.PhysicalId == request.CableId || EndpointReader.Snapshot().Take(2).Any(id => id != request.PhysicalId))
            throw new InvalidOperationException("请先把系统默认输出设为扬声器或耳机。");
        var pending = Path.Combine(directory, "pending.json");
        Restore(pending);
        if (Process.GetProcessesByName("LiveCaptions").Length != 0)
            throw new InvalidOperationException("应用音源模式需要新系统字幕实例，请先关闭现有 Windows 实时字幕。");
        using var policy = new AppPolicy();
        using var caption = Process.Start(new ProcessStartInfo(CaptionImage) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Normal })
            ?? throw new InvalidOperationException("系统字幕启动失败");
        var captionCreated = Created(caption);
        Trace(directory, request.RunId, "caption-created", new { captionPid = caption.Id, captionCreated });
        Process? relay = null;
        Task<string>? relayErrors = null;
        bool journalWritten = false;
        try
        {
            string?[]? before = null;
            for (int attempt = 0; attempt < 40; attempt++)
            {
                if (parent.HasExited || target?.HasExited == true || caption.HasExited) throw new InvalidOperationException("所需进程已退出");
                try { before = policy.Snapshot((uint)caption.Id); break; }
                catch (ArgumentException) { Thread.Sleep(250); }
            }
            if (before is null) throw new InvalidOperationException("系统字幕未就绪，请先完成语言设置。");
            Trace(directory, request.RunId, "preferences-before", new { captionPid = caption.Id, captionCreated, roleFingerprints = PreferenceFingerprints(before) });
            var journal = new Journal(Environment.ProcessId, Created(Process.GetCurrentProcess()), caption.Id, captionCreated, cable, before, request.RunId);
            Write(pending, journal); journalWritten = true;
            policy.Set(caption, 0, cable); policy.Set(caption, 1, cable);
            var during = policy.Snapshot((uint)caption.Id);
            if (during[0] != cable || during[1] != cable) throw new InvalidOperationException("字幕应用音源设置未生效");
            Trace(directory, request.RunId, "preferences-after", new { captionPid = caption.Id, captionCreated, roleFingerprints = PreferenceFingerprints(during), cableRolesApplied = during[0] == cable && during[1] == cable });
            var helper = Path.Combine(AppContext.BaseDirectory, "audio-helper", "StudySub.AudioRelay.exe");
            var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            var arguments = request.PipeName is not null ? new List<string> { "pipe", "--pipe-name", request.PipeName, "--sample-rate", request.SampleRate.ToString() }
                : request.MicrophoneId is null ? new List<string> { "relay", "--pid", request.TargetPid.ToString(), "--created", request.TargetCreated.ToString() }
                : new List<string> { "microphone", "--mic-id", request.MicrophoneId };
            arguments.AddRange(new[] { "--parent-pid", Environment.ProcessId.ToString(), "--parent-created", journal.OwnerCreated.ToString(), "--cable-id", request.CableId });
            arguments.AddRange(renderPreparation.HelperArguments);
            foreach (var part in arguments)
                start.ArgumentList.Add(part);
            relay = Process.Start(start) ?? throw new InvalidOperationException("声音捕获组件启动失败");
            relayErrors = relay.StandardError.ReadToEndAsync();
            var ready = relay.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            if (ready != "READY")
            {
                var detail = relayErrors.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                throw new InvalidOperationException("声音捕获组件未就绪：" + detail);
            }
            Trace(directory, request.RunId, "helper-ready", new { helper = Path.GetFileName(helper), readyToken = ready, captionPid = caption.Id, captionCreated });
            Write(Path.Combine(directory, "state.json"), new { state = "running", runId = request.RunId, captionPid = caption.Id, captionCreated,
                targetPid = target?.Id, sourceKind = request.PipeName is not null ? "browser-tab" : request.MicrophoneId is null ? "application" : "microphone",
                defaults = EndpointReader.Snapshot(), before, during });
            while (!parent.HasExited && target?.HasExited != true && !caption.HasExited && !relay.HasExited &&
                   !File.Exists(Path.Combine(directory, "stop.signal")))
            {
                if (EndpointReader.Snapshot().Take(2).Any(id => id != request.PhysicalId))
                    throw new InvalidOperationException("输出设备已更改，应用捕获已停止，请重新开始。");
                Thread.Sleep(250);
            }
            if (relay.HasExited && relay.ExitCode != 0) throw new InvalidOperationException("声音捕获中断：" + relayErrors.GetAwaiter().GetResult());
        }
        finally
        {
            var parentExitedAtCleanupEntry = parent.HasExited;
            var targetExitedAtCleanupEntry = target?.HasExited;
            var captionExitedAtCleanupEntry = caption.HasExited;
            var helperExitedAtCleanupEntry = relay?.HasExited;
            var helperExitCodeAtCleanupEntry = helperExitedAtCleanupEntry == true ? relay!.ExitCode : (int?)null;
            var stopSignalAtCleanupEntry = File.Exists(Path.Combine(directory, "stop.signal"));
            Trace(directory, request.RunId, "pre-cleanup-exit-conditions", new
            {
                parentExited = parentExitedAtCleanupEntry,
                targetExited = targetExitedAtCleanupEntry,
                captionExited = captionExitedAtCleanupEntry,
                helperExited = helperExitedAtCleanupEntry,
                helperExitCode = helperExitCodeAtCleanupEntry,
                stopSignalExists = stopSignalAtCleanupEntry
            });
            Trace(directory, request.RunId, "stop-begin", new { captionPid = caption.Id, captionCreated, stopRequested = File.Exists(Path.Combine(directory, "stop.signal")) });
            try
            {
                if (relay is not null)
                {
                    try
                    {
                        if (!relay.HasExited) { relay.StandardInput.WriteLine("stop"); relay.StandardInput.Flush(); }
                        if (!relay.WaitForExit(4000))
                        {
                            relay.Kill();
                            if (!relay.WaitForExit(3000)) throw new InvalidOperationException("声音捕获 helper 未在停止后退出。");
                        }
                    }
                    finally
                    {
                        try { SaveRelayDiagnostics(directory, relay, relayErrors, request.RunId); }
                        finally { relay.Dispose(); }
                    }
                }
            }
            finally
            {
                // A broken helper pipe or diagnostic write must never skip restore.
                if (journalWritten) Restore(pending);
                else if (!caption.HasExited)
                {
                    caption.Kill();
                    if (!caption.WaitForExit(3000)) throw new InvalidOperationException($"启动失败后字幕实例 PID {caption.Id} 仍未退出。");
                }
                if (!caption.HasExited)
                    throw new InvalidOperationException($"未能确认本次字幕实例 PID {caption.Id} 已退出。");
                Trace(directory, request.RunId, "caption-exit-confirmed", new { captionPid = caption.Id, captionCreated, exited = caption.HasExited, restored = !File.Exists(pending) });
                Write(Path.Combine(directory, "state.json"), new { state = "stopped", runId = request.RunId, captionPid = caption.Id, captionCreated, captionExitConfirmed = caption.HasExited, restored = !File.Exists(pending) });
            }
        }
        return 0;
    }
    static int Main(string[] args)
    {
        string? directory = null;
        try
        {
            if (args.Length != 2 || args[0] is not ("run" or "recover")) throw new ArgumentException("Expected run/recover <app-data/audio-route>");
            directory = Path.GetFullPath(args[1]);
            if (Path.GetFileName(directory) != "audio-route" || Path.GetFileName(Path.GetDirectoryName(directory)) != "data")
                throw new ArgumentException("Expected local data/audio-route directory");
            Directory.CreateDirectory(directory);
            if (args[0] == "recover") { Restore(Path.Combine(directory, "pending.json")); return 0; }
            return Run(directory);
        }
        catch (Exception error)
        {
            if (directory is not null) Write(Path.Combine(directory, "error.json"), new { error = error.GetBaseException().Message });
            Console.Error.WriteLine(error); return 1;
        }
    }
}
