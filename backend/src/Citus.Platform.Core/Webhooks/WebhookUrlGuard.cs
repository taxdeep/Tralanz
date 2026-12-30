using System.Net;
using System.Net.Sockets;

namespace Citus.Platform.Core.Webhooks;

public sealed class WebhookUrlGuardOptions
{
    public const string SectionName = "Platform:Webhooks";

    /// <summary>Only for isolated/test environments. Production requires https.</summary>
    public bool AllowHttp { get; set; }

    /// <summary>Extra hostnames explicitly allowed even when they resolve to private IPs.</summary>
    public string[] AllowedHosts { get; set; } = [];

    public int TimeoutSeconds { get; set; } = 10;

    public bool IsHostAllowed(string host) =>
        AllowedHosts.Any(h => string.Equals(h.Trim(), host, StringComparison.OrdinalIgnoreCase));
}

public interface IWebhookDnsResolver
{
    Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken = default);
}

public sealed class SystemWebhookDnsResolver : IWebhookDnsResolver
{
    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(
        string host,
        CancellationToken cancellationToken = default) =>
        await Dns.GetHostAddressesAsync(host, cancellationToken);
}

/// <summary>
/// SSRF guard for webhook target URLs. Validates scheme, shape and resolved
/// addresses before every outbound request (DNS is re-checked per delivery,
/// not only at subscription creation, because DNS may change).
/// </summary>
public static class WebhookUrlGuard
{
    public const int MaxUrlLength = 2048;

    public static string? ValidateSyntax(string? rawUrl, WebhookUrlGuardOptions options, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return "Target URL is required.";
        }

        var value = rawUrl.Trim();
        if (value.Length > MaxUrlLength)
        {
            return "Target URL is too long.";
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed))
        {
            return "Target URL is not a valid absolute URL.";
        }

        var isHttps = string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps && !(isHttp && options.AllowHttp))
        {
            return options.AllowHttp
                ? "Target URL must use http or https."
                : "Target URL must use https (http is disabled); contact the administrator to enable it for testing.";
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            return "Target URL must not contain credentials.";
        }

        if (string.IsNullOrWhiteSpace(parsed.Host))
        {
            return "Target URL must contain a host.";
        }

        if (!parsed.IsDefaultPort && parsed.Port < 1)
        {
            return "Target URL has an invalid port.";
        }

        // Reject obsolete Uri escaping tricks and fragments on the target.
        if (!string.IsNullOrEmpty(parsed.Fragment))
        {
            return "Target URL must not contain a fragment.";
        }

        uri = parsed;
        return null;
    }

    public static async Task<string?> ValidateResolvedAsync(
        Uri uri,
        WebhookUrlGuardOptions options,
        IWebhookDnsResolver resolver,
        CancellationToken cancellationToken = default)
    {
        var syntaxError = ValidateSyntax(uri.ToString(), options, out var parsed);
        if (syntaxError is not null || parsed is null)
        {
            return syntaxError;
        }

        if (options.IsHostAllowed(parsed.Host))
        {
            return null;
        }

        var addresses = await resolver.ResolveAsync(parsed.Host, cancellationToken);
        if (addresses.Count == 0)
        {
            return "Target URL host could not be resolved.";
        }

        if (addresses.Any(IsDisallowedAddress))
        {
            return "Target URL resolves to a loopback, private, link-local or reserved address.";
        }

        return null;
    }

    public static bool IsDisallowedAddress(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 127 || b[0] == 0 || b[0] >= 224)
            {
                return true; // loopback, 0.0.0.0/8, multicast/reserved
            }

            if (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                (b[0] == 192 && b[1] == 168))
            {
                return true; // RFC1918 private
            }

            if (b[0] == 169 && b[1] == 254)
            {
                return true; // link-local / cloud metadata
            }

            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
            {
                return true; // CGNAT 100.64/10
            }

            if ((b[0] == 192 && b[1] == 0 && b[2] == 0) ||
                (b[0] == 192 && b[1] == 0 && b[2] == 2) ||
                (b[0] == 198 && (b[1] == 18 || b[1] == 19)) ||
                (b[0] == 198 && b[1] == 51 && b[2] == 100) ||
                (b[0] == 203 && b[1] == 0 && b[2] == 113))
            {
                return true; // IETF protocol / documentation ranges
            }

            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            var isLinkLocal = b[0] == 0xFE && (b[1] & 0xC0) == 0x80; // fe80::/10
            var isSiteLocal = b[0] == 0xFE && (b[1] & 0xC0) == 0xC0; // fec0::/10 (deprecated)
            if (IPAddress.IsLoopback(address) || isLinkLocal || isSiteLocal ||
                b[0] == 0xFF || b.All(x => x == 0))
            {
                return true;
            }

            if ((b[0] & 0xFE) == 0xFC)
            {
                return true; // fc00::/7 unique local
            }

            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8)
            {
                return true; // 2001:db8::/32 documentation
            }

            return false;
        }

        return true; // unknown family: fail closed
    }
}
