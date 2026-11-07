using System.Diagnostics;
using System.Text.Json;
using StudySub.AudioProbe;

internal static class CaptionAppRoute
{
    // Invoke only after the user has paused other audio and closed captions.
    // No default endpoint is changed. No global app preference reset exists here.
    public static int Run(string physical, string cableId, string directory)
    {
        var cable = AppPolicy.DevicePath(cableId);
        _ = AppPolicy.DevicePath(physical);
        directory = Path.GetFullPath(directory);
        var allowed = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")) + Path.DirectorySeparatorChar;
        if (!directory.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) || Directory.Exists(directory))
            throw new ArgumentException("Require new directory under build/audio-routing");
        var defaults = EndpointRetentionGuard.Snapshot();
        if (defaults.Any(id => id != physical)) throw new InvalidOperationException("Default speakers differ; stop");
        if (Process.GetProcessesByName("LiveCaptions").Length != 0)
            throw new InvalidOperationException("Existing captions found; do not attach or replace");
        Directory.CreateDirectory(directory);
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "LiveCaptions.exe");
        using var policy = new AppPolicy();
        using var caption = Process.Start(new ProcessStartInfo(expected) { UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Normal }) ?? throw new InvalidOperationException("Caption launch failed");
        string?[]? before = null, during = null, after = null;
        Exception? problem = null;
        bool restored = false, closed = false;
        bool identityVerified = false;
        void Save(string name, object value) => File.WriteAllText(Path.Combine(directory, name),
            JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
        try
        {
            if (caption.HasExited || !string.Equals(caption.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Fresh owned caption identity mismatch");
            identityVerified = true;
            Save("state.json", new { state = "waiting-for-English-US-readiness", captionPid = caption.Id,
                defaults, defaultEndpointChanged = false, microphoneRequested = false });
            Console.WriteLine("CAPTION_STARTED: confirm English US readiness, then create ready.signal; bound 180s.");
            var deadline = Environment.TickCount64 + 180000;
            while (!File.Exists(Path.Combine(directory, "ready.signal")))
            {
                if (caption.HasExited || Environment.TickCount64 > deadline || File.Exists(Path.Combine(directory, "cancel.signal")))
                    throw new InvalidOperationException("Caption readiness cancelled/expired");
                Thread.Sleep(200);
            }
            before = policy.Snapshot((uint)caption.Id);
            Save("before.json", new { before, defaults, captionPid = caption.Id, captionStart = caption.StartTime });
            policy.Set(caption, 0, cable); policy.Set(caption, 1, cable);
            during = policy.Snapshot((uint)caption.Id);
            if (during[0] != cable || during[1] != cable) throw new InvalidOperationException("App preference readback mismatch");
            Save("state.json", new { state = "app-route-applied-awaiting-bounded-test", before, during,
                captionPid = caption.Id, defaultEndpointChanged = false });
            Console.WriteLine("APP_ROUTE_APPLIED: run bounded synthetic test, then create done.signal; bound 90s.");
            deadline = Environment.TickCount64 + 90000;
            while (!File.Exists(Path.Combine(directory, "done.signal")))
            {
                if (caption.HasExited || Environment.TickCount64 > deadline || File.Exists(Path.Combine(directory, "cancel.signal")))
                    throw new InvalidOperationException("Audio test cancelled/expired");
                if (!defaults.SequenceEqual(EndpointRetentionGuard.Snapshot()))
                    throw new InvalidOperationException("System output changed externally; stop");
                Thread.Sleep(200);
            }
        }
        catch (Exception error) { problem = error; }
        finally
        {
            if (before is not null)
            {
                for (int role = 0; role < 3; role++)
                    try
                    {
                        var current = policy.Get((uint)caption.Id, role);
                        if (current == cable && current != before[role]) policy.Set(caption, role, before[role]);
                    }
                    catch (Exception error) { problem ??= error; }
                try
                {
                    after = policy.Snapshot((uint)caption.Id);
                    restored = before.SequenceEqual(after);
                    if (!restored) throw new InvalidOperationException("App restoration mismatch; retain PID for repair");
                }
                catch (Exception error) { problem ??= error; }
            }
            // Keep the verified process available for repair if settings were not restored.
            if (identityVerified && (before is null || restored) && !caption.HasExited)
            {
                caption.Kill(); closed = caption.WaitForExit(3000);
            }
            var finalDefaults = EndpointRetentionGuard.Snapshot();
            Save("result.json", new { before, during, after, defaults, finalDefaults, restorationVerified = restored,
                defaultRolesUnchanged = defaults.SequenceEqual(finalDefaults), captionPid = caption.Id,
                ownedCaptionClosed = closed, microphoneRequested = false, pcmPersisted = false,
                recognitionVerified = false, error = problem?.ToString() });
        }
        Console.WriteLine("CAPTION_TEST_FINISHED: " + Path.Combine(directory, "result.json"));
        if (problem is not null) throw new InvalidOperationException("Caption app-route experiment incomplete", problem);
        return 0;
    }
}
