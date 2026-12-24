using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;
using SunLog.Server.Security;
using SunLog.Server.Services;

namespace SunLog.Server.Mcp;

/// <summary>
/// Built-in Streamable HTTP Model Context Protocol (MCP) tools powered by the official
/// ModelContextProtocol C# SDK, enforcing strict per-user RBAC and SQL-pushed project isolation
/// (fails closed when the authenticated HTTP user context is missing).
/// </summary>
[McpServerToolType]
public sealed class SunLogMcpTools(
    ISunLogMetadataStore metadataStore,
    ISunLogEventStore eventStore,
    IHttpContextAccessor httpContextAccessor)
{
    public const McpErrorCode ForbiddenErrorCode = (McpErrorCode)(-32003);

    public static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            NumberHandling = JsonNumberHandling.AllowReadingFromString
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    [McpServerTool(Name = "list_projects", Title = "列出项目", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("列出当前用户有权访问的 SunLog 项目列表（返回 projectId、名称与平台信息）")]
    public Task<CallToolResult> ListProjectsAsync(CancellationToken ct = default)
        => ExecuteAsync(async caller =>
        {
            var all = await metadataStore.GetProjectsAsync(ct);
            var accessible = caller.Role == UserRole.Admin
                ? all
                : all.Where(p => UserAuthService.CanAccessProject(caller, p.Id)).ToList();

            // Never expose project ingestion API keys over MCP
            return accessible.Select(p => new
            {
                p.Id,
                p.Name,
                p.Slug,
                p.Platform,
                p.RetentionDays,
                p.CreatedAt
            }).ToList();
        });

    [McpServerTool(Name = "get_dashboard_summary", Title = "获取健康快照", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("获取指定项目/环境/时间窗的线上健康快照（事件总量、错误率、环比变化、活跃异常数、Top 服务热点与高频异常）")]
    public Task<CallToolResult> GetDashboardSummaryAsync(
        [Description("可选：按项目 ID 筛选")] string? projectId = null,
        [Description("可选：按环境筛选，例如 production、staging")] string? environment = null,
        [Description("统计时间窗口小时数（1-720，默认 24）")] int? hours = null,
        CancellationToken ct = default)
        => ExecuteAsync(async caller =>
        {
            var (effectiveProj, allowedIds) = ResolveScope(caller, projectId);
            var env = TrimOrNull(environment);
            var windowHours = Math.Clamp(hours ?? 24, 1, 720);

            if (allowedIds is { Count: 0 })
            {
                return new
                {
                    hours = windowHours,
                    projectId = (string?)null,
                    environment = env,
                    totalEvents = 0L,
                    errorEvents = 0L,
                    errorRatePercent = 0.0,
                    affectedUsers = 0L,
                    openIssuesCount = 0L,
                    previousTotalEvents = 0L,
                    previousErrorEvents = 0L,
                    errorEventsChangePercent = (double?)null,
                    serviceHotspots = Array.Empty<ServiceHotspotItem>(),
                    topIssues = Array.Empty<IssueStack>()
                };
            }

            var now = DateTimeOffset.UtcNow;
            var currentStart = now.AddHours(-windowHours);
            var prevStart = currentStart.AddHours(-windowHours);

            var (total, errors, users) = await eventStore.GetMetricsInRangeAsync(effectiveProj, allowedIds, currentStart, now, env, ct);
            var (prevTotal, prevErrors, _) = await eventStore.GetMetricsInRangeAsync(effectiveProj, allowedIds, prevStart, currentStart, env, ct);
            var open = await metadataStore.GetOpenIssueCountAsync(effectiveProj, allowedIds, env, ct);
            var hotspots = await eventStore.GetServiceHotspotsAsync(effectiveProj, allowedIds, currentStart, now, env, 5, ct);
            var topIssues = await metadataStore.QueryStacksAsync(new StackQuery
            {
                ProjectId = effectiveProj,
                AllowedProjectIds = allowedIds,
                Environment = env,
                ActiveOnly = true,
                SortBy = "occurrences",
                Page = 1,
                PageSize = 5
            }, ct);

            return new
            {
                hours = windowHours,
                projectId = effectiveProj,
                environment = env,
                totalEvents = total,
                errorEvents = errors,
                errorRatePercent = total <= 0 ? 0.0 : Math.Round((double)errors / total * 100.0, 2),
                affectedUsers = users,
                openIssuesCount = open,
                previousTotalEvents = prevTotal,
                previousErrorEvents = prevErrors,
                errorEventsChangePercent = prevErrors <= 0 ? (double?)null : Math.Round((double)(errors - prevErrors) / prevErrors * 100.0, 1),
                serviceHotspots = hotspots,
                topIssues = topIssues.Items
            };
        });

    [McpServerTool(Name = "list_issues", Title = "列出异常 Issue", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("列出 SunLog 中聚合的异常 Issue（支持按项目、环境、状态、活跃态、服务名、关键字筛选与影响用户数排序）")]
    public Task<CallToolResult> ListIssuesAsync(
        [Description("可选：按项目 ID 筛选")] string? projectId = null,
        [Description("可选：按环境筛选")] string? environment = null,
        [Description("可选：按状态筛选（Open / Fixed / Ignored）")] string? status = null,
        [Description("可选：仅返回未解决且未处于静默期的活跃异常")] bool? activeOnly = null,
        [Description("可选：按服务名筛选")] string? serviceName = null,
        [Description("可选：按标题/异常类型/位置关键词搜索")] string? search = null,
        [Description("排序方式：last_seen、occurrences、first_seen 或 affected_users（默认 last_seen）")] string? sortBy = null,
        [Description("返回数量上限（1-100，默认 20）")] int? limit = null,
        CancellationToken ct = default)
        => ExecuteAsync(async caller =>
        {
            var parsedStatus = QueryParsing.ParseOptionalEnumStrict<IssueStatus>(status, nameof(status));
            var (effectiveProj, allowedIds) = ResolveScope(caller, projectId);
            var effectiveLimit = Math.Clamp(limit ?? 20, 1, 100);
            var effectiveSortBy = TrimOrNull(sortBy) ?? "last_seen";
            if (effectiveSortBy is not ("last_seen" or "occurrences" or "first_seen" or "affected_users"))
                throw new ArgumentException($"Invalid sortBy value '{effectiveSortBy}'. Allowed values: last_seen, occurrences, first_seen, affected_users.");

            if (allowedIds is { Count: 0 })
                return new PagedResult<IssueStack>([], 0, 1, effectiveLimit);

            return await metadataStore.QueryStacksAsync(new StackQuery
            {
                ProjectId = effectiveProj,
                AllowedProjectIds = allowedIds,
                Status = parsedStatus,
                ActiveOnly = activeOnly ?? false,
                ServiceName = TrimOrNull(serviceName),
                Environment = TrimOrNull(environment),
                Search = TrimOrNull(search),
                SortBy = effectiveSortBy,
                Page = 1,
                PageSize = effectiveLimit
            }, ct);
        });

    [McpServerTool(Name = "get_issue_detail", Title = "获取异常详情", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("获取指定 Issue 的完整堆栈、HTTP 上下文、用户行为面包屑、关联 Trace 时间线与团队排查笔记")]
    public Task<CallToolResult> GetIssueDetailAsync(
        [Description("异常 Issue ID（必填）")] string issueId,
        [Description("可选：用于校验归属的项目 ID")] string? projectId = null,
        CancellationToken ct = default)
        => ExecuteAsync(async caller =>
        {
            var id = TrimOrNull(issueId) ?? throw new ArgumentException("issueId is required");
            var stack = await LoadAuthorizedStackAsync(caller, id, TrimOrNull(projectId), ct);
            var detail = await IssueWorkflow.LoadDetailAsync(metadataStore, eventStore, stack, recentLimit: 5, activitiesLimit: 30, ct);

            return new
            {
                issue = detail.Issue,
                sampleEvent = detail.SampleEvent,
                recentEventCount = detail.RecentTotalCount,
                traceEvents = detail.TraceEvents,
                activities = detail.Activities
            };
        });

    [McpServerTool(Name = "search_logs", Title = "检索日志", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("按全文关键词、项目、环境、服务名、来源类型、用户、版本、耗时、时间范围、TraceId 与日志级别检索 SunLog 日志")]
    public Task<CallToolResult> SearchLogsAsync(
        [Description("可选：按项目 ID 筛选")] string? projectId = null,
        [Description("可选：按环境筛选")] string? environment = null,
        [Description("可选：全文检索关键词")] string? search = null,
        [Description("可选：按服务名筛选")] string? serviceName = null,
        [Description("可选：事件类型（Log / Error / Frontend / Trace）")] string? eventType = null,
        [Description("可选：按用户 ID 筛选")] string? userId = null,
        [Description("可选：按发布版本筛选")] string? release = null,
        [Description("可选：最小请求耗时（毫秒，>= 0）")] double? minDurationMs = null,
        [Description("可选：按 TraceId 筛选")] string? traceId = null,
        [Description("可选：最低日志级别（Trace / Debug / Info / Warning / Error / Fatal）")] string? minLevel = null,
        [Description("ISO-8601 UTC 开始时间，例如 2026-01-01T00:00:00Z")] string? fromUtc = null,
        [Description("ISO-8601 UTC 结束时间")] string? toUtc = null,
        [Description("返回数量上限（1-100，默认 25）")] int? limit = null,
        CancellationToken ct = default)
        => ExecuteAsync(async caller =>
        {
            var parsedMinLevel = QueryParsing.ParseOptionalEnumStrict<LogEventLevel>(minLevel, nameof(minLevel));
            var parsedEventType = QueryParsing.ParseOptionalEnumStrict<LogEventType>(eventType, nameof(eventType));
            var parsedFromUtc = QueryParsing.ParseOptionalUtcStrict(fromUtc, nameof(fromUtc));
            var parsedToUtc = QueryParsing.ParseOptionalUtcStrict(toUtc, nameof(toUtc));
            if (parsedFromUtc.HasValue && parsedToUtc.HasValue && parsedFromUtc.Value > parsedToUtc.Value)
                throw new ArgumentException("fromUtc must not be later than toUtc.");

            if (minDurationMs is not null && (!double.IsFinite(minDurationMs.Value) || minDurationMs.Value < 0))
                throw new ArgumentException("minDurationMs must be >= 0.");

            var (effectiveProj, allowedIds) = ResolveScope(caller, projectId);
            var effectiveLimit = Math.Clamp(limit ?? 25, 1, 100);

            if (allowedIds is { Count: 0 })
                return new PagedResult<LogEvent>([], 0, 1, effectiveLimit);

            return await eventStore.QueryEventsAsync(new EventQuery
            {
                ProjectId = effectiveProj,
                AllowedProjectIds = allowedIds,
                ServiceName = TrimOrNull(serviceName),
                Environment = TrimOrNull(environment),
                EventType = parsedEventType,
                UserId = TrimOrNull(userId),
                Release = TrimOrNull(release),
                MinDurationMs = minDurationMs,
                TraceId = TrimOrNull(traceId),
                Search = TrimOrNull(search),
                MinLevel = parsedMinLevel,
                FromUtc = parsedFromUtc,
                ToUtc = parsedToUtc,
                Page = 1,
                PageSize = effectiveLimit
            }, ct);
        });

    [McpServerTool(Name = "get_surrounding_logs", Title = "获取相邻上下文日志", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("按日志 eventId 获取同一服务前后指定秒数窗口内的相邻上下文日志（无 TraceId 时用于定位故障前后现场）")]
    public Task<CallToolResult> GetSurroundingLogsAsync(
        [Description("锚点日志事件 ID（必填）")] string eventId,
        [Description("可选：用于校验归属的项目 ID")] string? projectId = null,
        [Description("前后时间窗口秒数（1-3600，默认 30）")] int? windowSeconds = null,
        [Description("前后各返回的最大条数（1-100，默认 15）")] int? limit = null,
        CancellationToken ct = default)
        => ExecuteAsync(async caller =>
        {
            var id = TrimOrNull(eventId) ?? throw new ArgumentException("eventId is required");
            var requestedProjectId = TrimOrNull(projectId);
            var effectiveWindow = Math.Clamp(windowSeconds ?? 30, 1, 3600);
            var effectiveLimit = Math.Clamp(limit ?? 15, 1, 100);

            var anchor = await eventStore.GetEventAsync(id, ct)
                ?? throw new KeyNotFoundException($"Event '{id}' not found");

            if (!UserAuthService.CanAccessProject(caller, anchor.ProjectId))
                throw new UnauthorizedAccessException($"Access denied for event '{id}'.");

            if (requestedProjectId is not null && !string.Equals(anchor.ProjectId, requestedProjectId, StringComparison.OrdinalIgnoreCase))
                throw new KeyNotFoundException($"Event '{id}' not found in project '{requestedProjectId}'");

            var items = await eventStore.GetSurroundingEventsAsync(anchor, effectiveWindow, effectiveLimit, ct);
            return new
            {
                anchorEventId = anchor.Id,
                projectId = anchor.ProjectId,
                serviceName = anchor.ServiceName,
                windowSeconds = effectiveWindow,
                count = items.Count,
                events = items
            };
        });

    [McpServerTool(Name = "get_trace_timeline", Title = "获取链路时间线", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("按 TraceId（可选 projectId 隔离）获取跨前端与微服务的完整时间线关联日志")]
    public Task<CallToolResult> GetTraceTimelineAsync(
        [Description("分布式链路 TraceId（必填）")] string traceId,
        [Description("可选：按项目 ID 隔离")] string? projectId = null,
        CancellationToken ct = default)
        => ExecuteAsync(async caller =>
        {
            var effectiveTraceId = TrimOrNull(traceId) ?? throw new ArgumentException("traceId is required");
            var (effectiveProj, allowedIds) = ResolveScope(caller, projectId);

            if (allowedIds is { Count: 0 })
                return new { traceId = effectiveTraceId, projectId = (string?)null, total = 0L, returned = 0, truncated = false, timeline = Array.Empty<LogEvent>() };

            const int pageSize = 200;
            const int maxTraceEvents = 1000;
            var collected = new List<LogEvent>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            long totalCount = 0;
            long? cursorMs = null;
            string? cursorId = null;

            while (collected.Count < maxTraceEvents)
            {
                var res = await eventStore.QueryEventsAsync(new EventQuery
                {
                    ProjectId = effectiveProj,
                    AllowedProjectIds = allowedIds,
                    TraceId = effectiveTraceId,
                    CursorTimestampMs = cursorMs,
                    CursorEventId = cursorId,
                    Page = 1,
                    PageSize = pageSize,
                    IncludeTotalCount = cursorMs is null
                }, ct);

                if (cursorMs is null)
                    totalCount = res.TotalCount;
                if (res.Items.Count == 0)
                    break;

                foreach (var item in res.Items)
                {
                    if (collected.Count >= maxTraceEvents) break;
                    if (seenIds.Add(item.Id))
                        collected.Add(item);
                }

                if (res.Items.Count < pageSize)
                    break;

                var last = res.Items[^1];
                cursorMs = last.Timestamp.ToUnixTimeMilliseconds();
                cursorId = last.Id;
            }

            if (collected.Count > totalCount)
                totalCount = collected.Count;

            var items = collected.OrderBy(e => e.Timestamp).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
            return new
            {
                traceId = effectiveTraceId,
                projectId = effectiveProj,
                total = totalCount,
                returned = items.Count,
                truncated = totalCount > items.Count,
                timeline = items
            };
        });

    [McpServerTool(Name = "list_alerts", Title = "列出告警规则与推送记录", ReadOnly = true, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("列出当前用户有权访问项目的告警规则及近期告警推送历史（自动隐藏 Webhook 地址与加签密钥）")]
    public Task<CallToolResult> ListAlertsAsync(
        [Description("可选：按项目 ID 筛选")] string? projectId = null,
        [Description("是否包含近期告警推送历史（默认 true）")] bool? includeDeliveries = null,
        [Description("近期推送历史返回上限（1-50，默认 10）")] int? deliveryLimit = null,
        CancellationToken ct = default)
        => ExecuteAsync(async caller =>
        {
            var (effectiveProj, allowedIds) = ResolveScope(caller, projectId);
            var shouldIncludeDeliveries = includeDeliveries ?? true;
            var effectiveDeliveryLimit = Math.Clamp(deliveryLimit ?? 10, 1, 50);

            if (allowedIds is { Count: 0 })
                return new { rules = Array.Empty<object>(), recentDeliveries = Array.Empty<AlertDeliveryRecord>() };

            var allRules = await metadataStore.GetAlertRulesAsync(effectiveProj, ct);
            var visibleRules = caller.Role == UserRole.Admin
                ? allRules
                : allRules.Where(r => r.ProjectId == "*" || UserAuthService.CanAccessProject(caller, r.ProjectId)).ToList();

            // Never expose webhook URLs or signing secrets over MCP
            var sanitizedRules = visibleRules.Select(r => new
            {
                r.Id,
                r.Name,
                r.ProjectId,
                r.TriggerType,
                r.Environment,
                r.MinLevel,
                r.ServiceName,
                r.WindowMinutes,
                r.Threshold,
                r.CooldownMinutes,
                r.ChannelType,
                hasWebhookSecret = !string.IsNullOrWhiteSpace(r.WebhookSecret),
                r.Enabled,
                r.LastTriggeredAt
            }).ToList();

            IReadOnlyList<AlertDeliveryRecord> deliveries = [];
            if (shouldIncludeDeliveries)
            {
                var res = await metadataStore.QueryAlertDeliveriesAsync(new AlertDeliveryQuery
                {
                    ProjectId = effectiveProj,
                    AllowedProjectIds = allowedIds,
                    Page = 1,
                    PageSize = effectiveDeliveryLimit
                }, ct);
                deliveries = res.Items;
            }

            return new
            {
                rules = sanitizedRules,
                recentDeliveries = deliveries
            };
        });

    [McpServerTool(Name = "resolve_issue", Title = "更新异常状态", ReadOnly = false, Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("更新异常 Issue 的生命周期状态（Fixed / Ignored / Open），支持定时忽略（Snooze）")]
    public Task<CallToolResult> ResolveIssueAsync(
        [Description("异常 Issue ID（必填）")] string issueId,
        [Description("可选：用于校验归属的项目 ID")] string? projectId = null,
        [Description("目标状态：Open、Fixed 或 Ignored（默认 Fixed）")] string? status = null,
        [Description("当 status=Ignored 时定时忽略的小时数（如 24）")] int? snoozeHours = null,
        CancellationToken ct = default)
        => ExecuteAsync(async caller =>
        {
            if (caller.Role < UserRole.Developer)
                throw new UnauthorizedAccessException("Viewer role is read-only and cannot resolve issues.");

            var id = TrimOrNull(issueId) ?? throw new ArgumentException("issueId is required");
            var existing = await LoadAuthorizedStackAsync(caller, id, TrimOrNull(projectId), ct);

            var targetStatus = ParseResolveStatusStrict(status);
            int? normalizedSnooze = snoozeHours is > 0 ? Math.Clamp(snoozeHours.Value, 1, 8760) : null;
            var snoozeUntil = IssueWorkflow.ResolveSnoozeUntil(targetStatus, normalizedSnooze);

            await metadataStore.UpdateStackStatusAsync(id, targetStatus, snoozeUntil, ct);

            var actorName = $"{(string.IsNullOrWhiteSpace(caller.DisplayName) ? caller.Username : caller.DisplayName)} (AI / MCP)";
            await metadataStore.AddIssueActivityAsync(new IssueActivity
            {
                ProjectId = existing.ProjectId,
                IssueId = existing.Id,
                ActivityType = "status_change",
                ActorUserId = caller.Id,
                ActorName = actorName,
                Content = IssueWorkflow.FormatStatusChangeSummary(existing.Status, targetStatus, normalizedSnooze, viaMcp: true),
                CreatedAt = DateTimeOffset.UtcNow
            }, ct);

            var updated = await metadataStore.GetStackAsync(id, ct);
            return new { ok = true, issue = updated };
        });

    [McpServerTool(Name = "add_issue_comment", Title = "回写排查笔记", ReadOnly = false, Idempotent = false, Destructive = false, OpenWorld = false)]
    [Description("向指定 Issue 回写 AI 根因分析、排查结论或修复 Commit / PR 摘要，记录到团队排查时间线中")]
    public Task<CallToolResult> AddIssueCommentAsync(
        [Description("异常 Issue ID（必填）")] string issueId,
        [Description("排查结论、根因分析或修复说明（支持 Markdown）")] string content,
        [Description("可选：用于校验归属的项目 ID")] string? projectId = null,
        [Description("可选：关联的修复 Commit SHA 或 PR 链接")] string? commitRef = null,
        CancellationToken ct = default)
        => ExecuteAsync(async caller =>
        {
            if (caller.Role < UserRole.Developer)
                throw new UnauthorizedAccessException("Viewer role is read-only and cannot add issue comments.");

            var id = TrimOrNull(issueId) ?? throw new ArgumentException("issueId is required");
            var trimmedContent = TrimOrNull(content) ?? throw new ArgumentException("content is required");
            if (trimmedContent.Length > 4000)
                throw new ArgumentException("content must not exceed 4000 characters.");

            var trimmedCommitRef = TrimOrNull(commitRef);
            if (trimmedCommitRef is { Length: > 256 })
                throw new ArgumentException("commitRef must not exceed 256 characters.");

            var existing = await LoadAuthorizedStackAsync(caller, id, TrimOrNull(projectId), ct);

            var fullContent = trimmedCommitRef is null ? trimmedContent : $"{trimmedContent}\n\n`Commit / PR`: `{trimmedCommitRef}`";
            var actorName = $"{(string.IsNullOrWhiteSpace(caller.DisplayName) ? caller.Username : caller.DisplayName)} (AI / MCP)";
            var activity = await metadataStore.AddIssueActivityAsync(new IssueActivity
            {
                ProjectId = existing.ProjectId,
                IssueId = existing.Id,
                ActivityType = "ai_note",
                ActorUserId = caller.Id,
                ActorName = actorName,
                Content = fullContent,
                CreatedAt = DateTimeOffset.UtcNow
            }, ct);

            return new { ok = true, activity };
        });

    private async Task<CallToolResult> ExecuteAsync(Func<UserAccount, Task<object>> action)
    {
        try
        {
            var caller = GetCaller();
            var data = await action(caller);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(data, SunLogJson.Default) }],
                IsError = false
            };
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new McpProtocolException(ex.Message, ForbiddenErrorCode);
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = ex.Message }],
                IsError = true
            };
        }
    }

    private UserAccount GetCaller()
    {
        var httpContext = httpContextAccessor.HttpContext
            ?? throw new UnauthorizedAccessException("Missing HTTP request context for MCP invocation.");
        return UserAuthService.GetRequiredUser(httpContext);
    }

    private static (string? ProjectId, IReadOnlyCollection<string>? AllowedIds) ResolveScope(UserAccount caller, string? requestedProjectId)
    {
        var (allowed, effectivePid, allowedSet) = UserAuthService.ResolveProjectScope(caller, requestedProjectId);
        if (!allowed)
            throw new UnauthorizedAccessException($"Access denied for project '{requestedProjectId}'.");
        return (effectivePid, effectivePid is null ? allowedSet : null);
    }

    private async Task<IssueStack> LoadAuthorizedStackAsync(UserAccount caller, string issueId, string? projectId, CancellationToken ct)
    {
        var stack = await metadataStore.GetStackAsync(issueId, ct)
            ?? throw new KeyNotFoundException($"Issue '{issueId}' not found");
        if (!UserAuthService.CanAccessProject(caller, stack.ProjectId))
            throw new UnauthorizedAccessException($"Access denied for issue '{issueId}'.");
        if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(stack.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            throw new KeyNotFoundException($"Issue '{issueId}' not found in project '{projectId}'");
        return stack;
    }

    private static IssueStatus ParseResolveStatusStrict(string? rawStatus)
    {
        if (rawStatus is null)
            return IssueStatus.Fixed;

        return rawStatus.Trim().ToLowerInvariant() switch
        {
            "open" => IssueStatus.Open,
            "fixed" => IssueStatus.Fixed,
            "ignored" => IssueStatus.Ignored,
            _ => throw new ArgumentException($"Invalid issue status '{rawStatus}'. Allowed values: Open, Fixed, Ignored.")
        };
    }

    private static string? TrimOrNull(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
}
