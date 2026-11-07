using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace StudySub.Captions.Core;

public sealed record CablePackageLimits(int MaxRedirects, int TimeoutSeconds, int MaxArchiveBytes, int MaxExpandedBytes, int MaxEntries);
public sealed record CablePackageFile(string Path, long Size, string Sha256);
public sealed record CablePackageInstaller(string Path, string Sha256, string SignerThumbprint, string SignerCommonName);
public sealed record CablePackageManifest(
    int SchemaVersion,
    string PackageId,
    string SourceUrl,
    string ArchiveSha256,
    CablePackageLimits Limits,
    CablePackageInstaller Installer,
    IReadOnlyList<CablePackageFile> Files)
{
    public static CablePackageManifest LoadPinned()
    {
        var assembly = typeof(CablePackageManifest).Assembly;
        var resourceName = assembly.GetManifestResourceNames().SingleOrDefault(name =>
            name.EndsWith("vb-cable-pack45-manifest.json", StringComparison.Ordinal));
        if (resourceName is null) throw new InvalidOperationException("VB-CABLE package manifest is missing from the application.");
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("VB-CABLE package manifest cannot be opened.");
        var manifest = JsonSerializer.Deserialize<CablePackageManifest>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("VB-CABLE package manifest is invalid.");
        if (manifest.PackageId != "vb-audio-cable-pack45" ||
            manifest.SourceUrl != "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack45.zip" ||
            !manifest.ArchiveSha256.Equals("b950e39f01af1d04ea623c8f6d8eb9b6ea5c477c637295fabf20631c85116bfb", StringComparison.OrdinalIgnoreCase) ||
            manifest.Limits != new CablePackageLimits(3, 90, 10 * 1024 * 1024, 20 * 1024 * 1024, 64) ||
            manifest.Installer.Path != "VBCABLE_Setup_x64.exe" ||
            !manifest.Installer.Sha256.Equals("734c35dfa6d98f48782a451633ceb471166ec70d60482fd89a1123d0ee3c4f41", StringComparison.OrdinalIgnoreCase) ||
            !manifest.Installer.SignerThumbprint.Equals("A77952D93229D0EC36E2543081EEA7D125732B9C", StringComparison.OrdinalIgnoreCase) ||
            manifest.Installer.SignerCommonName != "BUREL VINCENT Entrepreneur individuel")
            throw new InvalidDataException("VB-CABLE package manifest does not match the pinned official package.");
        return manifest;
    }
}

public sealed record AuthenticodeCheck(string Status, string Thumbprint, string Subject);

public static class CablePackageVerifier
{
    public static string VerifyAndExtract(ReadOnlyMemory<byte> archiveBytes, CablePackageManifest manifest, string destination)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ValidateManifest(manifest);
        if (archiveBytes.Length <= 0 || archiveBytes.Length > manifest.Limits.MaxArchiveBytes)
            throw new InvalidDataException("VB-CABLE archive size is outside the permitted limit.");
        var archiveHash = Convert.ToHexString(SHA256.HashData(archiveBytes.Span));
        if (!archiveHash.Equals(manifest.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("VB-CABLE archive SHA-256 does not match the pinned package.");
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("Extraction destination already exists.");

        var expected = manifest.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var created = false;
        try
        {
            using var memory = new MemoryStream(archiveBytes.ToArray(), writable: false);
            using var archive = new ZipArchive(memory, ZipArchiveMode.Read, leaveOpen: false);
            var entries = archive.Entries;
            if (entries.Count == 0 || entries.Count > manifest.Limits.MaxEntries)
                throw new InvalidDataException("VB-CABLE archive entry count is outside the permitted limit.");

            long expanded = 0;
            foreach (var entry in entries)
            {
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                    throw new InvalidDataException("VB-CABLE archive contains an unapproved directory entry.");
                ValidateRelativePath(entry.FullName);
                if (!seen.Add(entry.FullName))
                    throw new InvalidDataException("VB-CABLE archive contains duplicate or case-colliding paths.");
                if (!expected.TryGetValue(entry.FullName, out var file))
                    throw new InvalidDataException("VB-CABLE archive contains a file not present in the reviewed manifest.");
                if (IsLinkOrReparsePoint(entry))
                    throw new InvalidDataException("VB-CABLE archive contains a link or reparse-point entry.");
                if (entry.Length < 0 || entry.Length != file.Size)
                    throw new InvalidDataException("VB-CABLE archive entry size does not match the reviewed manifest.");
                expanded = checked(expanded + entry.Length);
                if (expanded > manifest.Limits.MaxExpandedBytes)
                    throw new InvalidDataException("VB-CABLE expanded contents exceed the permitted limit.");
            }
            if (seen.Count != expected.Count)
                throw new InvalidDataException("VB-CABLE archive is missing reviewed manifest files.");

            var root = Path.GetFullPath(destination);
            var rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            Directory.CreateDirectory(root);
            created = true;
            foreach (var entry in entries)
            {
                var target = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("VB-CABLE archive path escaped its extraction directory.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var source = entry.Open();
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[64 * 1024];
                long written = 0;
                int count;
                while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    written += count;
                    if (written > manifest.Limits.MaxExpandedBytes || written > expected[entry.FullName].Size)
                        throw new InvalidDataException("VB-CABLE archive entry expanded beyond its reviewed size.");
                    hash.AppendData(buffer, 0, count);
                    output.Write(buffer, 0, count);
                }
                var actual = Convert.ToHexString(hash.GetHashAndReset());
                if (written != expected[entry.FullName].Size || !actual.Equals(expected[entry.FullName].Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("VB-CABLE archive file hash does not match the reviewed manifest.");
            }
            return Path.GetFullPath(Path.Combine(root, manifest.Installer.Path.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch
        {
            if (created)
            {
                try { Directory.Delete(destination, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    public static void ValidateAuthenticode(CablePackageManifest manifest, AuthenticodeCheck signature)
    {
        if (!string.Equals(signature.Status, "Valid", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(NormalizeThumbprint(signature.Thumbprint), NormalizeThumbprint(manifest.Installer.SignerThumbprint), StringComparison.OrdinalIgnoreCase) ||
            !HasExpectedCommonName(signature.Subject, manifest.Installer.SignerCommonName))
            throw new InvalidDataException("VB-CABLE installer signature is invalid or belongs to an unexpected signer.");
    }

    public static void ValidateRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith('/') || path.StartsWith('\\') || path.Contains('\\') ||
            path.Contains(':') || Path.IsPathRooted(path))
            throw new InvalidDataException("VB-CABLE archive contains an absolute or unsupported path.");
        foreach (var part in path.Split('/'))
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(char.IsControl))
                throw new InvalidDataException("VB-CABLE archive contains an unsafe path component.");
        }
    }

    private static void ValidateManifest(CablePackageManifest manifest)
    {
        if (manifest.SchemaVersion != 1 || manifest.PackageId != "vb-audio-cable-pack45" ||
            manifest.Limits.MaxRedirects is < 0 or > 3 || manifest.Limits.TimeoutSeconds is < 1 or > 90 ||
            manifest.Limits.MaxArchiveBytes is <= 0 or > 10 * 1024 * 1024 ||
            manifest.Limits.MaxExpandedBytes is <= 0 or > 20 * 1024 * 1024 ||
            manifest.Limits.MaxEntries is <= 0 or > 64 || manifest.Files.Count == 0)
            throw new InvalidDataException("VB-CABLE package manifest is outside the supported policy.");
        ValidateRelativePath(manifest.Installer.Path);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            ValidateRelativePath(file.Path);
            if (!paths.Add(file.Path) || file.Size < 0 || !IsSha256(file.Sha256))
                throw new InvalidDataException("VB-CABLE package manifest contains invalid file entries.");
        }
        if (!paths.Contains(manifest.Installer.Path) || !IsSha256(manifest.ArchiveSha256) || !IsSha256(manifest.Installer.Sha256))
            throw new InvalidDataException("VB-CABLE package manifest is incomplete.");
        var installerFile = manifest.Files.Single(file => file.Path.Equals(manifest.Installer.Path, StringComparison.Ordinal));
        if (!installerFile.Sha256.Equals(manifest.Installer.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("VB-CABLE installer hash does not match its reviewed file entry.");
    }

    private static bool IsLinkOrReparsePoint(ZipArchiveEntry entry)
    {
        var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        var isUnixLink = unixMode == 0xA000;
        var windowsAttributes = (FileAttributes)(entry.ExternalAttributes & 0xFFFF);
        return isUnixLink || (windowsAttributes & FileAttributes.ReparsePoint) != 0;
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    private static string NormalizeThumbprint(string value) => new(value.Where(c => !char.IsWhiteSpace(c)).ToArray());
    private static bool HasExpectedCommonName(string subject, string commonName)
    {
        var expected = "CN=" + commonName;
        return subject.Split(',').Select(part => part.Trim()).Any(part => part.Equals(expected, StringComparison.OrdinalIgnoreCase));
    }
}
