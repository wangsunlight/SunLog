using System.Net;
using System.Net.Sockets;

namespace SunLog.Core.Security;

/// <summary>
/// SSRF protection guard for outbound alert webhooks.
/// Enforces HTTP(S) schemes, blocks loopback/link-local/RFC1918/ULA/CGNAT/cloud-metadata IPs,
/// and provides a hardened SocketsHttpHandler whose ConnectCallback prevents DNS-rebinding &amp; redirect attacks.
/// </summary>
public static class AlertWebhookGuard
{
    public static (bool IsValid, string? Error) ValidateUrlFormat(string? rawUrl, bool allowPrivateHosts = false)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return (false, "Webhook 地址不能为空");

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return (false, "Webhook 地址格式无效");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return (false, "Webhook 仅允许 http 或 https 协议");

        if (!string.IsNullOrEmpty(uri.UserInfo))
            return (false, "Webhook 地址不允许包含内嵌凭据");

        if (string.IsNullOrWhiteSpace(uri.Host))
            return (false, "Webhook 缺少有效主机名");

        if (allowPrivateHosts)
            return (true, null);

        var host = uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host is "localhost" or "localhost.localdomain" or "metadata.google.internal"
            || host.EndsWith(".localhost", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal))
            return (false, "出于 SSRF 安全防护，禁止向本机或内网保留域名发送 Webhook");

        if (IPAddress.TryParse(host, out var literalIp) && IsPrivateOrReserved(literalIp))
            return (false, "出于 SSRF 安全防护，禁止向内网、回环或云元数据 IP 发送 Webhook");

        return (true, null);
    }

    public static HttpClient CreateHardenedHttpClient(bool allowPrivateHosts = false, TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = async (context, ct) =>
            {
                var host = context.DnsEndPoint.Host;
                var port = context.DnsEndPoint.Port;

                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out var ip))
                {
                    addresses = [ip];
                }
                else
                {
                    addresses = await Dns.GetHostAddressesAsync(host, ct);
                }

                if (addresses.Length == 0)
                    throw new InvalidOperationException("目标主机无法解析");

                if (!allowPrivateHosts)
                {
                    foreach (var addr in addresses)
                    {
                        if (IsPrivateOrReserved(addr))
                            throw new InvalidOperationException("已拦截对内网/回环/云元数据地址的出站请求");
                    }
                }

                Exception? lastEx = null;
                foreach (var addr in addresses)
                {
                    var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(addr, port, ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        lastEx = ex;
                    }
                }

                throw lastEx ?? new SocketException((int)SocketError.HostUnreachable);
            }
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(10)
        };
    }

    public static bool IsPrivateOrReserved(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            if (b[0] == 0) return true;                                  // 0.0.0.0/8 ("this" network)
            if (b[0] == 10) return true;                                 // 10.0.0.0/8 (RFC1918)
            if (b[0] == 100 && (b[1] & 0xC0) == 64) return true;         // 100.64.0.0/10 (CGNAT)
            if (b[0] == 127) return true;                                // 127.0.0.0/8 (Loopback)
            if (b[0] == 169 && b[1] == 254) return true;                 // 169.254.0.0/16 (Link-local / Cloud IMDS)
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;    // 172.16.0.0/12 (RFC1918)
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return true;      // 192.0.0.0/24
            if (b[0] == 192 && b[1] == 168) return true;                 // 192.168.0.0/16 (RFC1918)
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true;  // 198.18.0.0/15 (Benchmark)
            if (b[0] >= 224) return true;                                // Multicast & reserved
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback))
                return true;
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6Teredo)
                return true;
            var b = address.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // fc00::/7 Unique Local Address (ULA)
            if (b[0] == 0x01 && b[1] == 0x00 && b[2] == 0 && b[3] == 0 && b[4] == 0 && b[5] == 0 && b[6] == 0 && b[7] == 0)
                return true; // 100::/64 discard prefix
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8)
                return true; // 2001:db8::/32 documentation
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4] == 0x00 && b[5] == 0x01)
                return true; // 64:ff9b:1::/48 local-use NAT64 (RFC 8215)

            // Transition / IPv4-embedding IPv6 prefixes: validate embedded IPv4 address recursively
            // - 64:ff9b::/96 (NAT64 well-known, RFC 6052)
            // - ::/96 (deprecated IPv4-compatible)
            // - ::ffff:0:0:0/96 (IPv4-translated, RFC 2765)
            var isNat64 = b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4..12].All(x => x == 0);
            var isIpv4Compat = b[0..12].All(x => x == 0);
            var isIpv4Translated = b[0..8].All(x => x == 0) && b[8] == 0xff && b[9] == 0xff && b[10] == 0 && b[11] == 0;
            if (isNat64 || isIpv4Compat || isIpv4Translated)
                return IsPrivateOrReserved(new IPAddress(b[12..16]));

            // - 2002::/16 (6to4, RFC 3056 — embeds IPv4 in bytes 2..5)
            if (b[0] == 0x20 && b[1] == 0x02)
                return IsPrivateOrReserved(new IPAddress(b[2..6]));

            return false;
        }

        return true;
    }
}
