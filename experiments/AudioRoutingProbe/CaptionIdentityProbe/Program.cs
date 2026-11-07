using System.Diagnostics;
using System.Text.Json;
using System.Windows.Automation;
using StudySub.Captions;

internal static class Program
{
    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--identity-self-test") return SelfTest();
        if (args.Length == 1 && args[0] == "--snapshot-serialization-self-test") return SnapshotSerializationSelfTest();
        if (args.Length != 2 || !int.TryParse(args[0], out var expectedPid) || !long.TryParse(args[1], out var expectedCreated))
        {
            Console.Error.WriteLine("Usage: CaptionIdentityProbe <expected-pid> <expected-created-filetime-utc> | --identity-self-test");
            return 2;
        }

        var result = new Dictionary<string, object?>
        {
            ["expectedPid"] = expectedPid,
            ["expectedCreatedFileTimeUtc"] = expectedCreated,
            ["alive"] = false,
            ["identityMatches"] = false,
            ["windowFound"] = false,
            ["captionTextBlockFound"] = false,
            ["windowHandle"] = 0,
            ["error"] = null
        };
        try
        {
            using var process = Process.GetProcessById(expectedPid);
            var observedCreated = CaptionProcessIdentity.CreationTimeUtc(process);
            var alive = !process.HasExited;
            result["observedCreatedFileTimeUtc"] = observedCreated;
            result["alive"] = alive;
            result["identityMatches"] = new CaptionProcessIdentity(expectedPid, expectedCreated, "probe")
                .Matches(process.Id, observedCreated, alive);
            if (!((bool)result["identityMatches"]!))
                result["error"] = "PID now belongs to a different process creation time.";
            else
            {
                var condition = new AndCondition(
                    new PropertyCondition(AutomationElement.ProcessIdProperty, expectedPid),
                    new PropertyCondition(AutomationElement.ClassNameProperty, "LiveCaptionsDesktopWindow"));
                var window = AutomationElement.RootElement.FindFirst(TreeScope.Children, condition);
                result["windowFound"] = window is not null;
                if (window is not null)
                {
                    result["windowHandle"] = window.Current.NativeWindowHandle;
                    var text = window.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.AutomationIdProperty, "CaptionsTextBlock"));
                    result["captionTextBlockFound"] = text is not null;
                    result["captionTextNodeHasContent"] = !string.IsNullOrWhiteSpace(text?.Current.Name);
                    result["windowUiEvidence"] = ReadWindowUiEvidence(window, expectedPid);
                }
            }
        }
        catch (ArgumentException)
        {
            result["error"] = "The exact PID has exited.";
        }
        catch (Exception error)
        {
            result["error"] = error.GetType().Name + ": " + error.Message;
        }
        Console.WriteLine(JsonSerializer.Serialize(result));
        return 0;
    }

    static int SelfTest()
    {
        var identity = new CaptionProcessIdentity(42, 100, "test-run");
        var cases = new[]
        {
        (
            Name: "same PID and creation time while alive",
            Pass: identity.Matches(42, 100, true),
            Expected: true
        ),
        (
            Name: "different PID",
            Pass: identity.Matches(43, 100, true),
            Expected: false
        ),
        (
            Name: "reused PID with different creation time",
            Pass: identity.Matches(42, 101, true),
            Expected: false
        ),
        (
            Name: "process already exited",
            Pass: identity.Matches(42, 100, false),
            Expected: false
        )};
        foreach (var item in cases)
        {
            if (item.Pass != item.Expected)
            {
                Console.Error.WriteLine("FAIL: " + item.Name);
                return 1;
            }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { passed = cases.Length, pidReuseRejected = true, exitedProcessRejected = true }));
        return 0;
    }

    static int SnapshotSerializationSelfTest()
    {
        var serialized = JsonSerializer.Serialize(new
        {
            running = false,
            paused = false,
            routeRunId = "00112233445566778899aabbccddeeff",
            routeCaptionPid = 42,
            routeCaptionCreated = 100L,
            bridgeBoundPid = 42,
            bridgeBoundCreated = 100L,
            bridgeWindowHandle = (long)0x1234,
            bridgeCaptionTextBlockFound = false
        });
        using var parsed = JsonDocument.Parse(serialized);
        if (parsed.RootElement.GetProperty("bridgeWindowHandle").ValueKind != System.Text.Json.JsonValueKind.Number)
        {
            Console.Error.WriteLine("FAIL: bridgeWindowHandle must serialize as a JSON number.");
            return 1;
        }
        Console.WriteLine(JsonSerializer.Serialize(new { passed = true, bridgeWindowHandleJsonKind = "Number" }));
        return 0;
    }

    static object ReadWindowUiEvidence(AutomationElement exactWindow, int expectedPid)
    {
        // Descend only from the process-verified LiveCaptionsDesktopWindow. Never
        // search RootElement again and never retain the CaptionsTextBlock text.
        var languageLabels = new List<string>();
        var readinessLabels = new List<string>();
        var errors = new List<string>();
        var queue = new Queue<AutomationElement>();
        var walker = TreeWalker.ControlViewWalker;
        var elapsed = Stopwatch.StartNew();
        queue.Enqueue(exactWindow);
        const int maxNodes = 128;
        const int maxElapsedMs = 750;
        var visited = 0;
        var truncated = false;
        while (queue.Count > 0)
        {
            if (visited >= maxNodes || elapsed.ElapsedMilliseconds >= maxElapsedMs) { truncated = true; break; }
            var parent = queue.Dequeue();
            AutomationElement? child;
            if (elapsed.ElapsedMilliseconds >= maxElapsedMs) { truncated = true; break; }
            try { child = walker.GetFirstChild(parent); }
            catch (ElementNotAvailableException) { continue; }
            catch (Exception error) { errors.Add(error.GetType().Name); continue; }
            while (child is not null)
            {
                if (visited >= maxNodes || elapsed.ElapsedMilliseconds >= maxElapsedMs) { truncated = true; break; }
                visited++;
                try
                {
                    var current = child.Current;
                    if (current.ProcessId == expectedPid)
                    {
                        var automationId = current.AutomationId ?? string.Empty;
                        var name = current.Name ?? string.Empty;
                        if (!string.Equals(automationId, "CaptionsTextBlock", StringComparison.Ordinal))
                        {
                            var folded = name.ToLowerInvariant();
                            var languageToken = LanguageToken(folded);
                            if (languageToken is not null && languageLabels.Count < 8)
                                languageLabels.Add(languageToken + ": " + Truncate(name, 80));
                            var readinessToken = ReadinessToken(folded);
                            if (readinessToken is not null && readinessLabels.Count < 8)
                                readinessLabels.Add(readinessToken + ": " + Truncate(name, 80));
                        }
                        queue.Enqueue(child);
                    }
                    child = walker.GetNextSibling(child);
                }
                catch (ElementNotAvailableException) { child = null; }
                catch (Exception error)
                {
                    errors.Add(error.GetType().Name);
                    try { child = walker.GetNextSibling(child); }
                    catch (Exception siblingError)
                    {
                        errors.Add(siblingError.GetType().Name);
                        child = null;
                    }
                }
            }
        }
        return new
        {
            scope = "descendants-of-exact-pid-caption-window-only",
            visitedNodeCount = visited,
            elapsedMs = elapsed.ElapsedMilliseconds,
            truncatedByObservationBound = truncated,
            languageObservation = languageLabels.Count > 0 ? "candidate-labels-observed" : "unknown",
            languageLabelCandidates = languageLabels,
            readinessLabelCandidates = readinessLabels,
            engineReadiness = "unknown",
            errors = errors.Distinct(StringComparer.Ordinal).Take(4).ToArray(),
            interpretation = "UIA labels are observations only; absence or presence does not prove recognition-engine readiness."
        };
    }

    static string? LanguageToken(string name)
    {
        if (name.Contains("english") || name.Contains("英语")) return "english-label";
        if (name.Contains("japanese") || name.Contains("日本語") || name.Contains("日语")) return "japanese-label";
        if (name.Contains("chinese") || name.Contains("中文") || name.Contains("汉语")) return "chinese-label";
        if (name.Contains("spanish") || name.Contains("español")) return "spanish-label";
        if (name.Contains("french") || name.Contains("français")) return "french-label";
        if (name.Contains("german") || name.Contains("deutsch")) return "german-label";
        if (name.Contains("korean") || name.Contains("한국어")) return "korean-label";
        return null;
    }

    static string? ReadinessToken(string name)
    {
        if (name.Contains("ready") || name.Contains("就绪")) return "ready-word-candidate";
        if (name.Contains("listening") || name.Contains("正在听")) return "listening-word-candidate";
        if (name.Contains("download") || name.Contains("下载")) return "download-word-candidate";
        if (name.Contains("microphone") || name.Contains("麦克风")) return "microphone-word-candidate";
        return null;
    }

    static string Truncate(string? value, int limit)
    {
        value ??= string.Empty;
        return value.Length <= limit ? value : value[..limit];
    }
}
