using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using StudySub.Captions.Core;

namespace StudySub.Captions;

internal sealed record CableOnboardingCheck(DependencyCheckResult Result, bool? CableFound, string InventoryMessage);
internal sealed record CableSignatureResult(string Status, string Thumbprint, string Subject);

/// <summary>Downloads and validates the pinned VB-CABLE package. It never starts the installer without an explicit call.</summary>
internal sealed class CableOnboardingService : IDisposable
{
    private readonly HttpClient _http;
    private readonly Func<string, CancellationToken, Task<CableSignatureResult>> _signatureReader;
    private readonly Func<string, string, CancellationToken, Task<int>> _installerLauncher;
    private readonly RuntimePaths _paths;
    private readonly CablePackageManifest _manifest = CablePackageManifest.LoadPinned();
    private readonly string _cacheRoot;
    private readonly string _archivePath;
    private readonly string _packagePath;
    private readonly string _cacheOwnerMarker;
    private readonly string _helperPath;
    private readonly string _programDirectory;
    private bool _disposed;

    public CableOnboardingService(RuntimePaths paths, string? programDirectory = null,
        HttpMessageHandler? httpHandler = null,
        Func<string, CancellationToken, Task<CableSignatureResult>>? signatureReader = null,
        Func<string, string, CancellationToken, Task<int>>? installerLauncher = null)
    {
        _http = new HttpClient(httpHandler ?? new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true);
        _signatureReader = signatureReader ?? ReadAuthenticodeAsync;
        _installerLauncher = installerLauncher ?? LaunchInstallerAsync;
        _paths = paths;
        var baseDirectory = programDirectory ?? AppContext.BaseDirectory;
        _programDirectory = baseDirectory;
        _cacheRoot = Path.Combine(paths.DataDirectory, "setup-cache", _manifest.PackageId, Guid.NewGuid().ToString("N"));
        _cacheOwnerMarker = Path.Combine(_cacheRoot, UninstallOwnedDataPolicy.CacheMarkerName);
        _archivePath = Path.Combine(_cacheRoot, "VBCABLE_Driver_Pack45.zip");
        _packagePath = Path.Combine(_cacheRoot, "package");
        _helperPath = Path.Combine(baseDirectory, "audio-helper", "StudySub.AudioRelay.exe");
    }

    public async Task<CableOnboardingCheck> CheckAsync(AudioSourceKind source, CancellationToken cancellationToken = default)
    {
        var probe = await DependencyProbe.CheckAsync(source, _programDirectory,
            _paths, async token => await ReadPlaybackDevicesAsync(token).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        return new CableOnboardingCheck(probe.Check, probe.CableFound, probe.InventoryMessage);
    }

    public async Task<string> DownloadAndVerifyAsync(IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (Directory.Exists(_cacheRoot) || File.Exists(_cacheRoot))
            throw new IOException("A cache destination unexpectedly already exists.");
        Directory.CreateDirectory(_cacheRoot);
        await File.WriteAllTextAsync(_cacheOwnerMarker, UninstallOwnedDataPolicy.CacheMarkerContents, cancellationToken).ConfigureAwait(false);

        var temporaryArchive = Path.Combine(_cacheRoot, ".download-" + Guid.NewGuid().ToString("N") + ".partial");
        var temporaryPackage = Path.Combine(_cacheRoot, ".extract-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(_manifest.Limits.TimeoutSeconds));
            progress?.Report("正在从 VB-Audio 官方站点下载固定版本…");
            await DownloadPinnedArchiveAsync(temporaryArchive, timeout.Token).ConfigureAwait(false);
            var bytes = await File.ReadAllBytesAsync(temporaryArchive, timeout.Token).ConfigureAwait(false);
            progress?.Report("正在核对 ZIP 哈希并安全解压审核清单中的文件…");
            var installer = CablePackageVerifier.VerifyAndExtract(bytes, _manifest, temporaryPackage);
            var signature = await _signatureReader(installer, timeout.Token).ConfigureAwait(false);
            CablePackageVerifier.ValidateAuthenticode(_manifest, new AuthenticodeCheck(signature.Status, signature.Thumbprint, signature.Subject));
            File.Move(temporaryArchive, _archivePath);
            Directory.Move(temporaryPackage, _packagePath);
            progress?.Report("官方 ZIP、逐文件哈希与安装器签名均已验证。驱动尚未安装。");
            return InstallerPath;
        }
        catch
        {
            TryDeleteFile(temporaryArchive);
            TryDeleteDirectory(temporaryPackage);
            throw;
        }
    }

    public string InstallerPath => Path.Combine(_packagePath, _manifest.Installer.Path.Replace('/', Path.DirectorySeparatorChar));
    internal string PackageCacheDirectory => _packagePath;
    internal string ArchiveCachePath => _archivePath;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }

    public async Task RevalidateCacheAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_archivePath) || !Directory.Exists(_packagePath))
            throw new FileNotFoundException("未找到已验证的官方安装包缓存，请先下载并验证。");
        var archiveLength = new FileInfo(_archivePath).Length;
        CablePackageDownloadPolicy.ValidateArchiveLength(archiveLength, _manifest.Limits.MaxArchiveBytes);
        var archive = await File.ReadAllBytesAsync(_archivePath, cancellationToken).ConfigureAwait(false);
        var temp = Path.Combine(_cacheRoot, ".recheck-" + Guid.NewGuid().ToString("N"));
        try
        {
            ValidatePackageTree();
            var extractedInstaller = CablePackageVerifier.VerifyAndExtract(archive, _manifest, temp);
            foreach (var file in _manifest.Files)
            {
                var cached = Path.Combine(_packagePath, file.Path.Replace('/', Path.DirectorySeparatorChar));
                var verified = Path.Combine(temp, file.Path.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(cached) || new FileInfo(cached).Length != file.Size ||
                    !await SameHashAsync(cached, verified, cancellationToken).ConfigureAwait(false))
                    throw new InvalidDataException("已缓存安装包文件与审核清单不一致，请重新下载验证。");
            }
            var signature = await _signatureReader(InstallerPath, cancellationToken).ConfigureAwait(false);
            CablePackageVerifier.ValidateAuthenticode(_manifest, new AuthenticodeCheck(signature.Status, signature.Thumbprint, signature.Subject));
            if (!Path.GetFullPath(extractedInstaller).EndsWith(_manifest.Installer.Path.Replace('/', Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装程序路径与审核清单不一致。");
        }
        finally { TryDeleteDirectory(temp); }
    }

    public async Task<bool> LaunchAfterExplicitConsentAsync(CancellationToken cancellationToken = default)
    {
        await RevalidateCacheAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await _installerLauncher(InstallerPath, _packagePath, cancellationToken).ConfigureAwait(false) == 0;
        }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("你取消了 Windows 权限确认；没有启动 VB-CABLE 安装程序。", error, cancellationToken);
        }
    }

    private async Task DownloadPinnedArchiveAsync(string destination, CancellationToken cancellationToken)
    {
        var current = new Uri(_manifest.SourceUrl);
        for (var redirects = 0; ; redirects++)
        {
            CablePackageDownloadPolicy.ValidateOfficialUri(current);
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                CablePackageDownloadPolicy.ValidateRedirectCount(redirects, _manifest.Limits.MaxRedirects);
                if (response.Headers.Location is null) throw new HttpRequestException("VB-Audio 官方下载响应缺少重定向目标地址。");
                current = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(current, response.Headers.Location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length)
                CablePackageDownloadPolicy.ValidateArchiveLength(length, _manifest.Limits.MaxArchiveBytes);
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            var buffer = new byte[64 * 1024];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > _manifest.Limits.MaxArchiveBytes) throw new InvalidDataException("VB-CABLE 下载超过 10 MiB 限制。");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            CablePackageDownloadPolicy.ValidateArchiveLength(total, _manifest.Limits.MaxArchiveBytes);
            return;
        }
    }

    private static async Task<int> LaunchInstallerAsync(string installerPath, string packagePath, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(installerPath)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = packagePath
        };
        using var installer = Process.Start(info) ?? throw new InvalidOperationException("Windows 未能启动 VB-CABLE 安装程序。");
        await installer.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
        return installer.ExitCode;
    }

    private async Task<string[]> ReadPlaybackDevicesAsync(CancellationToken cancellationToken)
    {
        using var process = Process.Start(new ProcessStartInfo(_helperPath, "inventory")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })
            ?? throw new InvalidOperationException("无法启动播放设备枚举。");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try { await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(12), cancellationToken).ConfigureAwait(false); }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            throw;
        }
        if (process.ExitCode != 0) throw new InvalidOperationException("播放设备枚举失败：" + await error.ConfigureAwait(false));
        using var json = JsonDocument.Parse(await output.ConfigureAwait(false));
        return json.RootElement.GetProperty("devices").EnumerateArray()
            .Select(device => device.GetProperty("name").GetString() ?? "").ToArray();
    }

    internal static async Task<CableSignatureResult> ReadAuthenticodeAsync(string path, CancellationToken cancellationToken)
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var powershell = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell)) throw new PlatformNotSupportedException("无法验证安装程序 Authenticode 签名：Windows PowerShell 不存在。");
        const string command = "$ErrorActionPreference='Stop'; try { Import-Module Microsoft.PowerShell.Security -ErrorAction Stop; $target=$env:STUDYSUB_AUTHENTICODE_TARGET; if (!(Test-Path -LiteralPath $target -PathType Leaf)) { throw 'Target installer file does not exist.' }; $s=Get-AuthenticodeSignature -LiteralPath $target; [pscustomobject]@{Status=[string]$s.Status;Thumbprint=[string]$s.SignerCertificate.Thumbprint;Subject=[string]$s.SignerCertificate.Subject}|ConvertTo-Json -Compress } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }";
        var start = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", command }
        };
        start.Environment["STUDYSUB_AUTHENTICODE_TARGET"] = Path.GetFullPath(path);
        start.Environment["PSModulePath"] = Path.Combine(system, "WindowsPowerShell", "v1.0", "Modules");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法运行 Windows 签名验证。");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        try { await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false); }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        if (process.ExitCode != 0) throw new InvalidDataException("Windows 无法完成 Authenticode 验证：" + await stderr.ConfigureAwait(false));
        var signatureJson = await stdout.ConfigureAwait(false);
        using var document = JsonDocument.Parse(signatureJson);
        var signature = document.RootElement;
        return new CableSignatureResult(
            signature.GetProperty("Status").GetString() ?? "",
            signature.GetProperty("Thumbprint").GetString() ?? "",
            signature.GetProperty("Subject").GetString() ?? "");
    }

    private static async Task<bool> SameHashAsync(string left, string right, CancellationToken cancellationToken)
    {
        await using var leftStream = File.OpenRead(left);
        await using var rightStream = File.OpenRead(right);
        var leftHash = await SHA256.HashDataAsync(leftStream, cancellationToken).ConfigureAwait(false);
        var rightHash = await SHA256.HashDataAsync(rightStream, cancellationToken).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }

    private void ValidatePackageTree()
    {
        var expected = _manifest.Files.Select(file => file.Path.Replace('/', Path.DirectorySeparatorChar))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = Path.GetFullPath(_packagePath);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("缓存安装包根目录是链接或重解析点。");
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("缓存安装包中发现链接或重解析点。");
                if ((attributes & FileAttributes.Directory) != 0) { pending.Push(entry); continue; }
                var relative = Path.GetRelativePath(root, entry);
                if (!expected.Contains(relative) || !actual.Add(relative))
                    throw new InvalidDataException("缓存安装包包含未审核文件或重复路径。");
            }
        }
        if (!actual.SetEquals(expected)) throw new InvalidDataException("缓存安装包文件集与审核清单不一致。");
    }

    private static void TryDeleteFile(string path) { try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    private static void TryDeleteDirectory(string path) { try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}
