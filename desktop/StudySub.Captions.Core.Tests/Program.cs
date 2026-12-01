using StudySub.Captions.Core;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

if (args.Length == 1 && args[0] == "--journal")
{
    var dir = Path.Combine(Path.GetTempPath(), "StudySub-journal-probe-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var idle = new CaptionIdleTimer();
        idle.Start(TimeSpan.Zero);
        if (idle.IsExpired(TimeSpan.FromMinutes(8), 0, false) || idle.IsExpired(TimeSpan.FromMinutes(8), 8, true) ||
            idle.IsExpired(TimeSpan.FromMinutes(7), 8, false) || !idle.IsExpired(TimeSpan.FromMinutes(8), 8, false))
            throw new InvalidOperationException("Caption idle stop must honor disabled, paused and configured boundaries.");
        idle.ObserveNewText(TimeSpan.FromMinutes(7));
        if (idle.IsExpired(TimeSpan.FromMinutes(8), 8, false)) throw new InvalidOperationException("New captions did not reset idle time.");
        idle.Resume(TimeSpan.FromMinutes(100));
        if (idle.IsExpired(TimeSpan.FromMinutes(107), 8, false) || !idle.IsExpired(TimeSpan.FromMinutes(108), 8, false))
            throw new InvalidOperationException("Resuming did not restart idle time.");
        var probeStore = new SessionStore(dir);
        var probeSession = new CaptionSession { Title = "Synthetic" };
        probeStore.BeginLive(probeSession);
        probeSession.Reconcile("First sentence. Second sentence.");
        probeSession.Records[0].TranslationOriginal = "第一句。";
        probeSession.Records[0].TranslationSource = probeSession.Records[0].SourceText;
        probeStore.Save(probeSession);
        probeSession.Reconcile("First sentence. Revised ending.");
        probeStore.Save(probeSession);
        var reader = new SessionStore(dir);
        var recovered = reader.Load().Single();
        if (recovered.FullSource != probeSession.FullSource || recovered.Records.Count != 2 || recovered.Records[0].TranslationText != "第一句。" || recovered.Records[1].SourceText != "Revised ending.")
            throw new InvalidOperationException("Live journal did not recover revised text and translation.");
        var blocked = false;
        try { reader.Save(recovered); } catch (IOException) { blocked = true; }
        if (!blocked) throw new InvalidOperationException("Another history window could overwrite an active session.");
        var copy = Path.Combine(dir, "recovery"); Directory.CreateDirectory(copy);
        var basePath = probeStore.FilePath(probeSession);
        File.Copy(basePath, Path.Combine(copy, Path.GetFileName(basePath)));
        var journalCopy = Path.Combine(copy, Path.GetFileName(basePath) + ".journal");
        File.Copy(basePath + ".journal", journalCopy);
        File.AppendAllText(journalCopy, "{partial");
        var interrupted = new SessionStore(copy).Load().Single();
        if (interrupted.FullSource != probeSession.FullSource || interrupted.Records.Count != 2)
            throw new InvalidOperationException("Incomplete trailing transaction damaged committed history.");
        probeSession.EndedAt = DateTimeOffset.Now;
        probeStore.CompleteLive(probeSession);
        if (File.Exists(basePath + ".journal") || new SessionStore(dir).Load().Single().FullSource != probeSession.FullSource)
            throw new InvalidOperationException("Final compaction did not preserve complete history.");
        blocked = false;
        try { reader.Save(recovered); } catch (IOException) { blocked = true; }
        if (!blocked) throw new InvalidOperationException("A stale history window could overwrite the completed session.");
        var editorOne = new SessionStore(dir).Load().Single();
        var editorTwo = new SessionStore(dir).Load().Single();
        editorOne.Title = "Edited by one"; reader.Save(editorOne);
        editorTwo.Title = "Edited by two"; blocked = false;
        try { reader.Save(editorTwo); } catch (IOException) { blocked = true; }
        if (!blocked || new SessionStore(dir).Load().Single().Title != "Edited by one")
            throw new InvalidOperationException("Concurrent history edits silently overwrote each other.");
        reader.Archive(editorOne);
        var journalRestored = reader.RestoreLatest();
        if (journalRestored.FullSource != probeSession.FullSource || journalRestored.Records.Count != 2)
            throw new InvalidOperationException("Archive and restore lost session contents.");
        var destination = Path.Combine(dir, "destination");
        var destinationStore = new SessionStore(destination);
        if (reader.CopyTo(destinationStore) != 1 || destinationStore.Load().Single().FullSource != probeSession.FullSource)
            throw new InvalidOperationException("History directory copy lost recovered session contents.");
        var corruptDir = Path.Combine(dir, "corrupt"); Directory.CreateDirectory(corruptDir);
        File.Copy(basePath, Path.Combine(corruptDir, Path.GetFileName(basePath)));
        File.WriteAllText(Path.Combine(corruptDir, Path.GetFileName(basePath) + ".journal"), "{bad committed transaction}\n");
        var warnings = new List<string>();
        if (new SessionStore(corruptDir).Load(warnings.Add).Any() || warnings.Count != 1)
            throw new InvalidOperationException("Damaged committed history was exposed as complete.");
        Console.WriteLine("Journal recovery, revision, lock and compaction checks passed.");
    }
    finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    return;
}

if (args.Length == 1 && args[0] == "--session-coordinator")
{
    static void CoordinatorCheck(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    var ledger = new SessionCoordinatorLedger(new string('a', 32));
    var snapshot = ledger.Snapshot;
    var first = Guid.NewGuid().ToString("N");
    CoordinatorCheck(ledger.TryBegin(snapshot.Generation, first, "browser-tab", "合成测试页", out snapshot) &&
        snapshot.State == SessionCoordinatorStates.Starting && snapshot.Revision == 1, "first session enters starting");
    CoordinatorCheck(!ledger.TryBegin(snapshot.Generation, Guid.NewGuid().ToString("N"), "system", "扬声器", out _),
        "a second panel cannot start another session while one owns capture");
    CoordinatorCheck(ledger.TryMarkRunning(snapshot.Generation, first, out snapshot) &&
        snapshot.State == SessionCoordinatorStates.Running && snapshot.Revision == 2, "session enters running");
    CoordinatorCheck(ledger.TryUpdateText(snapshot.Generation, first, "Synthetic source", "合成译文", "Listening", 1,
        new[] { new SessionCoordinatorCaption("Synthetic source", "合成译文") }, out snapshot) &&
        snapshot.Total == 1 && snapshot.Records.Count == 1, "shared state carries the live caption and recent record");
    var runningRevision = snapshot.Revision;
    CoordinatorCheck(ledger.TrySetPaused(snapshot.Generation, first, runningRevision, true, out snapshot) &&
        snapshot.State == SessionCoordinatorStates.Paused && snapshot.Paused && snapshot.Total == 1 && snapshot.Records.Count == 1,
        "pause changes shared session state without dropping current transcript records");
    CoordinatorCheck(ledger.TrySetPaused(snapshot.Generation, first, runningRevision, true, out var retry) &&
        retry.Revision == snapshot.Revision, "retrying an already-applied pause is idempotent");
    CoordinatorCheck(!ledger.TrySetPaused(new string('b', 32), first, snapshot.Revision, false, out _),
        "a stale runtime generation cannot change the live session");
    CoordinatorCheck(!ledger.TrySetPaused(snapshot.Generation, Guid.NewGuid().ToString("N"), snapshot.Revision, false, out _),
        "a stale session ID cannot change the live session");
    CoordinatorCheck(!ledger.TrySetPaused(snapshot.Generation, first, runningRevision, false, out _),
        "a stale state revision cannot reverse a newer pause");
    CoordinatorCheck(ledger.TrySetPaused(snapshot.Generation, first, snapshot.Revision, false, out snapshot) &&
        snapshot.State == SessionCoordinatorStates.Running && !snapshot.Paused, "resume updates the shared session");
    CoordinatorCheck(ledger.TryBeginStop(snapshot.Generation, first, out snapshot) &&
        snapshot.State == SessionCoordinatorStates.Stopping, "stop remains pending until save is confirmed");
    CoordinatorCheck(ledger.TryMarkRecoveryRequired(snapshot.Generation, first, "sound restore pending", out snapshot) &&
        snapshot.State == SessionCoordinatorStates.RecoveryRequired, "uncertain cleanup is not reported as saved");
    CoordinatorCheck(!ledger.TryBegin(snapshot.Generation, Guid.NewGuid().ToString("N"), "microphone", "麦克风", out _),
        "new capture is blocked while recovery is required");
    CoordinatorCheck(ledger.TryBeginStop(snapshot.Generation, first, out snapshot) &&
        ledger.TryMarkSaved(snapshot.Generation, first, out snapshot) && snapshot.State == SessionCoordinatorStates.Saved,
        "session becomes saved only after explicit stop/save completion");
    CoordinatorCheck(ledger.TryBegin(snapshot.Generation, Guid.NewGuid().ToString("N"), "microphone", "麦克风", out snapshot),
        "a new session can start after confirmed save");
    var request = new SessionCoordinatorRequest(SessionCoordinatorProtocol.CreateRequestId(), snapshot.Generation,
        "get_state", snapshot.SessionId, snapshot.Revision);
    CoordinatorCheck(SessionCoordinatorProtocol.ValidateRequest(request, snapshot.Generation) == request,
        "coordinator accepts a valid current-generation request");
    var currentProcess = System.Diagnostics.Process.GetCurrentProcess();
    var callerCreated = currentProcess.StartTime.ToUniversalTime().ToFileTimeUtc();
    var browserStartData = JsonSerializer.SerializeToElement(new
    {
        sourceKind = "browser-tab", ownerPid = currentProcess.Id, ownerCreatedFileTimeUtc = callerCreated
    });
    var browserStart = request with { Operation = "start", Data = browserStartData };
    SessionCoordinatorProtocol.ValidateBrowserPipeOwner(browserStart, currentProcess.Id, callerCreated);
    try
    {
        SessionCoordinatorProtocol.ValidateBrowserPipeOwner(browserStart, currentProcess.Id + 1, callerCreated);
        throw new InvalidOperationException("Browser pipe ownership must match the authenticated IPC client.");
    }
    catch (InvalidDataException) { }
    try
    {
        SessionCoordinatorProtocol.ValidateRequest(request with { Operation = "exec" }, snapshot.Generation);
        throw new InvalidOperationException("Arbitrary coordinator operations must be rejected.");
    }
    catch (InvalidDataException) { }
    CoordinatorCheck(SessionCoordinatorProtocol.IsValidGeneration(snapshot.Generation) &&
        !SessionCoordinatorProtocol.IsValidGeneration(snapshot.Generation.ToUpperInvariant()), "generation must be lower-case hex");
    CoordinatorCheck(SessionPanelClosePolicy.ShouldKeepRuntimeOnPanelClose(true, extensionWorker: false, explicitExit: false) &&
        SessionPanelClosePolicy.ShouldKeepRuntimeOnPanelClose(false, extensionWorker: false, explicitExit: false) &&
        !SessionPanelClosePolicy.ShouldKeepRuntimeOnPanelClose(true, extensionWorker: true, explicitExit: false) &&
        !SessionPanelClosePolicy.ShouldKeepRuntimeOnPanelClose(true, extensionWorker: false, explicitExit: true),
        "closing any desktop dashboard keeps runtime unless explicit exit");
    var expectedPath = Environment.ProcessPath ?? throw new InvalidOperationException("Test executable path is unavailable.");
    var coordinatorSecret = SessionCoordinatorProtocol.CreateSecret();
    CoordinatorCheck(coordinatorSecret.Length == 64 && coordinatorSecret.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'),
        "coordinator secret is a 32-byte lower-case hex nonce");
    var discovery = new SessionCoordinatorDiscovery(SessionCoordinatorProtocol.CurrentVersion,
        "StudySub.Session." + snapshot.Generation, Environment.ProcessId,
        System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().ToFileTimeUtc(),
        expectedPath, coordinatorSecret, snapshot.Generation,
        DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeMilliseconds());
    CoordinatorCheck(SessionCoordinatorProtocol.ValidateDiscovery(discovery, expectedPath, DateTimeOffset.UtcNow, out _),
        "current coordinator discovery validates");
    CoordinatorCheck(!SessionCoordinatorProtocol.ValidateDiscovery(discovery with { ServerExecutablePath = expectedPath + ".other" },
        expectedPath, DateTimeOffset.UtcNow, out _), "discovery from another executable path is rejected");
    await using (var frame = new MemoryStream())
    {
        await SessionCoordinatorProtocol.WriteFrameAsync(frame, request);
        frame.Position = 0;
        var decoded = await SessionCoordinatorProtocol.ReadFrameAsync<SessionCoordinatorRequest>(frame);
        CoordinatorCheck(decoded == request, "bounded coordinator request frame round-trips");
    }
    if (OperatingSystem.IsWindows())
    {
        var directory = Path.Combine(Environment.CurrentDirectory, "build", "session-coordinator-ipc-" + Guid.NewGuid().ToString("N"));
        var descriptorPath = Path.Combine(directory, "session-coordinator.json");
        var server = new SessionCoordinatorServer(descriptorPath, new[] { expectedPath },
            (call, _) => ValueTask.FromResult(new SessionCoordinatorResponse(
                call.RequestId, call.Generation, true, new SessionCoordinatorLedger(call.Generation).Snapshot)));
        try
        {
            await server.StartAsync();
            var client = new SessionCoordinatorClient(descriptorPath, expectedPath);
            var response = await client.RequestAsync("get_state");
            CoordinatorCheck(response.Ok && response.Generation == server.Generation &&
                response.Snapshot.State == SessionCoordinatorStates.Idle,
                "authenticated same-user coordinator pipe returns current state");
        }
        finally
        {
            await server.DisposeAsync();
            try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch (IOException) { }
        }
    }
    Console.WriteLine("PASS shared-session ledger: ownership, stale-session rejection, idempotent pause, recovery gate, and save-gated restart");
    return;
}

if (args.Length == 1 && args[0] == "--theme-palette")
{
    var light = UiThemeResolver.Resolve(UiThemeChoice.PureLight, true);
    var systemLight = UiThemeResolver.Resolve(UiThemeChoice.System, true);
    if (light.AppBackground != "#FFFFFF" || light.Surface != "#F8FAFF" || light.Accent != "#0067C0" ||
        light.AccentForeground != "#FFFFFF" || systemLight.Accent != light.Accent)
        throw new InvalidOperationException("Windows Blue must match the pale blue-white preview with a readable blue accent.");
    var gray = UiThemeResolver.Resolve(UiThemeChoice.GrayLight, true);
    if (gray.AppBackground != "#FFFFFF" || gray.Surface != "#FAFAFA" || gray.Accent != "#111111" ||
        UiThemeResolver.ToWireName(UiThemeChoice.PureLight) != "light-blue" ||
        !UiThemeResolver.TryParseWireName("light-gray", out var grayChoice) || grayChoice != UiThemeChoice.GrayLight)
        throw new InvalidOperationException("Black-white and blue-white themes must retain their shared wire names.");
    Console.WriteLine("PASS theme palettes: Pure Light, Windows Blue, and shared theme names");
    foreach (var oldTheme in new[] { "crimson-trial", "electric-heart" })
    {
        if (UiThemeResolver.TryParseWireName(oldTheme, out _) || UiThemeResolver.Parse(oldTheme) != UiThemeChoice.GrayLight)
            throw new InvalidOperationException("Retired ornamental theme must fall back to Pure Light.");
    }
    return;
}

if (args.Length == 1 && args[0] == "--theme-sync")
{
    var root = Path.Combine(Environment.CurrentDirectory, "build", "core-theme-sync-" + Guid.NewGuid().ToString("N"));
    try
    {
        var syncStore = new UiThemePreferenceStore(root);
        if (syncStore.Load() != UiThemeChoice.GrayLight)
            throw new InvalidOperationException("A new profile must start with the Pure Light theme.");
        var first = syncStore.Save(UiThemeChoice.PureDark);
        if (first.Revision != 1 || !syncStore.TrySave(UiThemeChoice.GrayLight, first.Revision, out var second) || second.Revision != 2 ||
            syncStore.TrySave(UiThemeChoice.NeonLime, first.Revision, out var stale) || stale.Theme != UiThemeChoice.GrayLight)
            throw new InvalidOperationException("Shared theme revision or stale-write protection failed.");
        Console.WriteLine("PASS shared theme store: revisions increment and stale writes are rejected");
        foreach (var choice in new[] { UiThemeChoice.PureLight, UiThemeChoice.VioletSignal })
        {
            var before = syncStore.LoadSnapshot();
            if (!syncStore.TrySave(choice, before.Revision, out var saved) || new UiThemePreferenceStore(root).Load() != choice ||
                syncStore.TrySave(UiThemeChoice.PureDark, before.Revision, out var rejected) || rejected.Theme != choice)
                throw new InvalidOperationException("Theme did not survive reopening or rejected-write protection.");
            Console.WriteLine($"PASS {choice}: persisted, reopened, stale update rejected");
        }
        File.WriteAllText(Path.Combine(root, "ui-preferences.json"), "{\"theme\":\"CrimsonTrial\",\"revision\":99}");
        if (new UiThemePreferenceStore(root).Load() != UiThemeChoice.GrayLight)
            throw new InvalidOperationException("Stored 0.4.5 ornament must fall back to Pure Light.");
    }
    finally { try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } }
    return;
}

if (args.Length == 1 && args[0] == "--runtime-paths")
{
    var root = Path.Combine(Environment.CurrentDirectory, "build", "core-runtime-paths-" + Guid.NewGuid().ToString("N"));
    try
    {
        var program = Path.Combine(root, "installed"); var local = Path.Combine(root, "local"); var custom = Path.Combine(root, "custom-data");
        Directory.CreateDirectory(program); File.WriteAllText(Path.Combine(program, RuntimePaths.InstalledModeMarker), "installed");
        RuntimePaths.SetConfiguredDataDirectory(program, custom, local);
        if (!string.Equals(RuntimePaths.Resolve(program, local).DataDirectory, Path.GetFullPath(custom), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Configured user data directory was not restored by RuntimePaths.");
        RuntimePaths.ClearConfiguredDataDirectory(RuntimePaths.Resolve(program, local));
        if (!string.Equals(RuntimePaths.Resolve(program, local).DataDirectory, Path.Combine(local, "StudySub", "data"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Default installed data directory did not return after clearing the pointer.");
        if (Directory.Exists(Path.Combine(local, "StudySub")))
            throw new InvalidOperationException("Empty per-install LocalAppData container should be removed with its data-location pointer.");
        Console.WriteLine("PASS runtime paths: installed app resolves and clears its per-install custom data folder");
    }
    finally { try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } }
    return;
}

if (args.Length == 3 && args[0] == "--lease-probe")
{
    if (!UserSessionLease.TryAcquire(args[1], out var childLease) || childLease is null)
    { Console.WriteLine("blocked"); return; }
    using (childLease)
    {
        Console.WriteLine("acquired");
        Thread.Sleep(int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture));
    }
    return;
}

if (args.Length == 1 && args[0] == "--uninstall-cable-identity")
{
    var manifest = CablePackageManifest.LoadPinned();
    const string infHash = "61c857be74831cc299d9be62f8d49d137f14063454fc54f859d5bc9b4b813daf";
    PnpDriverDevice Device(string inf = "oem999.inf", string hardware = "VBAudioVACWDM", string provider = "VB-Audio Software", string version = "3.3.1.7") =>
        new("ROOT\\MEDIA\\0000", "VB-Audio Virtual Cable", inf, version, provider, hardware,
            inf + ":VBAudioVACWDM,VBCableInst.NTamd64", new[] { hardware });
    var sample = """
        DEVPKEY_Device_DeviceDesc [String]:
            VB-Audio Virtual Cable
        DEVPKEY_Device_DriverVersion [String]:
            3.3.1.7
        DEVPKEY_Device_InstanceId [String]:
            ROOT\MEDIA\0000
        DEVPKEY_Device_DriverInfPath [String]:
            oem999.inf
        DEVPKEY_Device_DriverProvider [String]:
            VB-Audio Software
        DEVPKEY_Device_MatchingDeviceId [String]:
            VBAudioVACWDM
        DEVPKEY_Device_ConfigurationId [String]:
            oem999.inf:VBAudioVACWDM,VBCableInst.NTamd64
        DEVPKEY_Device_HardwareIds [String]:
            VBAudioVACWDM
            VBAudioVACWDM\Other
        """;
    var parsed = CableDriverIdentityPolicy.ParsePnputilMediaProperties(sample);
    if (parsed.Count != 1 || parsed[0].DriverInfPath != "oem999.inf" || parsed[0].HardwareIds.Count != 2)
        throw new InvalidOperationException("Reordered PnP property fixture was not parsed correctly.");
    CableDriverIdentityResult Check(IReadOnlyList<PnpDriverDevice> devices, Func<string, string>? hash = null) =>
        CableDriverIdentityPolicy.Evaluate(devices, Path.Combine(Path.GetTempPath(), "synthetic-windows", "INF"), manifest,
            hash ?? (_ => infHash));
    if (Check(parsed).State != CableDriverIdentityState.Verified || Check(new[] { Device() }).State != CableDriverIdentityState.Verified)
        throw new InvalidOperationException("Exact Pack45 identity should verify independently of OEM INF number and property order.");
    if (Check(Array.Empty<PnpDriverDevice>()).State != CableDriverIdentityState.Unavailable ||
        Check(new[] { Device(hardware: "OTHER") }).State != CableDriverIdentityState.Absent ||
        Check(new[] { Device(provider: "Other") }).State != CableDriverIdentityState.Mismatch ||
        Check(new[] { Device(version: "9.9") }).State != CableDriverIdentityState.Mismatch ||
        Check(new[] { Device(inf: "custom.inf") }).State != CableDriverIdentityState.Mismatch ||
        Check(new[] { Device() }, _ => new string('a', 64)).State != CableDriverIdentityState.Mismatch)
        throw new InvalidOperationException("Missing, absent, mismatch, or wrong-hash cases were not rejected safely.");
    var second = Device(inf: "oem1000.inf");
    if (Check(new[] { Device(), second }, path => path.EndsWith("oem999.inf", StringComparison.OrdinalIgnoreCase) ? infHash : new string('a', 64)).State != CableDriverIdentityState.Ambiguous)
        throw new InvalidOperationException("Conflicting INF hashes must be classified as ambiguous.");
    Console.WriteLine("PASS uninstall CABLE identity policy: 9 focused assertions; synthetic PnP data only");
    return;
}

if (args.Length == 1 && args[0] == "--uninstall-cable-identity-live")
{
    var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    var pnputil = Path.Combine(windows, "System32", "pnputil.exe");
    var start = new System.Diagnostics.ProcessStartInfo(pnputil, "/enum-devices /class MEDIA /properties")
    { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
    using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Could not start PnPUtil.");
    var pnpOutput = process.StandardOutput.ReadToEndAsync();
    var errors = process.StandardError.ReadToEndAsync();
    process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
    _ = errors.GetAwaiter().GetResult();
    if (process.ExitCode != 0) throw new InvalidOperationException("Read-only PnPUtil query failed.");
    var identity = CableDriverIdentityPolicy.Evaluate(CableDriverIdentityPolicy.ParsePnputilMediaProperties(pnpOutput.GetAwaiter().GetResult()),
        Path.Combine(windows, "INF"), CablePackageManifest.LoadPinned());
    Console.WriteLine($"Live read-only CABLE identity: {identity.State}; eligible={identity.CanOpenOfficialPack45}; matches={identity.Devices.Count}; {identity.Message}");
    return;
}

if (args.Length == 1 && args[0] == "--uninstall-history-policy")
{
    var root = Path.Combine(Environment.CurrentDirectory, "build", "core-uninstall-policy-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(root, "已删除"));
    try
    {
        var active = Path.Combine(root, new string('a', 32) + ".session.json");
        var deleted = Path.Combine(root, "已删除", "0638967123456789012-" + new string('b', 32) + "-" + new string('c', 32) + ".session.json");
        var unknown = Path.Combine(root, "notes.txt");
        var unknownSession = Path.Combine(root, "not-a-session.session.json");
        File.WriteAllText(active, "synthetic active session");
        File.WriteAllText(deleted, "synthetic deleted session");
        File.WriteAllText(unknown, "keep document");
        File.WriteAllText(unknownSession, "keep unknown filename");
        var scan = UninstallHistoryPolicy.Inspect(root);
        if (!scan.SafeToInspect || scan.RecognizedFiles != 2 || scan.UnrecognizedEntries != 3)
            throw new InvalidOperationException($"Exact filename inspection failed: safe={scan.SafeToInspect}, files={scan.RecognizedFiles}, unknown={scan.UnrecognizedEntries}, reason={scan.Failure}");
        if (UninstallHistoryPolicy.DeleteRecognizedFiles(Path.Combine(root, "missing")) != 0)
            throw new InvalidOperationException("Missing history must be a no-op.");
        if (UninstallHistoryPolicy.DeleteRecognizedFiles(root) != 2 || File.Exists(active) || File.Exists(deleted))
            throw new InvalidOperationException("Explicit cleanup did not delete exactly the recognized sessions.");
        if (!File.Exists(unknown) || !File.Exists(unknownSession) || !Directory.Exists(Path.Combine(root, "已删除")))
            throw new InvalidOperationException("Unknown files or history directory were removed.");
        Console.WriteLine("PASS uninstall history policy: 4 focused assertions; synthetic paths only");
    }
    finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    return;
}

if (args.Length == 1 && args[0] == "--uninstall-owned-data-policy")
{
    var root = Path.Combine(Environment.CurrentDirectory, "build", "core-uninstall-owned-" + Guid.NewGuid().ToString("N"));
    try
    {
        var config = Path.Combine(root, "config"); Directory.CreateDirectory(config);
        foreach (var name in new[] { "translation.json", "translation.json.tmp", "ui-preferences.json", "ui-preferences.json.tmp", "history-location.json", "history-location.json.tmp", "first-run-guide-dismissed", "unknown.json" })
            File.WriteAllText(Path.Combine(config, name), "synthetic");
        if (UninstallOwnedDataPolicy.DeleteOwnedConfigurationFiles(config, removeHistoryLocation: false) != 5 ||
            File.Exists(Path.Combine(config, "translation.json")) || File.Exists(Path.Combine(config, "first-run-guide-dismissed")) ||
            !File.Exists(Path.Combine(config, "history-location.json")) || !File.Exists(Path.Combine(config, "unknown.json")))
            throw new InvalidOperationException("Configuration cleanup did not preserve history location and unknown config by default.");
        if (UninstallOwnedDataPolicy.DeleteOwnedConfigurationFiles(config, removeHistoryLocation: true) != 2 ||
            File.Exists(Path.Combine(config, "history-location.json")) || !File.Exists(Path.Combine(config, "unknown.json")))
            throw new InvalidOperationException("Explicit history-choice cleanup did not remove only the owned preference files.");

        var emptyCleanupRoot = Path.Combine(root, "empty-cleanup");
        Directory.CreateDirectory(Path.Combine(emptyCleanupRoot, "config", "nested"));
        File.WriteAllText(Path.Combine(emptyCleanupRoot, "unknown.txt"), "preserve");
        var removedEmptyFolders = UninstallOwnedDataPolicy.DeleteEmptyDirectories(emptyCleanupRoot, includeRoot: true);
        if (removedEmptyFolders != 2 || !Directory.Exists(emptyCleanupRoot) || !File.Exists(Path.Combine(emptyCleanupRoot, "unknown.txt")))
            throw new InvalidOperationException($"Empty-folder cleanup removed user content or left empty owned subfolders (removed {removedEmptyFolders}, root {Directory.Exists(emptyCleanupRoot)}, unknown {File.Exists(Path.Combine(emptyCleanupRoot, "unknown.txt"))}).");
        var fullyEmptyRoot = Path.Combine(root, "fully-empty"); Directory.CreateDirectory(fullyEmptyRoot);
        if (UninstallOwnedDataPolicy.DeleteEmptyDirectories(fullyEmptyRoot, includeRoot: true) != 1 || Directory.Exists(fullyEmptyRoot))
            throw new InvalidOperationException("Empty StudySub data root was not removed.");

        var manifest = new CablePackageManifest(1, "vb-audio-cable-pack45", "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip",
            new string('a', 64), new CablePackageLimits(3, 90, 1000, 2000, 10), new CablePackageInstaller("setup.exe", new string('b', 64), "0011", "Test"),
            new[] { new CablePackageFile("setup.exe", 4, new string('c', 64)), new CablePackageFile("docs/license.txt", 5, new string('d', 64)) });
        var cacheBase = Path.Combine(root, "data", "setup-cache", manifest.PackageId);
        var owned = Path.Combine(cacheBase, Guid.NewGuid().ToString("N"));
        var unknownCache = Path.Combine(cacheBase, Guid.NewGuid().ToString("N"));
        var emptyDirectoryCache = Path.Combine(cacheBase, Guid.NewGuid().ToString("N"));
        foreach (var cache in new[] { owned, unknownCache, emptyDirectoryCache })
        {
            Directory.CreateDirectory(Path.Combine(cache, "package", "docs"));
            File.WriteAllText(Path.Combine(cache, UninstallOwnedDataPolicy.CacheMarkerName), UninstallOwnedDataPolicy.CacheMarkerContents);
            File.WriteAllText(Path.Combine(cache, "VBCABLE_Driver_Pack45.zip"), "zip");
            File.WriteAllText(Path.Combine(cache, "package", "setup.exe"), "exe!");
            File.WriteAllText(Path.Combine(cache, "package", "docs", "license.txt"), "legal");
        }
        File.WriteAllText(Path.Combine(unknownCache, "foreign.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(emptyDirectoryCache, "package", "user-folder"));
        var cleanup = UninstallOwnedDataPolicy.DeleteOwnedCableCaches(Path.Combine(root, "data"), manifest);
        if (cleanup.RemovedCacheDirectories != 1 || cleanup.PreservedUnknownOrIncompleteDirectories != 2 ||
            Directory.Exists(owned) || !File.Exists(Path.Combine(unknownCache, "foreign.txt")) || !Directory.Exists(Path.Combine(emptyDirectoryCache, "package", "user-folder")))
            throw new InvalidOperationException("Owned cache cleanup did not require the marker and exact file set.");
        Console.WriteLine("PASS uninstall owned-data policy: 3 focused assertions; config/cache fixtures only");
    }
    finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    return;
}

if (args.Length == 1 && args[0] == "--uninstall-maintenance-gate")
{
    if (UninstallMaintenanceGate.IsBlocked(false, false) || UninstallMaintenanceGate.IsBlocked(false, true) ||
        UninstallMaintenanceGate.IsBlocked(true, false) || !UninstallMaintenanceGate.IsBlocked(true, true))
        throw new InvalidOperationException("Uninstall marker must block only an installed-mode application with its marker present.");
    Console.WriteLine("PASS uninstall maintenance gate: 4 focused assertions; synthetic flags only");
    return;
}

var checks = 0;

void Equal<T>(T expected, T actual, string name)
{
    checks++;
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{name}: expected <{expected}>, got <{actual}>");
}

void True(bool value, string name)
{
    checks++;
    if (!value)
        throw new InvalidOperationException($"{name}: expected true");
}

void Sequence(string[] expected, IReadOnlyList<string> actual, string name)
{
    checks++;
    if (!expected.SequenceEqual(actual))
        throw new InvalidOperationException($"{name}: expected [{string.Join(" | ", expected)}], got [{string.Join(" | ", actual)}]");
}

void Throws<TException>(Action action, string name) where TException : Exception
{
    checks++;
    try { action(); }
    catch (TException) { return; }
    throw new InvalidOperationException($"{name}: expected {typeof(TException).Name}");
}

byte[] MakeZip(params (string Path, byte[] Bytes, bool Link)[] entries)
{
    using var memory = new MemoryStream();
    using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        foreach (var (path, bytes, link) in entries)
        {
            var entry = archive.CreateEntry(path);
            if (link) entry.ExternalAttributes = 0xA000 << 16;
            using var stream = entry.Open(); stream.Write(bytes);
        }
    return memory.ToArray();
}

var firstCaptionWait = new FirstCaptionWaitState();
firstCaptionWait.Start(TimeSpan.FromSeconds(100));
True(firstCaptionWait.Display == FirstCaptionWaitDisplay.Waiting, "new run selects connected-waiting status");
True(!firstCaptionWait.TryShowPrompt(TimeSpan.FromSeconds(114.999), true), "first-caption prompt stays quiet before fifteen seconds");
True(!firstCaptionWait.TryShowPrompt(TimeSpan.FromSeconds(115), false), "higher-priority UIA or translation status suppresses first-caption prompt");
True(firstCaptionWait.TryShowPrompt(TimeSpan.FromSeconds(115), true), "first-caption prompt appears at fifteen seconds");
True(firstCaptionWait.Display == FirstCaptionWaitDisplay.Prompt, "timeout selects the one-time guidance status");
True(!firstCaptionWait.TryShowPrompt(TimeSpan.FromSeconds(130), true), "first-caption prompt appears only once");
True(firstCaptionWait.ObserveFirstText(), "first new caption clears an already-shown prompt");
True(firstCaptionWait.Display == FirstCaptionWaitDisplay.Active, "first new caption restores normal running status");
True(firstCaptionWait.HasObservedFirstText && !firstCaptionWait.IsWaiting, "first new caption ends the waiting state");
True(!firstCaptionWait.TryShowPrompt(TimeSpan.FromSeconds(200), true), "first-caption prompt remains cleared after text");
firstCaptionWait.Start(TimeSpan.FromSeconds(300));
True(firstCaptionWait.TryShowPrompt(TimeSpan.FromSeconds(315), true), "unread-caption session can enter prompted state before pausing");
firstCaptionWait.Pause();
True(!firstCaptionWait.TryShowPrompt(TimeSpan.FromSeconds(400), true), "paused session does not trigger no-caption prompt");
firstCaptionWait.Resume(TimeSpan.FromSeconds(500));
True(firstCaptionWait.Display == FirstCaptionWaitDisplay.Waiting && !firstCaptionWait.PromptWasShown,
    "resume restores waiting status and resets the one-time prompt window");
True(!firstCaptionWait.TryShowPrompt(TimeSpan.FromSeconds(514.999), true), "resume starts a fresh fifteen-second window");
True(firstCaptionWait.TryShowPrompt(TimeSpan.FromSeconds(515), true), "resumed no-caption session can prompt after fifteen seconds");
firstCaptionWait.Start(TimeSpan.FromSeconds(600));
True(!firstCaptionWait.PromptWasShown && !firstCaptionWait.HasObservedFirstText, "new run resets prompt and first-text state");
firstCaptionWait.Reset();
True(!firstCaptionWait.IsWaiting && !firstCaptionWait.PromptWasShown, "stop resets first-caption wait state");

using (var legacyError = System.Text.Json.JsonDocument.Parse("{\"error\":\"legacy safe message\"}"))
    Equal("legacy safe message", ExtensionStartupErrorProtocol.GetMessage(legacyError.RootElement), "legacy string error protocol");
using (var structuredError = System.Text.Json.JsonDocument.Parse("{\"error\":\"safe compatibility message\",\"terminalReason\":{\"source\":\"extension-loop\",\"safeDescription\":\"structured safe message\"}}"))
    Equal("safe compatibility message", ExtensionStartupErrorProtocol.GetMessage(structuredError.RootElement), "compatibility error wins without masking");
using (var structuredOnly = System.Text.Json.JsonDocument.Parse("{\"terminalReason\":{\"safeDescription\":\"structured safe message\"}}"))
    Equal("structured safe message", ExtensionStartupErrorProtocol.GetMessage(structuredOnly.RootElement), "structured-only error protocol");
using (var malformedShape = System.Text.Json.JsonDocument.Parse("{\"error\":{\"detail\":\"not a string\"}}"))
    Equal(ExtensionStartupErrorProtocol.GenericFailure, ExtensionStartupErrorProtocol.GetMessage(malformedShape.RootElement), "unexpected error shape is generic");

var gate = new SentenceTranslationGate();
var zero = TimeSpan.Zero;
var soon = TimeSpan.FromMilliseconds(599);
var ready = TimeSpan.FromMilliseconds(600);
True(!gate.IsReady(0, "", ready), "idle never submits a translation");
gate.Observe("A neural network learns", zero);
True(!gate.IsReady(0, "A neural network learns", TimeSpan.FromSeconds(60)), "unfinished text is never forced by a timer");
True(gate.IsReady(0, "A neural network learns", ready, flush: true), "stop flush includes unpunctuated final tail");
gate.Observe("A neural network learns patterns.", zero);
True(!gate.IsReady(0, "A neural network learns patterns.", soon), "provisional period receives a short revision window");
True(gate.IsReady(0, "A neural network learns patterns.", ready), "completed sentence submits promptly without stop");
for (var tick = 1; tick <= 6; tick++)
    gate.Observe("A neural network learns patterns. The next " + new string('x', tick), TimeSpan.FromMilliseconds(tick * 100));
True(gate.IsReady(0, "A neural network learns patterns.", ready), "next sentence growth does not delay previous complete sentence");
True(!gate.IsReady(1, "The next xxxxxx", TimeSpan.FromSeconds(30)), "only completed prefix submits during continuous speech");
gate.Reset(); gate.Observe("The rate.", zero);
gate.Observe("The rate of change", TimeSpan.FromMilliseconds(300));
True(!gate.IsReady(0, "The rate.", ready), "retracted provisional period cannot submit obsolete fragment");
True(!gate.IsReady(0, "The rate of change", TimeSpan.FromSeconds(10)), "revised unfinished clause waits for its actual ending");
gate.Observe("The rate of change.", TimeSpan.FromSeconds(10));
True(!gate.IsReady(0, "The rate of change.", TimeSpan.FromSeconds(10.3)), "revised sentence receives a new confirmation window");
True(gate.IsReady(0, "The rate of change.", TimeSpan.FromSeconds(10.6)), "corrected full sentence becomes eligible");
gate.Observe("The speed of change.", TimeSpan.FromSeconds(11));
True(!gate.IsReady(0, "The rate of change.", TimeSpan.FromSeconds(12), flush: true), "even stop flush rejects obsolete source");
True(!gate.IsReady(-1, "bad index", ready, flush: true), "invalid position rejected");
gate.Reset(); True(!gate.IsReady(0, "The speed of change.", TimeSpan.FromSeconds(20)), "restart clears prior sentence state");
True(!CaptionAccumulator.HasSentenceEnding("Ask Dr."), "abbreviation period does not finish a sentence");
True(!CaptionAccumulator.HasSentenceEnding("The value is 3.14"), "decimal does not finish a sentence");
True(!CaptionAccumulator.HasSentenceEnding("Please wait..."), "ellipsis is not a confirmed complete thought");
True(CaptionAccumulator.HasSentenceEnding("The value is 3.14."), "decimal followed by full stop is complete");
True(CaptionAccumulator.HasSentenceEnding("He said \"Ready.\""), "closing quote after full stop is supported");
True(CaptionAccumulator.HasSentenceEnding("Are you ready?"), "question mark is supported");
True(CaptionAccumulator.HasSentenceEnding("It works!"), "exclamation mark is supported");
True(CaptionAccumulator.HasSentenceEnding("这句话结束了。"), "Chinese full stop is supported");
gate.Observe("First sentence. Second sentence. Unfinished tail", zero);
True(gate.IsReady(0, "First sentence.", ready) && gate.IsReady(1, "Second sentence.", ready) &&
    !gate.IsReady(2, "Unfinished tail", ready), "multiple finished sentences queue but unfinished tail does not");
gate.Observe("First sentence continues", TimeSpan.FromSeconds(1));
True(!gate.IsReady(1, "Second sentence.", TimeSpan.FromSeconds(5), flush: true), "sentence merge removes obsolete queued position");
gate.Reset();
var submitted = new HashSet<int>();
var unfinishedTailsBlocked = true;
for (var tick = 0; tick <= 300; tick++)
{
    var finished = tick / 20;
    var parts = Enumerable.Range(0, finished).Select(i => $"Sentence {i} is complete.").ToArray();
    var stream = string.Join(" ", parts.Append("The next sentence " + new string('x', tick % 20 + 1)));
    var now = TimeSpan.FromMilliseconds(tick * 200);
    gate.Observe(stream, now);
    for (var i = 0; i < parts.Length; i++) if (gate.IsReady(i, parts[i], now)) submitted.Add(i);
    unfinishedTailsBlocked &= !gate.IsReady(finished, "The next sentence " + new string('x', tick % 20 + 1), now);
}
True(unfinishedTailsBlocked, "continuous stream never translates unfinished tails");
True(submitted.Count == 14, "one minute without global silence still submits all confirmed complete sentences");

var planner = new PreviewPlanner();
planner.Observe("one two");
True(planner.Take(TimeSpan.Zero) == null, "preview waits for enough initial words");
planner.Observe("one two three");
var firstPreview = planner.Take(TimeSpan.Zero)!;
Equal("one two three", firstPreview.Source, "preview starts without sentence punctuation");
planner.Observe("one two three four five six");
True(planner.Take(TimeSpan.FromMilliseconds(700)) == null, "preview submission spacing is bounded");
True(planner.Take(TimeSpan.FromMilliseconds(800)) != null, "three added words update partial preview");
True(planner.IsValid(firstPreview), "prefix result remains useful when more words arrive");
planner.Observe("one different three four five six");
True(!planner.IsValid(firstPreview), "changed source invalidates old preview");
planner.Reset();
planner.Observe(string.Join(" ", Enumerable.Range(0, 42).Select(i => "word" + i)));
var bounded = planner.Take(TimeSpan.Zero)!;
True(bounded.Source.Split(' ').Length == 42 && bounded.Start == 0, "long course sentence retains full context beyond old sixteen-word limit");
planner.Reset(); planner.Observe(string.Join(" ", Enumerable.Range(0, 100).Select(i => "word" + i)));
True(planner.Take(TimeSpan.Zero)!.Source.Split(' ').Length == 64, "expanded preview retains a bounded sixty-four-word window");
planner.Reset(); planner.Observe("First sentence ends. Second sentence continues");
Equal("First sentence ends. Second sentence continues", planner.Take(TimeSpan.Zero)!.Source, "two recent sentences translate together for context");
planner.Reset(); planner.Observe("Ready?");
True(planner.Take(TimeSpan.Zero)?.Source == "Ready?", "short complete utterance is not held for three words");

var previewRequests = new List<string>();
var replies = new List<TaskCompletionSource<string>>();
var preview = new PreviewTranslation((source, token) =>
{
    previewRequests.Add(source); var reply = new TaskCompletionSource<string>(); replies.Add(reply); return reply.Task;
}, TimeSpan.Zero);
preview.Reset();
preview.Tick("one two three", TimeSpan.Zero);
preview.Tick("one two three four five six", TimeSpan.FromSeconds(1));
preview.Tick("one two three four five six seven eight nine", TimeSpan.FromSeconds(2));
True(previewRequests.Count == 1 && preview.HasPending, "only one active request during slow response");
replies[0].SetResult("首个预览");
await Task.Delay(1);
True(previewRequests.Count == 2 && previewRequests[1].EndsWith("seven eight nine"), "pending previews coalesce to newest snapshot");
Equal("首个预览", preview.Chinese, "valid prefix response displays while newer translation is pending");
Equal("one two three", preview.Source, "prefix response stays paired with exact English snapshot");
replies[1].SetResult("最新预览"); await preview.Completion;
Equal("最新预览", preview.Chinese, "newest completed snapshot replaces prior preview");
var waitingDisplayEvents = 0;
preview.Changed += () => waitingDisplayEvents++;
preview.Tick("one corrected three four five six seven eight nine", TimeSpan.FromSeconds(4));
True(waitingDisplayEvents == 0, "queued correction does not clear or repaint the displayed subtitle pair");
Equal("最新预览", preview.Chinese, "recognition revision keeps previous complete translation visible until replacement");
Equal("one two three four five six seven eight nine", preview.Source, "held translation retains its own paired English");
preview.Reset(); preview.Tick("a new lesson", TimeSpan.Zero);
replies[2].SetResult("旧会话迟到结果"); await Task.Delay(1);
Equal("", preview.Chinese, "previous session response cannot update new session");
replies[3].SetResult("新课程"); await preview.Completion;
Equal("新课程", preview.Chinese, "reset does not break new session request");
preview.Stop(); preview.Tick("do not transmit this", TimeSpan.FromSeconds(10));
True(previewRequests.Count == 4, "stopped preview sends no more requests");

var requestStarts = new List<long>();
var spacingWatch = System.Diagnostics.Stopwatch.StartNew();
var paced = new PreviewTranslation((source, token) => { requestStarts.Add(spacingWatch.ElapsedMilliseconds); return Task.FromResult("合成译文"); });
paced.Reset(); paced.Tick("one two three", TimeSpan.Zero); await paced.Completion;
paced.Tick("one two three four five six", TimeSpan.FromSeconds(1)); await paced.Completion;
True(requestStarts.Count == 2 && requestStarts[1] - requestStarts[0] >= 750, "actual HTTP starts are paced even after queued catch-up");
paced.Stop();

var live = new LiveTranslation();
True(live.Accept(0, 0, "A neural network", "一个神经网络"), "partial result displays during ongoing speech");
// History invalidates a superseded revision, while the live snapshot keeps its own pair.
var evolving = new CaptionSession(); evolving.Reconcile("A neural network");
evolving.Reconcile("A neural network learns patterns.");
Equal("", evolving.Records[0].TranslationText, "new history revision has no obsolete translation");
Equal("A neural network", live.Source, "previous live English stays paired during revision");
Equal("一个神经网络", live.Chinese, "previous Chinese remains visible during revision");
True(live.Accept(0, 1, "A neural network learns patterns.", "神经网络学习规律。"), "revised translation updates live pair");
True(!live.Accept(0, 0, "A neural network", "旧译文"), "late old result cannot replace newer translation");
True(live.Accept(1, 0, "Next sentence.", "下一句话。"), "next sentence advances display");
True(!live.Accept(0, 2, "Older correction.", "旧句修订"), "history catch-up cannot move live view backward");
True(!live.Accept(-1, 0, "Removed record", "已移除"), "removed record does not display");
live.Reset();
True(live.Source == "" && live.Chinese == "" && live.Accept(0, 0, "New course", "新课程"), "course restart clears paired display");

var accumulator = new CaptionAccumulator();
accumulator.Observe("A NE.");
accumulator.Observe("A neural network.");
Equal("A neural network.", accumulator.Text, "real Windows partial-word revision");
accumulator.Reset();
True(accumulator.Observe("A."), "first partial");
True(accumulator.Observe("A neural network."), "corrected partial");
True(accumulator.Observe("A neural network learns patterns from training data."), "expanded final");
Equal("A neural network learns patterns from training data.", accumulator.Text, "single evolving sentence");

accumulator.Reset();
accumulator.Observe("The rate.");
accumulator.Observe("The rate of change.");
Equal("The rate of change.", accumulator.Text, "rate tail correction");

accumulator.Reset("Already on screen.");
True(!accumulator.Observe("Already on screen."), "baseline ignored");
True(accumulator.Observe("Already on screen. New sentence."), "new text after baseline");
Equal("New sentence.", accumulator.Text, "baseline excluded");

accumulator.Reset();
accumulator.Observe("First sentence. Second sentence.");
accumulator.Observe("Second sentence. Third sentence.");
Equal("First sentence. Second sentence. Third sentence.", accumulator.Text, "scroll overlap retains prior sentence");

accumulator.Reset();
accumulator.Observe("Please continue.");
accumulator.Observe("Please continue. Please continue.");
Equal("Please continue. Please continue.", accumulator.Text, "real repeated sentence retained");

accumulator.Reset();
accumulator.Observe("Please continue.");
accumulator.Observe("");
accumulator.Observe("Please continue.");
Equal("Please continue. Please continue.", accumulator.Text, "empty viewport separates repeated phrase");

accumulator.Reset();
accumulator.Observe("We saw a model.");
accumulator.Observe("We saw the model.");
Equal("We saw the model.", accumulator.Text, "article correction replaces hypothesis");

accumulator.Reset();
True(accumulator.Observe("A partial phrase"), "partial accepted");
Equal("A partial phrase", accumulator.Text, "stop keeps no-punctuation tail");

Sequence(["The value is 3.14.", "Dr. Smith used e.g. samples.", "U.S. policy changed!", "最后一句。", "次の文！", "tail"],
    CaptionAccumulator.SplitSentences("The value is 3.14. Dr. Smith used e.g. samples. U.S. policy changed! 最后一句。次の文！ tail"),
    "sentence split punctuation and abbreviation handling");

accumulator.Reset();
accumulator.Observe("The Neural Network.");
accumulator.Observe("the neural network!");
Equal("the neural network!", accumulator.Text, "case and punctuation correction");

accumulator.Reset("Old lesson.");
accumulator.Observe("Old lesson.");
accumulator.Observe("Old lesson. New clause");
accumulator.Observe("Old lesson. New clause finishes.");
Equal("New clause finishes.", accumulator.Text, "baseline remains excluded through revisions");

accumulator.Reset();
accumulator.Observe("这是。");
accumulator.Observe("这是一个测试。");
Equal("这是一个测试。", accumulator.Text, "Chinese hypothesis expansion");
accumulator.Observe("这是一个测试。第二句话");
accumulator.Observe("第二句话完成了。");
Equal("这是一个测试。第二句话完成了。", accumulator.Text, "Chinese scrolling overlap");

accumulator.Reset(); accumulator.Observe("Before pause.");
accumulator.ResumeFrom("During pause.");
True(!accumulator.Observe("During pause."), "resume ignores text spoken during pause");
accumulator.Observe("During pause. After resume.");
Equal("Before pause. After resume.", accumulator.Text, "resume preserves earlier history without importing paused speech");
accumulator.ResumeFrom("Unrelated paused content.");
accumulator.Observe("Only new speech.");
Equal("Before pause. After resume. Only new speech.", accumulator.Text, "resume handles replaced caption viewport");
accumulator.Reset(); accumulator.Observe("Before pause.");
accumulator.ResumeFrom("The answer is forty two. This sentence was spoken during pause.");
accumulator.Observe("The answer is 42. This sentence was spoken during pause. Only fresh speech.");
Equal("Before pause. Only fresh speech.", accumulator.Text, "earlier number correction cannot re-import paused viewport");
accumulator.Reset(); accumulator.Observe("Before pause.");
accumulator.ResumeFrom("The answer is forty two");
True(!accumulator.Observe("The answer is 42"), "uncertain baseline correction is skipped rather than stored");

var session = new CaptionSession { Title = "课程双语记录测试" };
session.Reconcile("A neural network.");
var recordId = session.Records[0].Id;
session.Records[0].TranslationOriginal = "神经网络。";
session.Records[0].TranslationSource = session.Records[0].SourceText;
session.Reconcile("A neural network learns patterns from training data.");
Equal(recordId, session.Records[0].Id, "revised hypothesis retains identity");
Equal("", session.Records[0].TranslationText, "stale translation invalidated");
True(session.Records.Count == 1 && session.Records[0].Revision == 1, "revision replaces intermediate fragment");
session.Reconcile("A neural network learns patterns from training data. The derivative measures the rate of change");
session.Reconcile(session.FullSource);
True(session.Records.Count == 2, "repeated flush does not duplicate partial tail");
session.Records[0].TranslationOriginal = "神经网络从训练数据中学习模式。";
session.Records[0].TranslationSource = session.Records[0].SourceText;
session.Records[0].Status = "已翻译";
session.Records[0].TranslationText = "神经网络从训练数据中学习规律。";
session.Records[1].TranslationOriginal = "导数衡量变化率。";
session.Records[1].TranslationSource = session.Records[1].SourceText;
session.Records[1].Status = "已翻译";
var output = Path.GetFullPath(Environment.GetEnvironmentVariable("STUDYSUB_TEST_OUTPUT") ?? Path.Combine(Path.GetTempPath(), "studysub-caption-check-" + Guid.NewGuid().ToString("N")));

var runtimePathRoot = Path.Combine(output, "runtime-path-check");
var portableProgram = Path.Combine(runtimePathRoot, "portable");
var installedProgram = Path.Combine(runtimePathRoot, "installed");
var localAppData = Path.Combine(runtimePathRoot, "local-app-data");
Directory.CreateDirectory(portableProgram);
Directory.CreateDirectory(installedProgram);
File.WriteAllText(Path.Combine(installedProgram, RuntimePaths.InstalledModeMarker), "installed");
var portablePaths = RuntimePaths.Resolve(portableProgram, localAppData);
var installedPaths = RuntimePaths.Resolve(installedProgram, localAppData);
Equal(Path.Combine(portableProgram, "data"), portablePaths.DataDirectory, "portable runtime stores data beside its binaries");
Equal(Path.Combine(localAppData, "StudySub", "data"), installedPaths.DataDirectory, "installed runtime stores data under current-user LocalAppData");
var customData = Path.Combine(runtimePathRoot, "custom user data");
RuntimePaths.SetConfiguredDataDirectory(installedProgram, customData, localAppData);
Equal(Path.GetFullPath(customData), RuntimePaths.Resolve(installedProgram, localAppData).DataDirectory, "installed runtime uses the saved custom user data directory");
Equal(Path.Combine(portableProgram, "data"), RuntimePaths.Resolve(portableProgram, localAppData).DataDirectory, "installed custom path does not change a separate portable copy");
RuntimePaths.ClearConfiguredDataDirectory(RuntimePaths.Resolve(installedProgram, localAppData));
Equal(Path.Combine(localAppData, "StudySub", "data"), RuntimePaths.Resolve(installedProgram, localAppData).DataDirectory, "removing the location pointer restores the installed default");
True(installedPaths.IsInstalledMode && !portablePaths.IsInstalledMode, "installed marker selects one consistent runtime mode");
True(!installedPaths.DataDirectory.StartsWith(installedPaths.ProgramDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "installed data is outside program directory");
Equal(Path.Combine(installedPaths.DataDirectory, "extension"), installedPaths.ExtensionDirectory, "extension IPC shares the selected data root");
Equal(Path.Combine(installedPaths.DataDirectory, "audio-route"), installedPaths.AudioRouteDirectory, "audio route shares the selected data root");
var replay = Environment.GetEnvironmentVariable("STUDYSUB_SNAPSHOT_REPLAY");
if (!string.IsNullOrEmpty(replay))
{
    using var replayJson = System.Text.Json.JsonDocument.Parse(File.ReadAllText(replay));
    accumulator.Reset();
    foreach (var snapshot in replayJson.RootElement.GetProperty("RecentSnapshots").EnumerateArray()) accumulator.Observe(snapshot.GetString()!);
    var replaySession = new CaptionSession(); replaySession.Reconcile(accumulator.Text);
    True(replaySession.Records.Count == 3, "real UI snapshot replay yields three records");
    True(replaySession.FullSource.Contains("instantaneous rate of change"), "real replay retains calculus tail");
    True(replaySession.Records[^1].SourceText.EndsWith("forty two"), "real replay preserves no-punctuation final tail");
}
Directory.CreateDirectory(output);
var pinnedCableManifest = CablePackageManifest.LoadPinned();
Equal("vb-audio-cable-pack45", pinnedCableManifest.PackageId, "embedded VB-CABLE package manifest identity");
Equal("b950e39f01af1d04ea623c8f6d8eb9b6ea5c477c637295fabf20631c85116bfb", pinnedCableManifest.ArchiveSha256, "embedded VB-CABLE archive pin");
Equal(31, pinnedCableManifest.Files.Count, "reviewed VB-CABLE archive file count");

var systemDependencies = DependencyRequirements.Evaluate(AudioSourceKind.SystemPlayback,
    new DependencyObservation(22621, true, true, false, null));
Equal(DependencyReadiness.Ready, systemDependencies.Readiness, "system audio does not require helper or VB-CABLE");
var missingCable = DependencyRequirements.Evaluate(AudioSourceKind.Application,
    new DependencyObservation(22621, true, true, true, false));
Equal(DependencyReadiness.NeedsSetup, missingCable.Readiness, "application source requests setup when CABLE playback endpoint is absent");
Equal("vb-cable-playback", missingCable.Missing.Single().Code, "missing cable has precise dependency code");
var unknownCable = DependencyRequirements.Evaluate(AudioSourceKind.Microphone,
    new DependencyObservation(22621, true, true, true, null));
Equal(DependencyReadiness.Unknown, unknownCable.Readiness, "failed playback inventory remains unknown");
True(unknownCable.Unknown.Contains("vb-cable-playback"), "unknown playback inventory is not misreported as missing cable");
var missingHelper = DependencyRequirements.Evaluate(AudioSourceKind.BrowserTab,
    new DependencyObservation(22621, true, true, false, null));
Equal("audio-helper", missingHelper.Missing.Single().Code, "missing helper is not mislabeled as missing cable");
var systemMissingCable = DependencyRequirements.Evaluate(AudioSourceKind.SystemPlayback,
    new DependencyObservation(22621, true, true, true, false));
Equal(DependencyReadiness.Ready, systemMissingCable.Readiness, "system source remains ready without CABLE");
Equal("需用户确认；不会仅凭语言包文件存在判断就绪。", systemDependencies.LanguageReadiness, "language readiness always requires user confirmation");
var probeProgram = Path.Combine(output, "dependency-probe-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(probeProgram);
try
{
var probePaths = RuntimePaths.Resolve(probeProgram);
var unexpectedlyEnumerated = false;
var systemProbe = await DependencyProbe.CheckAsync(AudioSourceKind.SystemPlayback, probeProgram, probePaths, _ =>
{ unexpectedlyEnumerated = true; throw new InvalidOperationException("system mode must not enumerate"); });
True(!unexpectedlyEnumerated && !systemProbe.Check.Missing.Any(item => item.Code == "vb-cable-playback"), "shared system dependency probe skips CABLE inventory");
True(systemProbe.DataWritable, "shared dependency probe checks the isolated data directory write access");
var missingHelperProbe = await DependencyProbe.CheckAsync(AudioSourceKind.BrowserTab, probeProgram, probePaths, _ =>
{ unexpectedlyEnumerated = true; throw new InvalidOperationException("missing helper must not enumerate"); });
True(missingHelperProbe.Check.Missing.Any(item => item.Code == "audio-helper") && !missingHelperProbe.Check.Missing.Any(item => item.Code == "vb-cable-playback"), "shared probe never mislabels missing helper as missing CABLE");
Directory.CreateDirectory(Path.Combine(probeProgram, "audio-helper"));
File.WriteAllText(Path.Combine(probeProgram, "audio-helper", "StudySub.AudioRelay.exe"), "synthetic placeholder; never executed by this test");
File.WriteAllText(Path.Combine(probeProgram, "StudySub.AudioRoute.exe"), "synthetic placeholder; never executed by this test");
var cableProbe = await DependencyProbe.CheckAsync(AudioSourceKind.Application, probeProgram, probePaths,
    _ => Task.FromResult<IReadOnlyCollection<string>>(new[] { "CABLE Input (VB-Audio Virtual Cable)" }));
True(cableProbe.CableFound == true && cableProbe.AudioHelperPresent, "shared source probe observes synthetic playback inventory without opening audio");
var unknownProbe = await DependencyProbe.CheckAsync(AudioSourceKind.Microphone, probeProgram, probePaths,
    _ => throw new IOException("synthetic inventory failure"));
True(unknownProbe.Check.Unknown.Contains("vb-cable-playback") && !unknownProbe.Check.Missing.Any(item => item.Code == "vb-cable-playback"), "shared probe preserves inventory exception as unknown");
}
finally
{
    if (Directory.Exists(probeProgram)) Directory.Delete(probeProgram, recursive: true);
}
CablePackageDownloadPolicy.ValidateOfficialUri(new Uri("https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip"));
True(true, "official HTTPS package URL is accepted");
Throws<InvalidDataException>(() => CablePackageDownloadPolicy.ValidateOfficialUri(new Uri("http://download.vb-audio.com/package.zip")), "non-HTTPS package URL is rejected");
Throws<InvalidDataException>(() => CablePackageDownloadPolicy.ValidateOfficialUri(new Uri("https://vb-audio.com/package.zip")), "redirect to a non-download host is rejected");
Throws<InvalidDataException>(() => CablePackageDownloadPolicy.ValidateOfficialUri(new Uri("https://user@download.vb-audio.com/package.zip")), "credential-bearing package URL is rejected");
CablePackageDownloadPolicy.ValidateRedirectCount(2, 3);
True(true, "third official redirect remains within policy");
Throws<InvalidDataException>(() => CablePackageDownloadPolicy.ValidateRedirectCount(3, 3), "redirect beyond limit is rejected");
CablePackageDownloadPolicy.ValidateArchiveLength(1024, 10 * 1024 * 1024);
True(true, "bounded non-empty archive size is accepted");
Throws<InvalidDataException>(() => CablePackageDownloadPolicy.ValidateArchiveLength(10 * 1024 * 1024 + 1L, 10 * 1024 * 1024), "oversized archive response is rejected");

var zipInstaller = System.Text.Encoding.UTF8.GetBytes("synthetic installer");
var zipReadme = System.Text.Encoding.UTF8.GetBytes("synthetic package notes");
var goodCableZip = MakeZip(("VBCABLE_Setup_x64.exe", zipInstaller, false), ("readme.txt", zipReadme, false));
string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
var tinyCableManifest = new CablePackageManifest(1, "vb-audio-cable-pack45", "https://download.vb-audio.com/test.zip", Hash(goodCableZip),
    new CablePackageLimits(3, 90, 1024 * 1024, 1024 * 1024, 64),
    new CablePackageInstaller("VBCABLE_Setup_x64.exe", Hash(zipInstaller), "001122", "Test Signer"),
    new[] { new CablePackageFile("VBCABLE_Setup_x64.exe", zipInstaller.Length, Hash(zipInstaller)), new CablePackageFile("readme.txt", zipReadme.Length, Hash(zipReadme)) });
var extractedInstaller = CablePackageVerifier.VerifyAndExtract(goodCableZip, tinyCableManifest, Path.Combine(output, "cable-package-valid"));
Equal(Path.Combine(output, "cable-package-valid", "VBCABLE_Setup_x64.exe"), extractedInstaller, "verified archive extracts approved installer path");
Equal(Hash(zipReadme), Hash(File.ReadAllBytes(Path.Combine(output, "cable-package-valid", "readme.txt"))), "verified archive preserves approved package readme");
Throws<InvalidDataException>(() => CablePackageVerifier.VerifyAndExtract(goodCableZip,
    tinyCableManifest with { ArchiveSha256 = new string('0', 64) }, Path.Combine(output, "cable-package-bad-archive-hash")), "archive hash mismatch is rejected");
var badFileManifest = tinyCableManifest with { Files = tinyCableManifest.Files.Select(f => f.Path == "readme.txt" ? f with { Sha256 = new string('0', 64) } : f).ToArray() };
Throws<InvalidDataException>(() => CablePackageVerifier.VerifyAndExtract(goodCableZip, badFileManifest,
    Path.Combine(output, "cable-package-bad-file-hash")), "per-file hash mismatch is rejected");
Throws<InvalidDataException>(() => CablePackageVerifier.ValidateRelativePath("../outside.exe"), "traversal path is rejected");
Throws<InvalidDataException>(() => CablePackageVerifier.ValidateRelativePath("C:/outside.exe"), "drive path is rejected");
Throws<InvalidDataException>(() => CablePackageVerifier.ValidateRelativePath("folder//outside.exe"), "empty path segment is rejected");
Throws<InvalidDataException>(() => CablePackageVerifier.ValidateRelativePath("unsafe.exe."), "trailing-dot path is rejected");
Throws<InvalidDataException>(() => CablePackageVerifier.ValidateRelativePath("unsafe.exe "), "trailing-space path is rejected");
Throws<InvalidDataException>(() => CablePackageVerifier.ValidateRelativePath("name:stream.exe"), "alternate data stream path is rejected");
var duplicateCableZip = MakeZip(("VBCABLE_Setup_x64.exe", zipInstaller, false), ("VBCABLE_Setup_x64.exe", zipInstaller, false));
var duplicateManifest = tinyCableManifest with { ArchiveSha256 = Hash(duplicateCableZip), Files = new[] { tinyCableManifest.Files[0] } };
Throws<InvalidDataException>(() => CablePackageVerifier.VerifyAndExtract(duplicateCableZip, duplicateManifest,
    Path.Combine(output, "cable-package-duplicate")), "duplicate archive paths are rejected");
var linkedCableZip = MakeZip(("VBCABLE_Setup_x64.exe", zipInstaller, true));
var linkedManifest = tinyCableManifest with { ArchiveSha256 = Hash(linkedCableZip), Files = new[] { tinyCableManifest.Files[0] } };
Throws<InvalidDataException>(() => CablePackageVerifier.VerifyAndExtract(linkedCableZip, linkedManifest,
    Path.Combine(output, "cable-package-link")), "linked archive entries are rejected");
Throws<InvalidDataException>(() => CablePackageVerifier.ValidateAuthenticode(tinyCableManifest, new AuthenticodeCheck("NotSigned", "001122", "CN=Test Signer")), "unsigned installer is rejected");
Throws<InvalidDataException>(() => CablePackageVerifier.ValidateAuthenticode(tinyCableManifest, new AuthenticodeCheck("Valid", "FFEEDD", "CN=Test Signer")), "unexpected signer thumbprint is rejected");
Throws<InvalidDataException>(() => CablePackageVerifier.ValidateAuthenticode(tinyCableManifest, new AuthenticodeCheck("Valid", "001122", "CN=Other Signer")), "unexpected signer subject is rejected");
CablePackageVerifier.ValidateAuthenticode(tinyCableManifest, new AuthenticodeCheck("Valid", "00 11 22", "CN=Test Signer, O=Test"));

True(BrowserControlProtocol.IsAllowedOperation("list_tabs"), "browser bridge permits the explicit list operation");
True(!BrowserControlProtocol.IsAllowedOperation("exec"), "browser bridge rejects arbitrary operations");
var missingControlRequest = System.Text.Json.JsonSerializer.Deserialize<BrowserControlPipeCall>("{\"nonce\":\"n\",\"request\":null}");
Throws<InvalidDataException>(() => BrowserControlProtocol.ValidateCall(missingControlRequest, "n", "g"),
    "malformed control call with a null request is rejected as one client frame");
var validAfterMalformed = BrowserControlProtocol.ValidateCall(new BrowserControlPipeCall("n",
    new BrowserControlRequest("0123456789abcdef0123456789abcdef", "g", "list_tabs")), "n", "g");
Equal("list_tabs", validAfterMalformed.Operation, "valid control call remains usable after a rejected malformed frame");
using (var controlFrame = new MemoryStream())
{
    await BrowserControlProtocol.WriteFrameAsync(controlFrame, new BrowserControlRequest("0123456789abcdef0123456789abcdef", "gen", "list_tabs"));
    controlFrame.Position = 0;
    var decoded = await BrowserControlProtocol.ReadFrameAsync<BrowserControlRequest>(controlFrame);
    Equal("list_tabs", decoded.Operation, "control request frame round trips without optional data");
    controlFrame.SetLength(0);
    await BrowserControlProtocol.WriteFrameAsync(controlFrame, new BrowserControlResponse("req", "gen", false, "failed", Error: "rejected"));
    controlFrame.Position = 0;
    var rejected = await BrowserControlProtocol.ReadFrameAsync<BrowserControlResponse>(controlFrame);
    Equal("rejected", rejected.Error, "control error response serializes without optional data");
}
var invalidExpiry = new BrowserControlDiscovery(1, "StudySub.Control.abc", Environment.ProcessId, 1,
    Environment.ProcessPath ?? "host.exe", new string('a', 64), new string('b', 32), long.MaxValue);
True(!BrowserControlProtocol.ValidateDiscovery(invalidExpiry, invalidExpiry.ServerExecutablePath, DateTimeOffset.UtcNow, out _),
    "out-of-range discovery expiry is rejected without throwing");
True(!BrowserControlProtocol.ValidateDiscovery(invalidExpiry with { ExpiresAtUnixMilliseconds = DateTimeOffset.UtcNow.AddMinutes(3).ToUnixTimeMilliseconds() },
    invalidExpiry.ServerExecutablePath, DateTimeOffset.UtcNow, out _), "discovery expiry beyond the short TTL is rejected");
if (OperatingSystem.IsWindows())
{
    var current = System.Diagnostics.Process.GetCurrentProcess();
    var exe = Environment.ProcessPath!;
    var created = current.StartTime.ToUniversalTime().ToFileTimeUtc();
    var name = "StudySub.Control.Test." + Guid.NewGuid().ToString("N");
    using var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, 1,
        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
    using var client = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
    var connected = server.WaitForConnectionAsync();
    await client.ConnectAsync(3000);
    await connected;
    var discovery = new BrowserControlDiscovery(1, name, current.Id, created, exe, new string('a', 64), new string('b', 32), DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());
    True(BrowserControlPipeIdentity.IsExpectedServer(client, discovery), "CurrentUserOnly control pipe verifies its actual server identity");
    True(!BrowserControlPipeIdentity.IsExpectedServer(client, discovery with { ServerProcessId = current.Id + 1 }), "control pipe rejects a mismatched server PID");
    True(BrowserControlPipeIdentity.IsExpectedClient(server, current.Id, created, exe), "CurrentUserOnly control pipe verifies its actual client identity");
}
{
    var pendingDirectory = Path.Combine(output, "browser-control-pending-" + Guid.NewGuid().ToString("N"));
    var current = System.Diagnostics.Process.GetCurrentProcess();
    var ownerPath = Environment.ProcessPath!;
    var ownerCreated = current.StartTime.ToUniversalTime().ToFileTimeUtc();
    var now = DateTimeOffset.UtcNow;
    var pendingStore = new BrowserControlPendingStore(pendingDirectory);
    var pending = new BrowserControlPendingBinding("0123456789abcdef0123456789abcdef", BrowserControlProtocol.CreateSecret(16),
        current.Id, ownerCreated, ownerPath, now.AddSeconds(90).ToUnixTimeMilliseconds(), false);
    pendingStore.Prepare(pending);
    var peerStore = new BrowserControlPendingStore(pendingDirectory);
    True(peerStore.TryClaim(pending.BindingId, now, out var claimed) && claimed?.Claimed == true,
        "independent store instance claims the exact prepared binding");
    True(!pendingStore.TryClaim(pending.BindingId, now, out _),
        "a claimed binding is consumed exactly once and its record is retained");
    True(!pendingStore.TryCancel(pending.RequestId, current.Id, ownerCreated, ownerPath),
        "claimed request cannot be cancelled into a later start");
    var retryAfterPermissionPrompt = pending with { RequestId = "3123456789abcdef0123456789abcdef", BindingId = BrowserControlProtocol.CreateSecret(16), Claimed = false };
    pendingStore.Prepare(retryAfterPermissionPrompt);
    var alternateDirectoryStore = new BrowserControlPendingStore(pendingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar);
    True(alternateDirectoryStore.TryClaim(retryAfterPermissionPrompt.BindingId, now, out _),
        "an unclaimed permission-denied request can be retried using a path with a trailing separator");
    True(!peerStore.TryClaim(retryAfterPermissionPrompt.BindingId, now, out _),
        "concurrent native-host views cannot consume the same retry binding twice");
    var concurrent = pending with { RequestId = "4123456789abcdef0123456789abcdef", BindingId = BrowserControlProtocol.CreateSecret(16), Claimed = false };
    pendingStore.Prepare(concurrent);
    var claimResults = new bool[2];
    Parallel.Invoke(
        () => claimResults[0] = peerStore.TryClaim(concurrent.BindingId, now, out _),
        () => claimResults[1] = alternateDirectoryStore.TryClaim(concurrent.BindingId, now, out _));
    True(claimResults.Count(value => value) == 1, "concurrent claim attempts have exactly one winner");
    var cancelable = pending with { RequestId = "1123456789abcdef0123456789abcdef", BindingId = BrowserControlProtocol.CreateSecret(16), Claimed = false };
    pendingStore.Prepare(cancelable);
    True(pendingStore.TryCancel(cancelable.RequestId, current.Id, ownerCreated, ownerPath), "exact desktop owner can cancel its unclaimed request");
    True(!peerStore.TryClaim(cancelable.BindingId, now, out _), "cancelled request cannot be claimed");
    var expiring = pending with { RequestId = "2123456789abcdef0123456789abcdef", BindingId = BrowserControlProtocol.CreateSecret(16), Claimed = false };
    pendingStore.Prepare(expiring);
    var pruned = peerStore.Prune(now.AddSeconds(91));
    True(pruned.Any(item => item.BindingId == expiring.BindingId && item.State == BrowserControlPendingStates.ExpiredUnclaimed), "expired unclaimed desktop request becomes a queryable terminal state");
    True(!peerStore.TryClaim(expiring.BindingId, now.AddSeconds(92), out _), "expired unclaimed binding cannot be claimed late");
    Equal(BrowserControlPendingStates.ExpiredUnclaimed,
        peerStore.CancelPending(expiring.RequestId, current.Id, ownerCreated, ownerPath, now.AddSeconds(92)).State,
        "expired terminal remains queryable by its owning desktop");

    var claimCancelRace = pending with { RequestId = "5123456789abcdef0123456789abcdef", BindingId = BrowserControlProtocol.CreateSecret(16), Claimed = false };
    pendingStore.Prepare(claimCancelRace);
    var raceClaimed = false;
    BrowserControlPendingCancelResult? raceCancelled = null;
    Parallel.Invoke(
        () => raceClaimed = peerStore.TryClaim(claimCancelRace.BindingId, now, out _),
        () => raceCancelled = alternateDirectoryStore.CancelPending(claimCancelRace.RequestId, current.Id, ownerCreated, ownerPath, now));
    True(raceClaimed ^ raceCancelled?.State == BrowserControlPendingStates.Cancelled, "claim and cancel are serialized so exactly one wins");

    var activeNoSession = pending with { RequestId = "6123456789abcdef0123456789abcdef", BindingId = BrowserControlProtocol.CreateSecret(16), Claimed = false };
    pendingStore.Prepare(activeNoSession);
    True(peerStore.TryClaim(activeNoSession.BindingId, now, out _), "desktop request can be claimed before a formal session id exists");
    Equal(BrowserControlPendingStates.Claimed,
        pendingStore.CancelPending(activeNoSession.RequestId, current.Id, ownerCreated, ownerPath, now).State,
        "claimed request without session id is not reported cancelled");
    True(!peerStore.Prune(now.AddSeconds(91)).Any(item => item.BindingId == activeNoSession.BindingId),
        "prepare TTL does not expire a claimed request without a session id");
    Equal(BrowserControlPendingStates.Claimed,
        peerStore.FindRequestOwned(activeNoSession.RequestId, current.Id, ownerCreated, ownerPath)!.State,
        "claimed request stays queryable after its original TTL");

    var retryAfterFailure = pending with { RequestId = "7123456789abcdef0123456789abcdef", BindingId = BrowserControlProtocol.CreateSecret(16), Claimed = false };
    pendingStore.Prepare(retryAfterFailure);
    True(pendingStore.TryClaim(retryAfterFailure.BindingId, now, out _), "failed-before-start case is claimed first");
    True(pendingStore.TrySetBindingState(retryAfterFailure.BindingId, BrowserControlPendingStates.FailedBeforeStart), "store records a pre-session start failure");
    Equal(BrowserControlPendingStates.FailedBeforeStart,
        peerStore.CancelPending(retryAfterFailure.RequestId, current.Id, ownerCreated, ownerPath, now).State,
        "pre-session failure is a clearable terminal state");
    True(pendingStore.TrySetBindingState(activeNoSession.BindingId, BrowserControlPendingStates.Starting), "claimed request enters starting");
    True(pendingStore.TrySetBindingState(activeNoSession.BindingId, BrowserControlPendingStates.Running, "session-live"), "starting request enters running with a session id");
    True(pendingStore.TrySetBindingState(activeNoSession.BindingId, BrowserControlPendingStates.Saved), "only confirmed save enters terminal saved state");
    Equal("session-live", peerStore.FindRequestOwned(activeNoSession.RequestId, current.Id, ownerCreated, ownerPath)!.SessionId,
        "saved terminal retains the exact session identity");
    Equal(BrowserControlPendingStates.Saved,
        peerStore.CancelPending(activeNoSession.RequestId, current.Id, ownerCreated, ownerPath, now.AddDays(1)).State,
        "late cancel reads saved terminal and cannot affect a later request");

    var nextRequest = pending with { RequestId = "8123456789abcdef0123456789abcdef", BindingId = BrowserControlProtocol.CreateSecret(16), Claimed = false };
    pendingStore.Prepare(nextRequest);
    Equal(BrowserControlPendingStates.Unclaimed,
        peerStore.FindRequestOwned(nextRequest.RequestId, current.Id, ownerCreated, ownerPath)!.State,
        "a new request remains independent of an older terminal request");
    var notOwned = pendingStore.CancelPending(nextRequest.RequestId, current.Id, ownerCreated + 1, ownerPath, now);
    True(!notOwned.Owned && notOwned.State == "not_owned", "unverified desktop cannot clear another request");
}
Equal(BrowserRemoteCancelAction.ClearUnstartedRequest,
    BrowserRemoteControlPolicy.ResolveCancelPending(true, BrowserControlPendingStates.Cancelled), "cancel response safely clears an unclaimed desktop request");
Equal(BrowserRemoteCancelAction.ClearUnstartedRequest,
    BrowserRemoteControlPolicy.ResolveCancelPending(true, BrowserControlPendingStates.FailedBeforeStart), "pre-session failure can be cleared without claiming a saved session");
Equal(BrowserRemoteCancelAction.ContinueMonitoring,
    BrowserRemoteControlPolicy.ResolveCancelPending(true, BrowserControlPendingStates.Claimed), "claimed request without session stays monitored");
Equal(BrowserRemoteCancelAction.ContinueMonitoring,
    BrowserRemoteControlPolicy.ResolveCancelPending(true, BrowserControlPendingStates.Running), "running request cannot be cleared by cancel");
Equal(BrowserRemoteCancelAction.ClearSavedSession,
    BrowserRemoteControlPolicy.ResolveCancelPending(true, BrowserControlPendingStates.Saved), "saved response clears only after explicit save confirmation");
Equal(BrowserRemoteCancelAction.PreserveUnknown,
    BrowserRemoteControlPolicy.ResolveCancelPending(false, BrowserControlPendingStates.Cancelled), "failed RPC preserves the request identity");
Equal(BrowserRemoteCancelAction.PreserveUnknown,
    BrowserRemoteControlPolicy.ResolveCancelPending(true, "failed"), "generic failed is not mistaken for a pre-session terminal");
True(BrowserRemoteControlPolicy.IsUnstartedTerminalState(BrowserControlPendingStates.Cancelled), "polling a confirmed cancellation releases the desktop pending lock");
True(BrowserRemoteControlPolicy.IsUnstartedTerminalState(BrowserControlPendingStates.ExpiredUnclaimed), "polling a confirmed unclaimed expiry releases the desktop pending lock");
True(BrowserRemoteControlPolicy.IsUnstartedTerminalState(BrowserControlPendingStates.FailedBeforeStart), "polling a confirmed pre-session failure releases the desktop pending lock");
True(!BrowserRemoteControlPolicy.IsUnstartedTerminalState(BrowserControlPendingStates.Unknown), "unknown state preserves the desktop request identity");
True(!BrowserRemoteControlPolicy.IsUnstartedTerminalState(BrowserControlPendingStates.Running), "running state preserves the desktop request identity");
True(true, "valid pinned signer is accepted");

var store = new SessionStore(Path.Combine(output, "data"));
store.Save(session);
var restored = store.Load().Single(s => s.Id == session.Id);
Equal(session.Records[0].TranslationText, restored.Records[0].TranslationText, "manual Chinese edit restored");
Equal(session.FullSource, restored.FullSource, "full session restored");
foreach (var format in new[] { "txt", "md", "csv", "json", "docx" })
{
    var destination = Path.Combine(output, "synthetic-export." + format);
    SessionExporter.Write(restored, destination, format);
    True(new FileInfo(destination).Length > 0, format + " exported");
    if (format != "docx")
    {
        var contents = File.ReadAllText(destination);
        True(contents.Contains("training data") && contents.Contains("变化率"), format + " bilingual text preserved");
    }
}
using (var word = System.IO.Compression.ZipFile.OpenRead(Path.Combine(output, "synthetic-export.docx")))
{
    using var reader = new StreamReader(word.GetEntry("word/document.xml")!.Open());
    var xml = System.Xml.Linq.XDocument.Parse(reader.ReadToEnd());
    True(xml.ToString().Contains("学习规律"), "Word contains corrected Chinese");
}
restored.Records[0].SourceText = "Corrected source";
Equal("", restored.Records[0].TranslationText, "English correction invalidates Chinese");
Equal("A neural network learns patterns from training data.", restored.Records[0].SourceOriginal, "ASR original retained after edit");
if (Environment.GetEnvironmentVariable("STUDYSUB_ONLINE_SYNTHETIC") == "1")
{
    // Opt-in only: production translator, synthetic text, no device audio or history.
    var online = new CaptionSession { Title = "Synthetic sentence timing check" };
    var onlineGate = new SentenceTranslationGate();
    const string first = "A neural network learns patterns from training data.";
    var initial = first + " The derivative";
    online.Reconcile(initial); onlineGate.Observe(initial, TimeSpan.Zero);
    True(onlineGate.IsReady(0, first, ready) && !onlineGate.IsReady(1, "The derivative", ready),
        "online request selects completed sentence only");
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var request = new StudySub.Captions.GoogleTranslator().TranslateAsync(first, "zh-CN", CancellationToken.None);
    var updates = 0;
    do
    {
        // Keep the next sentence changing while the actual HTTP request is in flight.
        var growing = first + " The derivative " + new string('x', ++updates);
        online.Reconcile(growing); onlineGate.Observe(growing, ready + watch.Elapsed);
        await Task.WhenAny(request, Task.Delay(100));
    } while (!request.IsCompleted);
    var chinese = await request;
    True(chinese.Any(c => c >= '\u4e00' && c <= '\u9fff'), "production endpoint returns Chinese for synthetic full sentence");
    online.Records[0].TranslationOriginal = chinese; online.Records[0].TranslationSource = first;
    var display = new LiveTranslation(); display.Accept(0, online.Records[0].Revision, first, chinese);
    True(online.EndedAt == null && display.Chinese.Length > 0 && online.Records[1].TranslationText == "",
        "translation available while session still running and next sentence unfinished");
    File.WriteAllText(Path.Combine(output, "sentence-online-evidence.json"),
        System.Text.Json.JsonSerializer.Serialize(new { SyntheticOnly = true, Source = first, Chinese = chinese,
            RequestMilliseconds = watch.ElapsedMilliseconds, NextSentenceUpdates = updates,
            TranslatedBeforeStop = online.EndedAt == null, UnfinishedTailTranslated = false }, SessionStore.JsonOptions));
    var liveOnline = new PreviewTranslation((source, token) => new StudySub.Captions.GoogleTranslator().TranslateAsync(source, "zh-CN", token));
    liveOnline.Reset(); liveOnline.Tick("A neural network", TimeSpan.Zero);
    await liveOnline.Completion;
    True(liveOnline.Source == "A neural network" && liveOnline.Chinese.Any(c => c >= '\u4e00' && c <= '\u9fff'),
        "production preview returns Chinese after three unpunctuated source words");
    liveOnline.Tick("A neural network learns patterns from training data", TimeSpan.FromSeconds(1));
    await liveOnline.Completion;
    True(liveOnline.Source.EndsWith("training data") && liveOnline.Chinese.Length > 0,
        "production preview revises translation before a sentence terminator");
    File.WriteAllText(Path.Combine(output, "preview-online-evidence.json"),
        System.Text.Json.JsonSerializer.Serialize(new { SyntheticOnly = true, liveOnline.Source, liveOnline.Chinese,
            BeforeSentenceEnd = true, UserAudioCaptured = false }, SessionStore.JsonOptions));
    liveOnline.Stop();
}
// History management uses only newly created synthetic records, never user history.
var historySource = new SessionStore(Path.Combine(output, "history-source-" + Guid.NewGuid().ToString("N")));
var historyDestination = new SessionStore(Path.Combine(output, "history-destination-" + Guid.NewGuid().ToString("N")));
var historyA = new CaptionSession { Title = "Synthetic A" };
var historyB = new CaptionSession { Title = "Synthetic B" };
historySource.Save(historyA); historySource.Save(historyB);
historyA.Title = "Renamed synthetic course"; historySource.Save(historyA);
Equal(historyA.Title, historySource.Load().Single(x => x.Id == historyA.Id).Title, "renamed history persists");
historySource.Archive(historyA); historySource.Archive(historyB);
True(!historySource.Load().Any(), "archived history hidden from active library");
Equal(historyB.Id, historySource.RestoreLatest().Id, "most recent delete restored first");
Equal(historyA.Id, historySource.RestoreLatest().Id, "older delete can also restore");
var archivedOnly = new CaptionSession { Title = "Deleted synthetic" }; historySource.Save(archivedOnly); historySource.Archive(archivedOnly);
True(historySource.CopyTo(historyDestination) == 2, "copies active records only");
True(historySource.Load().Count() == 2 && historyDestination.Load().Count() == 2, "copy retains source and destination");
True(historySource.CopyTo(historyDestination) == 0, "identical records skipped without rewrite");
historyB.Title = "Conflicting destination edit"; historyDestination.Save(historyB);
var historyC = new CaptionSession { Title = "Must not copy before conflict check" }; historySource.Save(historyC);
try { historySource.CopyTo(historyDestination); throw new Exception("expected conflict"); }
catch (IOException) { True(!File.Exists(historyDestination.FilePath(historyC)), "preflight conflict avoids partial copy"); }
historySource.Archive(historyA); historySource.Save(historyA);
try { historySource.RestoreLatest(); throw new Exception("expected restore conflict"); }
catch (IOException) { True(historySource.Load().Any(x => x.Id == historyA.Id), "restore never overwrites live history"); }
try { historySource.Archive(new CaptionSession { Id = "../outside" }); throw new Exception("expected invalid identifier"); }
catch (InvalidDataException) { True(true, "archive rejects path traversal"); }

// Uninstall policy only recognizes the exact session names generated by StudySub.
var uninstallHistory = Path.Combine(output, "uninstall-history-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(uninstallHistory, "已删除"));
File.WriteAllText(Path.Combine(uninstallHistory, new string('a', 32) + ".session.json"), "synthetic-session");
File.WriteAllText(Path.Combine(uninstallHistory, "notes.txt"), "keep this user document");
File.WriteAllText(Path.Combine(uninstallHistory, "not-a-session.session.json"), "keep unknown file");
File.WriteAllText(Path.Combine(uninstallHistory, "已删除", "0638967123456789012-" + new string('b', 32) + "-" + new string('c', 32) + ".session.json"), "synthetic-deleted-session");
File.WriteAllText(Path.Combine(uninstallHistory, "已删除", "notes.txt"), "keep deleted-folder document");
var retainedInspection = UninstallHistoryPolicy.Inspect(uninstallHistory);
True(retainedInspection.SafeToInspect && retainedInspection.RecognizedFiles == 2 && retainedInspection.UnrecognizedEntries == 4,
    "uninstall inspection lists only exact active/deleted session filenames");
Equal(0, UninstallHistoryPolicy.DeleteRecognizedFiles(Path.Combine(output, "does-not-exist-history")),
    "missing history directory is a safe no-op");
Equal(2, UninstallHistoryPolicy.DeleteRecognizedFiles(uninstallHistory), "explicit history cleanup deletes only recognized files");
True(!File.Exists(Path.Combine(uninstallHistory, new string('a', 32) + ".session.json")) &&
     !File.Exists(Directory.GetFiles(Path.Combine(uninstallHistory, "已删除"), "*.session.json").SingleOrDefault() ?? ""),
    "recognized active and deleted sessions are removed");
True(File.Exists(Path.Combine(uninstallHistory, "notes.txt")) && File.Exists(Path.Combine(uninstallHistory, "not-a-session.session.json")) &&
     File.Exists(Path.Combine(uninstallHistory, "已删除", "notes.txt")) && Directory.Exists(Path.Combine(uninstallHistory, "已删除")),
    "unknown documents and history directories remain after cleanup");

// Fixed synthetic Japanese only; this validates text handling, not Windows ASR.
const string japaneseFirst = "ニューラルネットワークは訓練データからパターンを学習します。";
const string japaneseSecond = "導関数は変化の割合を表します。";
Sequence(new[] { japaneseFirst, japaneseSecond }, CaptionAccumulator.SplitSentences(japaneseFirst + japaneseSecond), "Japanese sentence boundaries without spaces");
True(CaptionAccumulator.HasSentenceEnding("「日本語を学びます。」"), "Japanese quoted ending");
var jaAccumulator = new CaptionAccumulator();
jaAccumulator.Observe("ニューラルネットワークは訓練");
jaAccumulator.Observe(japaneseFirst);
Equal(japaneseFirst, jaAccumulator.Text, "Japanese growing hypothesis replaces tail");
jaAccumulator.Observe(japaneseFirst + japaneseSecond);
jaAccumulator.Observe(japaneseSecond + "次の例です。");
Equal(japaneseFirst + japaneseSecond + "次の例です。", jaAccumulator.Text, "Japanese rolling overlap");
var jaPlanner = new PreviewPlanner(); jaPlanner.Observe("ニューラルネットワーク");
True(jaPlanner.Take(TimeSpan.Zero) is not null, "Japanese preview does not wait for spaces");
var jaSession = new CaptionSession { Title = "固定日语测试" }; jaSession.Reconcile(japaneseFirst + japaneseSecond);
True(jaSession.Records.Count == 2, "Japanese history has two records");
if (Environment.GetEnvironmentVariable("STUDYSUB_JAPANESE_SYNTHETIC") == "1")
{
    Directory.CreateDirectory(output);
    var translator = new StudySub.Captions.GoogleTranslator();
    foreach (var record in jaSession.Records)
    {
        record.TranslationOriginal = await translator.TranslateAsync(record.SourceText, "zh-CN", CancellationToken.None);
        record.TranslationSource = record.SourceText; record.Status = "已翻译";
        True(record.TranslationText.Any(c => c >= '\u4e00' && c <= '\u9fff') && record.TranslationText != record.SourceText, "real free Japanese translation");
    }
    foreach (var format in new[] { "md", "txt", "csv", "json", "docx" })
    {
        var path = Path.Combine(output, "japanese-test." + format);
        SessionExporter.Write(jaSession, path, format);
        True(new FileInfo(path).Length > 20, "Japanese nonempty export " + format);
        if (format == "json")
        {
            var parsed = System.Text.Json.JsonSerializer.Deserialize<CaptionSession>(File.ReadAllText(path), SessionStore.JsonOptions)!;
            True(parsed.Records[0].SourceOriginal == japaneseFirst && parsed.Records[0].TranslationText == jaSession.Records[0].TranslationText, "Japanese JSON roundtrip");
        }
        else if (format != "docx") True(File.ReadAllText(path).Contains(japaneseFirst) && jaSession.Records.All(r => File.ReadAllText(path).Contains(r.TranslationText)), "Japanese bilingual export " + format);
    }
    using (var word = System.IO.Compression.ZipFile.OpenRead(Path.Combine(output, "japanese-test.docx")))
    using (var reader = new StreamReader(word.GetEntry("word/document.xml")!.Open()))
    {
        var xml = reader.ReadToEnd();
        True(xml.Contains(japaneseFirst) && jaSession.Records.All(r => xml.Contains(r.TranslationText)), "Japanese Word source and translations retained");
    }
    File.WriteAllText(Path.Combine(output, "japanese-text-evidence.json"), System.Text.Json.JsonSerializer.Serialize(new {
        SyntheticOnly = true, WindowsRecognitionTested = false, PaidApiCalled = false,
        SourceLanguage = "ja-JP", TargetLanguage = "zh-CN", Records = jaSession.Records,
        FiveExportsVerified = true }, SessionStore.JsonOptions));
}

// Source choices expose only opaque tokens; identities stay host-side.
var sourceNow = DateTimeOffset.UtcNow;
var descriptors = new[]
{
    SourceDescriptor.Create(AudioSourceKind.BrowserTab, "浏览器标签页", sourceNow.AddMinutes(2)),
    SourceDescriptor.Create(AudioSourceKind.SystemPlayback, "默认系统整体声音", sourceNow.AddMinutes(2)),
    SourceDescriptor.Create(AudioSourceKind.Application, "演示应用", sourceNow.AddMinutes(2), 1234, 987654321),
    SourceDescriptor.Create(AudioSourceKind.Microphone, "虚拟输入", sourceNow.AddMinutes(2), deviceId: "synthetic-device")
};
Equal(4, descriptors.Select(item => item.Kind).Distinct().Count(), "all four source kinds have distinct descriptors");
foreach (var descriptor in descriptors)
{
    True(descriptor.Token.Length == 64 && descriptor.Token.All(Uri.IsHexDigit), "source token is opaque 256-bit hex");
    True(SourceDescriptor.TryParseWireKind(SourceDescriptor.ToWireKind(descriptor.Kind), out var roundTrip) && roundTrip == descriptor.Kind,
        "source wire kind round trips: " + descriptor.Kind);
}
True(!SourceDescriptor.TryParseWireKind("invented", out _), "unsupported source kind rejected");
True(SourceDescriptor.AcceptsBrowserPcm(AudioSourceKind.BrowserTab), "tab source accepts its browser PCM transport");
foreach (var kind in new[] { AudioSourceKind.SystemPlayback, AudioSourceKind.Application, AudioSourceKind.Microphone })
    True(!SourceDescriptor.AcceptsBrowserPcm(kind), "native source rejects browser PCM: " + kind);
var sourceRegistry = new SourceTokenRegistry(); sourceRegistry.Replace(descriptors);
True(sourceRegistry.TryResolve(descriptors[0].Token, AudioSourceKind.BrowserTab, sourceNow, out _, out _), "fresh source token resolves");
True(!sourceRegistry.TryResolve(new string('a', 64), AudioSourceKind.BrowserTab, sourceNow, out _, out var forgedFailure) && forgedFailure == "unknown-source-token",
    "forged source token rejected");
True(!sourceRegistry.TryResolve(descriptors[0].Token, AudioSourceKind.SystemPlayback, sourceNow, out _, out var kindFailure) && kindFailure == "source-kind-mismatch",
    "source token cannot be used for another kind");
True(!sourceRegistry.TryResolve(descriptors[1].Token, AudioSourceKind.SystemPlayback, sourceNow.AddMinutes(3), out _, out var expiredFailure) && expiredFailure == "expired-source-token",
    "expired source token rejected");
True(descriptors[2].MatchesProcess(1234, 987654321, true), "application process identity matches PID and creation time");
True(!descriptors[2].MatchesProcess(1234, 987654322, true) && !descriptors[2].MatchesProcess(1234, 987654321, false),
    "PID reuse or exited application is rejected");
var leaseName = "Local\\StudySub.SourceProbe." + Guid.NewGuid().ToString("N");
True(UserSessionLease.TryAcquire(leaseName, out var firstLease) && firstLease is not null, "first session owner acquires lease");
True(!UserSessionLease.TryAcquire(leaseName, out var sameThreadLease) && sameThreadLease is null,
    "same-thread nested session owner is rejected");
var otherThreadBlocked = false;
var contender = new Thread(() => otherThreadBlocked = !UserSessionLease.TryAcquire(leaseName, out _));
contender.Start(); contender.Join();
True(otherThreadBlocked, "another thread in the same process is rejected");
var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Could not determine test process path.");
var probe = new System.Diagnostics.ProcessStartInfo(processPath)
{
    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
};
if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
    probe.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
probe.ArgumentList.Add("--lease-probe"); probe.ArgumentList.Add(leaseName); probe.ArgumentList.Add("0");
using (var otherProcess = System.Diagnostics.Process.Start(probe) ?? throw new InvalidOperationException("Could not start lease probe."))
{
    var crossProcess = otherProcess.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    otherProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    Equal("blocked", crossProcess, "another process cannot acquire an active session lease");
}
firstLease!.Dispose(); firstLease.Dispose();
True(UserSessionLease.TryAcquire(leaseName, out var resumedLease) && resumedLease is not null, "lease releases after completed session");
resumedLease!.Dispose();

var externalLeaseName = "Local\\StudySub.SourceProbe." + Guid.NewGuid().ToString("N");
var holdProbe = new System.Diagnostics.ProcessStartInfo(processPath)
{ UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
    holdProbe.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
holdProbe.ArgumentList.Add("--lease-probe"); holdProbe.ArgumentList.Add(externalLeaseName); holdProbe.ArgumentList.Add("1200");
using (var otherProcess = System.Diagnostics.Process.Start(holdProbe) ?? throw new InvalidOperationException("Could not start lease holder."))
{
    Equal("acquired", otherProcess.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(), "separate process owns lease fixture");
    True(!UserSessionLease.TryAcquire(externalLeaseName, out var blockedByProcess) && blockedByProcess is null,
        "mutex acquisition failure does not create a second owner");
    otherProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
}
True(UserSessionLease.TryAcquire(externalLeaseName, out var afterExternalLease) && afterExternalLease is not null,
    "failed mutex acquisition rolls back reservation so later owner can acquire");
afterExternalLease!.Dispose();

Equal(UiThemeChoice.GrayLight, UiThemeResolver.Parse(null), "missing theme defaults to Pure Light");
Equal(UiThemeChoice.GrayLight, UiThemeResolver.Parse("not-a-theme"), "unknown theme defaults to Pure Light");
Equal(UiThemeChoice.GrayLight, UiThemeResolver.Parse("99"), "undefined numeric theme defaults to Pure Light");
Equal(UiThemeChoice.VioletSignal, UiThemeResolver.Parse("violetsignal"), "theme names parse case-insensitively");
Equal("#FFFFFF", UiThemeResolver.Resolve(UiThemeChoice.System, true).AppBackground, "system light resolves to blue-white palette");
Equal("#000000", UiThemeResolver.Resolve(UiThemeChoice.System, false).AppBackground, "system dark resolves to dark palette");
Equal("#0067C0", UiThemeResolver.Resolve(UiThemeChoice.PureLight, true).Accent, "Windows Blue accent matches the blue-white preview");
Equal("#111111", UiThemeResolver.Resolve(UiThemeChoice.GrayLight, true).Accent, "Pure Light uses a black-and-white accent");
Equal("light-blue", UiThemeResolver.ToWireName(UiThemeChoice.PureLight), "blue-white theme has a shared cross-app wire name");
True(UiThemeResolver.TryParseWireName("light-gray", out var grayTheme) && grayTheme == UiThemeChoice.GrayLight, "gray-white shared theme maps back to the desktop choice");
Equal("#D8FF3E", UiThemeResolver.Resolve(UiThemeChoice.NeonLime, false).Accent, "neon accent palette");
Equal("#9B61F5", UiThemeResolver.Resolve(UiThemeChoice.VioletSignal, true).Accent, "violet accent palette");
    var themeDirectory = Path.Combine(Environment.CurrentDirectory, "build", "core-theme-test-" + Guid.NewGuid().ToString("N"));
try
{
    var themeStore = new UiThemePreferenceStore(themeDirectory);
    Equal(UiThemeChoice.GrayLight, themeStore.Load(), "missing preference file defaults to Pure Light");
    var firstTheme = themeStore.Save(UiThemeChoice.PureDark);
    Equal(UiThemeChoice.PureDark, themeStore.Load(), "theme preference persists");
    Equal(1L, firstTheme.Revision, "theme preference revision starts at one");
    True(!themeStore.TrySave(UiThemeChoice.GrayLight, 0, out var staleTheme) && staleTheme.Theme == UiThemeChoice.PureDark, "stale extension theme cannot overwrite a newer shared choice");
    True(themeStore.TrySave(UiThemeChoice.GrayLight, firstTheme.Revision, out var savedGray) && savedGray.Revision == 2, "theme preference compare-and-save increments revision");
    Equal(UiThemeChoice.GrayLight, themeStore.Load(), "shared gray-white choice persists");
    File.WriteAllText(Path.Combine(themeDirectory, "ui-preferences.json"), "{\"theme\":\"invalid\"}");
    Equal(UiThemeChoice.GrayLight, themeStore.Load(), "invalid preference falls back to Pure Light");
}
finally { try { Directory.Delete(themeDirectory, true); } catch (IOException) { } }

Console.WriteLine($"Caption/session/export checks passed: {checks}. Artifacts: {output}");
