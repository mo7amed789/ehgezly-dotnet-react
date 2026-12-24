using System.Net;

namespace EhGezly.Api.Services;

/// <summary>
/// Shape-only validation for externally hosted image URLs (clinic location
/// photos, doctor photo). The project has no safe upload pipeline, so images
/// are https URLs only and the server NEVER fetches them — a stored URL
/// cannot be used for SSRF from this host. Rejected: non-https, credentials,
/// non-443 ports, localhost/internal names, any IP literal (private,
/// loopback, link-local, or public — a real image host has a DNS name),
/// numeric-host tricks, and svg/executable/script extensions in the path.
/// </summary>
public static class SafeImageUrl
{
    public const int MaxLength = 1000;

    private static readonly string[] BlockedExtensions =
    {
        ".svg", ".exe", ".dll", ".com", ".scr", ".msi", ".bat", ".cmd", ".ps1",
        ".sh", ".js", ".mjs", ".html", ".htm", ".php", ".asp", ".aspx", ".jsp",
        ".jar", ".swf", ".xhtml", ".xml"
    };

    /// <summary>Hosts whose images are typically pulled/hotlinked without
    /// rights (Facebook/Instagram/Google CDNs and Maps imagery). Mirrors the
    /// frontend list in clinicPhotos.ts; applied to clinic photos.</summary>
    private static readonly string[] RightsBlockedHostSuffixes =
    {
        "facebook.com", "fbcdn.net", "cdninstagram.com", "instagram.com",
        "googleusercontent.com", "ggpht.com", "maps.googleapis.com",
        "maps.gstatic.com", "streetviewpixels-pa.googleapis.com"
    };

    public static bool IsSafePublicHttps(string? raw, bool blockRightsHosts = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var url = raw.Trim();
        if (url.Length is < 12 or > MaxLength) return false;
        if (url.Any(char.IsWhiteSpace) || url.Any(char.IsControl)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (uri.Port != 443) return false; // explicit non-standard port
        var path = uri.AbsolutePath.ToLowerInvariant();
        if (BlockedExtensions.Any(ext => path.EndsWith(ext, StringComparison.Ordinal)))
            return false;
        var host = uri.Host.Trim().ToLowerInvariant();
        if (host.Length is < 4 or > 253) return false;
        if (host.EndsWith('.')) return false;
        if (IPAddress.TryParse(host, out _)) return false; // any IP literal
        if (host.All(c => char.IsDigit(c) || c == '.')) return false;
        if (!host.Contains('.')) return false; // single-label / intranet name
        if (host is "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal))
            return false;
        foreach (var suffix in new[]
                 { ".local", ".internal", ".intranet", ".lan", ".home", ".corp", ".private" })
            if (host.EndsWith(suffix, StringComparison.Ordinal)) return false;
        if (blockRightsHosts && RightsBlockedHostSuffixes.Any(suffix =>
                host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal)))
            return false;
        foreach (var label in host.Split('.'))
        {
            if (label.Length is 0 or > 63) return false;
            if (label.StartsWith('-') || label.EndsWith('-')) return false;
            if (!label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
        }
        var tld = host[(host.LastIndexOf('.') + 1)..];
        return tld.Length >= 2 && tld.All(char.IsAsciiLetter);
    }
}
