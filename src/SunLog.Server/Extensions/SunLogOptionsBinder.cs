using System.Globalization;
using SunLog.Core.Models;

namespace SunLog.Server.Extensions;

/// <summary>
/// Binds SunLog storage and security options from configuration sections and environment variable overrides.
/// </summary>
public static class SunLogOptionsBinder
{
    public static SunLogStorageOptions BindStorageOptions(IConfiguration configuration)
    {
        var opts = configuration.GetSection("SunLog:Storage").Get<SunLogStorageOptions>() ?? new SunLogStorageOptions();
        var sqlite = opts.Sqlite ?? new SqliteStorageOptions();
        var mysql = opts.MySql ?? new MySqlStorageOptions();
        var postgres = opts.Postgres ?? new PostgresStorageOptions();
        var clickhouse = opts.ClickHouse ?? new ClickHouseStorageOptions();
        var doris = opts.Doris ?? new DorisStorageOptions();

        return opts with
        {
            Provider = EnvOr("SUNLOG_STORAGE_PROVIDER", opts.Provider)!,

            Sqlite = sqlite with
            {
                Path = EnvOr("SUNLOG_SQLITE_PATH", sqlite.Path)
            },
            MySql = mysql with
            {
                Host = EnvOr("SUNLOG_MYSQL_HOST", mysql.Host),
                Port = EnvIntOr("SUNLOG_MYSQL_PORT", mysql.Port),
                Database = EnvOr("SUNLOG_MYSQL_DATABASE", mysql.Database),
                User = EnvOr("SUNLOG_MYSQL_USER", mysql.User),
                Password = Environment.GetEnvironmentVariable("SUNLOG_MYSQL_PASSWORD") ?? mysql.Password,
                Ssl = EnvBoolOr("SUNLOG_MYSQL_SSL", mysql.Ssl)
            },
            Postgres = postgres with
            {
                Host = EnvOr("SUNLOG_POSTGRES_HOST", postgres.Host),
                Port = EnvIntOr("SUNLOG_POSTGRES_PORT", postgres.Port),
                Database = EnvOr("SUNLOG_POSTGRES_DATABASE", postgres.Database),
                User = EnvOr("SUNLOG_POSTGRES_USER", postgres.User),
                Password = Environment.GetEnvironmentVariable("SUNLOG_POSTGRES_PASSWORD") ?? postgres.Password,
                Ssl = EnvBoolOr("SUNLOG_POSTGRES_SSL", postgres.Ssl)
            },
            ClickHouse = clickhouse with
            {
                Host = EnvOr("SUNLOG_CLICKHOUSE_HOST", clickhouse.Host),
                Port = EnvIntOr("SUNLOG_CLICKHOUSE_PORT", clickhouse.Port),
                Database = EnvOr("SUNLOG_CLICKHOUSE_DATABASE", clickhouse.Database),
                User = EnvOr("SUNLOG_CLICKHOUSE_USER", clickhouse.User),
                Password = Environment.GetEnvironmentVariable("SUNLOG_CLICKHOUSE_PASSWORD") ?? clickhouse.Password,
                Ssl = EnvBoolOr("SUNLOG_CLICKHOUSE_SSL", clickhouse.Ssl)
            },
            Doris = doris with
            {
                Host = EnvOr("SUNLOG_DORIS_HOST", doris.Host),
                QueryPort = EnvIntOr("SUNLOG_DORIS_QUERY_PORT", doris.QueryPort),
                HttpPort = EnvIntOr("SUNLOG_DORIS_HTTP_PORT", doris.HttpPort),
                Database = EnvOr("SUNLOG_DORIS_DATABASE", doris.Database),
                User = EnvOr("SUNLOG_DORIS_USER", doris.User),
                Password = Environment.GetEnvironmentVariable("SUNLOG_DORIS_PASSWORD") ?? doris.Password,
                Ssl = EnvBoolOr("SUNLOG_DORIS_SSL", doris.Ssl)
            }
        };
    }

    public static SunLogSecurityOptions BindSecurityOptions(IConfiguration configuration)
    {
        var opts = configuration.GetSection("SunLog:Security").Get<SunLogSecurityOptions>() ?? new SunLogSecurityOptions();
        return opts with
        {
            InitialAdminPassword = EnvOr("SUNLOG_ADMIN_PASSWORD", opts.InitialAdminPassword)!,
            TokenSecret = EnvOr("SUNLOG_TOKEN_SECRET", opts.TokenSecret),
            DisableAuth = bool.TryParse(Environment.GetEnvironmentVariable("SUNLOG_DISABLE_AUTH"), out var disAuth) ? disAuth : opts.DisableAuth,
            AllowedOrigins = EnvOr("SUNLOG_CORS_ORIGINS", opts.AllowedOrigins),
            AllowPrivateAlertWebhooks = bool.TryParse(Environment.GetEnvironmentVariable("SUNLOG_ALLOW_PRIVATE_WEBHOOKS"), out var allowPriv) ? allowPriv : opts.AllowPrivateAlertWebhooks,
            TrustedProxies = EnvOr("SUNLOG_TRUSTED_PROXIES", opts.TrustedProxies),
            PublicBaseUrl = EnvOr("SUNLOG_PUBLIC_BASE_URL", opts.PublicBaseUrl),
            MaxIngestPayloadBytes = long.TryParse(Environment.GetEnvironmentVariable("SUNLOG_MAX_INGEST_BYTES"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxBytes) && maxBytes > 0 ? maxBytes : opts.MaxIngestPayloadBytes,
            IngestRateLimitPerMinute = int.TryParse(Environment.GetEnvironmentVariable("SUNLOG_INGEST_RATE_LIMIT"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ingestLimit) && ingestLimit > 0 ? ingestLimit : opts.IngestRateLimitPerMinute,
            LoginRateLimitPerMinute = int.TryParse(Environment.GetEnvironmentVariable("SUNLOG_LOGIN_RATE_LIMIT"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var loginLimit) && loginLimit > 0 ? loginLimit : opts.LoginRateLimitPerMinute,
            MaxLiveTailSubscribers = int.TryParse(Environment.GetEnvironmentVariable("SUNLOG_MAX_LIVE_TAIL_SUBSCRIBERS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxTail) && maxTail > 0 ? maxTail : opts.MaxLiveTailSubscribers
        };
    }

    private static string? EnvOr(string name, string? fallback)
    {
        var val = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(val) ? fallback : val;
    }

    private static int? EnvIntOr(string name, int? fallback)
    {
        var val = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(val)) return fallback;
        if (int.TryParse(val.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        throw new InvalidOperationException($"Invalid integer value '{val}' for environment variable '{name}'.");
    }

    private static bool? EnvBoolOr(string name, bool? fallback)
    {
        var val = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(val)) return fallback;
        if (bool.TryParse(val.Trim(), out var parsed)) return parsed;
        throw new InvalidOperationException($"Invalid boolean value '{val}' for environment variable '{name}'.");
    }
}
