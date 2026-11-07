namespace StudySub.AudioProbe;

internal sealed record RenderPreparationSelection(string? Mode, int? DelayMs, IReadOnlyList<string> HelperArguments);

internal static class RenderPreparationPolicy
{
    internal static RenderPreparationSelection Resolve(bool isPipe, bool syntheticTrace, string? mode, string? delayRaw)
    {
        if (!string.IsNullOrEmpty(mode))
        {
            if (!isPipe)
                throw new InvalidDataException("Render experiments are supported only for the tab pipe source.");
            if (!syntheticTrace)
                throw new InvalidDataException("Render experiments require STUDYSUB_AUDIO_TRACE=synthetic.");
            if (mode == "prime-render")
            {
                if (!string.IsNullOrEmpty(delayRaw))
                    throw new InvalidDataException("prime-render and delay-only are mutually exclusive.");
                return new("prime-render", null, new[] { "--prime-render" });
            }
            if (mode == "delay-only")
            {
                if (!int.TryParse(delayRaw, out var delayMs) || delayMs is < 0 or > 2000)
                    throw new InvalidDataException("STUDYSUB_AUDIO_RENDER_DELAY_MS must be 0..2000 for the delay-only experiment.");
                return new("delay-only", delayMs,
                    new[] { "--delay-only-ms", delayMs.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            }
            throw new InvalidDataException("Unsupported STUDYSUB_AUDIO_RENDER_EXPERIMENT mode.");
        }

        if (!string.IsNullOrEmpty(delayRaw))
            throw new InvalidDataException("STUDYSUB_AUDIO_RENDER_DELAY_MS requires the delay-only experiment mode.");

        return isPipe
            ? new("initialize-render", null, new[] { "--initialize-render" })
            : new(null, null, Array.Empty<string>());
    }
}
