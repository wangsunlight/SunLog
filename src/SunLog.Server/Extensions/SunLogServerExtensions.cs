using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Mcp;
using SunLog.Server.Middleware;
using SunLog.Server.Security;
using SunLog.Server.Services;
using SunLog.Server.Storage;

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

        var (metadataStore, eventStore) = StorageFactory.Create(storageOpts);

        services.AddProblemDetails();
        services.AddExceptionHandler<GlobalExceptionHandler>();
        services.AddControllers()
            .ConfigureApiBehaviorOptions(opt =>
            {
                // Keep consistent localized { error = "..." } payloads handled explicitly in controllers
                opt.SuppressModelStateInvalidFilter = true;
            })
            .AddJsonOptions(opt => ConfigureJson(opt.JsonSerializerOptions));

        services.ConfigureHttpJsonOptions(opt => ConfigureJson(opt.SerializerOptions));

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
                var authHdr = httpContext.Request.Headers["X-SunLog-Mcp-Token"].FirstOrDefault()
                    ?? httpContext.Request.Headers.Authorization.FirstOrDefault();
                var key = !string.IsNullOrWhiteSpace(authHdr)
                    ? $"mcp:tok:{HashShort(authHdr.Trim())}"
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
        services.AddSingleton(metadataStore);
        services.AddSingleton(eventStore);
        services.AddSingleton<UserAuthService>();
        services.AddSingleton<IngestProjectResolver>();
        services.AddSingleton(new SourceMapSymbolicator(securityOpts.SourceMapDirectory));
        services.AddSingleton<StackFingerprintEngine>();
        services.AddSingleton<PiiScrubber>();
        services.AddSingleton<LiveTailHub>();
        services.AddSingleton(_ => AlertWebhookGuard.CreateHardenedHttpClient(
            securityOpts.AllowPrivateAlertWebhooks,
            TimeSpan.FromSeconds(10)));
        services.AddSingleton(sp => new AlertEngine(
            sp.GetRequiredService<ISunLogMetadataStore>(),
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<ILogger<AlertEngine>>(),
            securityOpts.AllowPrivateAlertWebhooks));
        services.AddSingleton(sp => new SunLogMcpHandler(
            sp.GetRequiredService<ISunLogMetadataStore>(),
            sp.GetRequiredService<ISunLogEventStore>(),
            sp.GetRequiredService<SourceMapSymbolicator>(),
            sp.GetRequiredService<ILogger<SunLogMcpHandler>>()));
        services.AddSingleton(sp => new SunLogIngestionPipeline(
            sp.GetRequiredService<ISunLogMetadataStore>(),
            sp.GetRequiredService<ISunLogEventStore>(),
            sp.GetRequiredService<SunLogPipelineOptions>(),
            sp.GetRequiredService<StackFingerprintEngine>(),
            sp.GetRequiredService<PiiScrubber>(),
            sp.GetRequiredService<LiveTailHub>(),
            sp.GetRequiredService<AlertEngine>(),
            sp.GetRequiredService<ILogger<SunLogIngestionPipeline>>(),
            sp.GetRequiredService<SourceMapSymbolicator>()));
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
            && string.IsNullOrWhiteSpace(storageOpts.EventProvider)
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
                app.Logger.LogWarning(
                    ex,
                    "Storage initialization attempt {Attempt}/{Max} failed; retrying in {Delay}s…",
                    attempt,
                    initMaxAttempts,
                    delaySec);
                await Task.Delay(TimeSpan.FromSeconds(delaySec));
            }
        }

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

    private static void ConfigureJson(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.PropertyNameCaseInsensitive = true;
        options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
    }

    private static string EnvOr(string name, string fallback)
    {
        var val = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(val) ? fallback : val;
    }

    private static string? EnvOrNull(string name, string? fallback)
    {
        var val = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(val) ? fallback : val;
    }

    private static string HashShort(string input)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..16];

    private static string ResolveIngestRateLimitKey(HttpContext httpContext)
    {
        var req = httpContext.Request;
        var apiKey = req.Headers["X-SunLog-Key"].FirstOrDefault()
            ?? req.Query["apiKey"].FirstOrDefault()
            ?? req.Headers["X-Seq-ApiKey"].FirstOrDefault()
            ?? req.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(apiKey))
            return $"ingest:key:{HashShort(apiKey.Trim())}";
        return $"ingest:ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}";
    }

    private static SunLogStorageOptions BindStorageOptions(IConfiguration configuration)
    {
        var opts = configuration.GetSection("SunLog:Storage").Get<SunLogStorageOptions>() ?? new SunLogStorageOptions();
        return opts with
        {
            Provider = EnvOr("SUNLOG_STORAGE_PROVIDER", opts.Provider),
            EventProvider = EnvOrNull("SUNLOG_EVENT_PROVIDER", opts.EventProvider),
            ConnectionString = EnvOr("SUNLOG_STORAGE_CONNECTION", opts.ConnectionString),
            EventConnectionString = EnvOrNull("SUNLOG_EVENT_CONNECTION", opts.EventConnectionString),
            DorisStreamLoadUrl = EnvOrNull("SUNLOG_DORIS_STREAM_LOAD_URL", opts.DorisStreamLoadUrl),
            DorisUser = EnvOrNull("SUNLOG_DORIS_USER", opts.DorisUser),
            DorisPassword = Environment.GetEnvironmentVariable("SUNLOG_DORIS_PASSWORD") ?? opts.DorisPassword,
            DorisDatabase = EnvOrNull("SUNLOG_DORIS_DATABASE", opts.DorisDatabase),
            ClickHouseDatabase = EnvOrNull("SUNLOG_CLICKHOUSE_DATABASE", opts.ClickHouseDatabase)
        };
    }

    private static SunLogSecurityOptions BindSecurityOptions(IConfiguration configuration)
    {
        var opts = configuration.GetSection("SunLog:Security").Get<SunLogSecurityOptions>() ?? new SunLogSecurityOptions();
        return opts with
        {
            InitialAdminPassword = EnvOr("SUNLOG_ADMIN_PASSWORD", opts.InitialAdminPassword),
            TokenSecret = EnvOrNull("SUNLOG_TOKEN_SECRET", opts.TokenSecret),
            DisableAuth = bool.TryParse(Environment.GetEnvironmentVariable("SUNLOG_DISABLE_AUTH"), out var disAuth) ? disAuth : opts.DisableAuth,
            RequireApiKey = bool.TryParse(Environment.GetEnvironmentVariable("SUNLOG_REQUIRE_API_KEY"), out var reqKey) ? reqKey : opts.RequireApiKey,
            AllowedOrigins = EnvOrNull("SUNLOG_CORS_ORIGINS", opts.AllowedOrigins),
            SourceMapDirectory = EnvOr("SUNLOG_SOURCEMAP_DIR", opts.SourceMapDirectory),
            AllowPrivateAlertWebhooks = bool.TryParse(Environment.GetEnvironmentVariable("SUNLOG_ALLOW_PRIVATE_WEBHOOKS"), out var allowPriv) ? allowPriv : opts.AllowPrivateAlertWebhooks,
            TrustedProxies = EnvOrNull("SUNLOG_TRUSTED_PROXIES", opts.TrustedProxies)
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
