using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using SunLog.AI;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Serialization;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Demo;
using SunLog.Server.Ingestion;
using SunLog.Server.Security;
using SunLog.Server.Storage;

var builder = WebApplication.CreateBuilder(args);

// Bind configuration with SUNLOG_* environment variable overrides for Docker one-click deployment
var storageOpts = builder.Configuration.GetSection("SunLog:Storage").Get<SunLogStorageOptions>() ?? new SunLogStorageOptions();
storageOpts = storageOpts with
{
    Provider = Environment.GetEnvironmentVariable("SUNLOG_STORAGE_PROVIDER") ?? storageOpts.Provider,
    EventProvider = Environment.GetEnvironmentVariable("SUNLOG_EVENT_PROVIDER") ?? storageOpts.EventProvider,
    ConnectionString = Environment.GetEnvironmentVariable("SUNLOG_STORAGE_CONNECTION") ?? storageOpts.ConnectionString,
    EventConnectionString = Environment.GetEnvironmentVariable("SUNLOG_EVENT_CONNECTION") ?? storageOpts.EventConnectionString,
    DorisStreamLoadUrl = Environment.GetEnvironmentVariable("SUNLOG_DORIS_STREAM_LOAD_URL") ?? storageOpts.DorisStreamLoadUrl,
    DorisUser = Environment.GetEnvironmentVariable("SUNLOG_DORIS_USER") ?? storageOpts.DorisUser,
    DorisPassword = Environment.GetEnvironmentVariable("SUNLOG_DORIS_PASSWORD") ?? storageOpts.DorisPassword,
    DorisDatabase = Environment.GetEnvironmentVariable("SUNLOG_DORIS_DATABASE") ?? storageOpts.DorisDatabase,
    ClickHouseDatabase = Environment.GetEnvironmentVariable("SUNLOG_CLICKHOUSE_DATABASE") ?? storageOpts.ClickHouseDatabase
};

var pipelineOpts = builder.Configuration.GetSection("SunLog:Pipeline").Get<SunLogPipelineOptions>() ?? new SunLogPipelineOptions();
var secOpts = builder.Configuration.GetSection("SunLog:Security").Get<SunLogSecurityOptions>() ?? new SunLogSecurityOptions();
secOpts = secOpts with
{
    AdminPassword = Environment.GetEnvironmentVariable("SUNLOG_ADMIN_PASSWORD") ?? secOpts.AdminPassword,
    RequireApiKey = bool.TryParse(Environment.GetEnvironmentVariable("SUNLOG_REQUIRE_API_KEY"), out var reqKey) ? reqKey : secOpts.RequireApiKey,
    AllowedOrigins = Environment.GetEnvironmentVariable("SUNLOG_CORS_ORIGINS") ?? secOpts.AllowedOrigins,
    SourceMapDirectory = Environment.GetEnvironmentVariable("SUNLOG_SOURCEMAP_DIR") ?? secOpts.SourceMapDirectory
};

var (metadataStore, eventStore) = StorageFactory.Create(storageOpts);

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.PropertyNameCaseInsensitive = true;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
});

builder.Services.AddCors(o =>
{
    // Ingestion policy stays open for browser SDKs across origins (authenticated via X-SunLog-Key)
    o.AddPolicy("ingest", p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
    o.AddDefaultPolicy(p =>
    {
        if (!string.IsNullOrWhiteSpace(secOpts.AllowedOrigins))
        {
            var origins = secOpts.AllowedOrigins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            p.WithOrigins(origins).AllowAnyMethod().AllowAnyHeader().AllowCredentials();
        }
        else
        {
            p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
        }
    });
});

// Per-key / per-IP ingestion rate limiting preventing runaway client loops from exhausting server queues
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("ingest", httpContext =>
    {
        var key = httpContext.Request.Headers["X-SunLog-Key"].FirstOrDefault()
            ?? httpContext.Connection.RemoteIpAddress?.ToString()
            ?? "anonymous";
        var limit = Math.Max(60, secOpts.IngestRateLimitPerMinute);
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = limit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });
});

builder.Services.AddSingleton(storageOpts);
builder.Services.AddSingleton(pipelineOpts);
builder.Services.AddSingleton(secOpts);
builder.Services.AddSingleton(metadataStore);
builder.Services.AddSingleton(eventStore);
builder.Services.AddSingleton<AdminAuthService>();
builder.Services.AddSingleton(new SourceMapSymbolicator(secOpts.SourceMapDirectory));
builder.Services.AddSingleton<StackFingerprintEngine>();
builder.Services.AddSingleton<PiiScrubber>();
builder.Services.AddSingleton<LiveTailHub>();
builder.Services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromSeconds(15) });
builder.Services.AddSingleton<AlertEngine>();
builder.Services.AddSingleton<SunLogMcpHandler>();
builder.Services.AddSingleton<SunLogIngestionPipeline>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SunLogIngestionPipeline>());

var app = builder.Build();

// Ensure metadata and event schemas exist before accepting traffic
await metadataStore.InitializeAsync();
if (!ReferenceEquals(metadataStore, eventStore))
    await eventStore.InitializeAsync();

if (app.Environment.IsProduction() && !app.Services.GetRequiredService<AdminAuthService>().IsAuthEnabled)
{
    app.Logger.LogWarning(
        "SUNLOG_ADMIN_PASSWORD is not configured. Console APIs and /mcp are running in local open mode. Set SUNLOG_ADMIN_PASSWORD and SUNLOG_REQUIRE_API_KEY=true before exposing SunLog to untrusted networks.");
}

app.UseCors();
app.UseRateLimiter();

// Admin authentication guard for console management APIs and /mcp when SUNLOG_ADMIN_PASSWORD is set
app.Use(async (ctx, next) =>
{
    var authService = ctx.RequestServices.GetRequiredService<AdminAuthService>();
    if (!authService.IsAuthEnabled)
    {
        await next();
        return;
    }

    var path = ctx.Request.Path.Value ?? string.Empty;
    var isProtected = (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase)
        && !path.Equals("/api/v1/ingest", StringComparison.OrdinalIgnoreCase)
        && !path.Equals("/api/v1/sourcemaps", StringComparison.OrdinalIgnoreCase)
        && !path.Equals("/api/events/raw", StringComparison.OrdinalIgnoreCase))
        || path.Equals("/mcp", StringComparison.OrdinalIgnoreCase);

    if (isProtected && !authService.IsRequestAuthenticated(ctx.Request))
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await ctx.Response.WriteAsJsonAsync(new { error = "未登录或管理令牌无效，请先通过 /api/auth/login 登录" });
        return;
    }

    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

// Helper to authenticate an ingestion request by X-SunLog-Key / Authorization / ?apiKey
async Task<ProjectInfo?> ResolveProjectForIngestAsync(HttpRequest req, ISunLogMetadataStore meta, SunLogSecurityOptions sec, CancellationToken ct)
{
    var apiKey = req.Headers["X-SunLog-Key"].FirstOrDefault()
        ?? req.Query["apiKey"].FirstOrDefault()
        ?? ExtractBearerOrSeqKey(req.Headers.Authorization.FirstOrDefault())
        ?? req.Headers["X-Seq-ApiKey"].FirstOrDefault();

    if (!string.IsNullOrWhiteSpace(apiKey))
        return await meta.GetProjectByApiKeyAsync(apiKey.Trim(), ct);

    if (sec.RequireApiKey)
        return null;

    var projects = await meta.GetProjectsAsync(ct);
    return projects.FirstOrDefault();
}

static string? ExtractBearerOrSeqKey(string? header)
{
    if (string.IsNullOrWhiteSpace(header)) return null;
    if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        return header[7..].Trim();
    if (header.StartsWith("ApiKey ", StringComparison.OrdinalIgnoreCase))
        return header[7..].Trim();
    return null;
}

static string EscapeCsv(string? v)
{
    if (string.IsNullOrEmpty(v)) return "";
    if (v.Contains(',') || v.Contains('"') || v.Contains('\n') || v.Contains('\r'))
        return $"\"{v.Replace("\"", "\"\"")}\"";
    return v;
}

// =========================================================================
// Admin Auth Endpoints
// =========================================================================
app.MapGet("/api/auth/status", (HttpRequest req, AdminAuthService auth) => Results.Ok(new
{
    authRequired = auth.IsAuthEnabled,
    authenticated = auth.IsRequestAuthenticated(req)
}));

app.MapPost("/api/auth/login", (LoginRequest body, HttpResponse resp, AdminAuthService auth) =>
{
    if (!auth.IsAuthEnabled)
        return Results.Ok(new { authenticated = true, authRequired = false });

    if (!auth.VerifyPassword(body.Password))
        return Results.Unauthorized();

    var token = auth.IssueToken();
    resp.Cookies.Append(AdminAuthService.CookieName, token, new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        Expires = DateTimeOffset.UtcNow.AddDays(7)
    });

    return Results.Ok(new { authenticated = true, token });
});

app.MapPost("/api/auth/logout", (HttpResponse resp) =>
{
    resp.Cookies.Delete(AdminAuthService.CookieName, new CookieOptions { Path = "/" });
    return Results.Ok(new { authenticated = false });
});

// =========================================================================
// Health & System Info
// =========================================================================
app.MapGet("/health", (ISunLogMetadataStore meta, ISunLogEventStore evs, SunLogIngestionPipeline pipe) => Results.Ok(new
{
    status = "healthy",
    service = "SunLog.Server",
    version = "1.0.0",
    metadataProvider = meta.ProviderName,
    eventProvider = evs.ProviderName,
    queued = pipe.QueuedCount,
    ingested = pipe.TotalIngested,
    dropped = pipe.TotalDropped,
    duplicatesSkipped = pipe.TotalDuplicatesSkipped,
    poisonQuarantined = pipe.TotalPoisonQuarantined,
    utcTime = DateTimeOffset.UtcNow
}));

app.MapGet("/api/system/storage", (
    ISunLogMetadataStore meta,
    ISunLogEventStore evs,
    SunLogPipelineOptions po,
    SunLogSecurityOptions sec,
    AdminAuthService auth) =>
{
    var topology = StorageFactory.DescribeTopology(meta, evs);
    return Results.Ok(new
    {
        topology,
        pipeline = new
        {
            po.ChannelCapacity,
            po.BatchSize,
            po.FlushIntervalMs,
            po.InfoSampleRate,
            po.EnableDiskWal,
            po.EnablePiiScrubbing
        },
        security = new
        {
            adminAuthEnabled = auth.IsAuthEnabled,
            sec.RequireApiKey,
            sec.IngestRateLimitPerMinute
        },
        mcp = new
        {
            enabled = true,
            endpoint = "/mcp",
            tools = new[] { "list_issues", "get_issue_detail", "search_logs", "get_trace_timeline", "resolve_issue" }
        }
    });
});

// =========================================================================
// High-Throughput Fault-Isolated Ingestion Endpoints (Native / OTLP / CLEF)
// =========================================================================
app.MapPost("/api/v1/ingest", async (HttpRequest req, ISunLogMetadataStore meta, SunLogSecurityOptions sec, SunLogIngestionPipeline pipe, CancellationToken ct) =>
{
    if (req.ContentLength > sec.MaxIngestPayloadBytes)
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

    var project = await ResolveProjectForIngestAsync(req, meta, sec, ct);
    if (project is null)
        return Results.Unauthorized();

    try
    {
        var body = await ProtocolDecoders.ReadRequestBodyTextAsync(req, ct);
        if (Encoding.UTF8.GetByteCount(body) > sec.MaxIngestPayloadBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        var (events, rejected) = ProtocolDecoders.DecodeNativePayloadTolerant(body, project.Id);
        var accepted = pipe.EnqueueBatch(events);
        return Results.Accepted(value: new { accepted, received = events.Count + rejected, rejected, projectId = project.Id });
    }
    catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException)
    {
        return Results.BadRequest(new { error = "无效的 SunLog 日志载荷格式", detail = ex.Message });
    }
}).RequireCors("ingest").RequireRateLimiting("ingest");

app.MapPost("/v1/logs", async (HttpRequest req, ISunLogMetadataStore meta, SunLogSecurityOptions sec, SunLogIngestionPipeline pipe, CancellationToken ct) =>
{
    if (req.ContentLength > sec.MaxIngestPayloadBytes)
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

    var project = await ResolveProjectForIngestAsync(req, meta, sec, ct);
    if (project is null)
        return Results.Unauthorized();

    try
    {
        var body = await ProtocolDecoders.ReadRequestBodyTextAsync(req, ct);
        var events = ProtocolDecoders.DecodeOtlpLogsJson(body, project.Id);
        var accepted = pipe.EnqueueBatch(events);
        return Results.Ok(new { partialSuccess = new { rejectedLogRecords = events.Count - accepted }, accepted });
    }
    catch (Exception ex) when (ex is JsonException or InvalidDataException)
    {
        return Results.BadRequest(new { error = "无效的 OTLP JSON 日志载荷", detail = ex.Message });
    }
}).RequireCors("ingest").RequireRateLimiting("ingest");

app.MapPost("/api/events/raw", async (HttpRequest req, ISunLogMetadataStore meta, SunLogSecurityOptions sec, SunLogIngestionPipeline pipe, CancellationToken ct) =>
{
    if (req.ContentLength > sec.MaxIngestPayloadBytes)
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

    var project = await ResolveProjectForIngestAsync(req, meta, sec, ct);
    if (project is null)
        return Results.Unauthorized();

    try
    {
        var body = await ProtocolDecoders.ReadRequestBodyTextAsync(req, ct);
        var events = ProtocolDecoders.DecodeClefLines(body, project.Id);
        _ = pipe.EnqueueBatch(events);
        return Results.StatusCode(StatusCodes.Status201Created);
    }
    catch (Exception ex) when (ex is JsonException or InvalidDataException)
    {
        return Results.BadRequest(new { error = "无效的 CLEF 日志行格式", detail = ex.Message });
    }
}).RequireCors("ingest").RequireRateLimiting("ingest");

// =========================================================================
// Frontend SourceMap Upload & Listing (for Production JS/Vue Symbolication)
// =========================================================================
app.MapPost("/api/v1/sourcemaps", async (
    HttpRequest req,
    string? release,
    string? fileName,
    ISunLogMetadataStore meta,
    SunLogSecurityOptions sec,
    SourceMapSymbolicator symbolicator,
    CancellationToken ct) =>
{
    var project = await ResolveProjectForIngestAsync(req, meta, sec, ct);
    if (project is null) return Results.Unauthorized();

    var rel = string.IsNullOrWhiteSpace(release) ? "1.0.0" : release.Trim();
    var fn = string.IsNullOrWhiteSpace(fileName) ? "app.js.map" : fileName.Trim();

    try
    {
        var body = await ProtocolDecoders.ReadRequestBodyTextAsync(req, ct);
        var saved = await symbolicator.SaveAsync(project.Id, rel, fn, body, ct);
        return Results.Created($"/api/sourcemaps?projectId={project.Id}", saved);
    }
    catch (Exception ex) when (ex is JsonException or FormatException)
    {
        return Results.BadRequest(new { error = "无效的 SourceMap v3 文件", detail = ex.Message });
    }
}).RequireCors("ingest");

app.MapGet("/api/sourcemaps", (string? projectId, SourceMapSymbolicator symbolicator) =>
    Results.Ok(symbolicator.ListArtifacts(projectId)));

// =========================================================================
// Dashboard & Histogram Analytics
// =========================================================================
app.MapGet("/api/dashboard", async (string? projectId, int? hours, ISunLogMetadataStore meta, ISunLogEventStore evs, SunLogIngestionPipeline pipe, CancellationToken ct) =>
{
    var windowHours = Math.Clamp(hours ?? 24, 1, 720);
    var (total, errors, users) = await evs.GetRecentMetricsAsync(projectId, windowHours, ct);
    var (openIssues, regressedIssues) = await meta.GetIssueCountsAsync(projectId, ct);
    var projects = await meta.GetProjectsAsync(ct);

    return Results.Ok(new DashboardStats
    {
        TotalEvents24h = total,
        ErrorEvents24h = errors,
        OpenIssuesCount = openIssues,
        RegressedIssuesCount = regressedIssues,
        AffectedUsers24h = users,
        TotalProjects = projects.Count,
        MetadataProvider = meta.ProviderName,
        EventProvider = evs.ProviderName,
        QueuedInPipeline = pipe.QueuedCount,
        TotalIngestedSinceBoot = pipe.TotalIngested
    });
});

app.MapGet("/api/histogram", async (string? projectId, int? hours, int? bucketMinutes, ISunLogEventStore evs, CancellationToken ct) =>
{
    var h = Math.Clamp(hours ?? 24, 1, 720);
    var b = Math.Clamp(bucketMinutes ?? (h <= 6 ? 15 : 60), 1, 1440);
    var now = DateTimeOffset.UtcNow;
    var buckets = await evs.GetHistogramAsync(new HistogramQuery
    {
        ProjectId = projectId,
        FromUtc = now.AddHours(-h),
        ToUtc = now,
        BucketMinutes = b
    }, ct);
    return Results.Ok(buckets);
});

// =========================================================================
// Issue Aggregation Center & Project-Isolated Triage
// =========================================================================
app.MapGet("/api/issues", async (
    string? projectId,
    string? status,
    string? serviceName,
    string? environment,
    string? search,
    string? sortBy,
    int? page,
    int? pageSize,
    ISunLogMetadataStore meta,
    CancellationToken ct) =>
{
    IssueStatus? parsedStatus = Enum.TryParse<IssueStatus>(status, true, out var st) ? st : null;
    var res = await meta.QueryStacksAsync(new StackQuery
    {
        ProjectId = projectId,
        Status = parsedStatus,
        ServiceName = serviceName,
        Environment = environment,
        Search = search,
        SortBy = string.IsNullOrWhiteSpace(sortBy) ? "last_seen" : sortBy,
        Page = Math.Max(1, page ?? 1),
        PageSize = Math.Clamp(pageSize ?? 30, 1, 100)
    }, ct);
    return Results.Ok(res);
});

app.MapGet("/api/issues/{id}", async (
    string id,
    string? projectId,
    ISunLogMetadataStore meta,
    ISunLogEventStore evs,
    SourceMapSymbolicator symbolicator,
    CancellationToken ct) =>
{
    var stack = await meta.GetStackAsync(id, ct);
    if (stack is null) return Results.NotFound();

    // Enforce project isolation when caller specifies a projectId scope
    if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(stack.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
        return Results.NotFound();

    LogEvent? sample = null;
    if (!string.IsNullOrWhiteSpace(stack.SampleEventId))
        sample = await evs.GetEventAsync(stack.SampleEventId, ct);

    if (sample is not null && !string.Equals(sample.ProjectId, stack.ProjectId, StringComparison.OrdinalIgnoreCase))
        sample = null;

    var recent = await evs.QueryEventsAsync(new EventQuery
    {
        ProjectId = stack.ProjectId,
        StackHash = stack.StackHash,
        Page = 1,
        PageSize = 15
    }, ct);

    sample ??= recent.Items.FirstOrDefault();
    if (sample is not null)
        sample = symbolicator.SymbolicateEvent(sample);

    // Strictly isolate TraceId correlation within the issue's own ProjectId
    IReadOnlyList<LogEvent> traceEvents = [];
    if (!string.IsNullOrWhiteSpace(sample?.TraceId))
    {
        var tr = await evs.QueryEventsAsync(new EventQuery
        {
            ProjectId = stack.ProjectId,
            TraceId = sample.TraceId,
            Page = 1,
            PageSize = 50
        }, ct);
        traceEvents = tr.Items.OrderBy(e => e.Timestamp).ToList();
    }

    return Results.Ok(new
    {
        issue = stack,
        sampleEvent = sample,
        recentEvents = recent.Items,
        traceEvents
    });
});

app.MapPatch("/api/issues/{id}/status", async (string id, string? projectId, UpdateIssueStatusRequest body, ISunLogMetadataStore meta, CancellationToken ct) =>
{
    var existing = await meta.GetStackAsync(id, ct);
    if (existing is null) return Results.NotFound();
    if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(existing.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
        return Results.NotFound();

    await meta.UpdateStackStatusAsync(id, body.Status, body.FixedInRelease, ct);
    var updated = await meta.GetStackAsync(id, ct);
    return Results.Ok(updated);
});

app.MapPost("/api/issues/bulk-status", async (BulkIssueStatusRequest body, ISunLogMetadataStore meta, CancellationToken ct) =>
{
    if (body.Ids is null || body.Ids.Count == 0)
        return Results.BadRequest(new { error = "请至少选择一条异常" });

    var updated = 0;
    foreach (var id in body.Ids.Take(100))
    {
        var existing = await meta.GetStackAsync(id, ct);
        if (existing is null) continue;
        if (!string.IsNullOrWhiteSpace(body.ProjectId) && !string.Equals(existing.ProjectId, body.ProjectId, StringComparison.OrdinalIgnoreCase))
            continue;

        var fixedVer = body.Status == IssueStatus.Fixed ? (body.FixedInRelease ?? existing.LastRelease) : null;
        await meta.UpdateStackStatusAsync(id, body.Status, fixedVer, ct);
        updated++;
    }

    return Results.Ok(new { updated, status = body.Status });
});

// =========================================================================
// Log Search, Export & Live Tail SSE
// =========================================================================
app.MapGet("/api/events", async (
    string? projectId,
    string? minLevel,
    string? level,
    string? eventType,
    string? serviceName,
    string? environment,
    string? stackHash,
    string? traceId,
    string? search,
    DateTimeOffset? fromUtc,
    DateTimeOffset? toUtc,
    int? page,
    int? pageSize,
    ISunLogEventStore evs,
    CancellationToken ct) =>
{
    LogEventLevel? parsedMin = Enum.TryParse<LogEventLevel>(minLevel, true, out var ml) ? ml : null;
    LogEventLevel? parsedExact = Enum.TryParse<LogEventLevel>(level, true, out var el) ? el : null;
    LogEventType? parsedType = Enum.TryParse<LogEventType>(eventType, true, out var et) ? et : null;

    var result = await evs.QueryEventsAsync(new EventQuery
    {
        ProjectId = projectId,
        MinLevel = parsedMin,
        ExactLevel = parsedExact,
        EventType = parsedType,
        ServiceName = serviceName,
        Environment = environment,
        StackHash = stackHash,
        TraceId = traceId,
        Search = search,
        FromUtc = fromUtc,
        ToUtc = toUtc,
        Page = Math.Max(1, page ?? 1),
        PageSize = Math.Clamp(pageSize ?? 50, 1, 200)
    }, ct);

    return Results.Ok(result);
});

app.MapGet("/api/events/export", async (
    string? format,
    string? projectId,
    string? minLevel,
    string? eventType,
    string? traceId,
    string? search,
    ISunLogEventStore evs,
    CancellationToken ct) =>
{
    LogEventLevel? parsedMin = Enum.TryParse<LogEventLevel>(minLevel, true, out var ml) ? ml : null;
    LogEventType? parsedType = Enum.TryParse<LogEventType>(eventType, true, out var et) ? et : null;

    var res = await evs.QueryEventsAsync(new EventQuery
    {
        ProjectId = projectId,
        MinLevel = parsedMin,
        EventType = parsedType,
        TraceId = traceId,
        Search = search,
        Page = 1,
        PageSize = 500
    }, ct);

    var tsTag = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
    if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
    {
        var sb = new StringBuilder();
        sb.AppendLine("Timestamp,Level,Type,Service,Environment,Release,DurationMs,UserId,TraceId,ExceptionType,Message");
        foreach (var e in res.Items)
        {
            sb.AppendLine(string.Join(',',
                EscapeCsv(e.Timestamp.ToString("O")),
                EscapeCsv(e.Level.ToString()),
                EscapeCsv(e.EventType.ToString()),
                EscapeCsv(e.ServiceName),
                EscapeCsv(e.Environment),
                EscapeCsv(e.Release),
                e.DurationMs.ToString("F1"),
                EscapeCsv(e.UserId),
                EscapeCsv(e.TraceId),
                EscapeCsv(e.ExceptionType),
                EscapeCsv(e.Message)));
        }

        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return Results.File(bytes, "text/csv; charset=utf-8", $"sunlog-events-{tsTag}.csv");
    }

    var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(res.Items, SunLogJson.Default);
    return Results.File(jsonBytes, "application/json; charset=utf-8", $"sunlog-events-{tsTag}.json");
});

app.MapGet("/api/events/{id}", async (string id, string? projectId, ISunLogEventStore evs, CancellationToken ct) =>
{
    var ev = await evs.GetEventAsync(id, ct);
    if (ev is null) return Results.NotFound();
    if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(ev.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
        return Results.NotFound();
    return Results.Ok(ev);
});

app.MapGet("/api/live-tail", async (HttpContext ctx, string? projectId, string? minLevel, string? serviceName, LiveTailHub hub, CancellationToken ct) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";

    LogEventLevel? minLv = Enum.TryParse<LogEventLevel>(minLevel, true, out var ml) ? ml : null;
    var reader = hub.Subscribe(out var subId);

    try
    {
        await ctx.Response.WriteAsync(": sunlog-live-tail-connected\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);

        while (!ct.IsCancellationRequested)
        {
            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            heartbeatCts.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                if (!await reader.WaitToReadAsync(heartbeatCts.Token))
                    break;

                while (reader.TryRead(out var ev))
                {
                    if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(ev.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (minLv.HasValue && ev.Level < minLv.Value)
                        continue;
                    if (!string.IsNullOrWhiteSpace(serviceName) && !string.Equals(ev.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var json = JsonSerializer.Serialize(ev, SunLogJson.Default);
                    await ctx.Response.WriteAsync($"data: {json}\n\n", ct);
                }

                await ctx.Response.Body.FlushAsync(ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await ctx.Response.WriteAsync(": heartbeat\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
        }
    }
    finally
    {
        hub.Unsubscribe(subId);
    }
});

// =========================================================================
// Projects & API Keys (CRUD + Key Rotation + Cascade Delete)
// =========================================================================
app.MapGet("/api/projects", async (ISunLogMetadataStore meta, CancellationToken ct)
    => Results.Ok(await meta.GetProjectsAsync(ct)));

app.MapPost("/api/projects", async (CreateProjectRequest req, ISunLogMetadataStore meta, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Name))
        return Results.BadRequest(new { error = "项目名称不能为空" });

    var slug = string.IsNullOrWhiteSpace(req.Slug)
        ? req.Name.Trim().ToLowerInvariant().Replace(' ', '-')
        : req.Slug.Trim().ToLowerInvariant();

    var project = new ProjectInfo
    {
        Id = $"proj-{Guid.NewGuid():N}"[..13],
        Name = req.Name.Trim(),
        Slug = $"{slug}-{Random.Shared.Next(100, 999)}",
        Platform = string.IsNullOrWhiteSpace(req.Platform) ? "universal" : req.Platform.Trim().ToLowerInvariant(),
        ApiKey = $"sl_{Guid.NewGuid():N}",
        RetentionDays = Math.Clamp(req.RetentionDays ?? 30, 1, 3650),
        CreatedAt = DateTimeOffset.UtcNow
    };

    await meta.UpsertProjectAsync(project, ct);
    return Results.Created($"/api/projects/{project.Id}", project);
});

app.MapPatch("/api/projects/{id}", async (string id, UpdateProjectRequest req, ISunLogMetadataStore meta, CancellationToken ct) =>
{
    var existing = await meta.GetProjectByIdAsync(id, ct);
    if (existing is null) return Results.NotFound();

    var updated = existing with
    {
        Name = string.IsNullOrWhiteSpace(req.Name) ? existing.Name : req.Name.Trim(),
        Platform = string.IsNullOrWhiteSpace(req.Platform) ? existing.Platform : req.Platform.Trim().ToLowerInvariant(),
        RetentionDays = req.RetentionDays.HasValue ? Math.Clamp(req.RetentionDays.Value, 1, 3650) : existing.RetentionDays
    };

    await meta.UpsertProjectAsync(updated, ct);
    return Results.Ok(updated);
});

app.MapPost("/api/projects/{id}/rotate-key", async (string id, ISunLogMetadataStore meta, CancellationToken ct) =>
{
    var existing = await meta.GetProjectByIdAsync(id, ct);
    if (existing is null) return Results.NotFound();

    var rotated = existing with { ApiKey = $"sl_{Guid.NewGuid():N}" };
    await meta.UpsertProjectAsync(rotated, ct);
    return Results.Ok(rotated);
});

app.MapDelete("/api/projects/{id}", async (string id, ISunLogMetadataStore meta, CancellationToken ct) =>
{
    if (string.Equals(id, "proj-default", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "默认示例项目不可删除" });

    await meta.DeleteProjectAsync(id, ct);
    return Results.NoContent();
});

// =========================================================================
// Alert Rules (CRUD + Toggle + Test)
// =========================================================================
app.MapGet("/api/alerts", async (string? projectId, ISunLogMetadataStore meta, CancellationToken ct)
    => Results.Ok(await meta.GetAlertRulesAsync(projectId, ct)));

app.MapPost("/api/alerts", async (AlertRule req, ISunLogMetadataStore meta, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Name))
        return Results.BadRequest(new { error = "告警规则名称不能为空" });

    var rule = req with
    {
        Id = string.IsNullOrWhiteSpace(req.Id) ? $"alr-{Guid.NewGuid():N}"[..12] : req.Id,
        ProjectId = string.IsNullOrWhiteSpace(req.ProjectId) ? "*" : req.ProjectId,
        ChannelType = string.IsNullOrWhiteSpace(req.ChannelType) ? "webhook" : req.ChannelType.ToLowerInvariant()
    };

    await meta.UpsertAlertRuleAsync(rule, ct);
    return Results.Ok(rule);
});

app.MapPatch("/api/alerts/{id}/toggle", async (string id, ISunLogMetadataStore meta, CancellationToken ct) =>
{
    var rules = await meta.GetAlertRulesAsync(null, ct);
    var existing = rules.FirstOrDefault(r => r.Id == id);
    if (existing is null) return Results.NotFound();

    var toggled = existing with { Enabled = !existing.Enabled };
    await meta.UpsertAlertRuleAsync(toggled, ct);
    return Results.Ok(toggled);
});

app.MapDelete("/api/alerts/{id}", async (string id, ISunLogMetadataStore meta, CancellationToken ct) =>
{
    await meta.DeleteAlertRuleAsync(id, ct);
    return Results.NoContent();
});

app.MapPost("/api/alerts/{id}/test", async (string id, ISunLogMetadataStore meta, AlertEngine alerts, CancellationToken ct) =>
{
    var rules = await meta.GetAlertRulesAsync(null, ct);
    var rule = rules.FirstOrDefault(r => r.Id == id);
    if (rule is null) return Results.NotFound();

    var res = await alerts.SendTestAlertAsync(rule, ct);
    return Results.Ok(res);
});

// =========================================================================
// One-Click Demo Traffic Simulator
// =========================================================================
app.MapPost("/api/demo/simulate", async (string? projectId, int? count, ISunLogMetadataStore meta, SunLogIngestionPipeline pipe, CancellationToken ct) =>
{
    var pid = projectId;
    if (string.IsNullOrWhiteSpace(pid))
    {
        var projects = await meta.GetProjectsAsync(ct);
        pid = projects.FirstOrDefault()?.Id ?? "proj-default";
    }

    var batch = DemoTrafficSimulator.GenerateBatch(pid, Math.Clamp(count ?? 36, 5, 200));
    var accepted = pipe.EnqueueBatch(batch);
    await pipe.FlushNowAsync(ct);

    return Results.Ok(new { simulated = accepted, projectId = pid });
});

// =========================================================================
// Built-in Streamable HTTP MCP Server (/mcp)
// =========================================================================
app.MapPost("/mcp", async (HttpRequest req, SunLogMcpHandler mcp, CancellationToken ct) =>
{
    try
    {
        using var doc = await JsonDocument.ParseAsync(req.Body, cancellationToken: ct);
        var resp = await mcp.HandleJsonRpcAsync(doc.RootElement, ct);
        return resp is null ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Ok(resp);
    }
    catch (JsonException ex)
    {
        return Results.BadRequest(new { jsonrpc = "2.0", error = new { code = -32700, message = ex.Message } });
    }
});

// SPA fallback for Vue 3 History Router
app.MapFallbackToFile("index.html");

app.Run();

public sealed record LoginRequest(string Password);
public sealed record UpdateIssueStatusRequest(IssueStatus Status, string? FixedInRelease = null);
public sealed record BulkIssueStatusRequest(List<string> Ids, IssueStatus Status, string? FixedInRelease = null, string? ProjectId = null);
public sealed record CreateProjectRequest(string Name, string? Slug = null, string? Platform = null, int? RetentionDays = 30);
public sealed record UpdateProjectRequest(string? Name = null, string? Platform = null, int? RetentionDays = null);

public partial class Program;
