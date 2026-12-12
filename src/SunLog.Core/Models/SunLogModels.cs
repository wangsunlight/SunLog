namespace SunLog.Core.Models;

public enum LogEventLevel
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warning = 3,
    Error = 4,
    Fatal = 5
}

public enum LogEventType
{
    Log = 0,
    Error = 1,
    Frontend = 2,
    Trace = 3
}

public enum IssueStatus
{
    Open = 0,
    Fixed = 1,
    Ignored = 2,
    Regressed = 3
}

public enum AlertTriggerType
{
    FirstSeen = 0,
    Regression = 1,
    SpikeRate = 2
}

public sealed record ProjectInfo
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
    public string Platform { get; init; } = "dotnet"; // dotnet | web | universal
    public string ApiKey { get; init; } = $"sl_{Guid.NewGuid():N}";
    public int RetentionDays { get; init; } = 30;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record StackFrameInfo
{
    public string Function { get; init; } = string.Empty;
    public string? FileName { get; init; }
    public int? LineNumber { get; init; }
    public int? ColumnNumber { get; init; }
    public bool InApp { get; init; } = true;
    public string? OriginalFileName { get; init; }
    public int? OriginalLineNumber { get; init; }
    public int? OriginalColumnNumber { get; init; }
    public string? SourceContext { get; init; }
}

public sealed record BreadcrumbInfo
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string Category { get; init; } = "default";
    public string Message { get; init; } = string.Empty;
    public string Level { get; init; } = "info";
    public Dictionary<string, string>? Data { get; init; }
}

public sealed record HttpContextInfo
{
    public string? Method { get; init; }
    public string? Url { get; init; }
    public int? StatusCode { get; init; }
    public string? ClientIp { get; init; }
    public string? UserAgent { get; init; }
    public string? RequestBody { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
}

public sealed record LogEvent
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string ProjectId { get; init; } = string.Empty;
    public LogEventLevel Level { get; init; } = LogEventLevel.Info;
    public LogEventType EventType { get; init; } = LogEventType.Log;
    public string ServiceName { get; init; } = "default";
    public string Environment { get; init; } = "production";
    public string Release { get; init; } = "1.0.0";
    public string StackHash { get; init; } = string.Empty;
    public string? TraceId { get; init; }
    public string? SpanId { get; init; }
    public double DurationMs { get; init; }
    public string? UserId { get; init; }
    public string? UserEmail { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? ExceptionType { get; init; }
    public string? StackTrace { get; init; }
    public List<StackFrameInfo> StackFrames { get; init; } = [];
    public List<BreadcrumbInfo> Breadcrumbs { get; init; } = [];
    public HttpContextInfo? Http { get; init; }
    public Dictionary<string, string> Tags { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, object?> Properties { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record IssueStack
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string ProjectId { get; init; } = string.Empty;
    public string StackHash { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? ExceptionType { get; init; }
    public string Culprit { get; init; } = string.Empty;
    public string ServiceName { get; init; } = string.Empty;
    public string Environment { get; init; } = "production";
    public IssueStatus Status { get; init; } = IssueStatus.Open;
    public LogEventLevel Level { get; init; } = LogEventLevel.Error;
    public DateTimeOffset FirstSeenAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; init; } = DateTimeOffset.UtcNow;
    public string FirstRelease { get; init; } = "1.0.0";
    public string LastRelease { get; init; } = "1.0.0";
    public string? FixedInRelease { get; init; }
    public long TotalOccurrences { get; init; } = 1;
    public long AffectedUsers { get; init; }
    public string? SampleEventId { get; init; }
}

public sealed record StackOccurrenceUpdate(
    string ProjectId,
    string StackHash,
    string Title,
    string? ExceptionType,
    string Culprit,
    string ServiceName,
    string Environment,
    LogEventLevel Level,
    string Release,
    DateTimeOffset OccurredAt,
    string SampleEventId,
    string? UserId
);

public sealed record StackUpsertResult(
    IssueStack Stack,
    bool IsNew,
    bool IsRegressed
);

public sealed record AlertRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string ProjectId { get; init; } = "*";
    public string Name { get; init; } = string.Empty;
    public AlertTriggerType TriggerType { get; init; } = AlertTriggerType.FirstSeen;
    public int WindowMinutes { get; init; } = 5;
    public int Threshold { get; init; } = 10;
    public int CooldownMinutes { get; init; } = 15;
    public string ChannelType { get; init; } = "webhook"; // feishu | dingtalk | wecom | slack | webhook
    public string WebhookUrl { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public DateTimeOffset? LastTriggeredAt { get; init; }
}

public sealed record EventQuery
{
    public string? ProjectId { get; init; }
    public LogEventLevel? MinLevel { get; init; }
    public LogEventLevel? ExactLevel { get; init; }
    public LogEventType? EventType { get; init; }
    public string? ServiceName { get; init; }
    public string? Environment { get; init; }
    public string? StackHash { get; init; }
    public string? TraceId { get; init; }
    public string? Search { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}

public sealed record StackQuery
{
    public string? ProjectId { get; init; }
    public IssueStatus? Status { get; init; }
    public string? ServiceName { get; init; }
    public string? Environment { get; init; }
    public string? Search { get; init; }
    public string SortBy { get; init; } = "last_seen"; // last_seen | occurrences | first_seen
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 30;
}

public sealed record HistogramQuery
{
    public string? ProjectId { get; init; }
    public DateTimeOffset FromUtc { get; init; } = DateTimeOffset.UtcNow.AddHours(-24);
    public DateTimeOffset ToUtc { get; init; } = DateTimeOffset.UtcNow;
    public int BucketMinutes { get; init; } = 60;
}

public sealed record HistogramBucket(
    DateTimeOffset BucketStartUtc,
    long TotalCount,
    long ErrorCount,
    long WarningCount
);

public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    long TotalCount,
    int Page,
    int PageSize
);

public sealed record DashboardStats
{
    public long TotalEvents24h { get; init; }
    public long ErrorEvents24h { get; init; }
    public long OpenIssuesCount { get; init; }
    public long RegressedIssuesCount { get; init; }
    public long AffectedUsers24h { get; init; }
    public long TotalProjects { get; init; }
    public double ErrorRatePercent => TotalEvents24h <= 0 ? 0 : Math.Round((double)ErrorEvents24h / TotalEvents24h * 100.0, 2);
    public string MetadataProvider { get; init; } = "sqlite";
    public string EventProvider { get; init; } = "sqlite";
    public long QueuedInPipeline { get; init; }
    public long TotalIngestedSinceBoot { get; init; }
}

public sealed record SunLogStorageOptions
{
    /// <summary>Primary provider: sqlite | mysql | postgres | clickhouse | doris</summary>
    public string Provider { get; init; } = "sqlite";
    /// <summary>Optional separate event OLAP store (e.g. clickhouse or doris) while metadata stays on sqlite/mysql/postgres.</summary>
    public string? EventProvider { get; init; }
    public string ConnectionString { get; init; } = "Data Source=data/sunlog.db;Cache=Shared";
    public string? EventConnectionString { get; init; }
    public string? DorisStreamLoadUrl { get; init; }
    public string? DorisUser { get; init; } = "root";
    public string? DorisPassword { get; init; } = string.Empty;
    public string? DorisDatabase { get; init; } = "sunlog";
    public string? ClickHouseDatabase { get; init; } = "sunlog";
}

public sealed record SunLogPipelineOptions
{
    public int ChannelCapacity { get; init; } = 50_000;
    public int BatchSize { get; init; } = 1_000;
    public int FlushIntervalMs { get; init; } = 400;
    public double InfoSampleRate { get; init; } = 1.0;
    public bool EnableDiskWal { get; init; } = true;
    public string WalDirectory { get; init; } = "data/wal";
    public bool EnablePiiScrubbing { get; init; } = true;
}

public sealed record SunLogSecurityOptions
{
    /// <summary>Optional admin password protecting console APIs and /mcp. Empty = zero-config local open mode.</summary>
    public string? AdminPassword { get; init; }
    /// <summary>When true, rejects ingestion requests without a valid project API key.</summary>
    public bool RequireApiKey { get; init; }
    /// <summary>Optional comma-separated CORS origins for console APIs (default "*" for ingestion compatibility).</summary>
    public string? AllowedOrigins { get; init; }
    /// <summary>Max request payload bytes accepted by ingestion endpoints (default 4 MB).</summary>
    public long MaxIngestPayloadBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>Per-key/IP sliding ingestion rate limit per minute.</summary>
    public int IngestRateLimitPerMinute { get; init; } = 6000;
    /// <summary>Directory storing uploaded frontend SourceMap (.map) files.</summary>
    public string SourceMapDirectory { get; init; } = "data/sourcemaps";
}
