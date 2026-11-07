using System.Diagnostics;
using System.Text.Json;
using Microsoft.Windows.AI.Speech;

// Generate only fixed synthetic speech into a local file; never plays audio.
if (args.Contains("--make-synthetic", StringComparer.Ordinal))
{
    const string expected = "A neural network learns patterns from training data. The derivative describes how a function changes. In this experiment, only the selected application should be recognized.";
    using var synth = new Windows.Media.SpeechSynthesis.SpeechSynthesizer();
    synth.Voice = Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices
        .FirstOrDefault(v => v.Language.Equals("en-US", StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException("No accessible en-US synthesis voice. Run fixture generation outside the restricted sandbox.");
    using var speech = await synth.SynthesizeTextToStreamAsync(expected);
    using var input = speech.AsStreamForRead();
    var path = Path.Combine(AppContext.BaseDirectory, "synthetic-english.wav");
    using (var file = File.Create(path)) await input.CopyToAsync(file);
    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "synthetic-english.expected.txt"), expected);
    Console.WriteLine(JsonSerializer.Serialize(new { fixture = path, voice = synth.Voice.DisplayName, played = false, microphoneOpened = false }));
    return;
}

if (args.Contains("--fixture-check", StringComparer.Ordinal))
{
    var samples = PcmFixture.Read(Path.Combine(AppContext.BaseDirectory, "synthetic-english.wav"));
    Console.WriteLine(JsonSerializer.Serialize(new { sampleRate = 16000, channels = 1, samples = samples.Length, seconds = samples.Length / 16000.0, audioDeviceOpened = false }));
    return;
}

// Default is readiness only. --prepare requires explicit human authorization.
var prepare = args.Contains("--prepare", StringComparer.Ordinal);
var syntheticFile = args.FirstOrDefault(a => a.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
var result = new Dictionary<string, object?>
{
    ["osVersion"] = Environment.OSVersion.Version.ToString(),
    ["architecture"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
    ["mode"] = "isolated-self-contained-probe",
    ["audioDeviceOpened"] = false,
    ["modelPreparationRequested"] = prepare
};
try
{
    try { result["packageIdentity"] = Windows.ApplicationModel.Package.Current.Id.FullName; }
    catch { result["packageIdentity"] = null; }
    if (args.Contains("--inspect-ml", StringComparer.Ordinal))
    {
        var catalog = Microsoft.Windows.AI.MachineLearning.ExecutionProviderCatalog.GetDefault();
        result["mlProviders"] = catalog.FindAllProviders().Select(p => new { name = p.Name, readyState = p.ReadyState.ToString() }).ToArray();
    }
    result["defaultLocale"] = SpeechRecognitionModelFactoryOptions.DefaultLocale;
    var englishCpu = args.Contains("--english-cpu", StringComparer.Ordinal);
    result["factoryConfiguration"] = englishCpu ? "en-US, CPU" : "Default";
    var factory = englishCpu
        ? new SpeechRecognitionModelFactory(new SpeechRecognitionModelFactoryOptions("en-US", new List<Microsoft.Windows.AI.AIComputeDevice> { Microsoft.Windows.AI.AIComputeDevice.CPU }))
        : SpeechRecognitionModelFactory.Default;
    result["readyStateBefore"] = factory.GetReadyState().ToString();
    result["apiCallSucceeded"] = true;
    if (prepare && result["readyStateBefore"]?.ToString() != "Ready")
    {
        Console.Error.WriteLine("Preparing optional Microsoft model; explicitly authorized. No audio device is opened.");
        var clock = Stopwatch.StartNew();
        var preparation = factory.EnsureReadyAsync();
        preparation.Progress = (_, progress) => Console.Error.WriteLine("Model preparation progress: " + progress.Status + " " + progress.Progress);
        var prepared = await preparation;
        result["preparationSeconds"] = clock.Elapsed.TotalSeconds;
        result["preparationStatus"] = prepared.Status.ToString();
        result["preparationError"] = prepared.ExtendedError?.Message;
        result["preparationHresult"] = prepared.ExtendedError is null ? null : $"0x{prepared.ExtendedError.HResult:X8}";
        result["readyStateAfter"] = factory.GetReadyState().ToString();
    }
    if (syntheticFile is not null)
    {
        // Restrict this diagnostic to its fixed, locally synthesized fixture.
        var fixture = Path.GetFullPath(syntheticFile);
        var allowed = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "synthetic-english.wav"));
        if (!string.Equals(fixture, allowed, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only the synthetic-english.wav fixture beside this probe is allowed.");
        if (factory.GetReadyState().ToString() != "Ready")
            result["recognitionSkipped"] = "Model is not ready.";
        else
        {
            var clock = Stopwatch.StartNew();
            using var model = await factory.CreateAsync();
            result["modelLoadSeconds"] = clock.Elapsed.TotalSeconds;
            using var recognizer = new BatchRecognition(model);
            clock.Restart();
            result["recognizedText"] = await recognizer.RecognizeFromFile(fixture);
            result["recognitionSeconds"] = clock.Elapsed.TotalSeconds;
            if (args.Contains("--stream", StringComparer.Ordinal))
            {
                var samples = PcmFixture.Read(fixture);
                using var provider = new SpeechAudioProvider();
                var configuration = AudioConfiguration.ForProvider(provider);
                using var streaming = new StreamingRecognition(configuration, model);
                var updates = new System.Collections.Concurrent.ConcurrentQueue<object>();
                var streamClock = Stopwatch.StartNew();
                streaming.Recognizing += (_, e) => updates.Enqueue(new { final = false, seconds = streamClock.Elapsed.TotalSeconds, text = e.Text });
                streaming.Recognized += (_, e) => updates.Enqueue(new { final = true, seconds = streamClock.Elapsed.TotalSeconds, text = e.Text });
                await streaming.StartContinuousRecognitionAsync();
                try
                {
                    for (var offset = 0; offset < samples.Length; offset += 320)
                    {
                        provider.PushData(samples.Skip(offset).Take(320).ToArray());
                        await Task.Delay(20);
                    }
                    for (var i = 0; i < 50; i++) { provider.PushData(new ushort[320]); await Task.Delay(20); }
                    await Task.Delay(1000);
                }
                finally { await streaming.StopContinuousRecognitionAsync(); }
                result["streamingUpdates"] = updates.ToArray();
                result["streamingSeconds"] = streamClock.Elapsed.TotalSeconds;
            }
        }
    }
}
catch (Exception ex)
{
    result["errorType"] = ex.GetType().FullName;
    result["hresult"] = $"0x{ex.HResult:X8}";
    result["error"] = ex.Message;
}
Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
