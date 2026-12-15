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
    Ignored = 2
}

public enum AlertTriggerType
{
    FirstSeen = 0,
    SpikeRate = 1
}

public enum UserRole
{
    Viewer = 0,
    Developer = 1,
    Admin = 2
}

public sealed record UserAccount
{
    public string Id { get; init; } = $"usr-{Guid.NewGuid():N}"[..12];
    public string Username { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string? Email { get; init; }
    public string PasswordHash { get; init; } = string.Empty;
    public UserRole Role { get; init; } = UserRole.Developer;
    public bool Enabled { get; init; } = true;
    public bool MustChangePassword { get; init; }
    public List<string> ProjectIds { get; init; } = [];
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastLoginAt { get; init; }

    public UserProfile ToProfile() => new(
        Id, Username, DisplayName, Email, Role, Enabled, ProjectIds, CreatedAt, LastLoginAt, false, MustChangePassword);
}

public sealed record UserProfile(
    string Id,
    string Username,
    string DisplayName,
    string? Email,
    UserRole Role,
    bool Enabled,
    List<string> ProjectIds,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastLoginAt,
    bool HasMcpToken = false,
    bool MustChangePassword = false
);

public sealed record ProjectInfo
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
    public string Platform { get; init; } = "dotnet"; // dotnet | web | universal
    public string ApiKey { get; init; } = $"sl_{Guid.NewGuid():N}";
    public int RetentionDays { get; init; } = 30;
    /// <summary>Optional daily event ingestion quota per UTC day (0 = unlimited).</summary>
    public long DailyEventQuota { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record StackFrameInfo
{
    public string Function { get; init; } = string.Empty;
    public string? FileName { get; init; }
    public int? LineNumber { get; init; }
    public int? ColumnNumber { get; init; }
    public bool InApp { get; init; } = true;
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
    public string Release { get; init; } = string.Empty;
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
    public DateTimeOffset? SnoozeUntil { get; init; }
    public long TotalOccurrences { get; init; } = 1;
    public long AffectedUsers { get; init; }
    public string? SampleEventId { get; init; }
}

public sealed record IssueActivity
{
    public string Id { get; init; } = $"act-{Guid.NewGuid():N}"[..16];
    public string ProjectId { get; init; } = string.Empty;
    public string IssueId { get; init; } = string.Empty;
    /// <summary>comment | ai_note | status_change | snooze_expired</summary>
    public string ActivityType { get; init; } = "comment";
    public string? ActorUserId { get; init; }
    public string ActorName { get; init; } = "系统";
    public string Content { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record SavedLogView
{
    public string Id { get; init; } = $"view-{Guid.NewGuid():N}"[..16];
    public string UserId { get; init; } = string.Empty;
    public string? ProjectId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string QueryJson { get; init; } = "{}";
    public bool IsShared { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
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
    DateTimeOffset OccurredAt,
    string SampleEventId,
    string? UserId
);

public sealed record StackUpsertResult(
    IssueStack Stack,
    bool IsNew,
    DateTimeOffset? EventOccurredAt = null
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
    public string? WebhookSecret { get; init; }
    public string? Environment { get; init; }
    public LogEventLevel? MinLevel { get; init; }
    public string? ServiceName { get; init; }
    public bool Enabled { get; init; } = true;
    public DateTimeOffset? LastTriggeredAt { get; init; }
}

public sealed record AlertDeliveryRecord
{
    public string Id { get; init; } = $"dlv-{Guid.NewGuid():N}"[..16];
    public string RuleId { get; init; } = string.Empty;
    public string RuleName { get; init; } = string.Empty;
    public string ProjectId { get; init; } = string.Empty;
    public string? IssueId { get; init; }
    public string? IssueTitle { get; init; }
    public string ChannelType { get; init; } = "webhook";
    public string TriggerReason { get; init; } = string.Empty;
    public bool Success { get; init; }
    public int StatusCode { get; init; }
    public string Message { get; init; } = string.Empty;
    public DateTimeOffset SentAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AlertDeliveryQuery
{
    public string? ProjectId { get; init; }
    public IReadOnlyCollection<string>? AllowedProjectIds { get; init; }
    public string? RuleId { get; init; }
    public bool? Success { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 30;
}

public sealed record EventQuery
{
    public string? ProjectId { get; init; }
    /// <summary>Optional RBAC project scope pushed down into SQL (empty collection = no access).</summary>
    public IReadOnlyCollection<string>? AllowedProjectIds { get; init; }
    public LogEventLevel? MinLevel { get; init; }
    public LogEventLevel? ExactLevel { get; init; }
    public LogEventType? EventType { get; init; }
    public string? ServiceName { get; init; }
    public string? Environment { get; init; }
    public string? UserId { get; init; }
    public string? Release { get; init; }
    public double? MinDurationMs { get; init; }
    public string? StackHash { get; init; }
    public string? TraceId { get; init; }
    public string? Search { get; init; }
    public DateTimeOffset? FromUtc { get; init; }
    public DateTimeOffset? ToUtc { get; init; }
    /// <summary>Optional keyset pagination cursor (ordered by timestamp_ms DESC, id DESC) to prevent concurrent drift duplicates.</summary>
    public long? CursorTimestampMs { get; init; }
    public string? CursorEventId { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
    /// <summary>Set false on keyset cursor streams/exports to avoid redundant SELECT COUNT(*) full scans per page.</summary>
    public bool IncludeTotalCount { get; init; } = true;
}

public sealed record StackQuery
{
    public string? ProjectId { get; init; }
    /// <summary>Optional RBAC project scope pushed down into SQL (empty collection = no access).</summary>
    public IReadOnlyCollection<string>? AllowedProjectIds { get; init; }
    public IssueStatus? Status { get; init; }
    /// <summary>When true and Status is null, returns only unresolved active issues (Open).</summary>
    public bool ActiveOnly { get; init; }
    public string? ServiceName { get; init; }
    public string? Environment { get; init; }
    public string? Search { get; init; }
    public string SortBy { get; init; } = "last_seen"; // last_seen | occurrences | first_seen | affected_users
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 30;
}

public sealed record HistogramQuery
{
    public string? ProjectId { get; init; }
    /// <summary>Optional RBAC project scope pushed down into SQL (empty collection = no access).</summary>
    public IReadOnlyCollection<string>? AllowedProjectIds { get; init; }
    public string? Environment { get; init; }
    public string? StackHash { get; init; }
    public DateTimeOffset FromUtc { get; init; } = DateTimeOffset.UtcNow.AddHours(-24);
    public DateTimeOffset ToUtc { get; init; } = DateTimeOffset.UtcNow;
    public int BucketMinutes { get; init; } = 60;
}

public sealed record ServiceHotspotItem(
    string ServiceName,
    long TotalEvents,
    long ErrorEvents,
    long WarningEvents,
    long DistinctIssues,
    bool HasFatal
);

public sealed record AuditLogRecord
{
    public string Id { get; init; } = $"aud-{Guid.NewGuid():N}"[..16];
    public string? ActorUserId { get; init; }
    public string ActorUsername { get; init; } = "system";
    public string Action { get; init; } = string.Empty;
    public string TargetType { get; init; } = string.Empty;
    public string? TargetId { get; init; }
    public string? ProjectId { get; init; }
    public string Summary { get; init; } = string.Empty;
    public string? ClientIp { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AuditLogQuery
{
    public string? Action { get; init; }
    public string? ActorUsername { get; init; }
    public string? ProjectId { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 30;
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
    public long AffectedUsers24h { get; init; }
    public long TotalProjects { get; init; }
    public double ErrorRatePercent => TotalEvents24h <= 0 ? 0 : Math.Round((double)ErrorEvents24h / TotalEvents24h * 100.0, 2);
    public long PreviousTotalEvents { get; init; }
    public long PreviousErrorEvents { get; init; }
    public long PreviousAffectedUsers { get; init; }
    public double? TotalEventsChangePercent => PreviousTotalEvents <= 0
        ? null
        : Math.Round((double)(TotalEvents24h - PreviousTotalEvents) / PreviousTotalEvents * 100.0, 1);
    public double? ErrorEventsChangePercent => PreviousErrorEvents <= 0
        ? null
        : Math.Round((double)(ErrorEvents24h - PreviousErrorEvents) / PreviousErrorEvents * 100.0, 1);
    public string? Environment { get; init; }
    public long QueuedInPipeline { get; init; }
    public long TotalIngestedSinceBoot { get; init; }
}

public sealed record SqliteStorageOptions
{
    /// <summary>SQLite database file path (default: data/sunlog.db).</summary>
    public string? Path { get; init; }
}

public sealed record MySqlStorageOptions
{
    public string? Host { get; init; }
    public int? Port { get; init; }
    public string? Database { get; init; }
    public string? User { get; init; }
    public string? Password { get; init; }
    public bool? Ssl { get; init; }
}

public sealed record PostgresStorageOptions
{
    public string? Host { get; init; }
    public int? Port { get; init; }
    public string? Database { get; init; }
    public string? User { get; init; }
    public string? Password { get; init; }
    public bool? Ssl { get; init; }
}

public sealed record ClickHouseStorageOptions
{
    public string? Host { get; init; }
    public int? Port { get; init; }
    public string? Database { get; init; }
    public string? User { get; init; }
    public string? Password { get; init; }
    public bool? Ssl { get; init; }
}

public sealed record DorisStorageOptions
{
    public string? Host { get; init; }
    /// <summary>Apache Doris FE MySQL protocol query port (default: 9030).</summary>
    public int? QueryPort { get; init; }
    /// <summary>Apache Doris FE HTTP Stream Load port (default: 8030).</summary>
    public int? HttpPort { get; init; }
    public string? Database { get; init; }
    public string? User { get; init; }
    public string? Password { get; init; }
    public bool? Ssl { get; init; }
}

public sealed record SunLogStorageOptions
{
    /// <summary>Storage engine: sqlite | mysql | postgres | clickhouse | doris</summary>
    public string Provider { get; init; } = "sqlite";

    public SqliteStorageOptions Sqlite { get; init; } = new();
    public MySqlStorageOptions MySql { get; init; } = new();
    public PostgresStorageOptions Postgres { get; init; } = new();
    public ClickHouseStorageOptions ClickHouse { get; init; } = new();
    public DorisStorageOptions Doris { get; init; } = new();
}

public sealed record SunLogPipelineOptions
{
    public int ChannelCapacity { get; init; } = 50_000;
    public int BatchSize { get; init; } = 1_000;
    public int FlushIntervalMs { get; init; } = 400;
    public double InfoSampleRate { get; init; } = 1.0;
    public bool EnableDiskWal { get; init; } = true;
    public string WalDirectory { get; init; } = "data/wal";
}

public sealed record SunLogSecurityOptions
{
    /// <summary>Initial password for the seeded 'admin' account on first boot (default: admin123).</summary>
    public string InitialAdminPassword { get; init; } = "admin123";
    /// <summary>Optional signing secret for auth tokens (auto-derived if empty).</summary>
    public string? TokenSecret { get; init; }
    /// <summary>Disable console login requirement (for local unauthenticated dev/testing only; default false).</summary>
    public bool DisableAuth { get; init; }
    /// <summary>Optional comma-separated CORS origins for console APIs.</summary>
    public string? AllowedOrigins { get; init; }
    /// <summary>Max request payload bytes accepted by ingestion endpoints (default 4 MB).</summary>
    public long MaxIngestPayloadBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>Per-key/IP sliding ingestion rate limit per minute.</summary>
    public int IngestRateLimitPerMinute { get; init; } = 6000;
    /// <summary>Allow alert webhooks to target loopback/private RFC1918 hosts (default false for SSRF defense).</summary>
    public bool AllowPrivateAlertWebhooks { get; init; }
    /// <summary>Per-IP login rate limit per minute to mitigate brute-force and PBKDF2 CPU DoS.</summary>
    public int LoginRateLimitPerMinute { get; init; } = 20;
    /// <summary>Max concurrent Live Tail SSE connections allowed server-wide.</summary>
    public int MaxLiveTailSubscribers { get; init; } = 128;
    /// <summary>Comma-separated trusted reverse proxy IPs/CIDRs (or "*" to trust any proxy) for X-Forwarded-For/Proto.</summary>
    public string? TrustedProxies { get; init; }
    /// <summary>Optional public base URL of SunLog Console (e.g. https://log.company.com) used in outbound alert deep links.</summary>
    public string? PublicBaseUrl { get; init; }
}

/// <summary>
/// Per-user personal MCP credential bound to a single SunLog user account.
/// Only the SHA-256 hash and display prefix are persisted; plaintext is returned once on creation.
/// </summary>
public sealed record UserMcpToken
{
    public string Id { get; init; } = $"mcp-{Guid.NewGuid():N}"[..16];
    public string UserId { get; init; } = string.Empty;
    public string Name { get; init; } = "个人 MCP 凭证";
    public string TokenHash { get; init; } = string.Empty;
    public string TokenPrefix { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAt { get; init; }

    public UserMcpTokenSummary ToSummary() => new(true, Id, Name, TokenPrefix, CreatedAt, LastUsedAt);
}

public sealed record UserMcpTokenSummary(
    bool HasToken,
    string? Id,
    string? Name,
    string? TokenPrefix,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? LastUsedAt
)
{
    public static UserMcpTokenSummary Empty { get; } = new(false, null, null, null, null, null);
}
