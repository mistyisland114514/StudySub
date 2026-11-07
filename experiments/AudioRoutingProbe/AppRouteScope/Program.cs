// Interop ABI facts checked against EarTrumpet's 21H2 declaration (see ../APP_ROUTE_TEST.md).
// This experiment exposes no global preference-reset or system-default setter.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using StudySub.AudioProbe;

internal static class Program
{
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct WaveFormat
    {
        public ushort format, channels;
        public uint rate, bytesPerSecond;
        public ushort blockAlign, bits, extra;
    }
    [DllImport("winmm.dll")]
    static extern uint waveOutOpen(out IntPtr output, uint device, ref WaveFormat format,
        IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] static extern uint waveOutClose(IntPtr output);
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    static void Save(string path, object data) => File.WriteAllText(path, JsonSerializer.Serialize(data, Json));
    static Process Worker(string executable)
    {
        var start = new ProcessStartInfo(executable) { RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("hold");
        var worker = Process.Start(start) ?? throw new InvalidOperationException("Worker creation failed");
        try
        {
            var ready = worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if (ready != "READY " + worker.Id) throw new InvalidOperationException("Worker readiness mismatch");
            if (!string.Equals(worker.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Owned image path mismatch");
            return worker;
        }
        catch { if (!worker.HasExited) worker.Kill(); worker.Dispose(); throw; }
    }
    static void Close(Process worker)
    {
        if (!worker.HasExited)
        {
            worker.StandardInput.WriteLine("quit"); worker.StandardInput.Flush();
            if (!worker.WaitForExit(3000)) { worker.Kill(); worker.WaitForExit(3000); }
        }
        worker.Dispose();
    }
    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "hold")
            {
                // Register a real render session but never submit audio buffers.
                var format = new WaveFormat { format = 1, channels = 1, rate = 16000,
                    bytesPerSecond = 32000, blockAlign = 2, bits = 16 };
                uint status = waveOutOpen(out var output, uint.MaxValue, ref format, IntPtr.Zero, IntPtr.Zero, 0);
                if (status != 0) throw new InvalidOperationException("Silent output initialization failed: " + status);
                try
                {
                    Console.WriteLine("READY " + Environment.ProcessId);
                    Console.Out.Flush();
                    Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90)).GetAwaiter().GetResult();
                }
                finally { waveOutClose(output); }
                return 0;
            }
            if (args.Length == 1 && args[0] == "inspect")
            {
                using var policy = new AppPolicy();
                Console.WriteLine(JsonSerializer.Serialize(new { defaults = EndpointRetentionGuard.Snapshot(),
                    ownPreferences = policy.Snapshot((uint)Environment.ProcessId), audioOpened = false }, Json));
                return 0;
            }
            if (args.Length == 4 && args[0] == "caption")
                return CaptionAppRoute.Run(args[1], args[2], args[3]);
            if (args.Length != 4 || args[0] != "scope")
                throw new ArgumentException("Use inspect, or scope <physical-id> <cable-id> <NEW-build-directory>");
            var physical = args[1]; var cable = AppPolicy.DevicePath(args[2]);
            _ = AppPolicy.DevicePath(physical);
            var directory = Path.GetFullPath(args[3]);
            // Executable is built directly in build/audio-routing/app-route-bin.
            var allowed = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")) + Path.DirectorySeparatorChar;
            if (!directory.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) || Directory.Exists(directory))
                throw new ArgumentException("Require a new isolated directory under build/audio-routing");
            var defaults = EndpointRetentionGuard.Snapshot();
            if (defaults.Any(id => id != physical)) throw new InvalidOperationException("All defaults must be expected speakers");
            Directory.CreateDirectory(directory);
            foreach (var copy in new[] { "a", "b" })
            {
                var destination = Directory.CreateDirectory(Path.Combine(directory, copy)).FullName;
                foreach (var source in Directory.GetFiles(AppContext.BaseDirectory))
                    File.Copy(source, Path.Combine(destination, Path.GetFileName(source)), false);
            }
            using var policy2 = new AppPolicy();
            var workers = new List<Process>();
            string?[][]? before = null;
            string?[][]? during = null;
            string?[][]? after = null;
            Exception? problem = null;
            try
            {
                var imageA = Path.Combine(directory, "a", "StudySub.RouteScope.exe");
                workers.Add(Worker(imageA)); workers.Add(Worker(imageA));
                workers.Add(Worker(Path.Combine(directory, "b", "StudySub.RouteScope.exe")));
                before = workers.Select(p => policy2.Snapshot((uint)p.Id)).ToArray();
                Save(Path.Combine(directory, "before.json"), new { defaults, before, pids = workers.Select(p => p.Id) });
                if (before.SelectMany(row => row).Any(id => !string.IsNullOrEmpty(id)))
                    throw new InvalidOperationException("Unexpected existing preference in fresh image; stop");
                policy2.Set(workers[0], 1, cable);
                during = workers.Select(p => policy2.Snapshot((uint)p.Id)).ToArray();
                Save(Path.Combine(directory, "during.json"), new { during });
            }
            catch (Exception error) { problem = error; }
            finally
            {
                if (before is not null)
                {
                    for (int index = 0; index < workers.Count; index++)
                        for (int role = 0; role < 3; role++)
                            try
                            {
                                var current = policy2.Get((uint)workers[index].Id, role);
                                if (current == cable && current != before[index][role])
                                    policy2.Set(workers[index], role, before[index][role]);
                            }
                            catch (Exception error) { problem ??= error; }
                    try
                    {
                        after = workers.Select(p => policy2.Snapshot((uint)p.Id)).ToArray();
                        if (!JsonSerializer.Serialize(before).Equals(JsonSerializer.Serialize(after)))
                            throw new InvalidOperationException("App preference restoration mismatch");
                    }
                    catch (Exception error) { problem ??= error; }
                }
                var finalDefaults = EndpointRetentionGuard.Snapshot();
                if (!defaults.SequenceEqual(finalDefaults)) problem ??= new InvalidOperationException("Default roles changed externally");
                try { Save(Path.Combine(directory, "result.json"), new { before, during, after, defaults, finalDefaults,
                    restorationVerified = before is not null && after is not null &&
                        JsonSerializer.Serialize(before) == JsonSerializer.Serialize(after),
                    defaultRolesUnchanged = defaults.SequenceEqual(finalDefaults),
                    sameImageSiblingAffected = during is null ? (bool?)null : during[1][1] == cable,
                    distinctImageAffected = during is null ? (bool?)null : during[2][1] == cable,
                    outputSessionOpenedWithoutBuffers = true, audioSubmitted = false,
                    microphoneOpened = false, error = problem?.ToString() }); }
                finally { foreach (var worker in workers) Close(worker); }
            }
            Console.WriteLine("Result: " + Path.Combine(directory, "result.json"));
            if (problem is not null) throw new InvalidOperationException("Scope experiment failed; inspect result", problem);
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
