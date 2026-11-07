using System.IO;

namespace StudySub.Captions;

internal sealed record CaptionProcessIdentity(int ProcessId, long CreatedFileTimeUtc, string RunId)
{
    internal bool Matches(int processId, long createdFileTimeUtc, bool alive) =>
        alive && ProcessId == processId && CreatedFileTimeUtc == createdFileTimeUtc;

    internal static long CreationTimeUtc(System.Diagnostics.Process process) =>
        process.StartTime.ToUniversalTime().ToFileTimeUtc();
}

internal static class CaptionRunTrace
{
    internal static bool Enabled => Environment.GetEnvironmentVariable("STUDYSUB_AUDIO_TRACE") == "synthetic";

    internal static void Write(string directory, string runId, string component, string eventName, object details)
    {
        if (!Enabled) return;
        if (!Guid.TryParseExact(runId, "N", out _)) throw new InvalidDataException("Invalid diagnostic run ID.");
        var configured = Environment.GetEnvironmentVariable("STUDYSUB_AUDIO_TRACE_DIR");
        var targetDirectory = string.IsNullOrWhiteSpace(configured) ? directory : configured;
        try
        {
            Directory.CreateDirectory(targetDirectory);
            var line = System.Text.Json.JsonSerializer.Serialize(new
            {
                timestampUtc = DateTimeOffset.UtcNow,
                runId,
                component,
                eventName,
                details
            });
            File.AppendAllText(Path.Combine(targetDirectory, runId + "-" + component + ".jsonl"), line + Environment.NewLine);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine("Optional synthetic audio trace could not be written: " + error.Message); }
    }
}
