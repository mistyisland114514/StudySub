using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace StudySub.Captions;

internal static class CaptionStartupTrace
{
    internal static bool Enabled => Environment.GetEnvironmentVariable("STUDYSUB_AUDIO_TRACE") == "synthetic";

    internal static void Write(string eventName, object details)
    {
        if (!Enabled) return;
        var directory = Environment.GetEnvironmentVariable("STUDYSUB_AUDIO_TRACE_DIR");
        if (string.IsNullOrWhiteSpace(directory)) return;
        try
        {
            Directory.CreateDirectory(directory);
            var line = JsonSerializer.Serialize(new
            {
                timestampUtc = DateTimeOffset.UtcNow,
                component = "captions-startup",
                eventName,
                processId = Environment.ProcessId,
                details
            });
            File.AppendAllText(Path.Combine(directory, $"startup-{Environment.ProcessId}.jsonl"), line + Environment.NewLine);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Debug.WriteLine("Optional synthetic startup trace could not be written: " + error.GetType().Name); }
    }
}
