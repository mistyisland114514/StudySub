using StudySub.AudioProbe;

var checks = 0;
void True(bool value, string message)
{
    checks++;
    if (!value) throw new InvalidOperationException(message);
}
void Throws(string expected, Action action, string message)
{
    checks++;
    try { action(); }
    catch (InvalidDataException error) when (error.Message.Contains(expected, StringComparison.Ordinal)) { return; }
    throw new InvalidOperationException(message);
}

var productionPipe = RenderPreparationPolicy.Resolve(true, false, null, null);
True(productionPipe.Mode == "initialize-render" && productionPipe.HelperArguments.SequenceEqual(new[] { "--initialize-render" }),
    "production pipe enables render initialization without synthetic trace");
var nonPipe = RenderPreparationPolicy.Resolve(false, false, null, null);
True(nonPipe.Mode is null && nonPipe.HelperArguments.Count == 0, "application and microphone routes stay unchanged");
var prime = RenderPreparationPolicy.Resolve(true, true, "prime-render", null);
True(prime.HelperArguments.SequenceEqual(new[] { "--prime-render" }), "synthetic prime experiment preserves explicit helper flag");
var delay = RenderPreparationPolicy.Resolve(true, true, "delay-only", "31");
True(delay.DelayMs == 31 && delay.HelperArguments.SequenceEqual(new[] { "--delay-only-ms", "31" }),
    "synthetic delay experiment preserves explicit delay value");
Throws("require STUDYSUB_AUDIO_TRACE=synthetic", () => RenderPreparationPolicy.Resolve(true, false, "prime-render", null),
    "experiments cannot silently fall back to production initialization");
Throws("only for the tab pipe", () => RenderPreparationPolicy.Resolve(false, true, "prime-render", null),
    "experiments are pipe-only");
Throws("Unsupported STUDYSUB_AUDIO_RENDER_EXPERIMENT", () => RenderPreparationPolicy.Resolve(true, true, "unknown", null),
    "unknown experiment is rejected");
Throws("0..2000", () => RenderPreparationPolicy.Resolve(true, true, "delay-only", "2001"),
    "invalid delay is rejected");
Throws("mutually exclusive", () => RenderPreparationPolicy.Resolve(true, true, "prime-render", "31"),
    "prime and delay cannot be combined");
Throws("requires the delay-only experiment", () => RenderPreparationPolicy.Resolve(true, false, null, "31"),
    "orphan delay cannot silently select production initialization");

Console.WriteLine($"Render preparation policy checks passed: {checks}");
