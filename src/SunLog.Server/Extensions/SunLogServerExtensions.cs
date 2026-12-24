using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Serialization;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Middleware;
using SunLog.Server.Security;
using SunLog.Server.Services;
using SunLog.Server.Storage;
using SunLog.Storage.Sqlite;

namespace SunLog.Server.Extensions;

/// <summary>
/// Centralized dependency injection and startup initialization extensions for SunLog.Server.
/// </summary>
public static partial class SunLogServerExtensions
{
    public const string IngestCorsPolicy = "ingest";
    public const string IngestRateLimitPolicy = "ingest";
    public const string LoginRateLimitPolicy = "login";
    public const string McpRateLimitPolicy = "mcp";

    public static IServiceCollection AddSunLogServer(this IServiceCollection services, IConfiguration configuration)
    {
        var storageOpts = SunLogOptionsBinder.BindStorageOptions(configuration);
        var pipelineOpts = configuration.GetSection("SunLog:Pipeline").Get<SunLogPipelineOptions>() ?? new SunLogPipelineOptions();
        var securityOpts = SunLogOptionsBinder.BindSecurityOptions(configuration);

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

        services.AddSunLogRateLimiting(securityOpts);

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
        services.AddSunLogMcp();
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
                    LogSqliteInitRetry(app.Logger, ex, attempt, initMaxAttempts, sqliteEx.SqliteErrorCode, sqliteEx.SqliteExtendedErrorCode, delaySec);
                }
                else
                {
                    LogStorageInitRetry(app.Logger, ex, attempt, initMaxAttempts, delaySec);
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
            LogDefaultAdminPasswordWarning(app.Logger);
        }
    }

    private static void LogSqliteFallbackIfNeeded(ILogger logger, object store, string role)
    {
        if (store is SqliteSunLogStorage { FallbackReason: not null } sqlite)
        {
            LogSqliteFallbackWarning(
                logger,
                role,
                sqlite.ActiveProfileName,
                sqlite.ActiveJournalMode,
                sqlite.ActiveVfs ?? "default",
                sqlite.FallbackReason);
        }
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storage initialization attempt {Attempt}/{Max} failed (SQLite code={ErrorCode}, extended={ExtendedCode}); retrying in {Delay}s…")]
    private static partial void LogSqliteInitRetry(ILogger logger, Exception ex, int attempt, int max, int errorCode, int extendedCode, int delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storage initialization attempt {Attempt}/{Max} failed; retrying in {Delay}s…")]
    private static partial void LogStorageInitRetry(ILogger logger, Exception ex, int attempt, int max, int delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SunLog is running with the default initial admin password ('admin123'). Change it immediately after first login or set SUNLOG_ADMIN_PASSWORD.")]
    private static partial void LogDefaultAdminPasswordWarning(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SQLite {Role} store fell back from WAL to compatibility profile '{Profile}' (journal_mode={JournalMode}, vfs={Vfs}) due to: {Reason}. For native WAL performance and full durability in Docker on Windows/macOS/NAS, prefer a Docker named volume (-v sunlog_data:/app/data) over a host bind mount.")]
    private static partial void LogSqliteFallbackWarning(ILogger logger, string role, string profile, string journalMode, string vfs, string reason);
}
