using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Serialization;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Mcp;
using SunLog.Server.Middleware;
using SunLog.Server.Security;
using SunLog.Server.Services;
using SunLog.Server.Storage;
using SunLog.Storage.Sqlite;

namespace SunLog.Server.Extensions;

/// <summary>
/// Centralized dependency injection and startup initialization extensions for SunLog.Server.
/// </summary>
public static class SunLogServerExtensions
{
    public const string IngestCorsPolicy = "ingest";
    public const string IngestRateLimitPolicy = "ingest";
    public const string LoginRateLimitPolicy = "login";
    public const string McpRateLimitPolicy = "mcp";

    public static IServiceCollection AddSunLogServer(this IServiceCollection services, IConfiguration configuration)
    {
        var storageOpts = BindStorageOptions(configuration);
        var pipelineOpts = configuration.GetSection("SunLog:Pipeline").Get<SunLogPipelineOptions>() ?? new SunLogPipelineOptions();
        var securityOpts = BindSecurityOptions(configuration);

        services.AddProblemDetails();
        services.AddExceptionHandler<GlobalExceptionHandler>();
        services.AddControllers()
            .ConfigureApiBehaviorOptions(opt =>
            {
                // Keep consistent localized { error = "..." } payloads handled explicitly in controllers
                opt.SuppressModelStateInvalidFilter = true;
            })
            .AddJsonOptions(opt => SunLogJson.Configure(opt.JsonSerializerOptions));

        services.ConfigureHttpJsonOptions(opt => SunLogJson.Configure(opt.SerializerOptions));

        services.AddCors(options =>
        {
            options.AddPolicy(IngestCorsPolicy, p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
            options.AddDefaultPolicy(p =>
            {
                if (!string.IsNullOrWhiteSpace(securityOpts.AllowedOrigins))
                {
                    var origins = securityOpts.AllowedOrigins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (origins.Any(o => o == "*"))
                        p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
                    else
                        p.WithOrigins(origins).AllowAnyMethod().AllowAnyHeader().AllowCredentials();
                }
                else
                {
                    p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
                }
            });
        });

        services.Configure<ForwardedHeadersOptions>(opts =>
        {
            opts.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            ConfigureTrustedProxies(opts, securityOpts.TrustedProxies);
        });

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(IngestRateLimitPolicy, httpContext =>
            {
                // Partition by API key when provided (preventing cross-project starvation behind shared NAT/proxy), else IP
                var partition = ResolveIngestRateLimitKey(httpContext);
                var limit = Math.Max(60, securityOpts.IngestRateLimitPerMinute);
                return RateLimitPartition.GetSlidingWindowLimiter(partition, _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = limit,
                    Window = TimeSpan.FromMinutes(1),
                    SegmentsPerWindow = 6,
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            });
            options.AddPolicy(LoginRateLimitPolicy, httpContext =>
            {
                var ipKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
                var limit = Math.Max(5, securityOpts.LoginRateLimitPerMinute);
                return RateLimitPartition.GetFixedWindowLimiter($"login:{ipKey}", _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = limit,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            });
            options.AddPolicy(McpRateLimitPolicy, httpContext =>
            {
                var ipKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
                var rawToken = httpContext.Request.Headers["X-SunLog-Mcp-Token"].FirstOrDefault()?.Trim()
                    ?? ExtractBearerToken(httpContext.Request.Headers.Authorization.FirstOrDefault());
                // Only partition on recognized SunLog MCP/session tokens; random attacker headers fall back to IP
                var key = !string.IsNullOrWhiteSpace(rawToken)
                    && (rawToken.StartsWith(UserAuthService.McpTokenPrefix, StringComparison.Ordinal) || rawToken.StartsWith("v2.", StringComparison.Ordinal))
                    ? $"mcp:tok:{HashShort(rawToken)}"
                    : $"mcp:ip:{ipKey}";
                return RateLimitPartition.GetSlidingWindowLimiter(key, _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = 300,
                    Window = TimeSpan.FromMinutes(1),
                    SegmentsPerWindow = 6,
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            });
        });

        services.AddSingleton(storageOpts);
        services.AddSingleton(pipelineOpts);
        services.AddSingleton(securityOpts);
        // Construct storage inside DI factory so ASP.NET Core disposes both stores cleanly on host shutdown
        services.AddSingleton(sp =>
        {
            var (meta, ev) = StorageFactory.Create(sp.GetRequiredService<SunLogStorageOptions>());
            return new StorageLifetimeHolder(meta, ev);
        });
        services.AddSingleton(sp => sp.GetRequiredService<StorageLifetimeHolder>().Metadata);
        services.AddSingleton(sp => sp.GetRequiredService<StorageLifetimeHolder>().Events);
        services.AddSingleton<UserAuthService>();
        services.AddSingleton<IngestProjectResolver>();
        services.AddSingleton<StackFingerprintEngine>();
        services.AddSingleton<LiveTailHub>();
        services.AddSingleton(_ => new AlertWebhookHttpClient(
            AlertWebhookGuard.CreateHardenedHttpClient(
                securityOpts.AllowPrivateAlertWebhooks,
                TimeSpan.FromSeconds(10))));
        services.AddSingleton(sp => new AlertEngine(
            sp.GetRequiredService<ISunLogMetadataStore>(),
            sp.GetRequiredService<AlertWebhookHttpClient>().Client,
            sp.GetRequiredService<ILogger<AlertEngine>>(),
            securityOpts.AllowPrivateAlertWebhooks,
            securityOpts.PublicBaseUrl));
        services.AddSingleton(sp => new SunLogMcpHandler(
            sp.GetRequiredService<ISunLogMetadataStore>(),
            sp.GetRequiredService<ISunLogEventStore>(),
            sp.GetRequiredService<ILogger<SunLogMcpHandler>>()));
        services.AddSingleton(sp => new SunLogIngestionPipeline(
            sp.GetRequiredService<ISunLogMetadataStore>(),
            sp.GetRequiredService<ISunLogEventStore>(),
            sp.GetRequiredService<SunLogPipelineOptions>(),
            sp.GetRequiredService<StackFingerprintEngine>(),
            sp.GetRequiredService<LiveTailHub>(),
            sp.GetRequiredService<AlertEngine>(),
            sp.GetRequiredService<ILogger<SunLogIngestionPipeline>>()));
        services.AddHostedService(sp => sp.GetRequiredService<SunLogIngestionPipeline>());

        return services;
    }

    public static async Task InitializeSunLogAsync(this WebApplication app)
    {
        var storageOpts = app.Services.GetRequiredService<SunLogStorageOptions>();
        var secOpts = app.Services.GetRequiredService<SunLogSecurityOptions>();
        var metadataStore = app.Services.GetRequiredService<ISunLogMetadataStore>();
        var eventStore = app.Services.GetRequiredService<ISunLogEventStore>();

        // Exponential-backoff startup retry for external databases (ClickHouse / Doris / MySQL / PostgreSQL cold start)
        var initMaxAttempts = string.Equals(storageOpts.Provider, "sqlite", StringComparison.OrdinalIgnoreCase)
            ? 2
            : 8;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await metadataStore.InitializeAsync();
                if (!ReferenceEquals(metadataStore, eventStore))
                    await eventStore.InitializeAsync();
                break;
            }
            catch (Exception ex) when (attempt < initMaxAttempts)
            {
                var delaySec = Math.Min(15, attempt * 2);
                if (ex is SqliteException sqliteEx)
                {
                    app.Logger.LogWarning(
                        ex,
                        "Storage initialization attempt {Attempt}/{Max} failed (SQLite code={ErrorCode}, extended={ExtendedCode}); retrying in {Delay}s…",
                        attempt,
                        initMaxAttempts,
                        sqliteEx.SqliteErrorCode,
                        sqliteEx.SqliteExtendedErrorCode,
                        delaySec);
                }
                else
                {
                    app.Logger.LogWarning(
                        ex,
                        "Storage initialization attempt {Attempt}/{Max} failed; retrying in {Delay}s…",
                        attempt,
                        initMaxAttempts,
                        delaySec);
                }
                await Task.Delay(TimeSpan.FromSeconds(delaySec));
            }
        }

        LogSqliteFallbackIfNeeded(app.Logger, metadataStore, "metadata");
        if (!ReferenceEquals(metadataStore, eventStore))
            LogSqliteFallbackIfNeeded(app.Logger, eventStore, "event");

        // Seed default administrator account & load/create persistent CSPRNG signing secret + WAL scope tag
        await metadataStore.EnsureDefaultAdminAsync(secOpts.InitialAdminPassword);
        await app.Services.GetRequiredService<UserAuthService>().InitializeSigningKeyAsync(metadataStore);
        await app.Services.GetRequiredService<SunLogIngestionPipeline>().ResolveStorageScopeTagAsync();

        if (!secOpts.DisableAuth && secOpts.InitialAdminPassword == "admin123")
        {
            app.Logger.LogWarning(
                "SunLog is running with the default initial admin password ('admin123'). Change it immediately after first login or set SUNLOG_ADMIN_PASSWORD.");
        }
    }

    private static void LogSqliteFallbackIfNeeded(ILogger logger, object store, string role)
    {
        if (store is SqliteSunLogStorage { FallbackReason: not null } sqlite)
        {
            logger.LogWarning(
                "SQLite {Role} store fell back from WAL to compatibility profile '{Profile}' (journal_mode={JournalMode}, vfs={Vfs}) due to: {Reason}. " +
                "For native WAL performance and full durability in Docker on Windows/macOS/NAS, prefer a Docker named volume (-v sunlog_data:/app/data) over a host bind mount.",
                role,
                sqlite.ActiveProfileName,
                sqlite.ActiveJournalMode,
                sqlite.ActiveVfs ?? "default",
                sqlite.FallbackReason);
        }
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
        if (int.TryParse(val.Trim(), out var parsed)) return parsed;
        throw new InvalidOperationException($"Invalid integer value '{val}' for environment variable '{name}'.");
    }

    private static bool? EnvBoolOr(string name, bool? fallback)
    {
        var val = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(val)) return fallback;
        if (bool.TryParse(val.Trim(), out var parsed)) return parsed;
        throw new InvalidOperationException($"Invalid boolean value '{val}' for environment variable '{name}'.");
    }

    private static string HashShort(string input)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..16];

    private static string? ExtractBearerToken(string? authHeader)
    {
        if (string.IsNullOrWhiteSpace(authHeader)) return null;
        return authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authHeader[7..].Trim()
            : authHeader.Trim();
    }

    private static string ResolveIngestRateLimitKey(HttpContext httpContext)
    {
        var apiKey = IngestProjectResolver.ExtractApiKey(httpContext.Request);
        // Only partition by API key when it carries SunLog's sl_ prefix; arbitrary/invalid attacker headers fall back to IP
        if (!string.IsNullOrWhiteSpace(apiKey) && apiKey.StartsWith("sl_", StringComparison.Ordinal))
            return $"ingest:key:{HashShort(apiKey)}";
        return $"ingest:ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}";
    }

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

    private static SunLogSecurityOptions BindSecurityOptions(IConfiguration configuration)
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
            MaxIngestPayloadBytes = long.TryParse(Environment.GetEnvironmentVariable("SUNLOG_MAX_INGEST_BYTES"), out var maxBytes) && maxBytes > 0 ? maxBytes : opts.MaxIngestPayloadBytes,
            IngestRateLimitPerMinute = int.TryParse(Environment.GetEnvironmentVariable("SUNLOG_INGEST_RATE_LIMIT"), out var ingestLimit) && ingestLimit > 0 ? ingestLimit : opts.IngestRateLimitPerMinute,
            LoginRateLimitPerMinute = int.TryParse(Environment.GetEnvironmentVariable("SUNLOG_LOGIN_RATE_LIMIT"), out var loginLimit) && loginLimit > 0 ? loginLimit : opts.LoginRateLimitPerMinute,
            MaxLiveTailSubscribers = int.TryParse(Environment.GetEnvironmentVariable("SUNLOG_MAX_LIVE_TAIL_SUBSCRIBERS"), out var maxTail) && maxTail > 0 ? maxTail : opts.MaxLiveTailSubscribers
        };
    }

    private static void ConfigureTrustedProxies(ForwardedHeadersOptions opts, string? rawProxies)
    {
        if (string.IsNullOrWhiteSpace(rawProxies)) return;
        var entries = rawProxies.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Any(e => e == "*"))
        {
            opts.KnownIPNetworks.Clear();
            opts.KnownProxies.Clear();
            return;
        }

        foreach (var entry in entries)
        {
            if (System.Net.IPNetwork.TryParse(entry, out var network))
            {
                opts.KnownIPNetworks.Add(network);
            }
            else if (IPAddress.TryParse(entry, out var ip))
            {
                opts.KnownProxies.Add(ip);
            }
        }
    }
}
