using System.Security.Cryptography;
using System.Text;
using SunLog.Core.Models;

namespace SunLog.Server.Security;

/// <summary>
/// Optional stateless HMAC-SHA256 admin authentication guard.
/// When SUNLOG_ADMIN_PASSWORD is empty (default), SunLog runs in zero-config open mode.
/// When configured, all console management APIs and /mcp require a valid signed session token.
/// </summary>
public sealed class AdminAuthService
{
    public const string CookieName = "sunlog_session";
    private readonly byte[]? _passwordBytes;
    private readonly byte[] _signingKey;

    public bool IsAuthEnabled => _passwordBytes is { Length: > 0 };

    public AdminAuthService(SunLogSecurityOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.AdminPassword))
        {
            _passwordBytes = Encoding.UTF8.GetBytes(options.AdminPassword);
            _signingKey = SHA256.HashData(Encoding.UTF8.GetBytes($"sunlog-hmac-v1:{options.AdminPassword}"));
        }
        else
        {
            _signingKey = RandomNumberGenerator.GetBytes(32);
        }
    }

    public bool VerifyPassword(string? candidate)
    {
        if (!IsAuthEnabled) return true;
        if (string.IsNullOrEmpty(candidate)) return false;
        var candidateBytes = Encoding.UTF8.GetBytes(candidate);
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(candidateBytes),
            SHA256.HashData(_passwordBytes!));
    }

    public string IssueToken(TimeSpan? lifetime = null)
    {
        var exp = DateTimeOffset.UtcNow.Add(lifetime ?? TimeSpan.FromDays(7)).ToUnixTimeSeconds();
        var payload = $"admin.{exp}";
        var sig = ComputeSignature(payload);
        return $"{payload}.{sig}";
    }

    public bool ValidateToken(string? token)
    {
        if (!IsAuthEnabled) return true;
        if (string.IsNullOrWhiteSpace(token)) return false;

        var parts = token.Split('.');
        if (parts.Length != 3 || parts[0] != "admin" || !long.TryParse(parts[1], out var exp))
            return false;

        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp)
            return false;

        var expectedSig = ComputeSignature($"{parts[0]}.{parts[1]}");
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(parts[2]),
            Encoding.UTF8.GetBytes(expectedSig));
    }

    public bool IsRequestAuthenticated(HttpRequest request)
    {
        if (!IsAuthEnabled) return true;

        var headerToken = request.Headers["X-SunLog-Admin-Token"].FirstOrDefault();
        if (ValidateToken(headerToken)) return true;

        var auth = request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var raw = auth[7..].Trim();
            if (ValidateToken(raw) || VerifyPassword(raw))
                return true;
        }

        if (request.Cookies.TryGetValue(CookieName, out var cookieToken) && ValidateToken(cookieToken))
            return true;

        return false;
    }

    private string ComputeSignature(string payload)
    {
        using var hmac = new HMACSHA256(_signingKey);
        return Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }
}
