using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Storage;

namespace SunLog.Server.Security;

/// <summary>
/// Stateless HMAC-SHA256 user authentication &amp; RBAC authorization service.
/// Uses a CSPRNG persistent signing secret (never derived from InitialAdminPassword)
/// and embeds a password-hash security stamp so password changes/resets immediately revoke old tokens.
/// </summary>
public sealed class UserAuthService
{
    public const string CookieName = "sunlog_session";
    public const string HttpContextUserKey = "SunLog.CurrentUser";
    public const string HttpContextTokenExpiryKey = "SunLog.TokenExpiryUnix";
    public const string McpTokenPrefix = "sl_mcp_";
    private const string SigningSecretSettingKey = "security.token_signing_secret";

    private readonly bool _disableAuth;
    private readonly string? _configuredSecret;
    private byte[] _signingKey;
    private volatile DefaultPasswordCacheEntry? _defaultAdminPwdCache;

    public bool IsAuthEnabled => !_disableAuth;

    public UserAuthService(SunLogSecurityOptions options)
    {
        _disableAuth = options.DisableAuth;
        _configuredSecret = string.IsNullOrWhiteSpace(options.TokenSecret) ? null : options.TokenSecret.Trim();
        // Safe random ephemeral fallback until InitializeSigningKeyAsync loads/persists the durable key
        _signingKey = _configuredSecret is not null
            ? SHA256.HashData(Encoding.UTF8.GetBytes(_configuredSecret))
            : RandomNumberGenerator.GetBytes(32);
    }

    /// <summary>
    /// Ensures a durable CSPRNG signing key is loaded from or persisted to the metadata store
    /// when SUNLOG_TOKEN_SECRET is not explicitly configured.
    /// </summary>
    public async Task InitializeSigningKeyAsync(ISunLogMetadataStore meta, CancellationToken ct = default)
    {
        if (_configuredSecret is not null)
            return;

        try
        {
            var existing = await meta.GetSettingAsync(SigningSecretSettingKey, ct);
            if (!string.IsNullOrWhiteSpace(existing))
            {
                _signingKey = SHA256.HashData(Encoding.UTF8.GetBytes(existing));
                return;
            }

            var generated = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await meta.TrySetSettingIfAbsentAsync(SigningSecretSettingKey, generated, ct);
            // Re-read canonical persisted secret so multi-replica cold starts converge on the same key
            var canonical = await meta.GetSettingAsync(SigningSecretSettingKey, ct) ?? generated;
            _signingKey = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        }
        catch (Exception)
        {
            // Keep process CSPRNG key if metadata store doesn't persist settings
        }
    }

    public string IssueToken(UserAccount user, TimeSpan? lifetime = null)
    {
        var exp = DateTimeOffset.UtcNow.Add(lifetime ?? TimeSpan.FromDays(7)).ToUnixTimeSeconds();
        var stamp = ComputeUserStamp(user);
        var payload = $"v2.{user.Id}.{exp}.{stamp}";
        var sig = ComputeSignature(payload);
        return $"{payload}.{sig}";
    }

    public (string? UserId, string? Stamp, long? ExpiresAtUnix) ValidateAndExtractToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return (null, null, null);
        var parts = token.Split('.');
        if (parts.Length != 5 || parts[0] != "v2" || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var exp))
            return (null, null, null);

        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp)
            return (null, null, null);

        var payload = $"{parts[0]}.{parts[1]}.{parts[2]}.{parts[3]}";
        var expectedSig = ComputeSignature(payload);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(parts[4]),
                Encoding.UTF8.GetBytes(expectedSig)))
            return (null, null, null);

        return (parts[1], parts[3], exp);
    }

    public bool IsUsingDefaultAdminPassword(UserAccount user)
    {
        if (!IsAuthEnabled || !string.Equals(user.Username, "admin", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrEmpty(user.PasswordHash))
            return false;

        var cached = _defaultAdminPwdCache;
        if (cached is not null && string.Equals(cached.PasswordHash, user.PasswordHash, StringComparison.Ordinal))
            return cached.IsDefault;

        var isDefault = PasswordHasher.Verify("admin123", user.PasswordHash);
        _defaultAdminPwdCache = new DefaultPasswordCacheEntry(user.PasswordHash, isDefault);
        return isDefault;
    }

    public static string GenerateMcpToken()
    {
        var raw = Convert.ToBase64String(RandomNumberGenerator.GetBytes(30))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        return $"{McpTokenPrefix}{raw}";
    }

    public static string HashMcpToken(string rawToken)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken.Trim())));

    public static string BuildMcpTokenPrefix(string rawToken)
        => rawToken.Length > 18 ? $"{rawToken[..13]}••••{rawToken[^4..]}" : rawToken;

    public async Task<UserAccount?> ResolveRequestUserAsync(
        HttpRequest request,
        ISunLogMetadataStore meta,
        CancellationToken ct,
        bool allowMcpToken = false)
    {
        if (_disableAuth)
        {
            return new UserAccount
            {
                Id = "usr-admin",
                Username = "admin",
                DisplayName = "系统管理员",
                Role = UserRole.Admin,
                Enabled = true
            };
        }

        string? token = allowMcpToken ? request.Headers["X-SunLog-Mcp-Token"].FirstOrDefault()?.Trim() : null;
        if (string.IsNullOrWhiteSpace(token))
            token = request.Headers["X-SunLog-Token"].FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            var auth = request.Headers.Authorization.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                token = auth[7..].Trim();
        }
        if (string.IsNullOrWhiteSpace(token))
            request.Cookies.TryGetValue(CookieName, out token);

        if (string.IsNullOrWhiteSpace(token))
            return null;

        // Per-user personal MCP credentials (sl_mcp_*) are strictly scoped to /mcp endpoints
        if (token.StartsWith(McpTokenPrefix, StringComparison.Ordinal))
        {
            if (!allowMcpToken)
                return null;

            var record = await meta.GetUserMcpTokenByHashAsync(HashMcpToken(token), ct);
            if (record is null)
                return null;

            var owner = await meta.GetUserByIdAsync(record.UserId, ct);
            if (owner is not { Enabled: true })
                return null;

            var now = DateTimeOffset.UtcNow;
            if (record.LastUsedAt is null || (now - record.LastUsedAt.Value) >= TimeSpan.FromMinutes(1))
            {
                try { await meta.UpdateUserMcpTokenLastUsedAsync(record.Id, now, ct); }
                catch (Exception) { }
            }

            return owner;
        }

        var (userId, tokenStamp, expUnix) = ValidateAndExtractToken(token);
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(tokenStamp))
            return null;

        var user = await meta.GetUserByIdAsync(userId, ct);
        if (user is not { Enabled: true })
            return null;

        // Verify password-hash security stamp so password change/reset immediately revokes old tokens
        var currentStamp = ComputeUserStamp(user);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(tokenStamp),
                Encoding.UTF8.GetBytes(currentStamp)))
            return null;

        if (expUnix.HasValue)
            request.HttpContext.Items[HttpContextTokenExpiryKey] = expUnix.Value;

        return user;
    }

    public static UserAccount GetRequiredUser(HttpContext ctx)
    {
        if (ctx.Items.TryGetValue(HttpContextUserKey, out var obj) && obj is UserAccount user)
            return user;
        throw new UnauthorizedAccessException("Missing authenticated user context.");
    }

    public static bool IsAdmin(UserAccount user) => user.Role == UserRole.Admin;

    public static bool CanWriteIssues(UserAccount user) => user.Role >= UserRole.Developer;

    public static bool CanAccessProject(UserAccount user, string projectId)
        => user.Role == UserRole.Admin
        || user.ProjectIds.Contains(projectId, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves effective project filter for a caller.
    /// Returns (Allowed=false) when non-admin requests a forbidden projectId.
    /// </summary>
    public static (bool Allowed, string? EffectiveProjectId, HashSet<string>? AllowedSet) ResolveProjectScope(
        UserAccount user,
        string? requestedProjectId)
    {
        if (user.Role == UserRole.Admin)
            return (true, string.IsNullOrWhiteSpace(requestedProjectId) ? null : requestedProjectId, null);

        var allowed = new HashSet<string>(user.ProjectIds, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(requestedProjectId))
        {
            if (!allowed.Contains(requestedProjectId))
                return (false, null, allowed);
            return (true, requestedProjectId, allowed);
        }

        if (allowed.Count == 1)
            return (true, allowed.First(), allowed);

        return (true, null, allowed);
    }

    private string ComputeUserStamp(UserAccount user)
    {
        using var hmac = new HMACSHA256(_signingKey);
        var material = Encoding.UTF8.GetBytes($"stamp:{user.Id}:{user.PasswordHash}:{(int)user.Role}");
        return Convert.ToHexStringLower(hmac.ComputeHash(material))[..16];
    }

    private string ComputeSignature(string payload)
    {
        using var hmac = new HMACSHA256(_signingKey);
        return Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }
}
