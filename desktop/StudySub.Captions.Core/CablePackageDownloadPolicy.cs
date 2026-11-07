namespace StudySub.Captions.Core;

public static class CablePackageDownloadPolicy
{
    public const string OfficialDownloadHost = "download.vb-audio.com";

    public static void ValidateOfficialUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IdnHost.Equals(OfficialDownloadHost, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("VB-CABLE 下载只允许官方 HTTPS 下载主机。");
    }

    public static void ValidateRedirectCount(int redirectsFollowed, int maximum)
    {
        if (redirectsFollowed < 0 || maximum is < 0 or > 3 || redirectsFollowed >= maximum)
            throw new InvalidDataException("VB-CABLE 官方下载重定向超过允许次数。");
    }

    public static void ValidateArchiveLength(long length, int maximum)
    {
        if (length <= 0 || maximum is <= 0 or > 10 * 1024 * 1024 || length > maximum)
            throw new InvalidDataException("VB-CABLE 下载大小不在允许范围内。");
    }
}
