using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using StudySub.Captions;
using StudySub.Captions.Core;

var root = Path.GetFullPath(Path.Combine("build", "audio-routing", "dependency-onboarding-probe-" + Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(root);
try
{
    if (args.Contains("--online", StringComparer.Ordinal))
    {
        var onlineRoot = Path.GetFullPath(args.SkipWhile(a => a != "--online").Skip(1).FirstOrDefault()
            ?? throw new ArgumentException("--online requires an isolated root path."));
        Directory.CreateDirectory(onlineRoot);
        var service = new CableOnboardingService(RuntimePaths.Resolve(onlineRoot), onlineRoot);
        var installer = await service.DownloadAndVerifyAsync();
        await service.RevalidateCacheAsync();
        var online = new { downloadedAndVerified = true, cacheRevalidated = true, installerRelativePath = Path.GetRelativePath(onlineRoot, installer), installerLaunched = false, runasLaunches = 0 };
        var reportPath = Path.Combine(onlineRoot, "download-verify.json");
        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(online, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(reportPath);
        return;
    }

    if (args.Contains("--signature-debug", StringComparer.Ordinal))
    {
        var bytes = await File.ReadAllBytesAsync(Path.GetFullPath(Path.Combine("build", "audio-routing", "VBCABLE_Driver_Pack45.zip")));
        var debugManifest = CablePackageManifest.LoadPinned();
        var dest = Path.Combine(root, "signature-package");
        var installer = CablePackageVerifier.VerifyAndExtract(bytes, debugManifest, dest);
        var signature = await CableOnboardingService.ReadAuthenticodeAsync(installer, CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(signature));
        CablePackageVerifier.ValidateAuthenticode(debugManifest, new AuthenticodeCheck(signature.Status, signature.Thumbprint, signature.Subject));
        Console.WriteLine("Authenticode acceptance passed.");
        return;
    }

    var archivePath = Path.GetFullPath(Path.Combine("build", "audio-routing", "VBCABLE_Driver_Pack45.zip"));
    var archive = await File.ReadAllBytesAsync(archivePath);
    var manifest = CablePackageManifest.LoadPinned();
    var checks = new List<string>();
    var actualRunas = 0;
    var fakeLauncherCalls = 0;

    Task<CableSignatureResult> FakeValidSignature(string _, CancellationToken __) => Task.FromResult(new CableSignatureResult(
        "Valid", manifest.Installer.SignerThumbprint, "CN=" + manifest.Installer.SignerCommonName + ", O=" + manifest.Installer.SignerCommonName));

    using (var service = NewService(root, new QueueHandler(_ => Ok(archive)), (p, ct) => FakeValidSignature(p, ct),
        (_, _, _) => { fakeLauncherCalls++; return Task.FromResult(0); }))
    {
        var installer = await service.DownloadAndVerifyAsync();
        Ensure(File.Exists(installer), "valid service download extracted installer"); checks.Add("download-extract");
        await service.RevalidateCacheAsync(); checks.Add("cache-revalidation");
        Ensure(fakeLauncherCalls == 0 && actualRunas == 0, "download does not launch installer"); checks.Add("no-implicit-launch");
        await File.WriteAllTextAsync(Path.Combine(service.PackageCacheDirectory, "unexpected.dll"), "extra");
        await ExpectAsync<InvalidDataException>(() => service.RevalidateCacheAsync()); checks.Add("extra-cache-file-rejected");
        File.Delete(Path.Combine(service.PackageCacheDirectory, "unexpected.dll"));
        await File.WriteAllBytesAsync(service.ArchiveCachePath, new byte[10 * 1024 * 1024 + 1]);
        await ExpectAsync<InvalidDataException>(() => service.RevalidateCacheAsync()); checks.Add("oversized-cache-archive-rejected");
    }

    var redirectHandler = new QueueHandler(_ => new HttpResponseMessage(HttpStatusCode.Redirect)
    { Headers = { Location = new Uri("https://example.com/evil.zip") } });
    using (var service = NewService(root, redirectHandler, FakeValidSignature, (_, _, _) => Task.FromResult(0)))
    {
        await ExpectAsync<InvalidDataException>(() => service.DownloadAndVerifyAsync());
        Ensure(redirectHandler.Calls == 1, "foreign redirect was never followed"); checks.Add("foreign-redirect-rejected");
    }

    using (var service = NewService(root, new QueueHandler(_ => Ok(new byte[10 * 1024 * 1024 + 1])), FakeValidSignature, (_, _, _) => Task.FromResult(0)))
    {
        await ExpectAsync<InvalidDataException>(() => service.DownloadAndVerifyAsync()); checks.Add("oversized-response-rejected");
    }

    using (var service = NewService(root, new QueueHandler(async (_, ct) =>
    { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return Ok([]); }), FakeValidSignature, (_, _, _) => Task.FromResult(0)))
    using (var cancel = new CancellationTokenSource(100))
    {
        await ExpectCancellationAsync(() => service.DownloadAndVerifyAsync(cancellationToken: cancel.Token)); checks.Add("download-cancellation");
    }

    using (var service = NewService(root, new QueueHandler(_ => Ok(archive)), (_, _) => Task.FromResult(new CableSignatureResult("NotSigned", "", "")), (_, _, _) => Task.FromResult(0)))
    {
        await ExpectAsync<InvalidDataException>(() => service.DownloadAndVerifyAsync());
        Ensure(!File.Exists(service.ArchiveCachePath) && !Directory.Exists(service.PackageCacheDirectory), "bad signature leaves no accepted cache");
        checks.Add("invalid-signature-rejected");
    }

    using (var service = NewService(root, new QueueHandler(_ => Ok(archive)), FakeValidSignature, (_, _, _) =>
    { fakeLauncherCalls++; throw new Win32Exception(1223); }))
    {
        await service.DownloadAndVerifyAsync();
        Ensure(fakeLauncherCalls == 0, "installer not invoked before explicit consent call"); checks.Add("no-launch-before-consent");
        try { await service.LaunchAfterExplicitConsentAsync(); throw new InvalidOperationException("Expected simulated UAC cancellation."); }
        catch (OperationCanceledException) { }
        Ensure(fakeLauncherCalls == 1 && actualRunas == 0, "simulated UAC cancellation is handled without real elevation"); checks.Add("uac-cancel-simulation");
    }

    var cancelBeforeLaunch = new CancellationTokenSource();
    var cancelSignature = false;
    using (var service = NewService(root, new QueueHandler(_ => Ok(archive)), (path, token) =>
    {
        if (cancelSignature) cancelBeforeLaunch.Cancel();
        return FakeValidSignature(path, token);
    }, (_, _, _) => { fakeLauncherCalls++; return Task.FromResult(0); }))
    {
        await service.DownloadAndVerifyAsync();
        var callsBefore = fakeLauncherCalls;
        cancelSignature = true;
        await ExpectCancellationAsync(() => service.LaunchAfterExplicitConsentAsync(cancelBeforeLaunch.Token));
        Ensure(fakeLauncherCalls == callsBefore, "canceled token does not enter installer launcher"); checks.Add("cancel-before-launcher");
    }
    cancelBeforeLaunch.Dispose();

    var report = new { checks = checks.Count, passed = checks, officialArchiveSha256 = manifest.ArchiveSha256, runasLaunches = actualRunas,
        note = "Service tests use the pinned local official ZIP and injected HTTP/signature/launcher; no installer process or audio endpoint was started." };
    var output = Path.GetFullPath(Path.Combine("build", "audio-routing", "dependency-onboarding-service-tests.json"));
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"PASS {checks.Count}: {string.Join(", ", checks)}");
    Console.WriteLine(output);
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch { }
}

CableOnboardingService NewService(string parent, HttpMessageHandler handler,
    Func<string, CancellationToken, Task<CableSignatureResult>> signature,
    Func<string, string, CancellationToken, Task<int>> launcher)
{
    var program = Path.Combine(parent, "program-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(program);
    return new CableOnboardingService(RuntimePaths.Resolve(program), program, handler, signature, launcher);
}

static HttpResponseMessage Ok(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
static void Ensure(bool condition, string name) { if (!condition) throw new InvalidOperationException("FAIL: " + name); }
static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
static async Task ExpectCancellationAsync(Func<Task> action)
{
    try { await action(); } catch (OperationCanceledException) { return; }
    throw new InvalidOperationException("Expected cancellation.");
}

sealed class QueueHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;
    public int Calls { get; private set; }
    public QueueHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : this((request, _) => Task.FromResult(respond(request))) { }
    public QueueHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    { Calls++; return _respond(request, cancellationToken); }
}
