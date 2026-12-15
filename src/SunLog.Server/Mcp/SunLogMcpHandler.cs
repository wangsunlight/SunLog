using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;
using SunLog.Server.Security;
using SunLog.Server.Services;

namespace SunLog.Server.Mcp;

/// <summary>
/// Built-in Streamable HTTP Model Context Protocol (MCP) JSON-RPC 2.0 handler with strict RBAC
/// and SQL-pushed project-level access control (fails closed when caller is missing).
/// </summary>
public sealed class SunLogMcpHandler
{
    private readonly ISunLogMetadataStore _metadataStore;
    private readonly ISunLogEventStore _eventStore;
    private readonly ILogger<SunLogMcpHandler>? _logger;

    public SunLogMcpHandler(
        ISunLogMetadataStore metadataStore,
        ISunLogEventStore eventStore,
        ILogger<SunLogMcpHandler>? logger = null)
    {
        _metadataStore = metadataStore;
        _eventStore = eventStore;
        _logger = logger;
    }

    private static readonly string[] SupportedProtocolVersions = ["2025-03-26", "2024-11-05"];

    public async Task<object?> HandleJsonRpcAsync(JsonElement request, UserAccount caller, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(caller);

        if (request.ValueKind != JsonValueKind.Object)
            return RpcError(null, -32600, "Invalid Request: expected JSON-RPC object.");

        var hasId = request.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Undefined;
        var id = hasId ? JsonNode.Parse(idEl.GetRawText()) : null;
        var method = request.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String
            ? mEl.GetString() ?? ""
            : "";
        var hasParams = request.TryGetProperty("params", out var paramsEl);

        // JSON-RPC 2.0 notifications have no "id" and receive 202 Accepted with no response body
        if (!hasId)
            return null;

        if (string.IsNullOrWhiteSpace(method))
            return RpcError(id, -32600, "Invalid Request: missing method.");

        try
        {
            switch (method)
            {
                case "initialize":
                {
                    var requestedVersion = hasParams ? GetStr(paramsEl, "protocolVersion") : null;
                    var negotiatedVersion = requestedVersion is not null && SupportedProtocolVersions.Contains(requestedVersion, StringComparer.Ordinal)
                        ? requestedVersion
                        : SupportedProtocolVersions[0];

                    return RpcOk(id, new
                    {
                        protocolVersion = negotiatedVersion,
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "sunlog-mcp", version = SunLogVersion.Current }
                    });
                }
                case "ping":
                    return RpcOk(id, new { });
                case "tools/list":
                    return RpcOk(id, new { tools = GetToolDefinitions() });
                case "tools/call":
                {
                    if (!hasParams || paramsEl.ValueKind != JsonValueKind.Object)
                        return RpcError(id, -32602, "Invalid params: expected object with 'name'.");

                    return RpcOk(id, await ExecuteToolAsync(paramsEl, caller, ct));
                }
                default:
                    return RpcError(id, -32601, $"Method not found: {method}");
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            return RpcError(id, -32003, ex.Message);
        }
        catch (InvalidParamsException ex)
        {
            return RpcError(id, -32602, ex.Message);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Unhandled exception while processing MCP method {Method}", method);
            return RpcError(id, -32603, "Internal server error.");
        }
    }

    private static object RpcOk(JsonNode? id, object result) => new { jsonrpc = "2.0", id, result };
    private static object RpcError(JsonNode? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };

    private async Task<object> ExecuteToolAsync(JsonElement paramsEl, UserAccount caller, CancellationToken ct)
    {
        if (!paramsEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
            throw new InvalidParamsException("Missing required string parameter 'name'.");

        var toolName = nameEl.GetString() ?? string.Empty;
        var args = paramsEl.TryGetProperty("arguments", out var argsEl) ? argsEl : default;

        try
        {
            object data = toolName switch
            {
                "list_projects" => await HandleListProjectsAsync(caller, ct),
                "get_dashboard_summary" => await HandleGetDashboardSummaryAsync(args, caller, ct),
                "list_issues" => await HandleListIssuesAsync(args, caller, ct),
                "get_issue_detail" => await HandleGetIssueDetailAsync(args, caller, ct),
                "search_logs" => await HandleSearchLogsAsync(args, caller, ct),
                "get_surrounding_logs" => await HandleGetSurroundingLogsAsync(args, caller, ct),
                "get_trace_timeline" => await HandleGetTraceTimelineAsync(args, caller, ct),
                "list_alerts" => await HandleListAlertsAsync(args, caller, ct),
                "resolve_issue" => await HandleResolveIssueAsync(args, caller, ct),
                "add_issue_comment" => await HandleAddIssueCommentAsync(args, caller, ct),
                _ => throw new InvalidParamsException($"Unknown SunLog MCP tool: {toolName}")
            };

            var jsonText = JsonSerializer.Serialize(data, SunLogJson.Default);
            return new
            {
                content = new[]
                {
                    new { type = "text", text = jsonText }
                },
                isError = false
            };
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
            return new
            {
                content = new[]
                {
                    new { type = "text", text = ex.Message }
                },
                isError = true
            };
        }
    }

    private async Task<object> HandleListProjectsAsync(UserAccount caller, CancellationToken ct)
    {
        var all = await _metadataStore.GetProjectsAsync(ct);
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
        var stack = await _metadataStore.GetStackAsync(issueId, ct)
            ?? throw new KeyNotFoundException($"Issue '{issueId}' not found");
        if (!UserAuthService.CanAccessProject(caller, stack.ProjectId))
            throw new UnauthorizedAccessException($"Access denied for issue '{issueId}'.");
        if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(stack.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            throw new KeyNotFoundException($"Issue '{issueId}' not found in project '{projectId}'");
        return stack;
    }

    private async Task<object> HandleGetDashboardSummaryAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        var (effectiveProj, allowedIds) = ResolveScope(caller, GetStr(args, "projectId"));
        var environment = TrimOrNull(GetStr(args, "environment"));
        var hours = Math.Clamp(GetInt(args, "hours", 24), 1, 720);

        if (allowedIds is { Count: 0 })
        {
            return new
            {
                hours,
                projectId = (string?)null,
                environment,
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
        var currentStart = now.AddHours(-hours);
        var prevStart = currentStart.AddHours(-hours);

        var (total, errors, users) = await _eventStore.GetMetricsInRangeAsync(effectiveProj, allowedIds, currentStart, now, environment, ct);
        var (prevTotal, prevErrors, _) = await _eventStore.GetMetricsInRangeAsync(effectiveProj, allowedIds, prevStart, currentStart, environment, ct);
        var open = await _metadataStore.GetOpenIssueCountAsync(effectiveProj, allowedIds, environment, ct);
        var hotspots = await _eventStore.GetServiceHotspotsAsync(effectiveProj, allowedIds, currentStart, now, environment, 5, ct);
        var topIssues = await _metadataStore.QueryStacksAsync(new StackQuery
        {
            ProjectId = effectiveProj,
            AllowedProjectIds = allowedIds,
            Environment = environment,
            ActiveOnly = true,
            SortBy = "occurrences",
            Page = 1,
            PageSize = 5
        }, ct);

        return new
        {
            hours,
            projectId = effectiveProj,
            environment,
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
    }

    private async Task<object> HandleListIssuesAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        var status = QueryParsing.ParseOptionalEnumStrict<IssueStatus>(GetStr(args, "status"), "status");
        var (effectiveProj, allowedIds) = ResolveScope(caller, GetStr(args, "projectId"));
        var limit = Math.Clamp(GetInt(args, "limit", 20), 1, 100);
        var sortBy = TrimOrNull(GetStr(args, "sortBy")) ?? "last_seen";
        if (sortBy is not ("last_seen" or "occurrences" or "first_seen" or "affected_users"))
            throw new ArgumentException($"Invalid sortBy value '{sortBy}'. Allowed values: last_seen, occurrences, first_seen, affected_users.");

        if (allowedIds is { Count: 0 })
            return new PagedResult<IssueStack>([], 0, 1, limit);

        return await _metadataStore.QueryStacksAsync(new StackQuery
        {
            ProjectId = effectiveProj,
            AllowedProjectIds = allowedIds,
            Status = status,
            ActiveOnly = GetBool(args, "activeOnly", false),
            ServiceName = TrimOrNull(GetStr(args, "serviceName")),
            Environment = TrimOrNull(GetStr(args, "environment")),
            Search = TrimOrNull(GetStr(args, "search")),
            SortBy = sortBy,
            Page = 1,
            PageSize = limit
        }, ct);
    }

    private async Task<object> HandleGetIssueDetailAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        var issueId = GetStr(args, "issueId") ?? throw new ArgumentException("issueId is required");
        var stack = await LoadAuthorizedStackAsync(caller, issueId, GetStr(args, "projectId"), ct);
        var detail = await IssueWorkflow.LoadDetailAsync(_metadataStore, _eventStore, stack, recentLimit: 5, activitiesLimit: 30, ct);

        return new
        {
            issue = detail.Issue,
            sampleEvent = detail.SampleEvent,
            recentEventCount = detail.RecentTotalCount,
            traceEvents = detail.TraceEvents,
            activities = detail.Activities
        };
    }

    private async Task<object> HandleSearchLogsAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        var minLevel = QueryParsing.ParseOptionalEnumStrict<LogEventLevel>(GetStr(args, "minLevel"), "minLevel");
        var eventType = QueryParsing.ParseOptionalEnumStrict<LogEventType>(GetStr(args, "eventType"), "eventType");
        var fromUtc = QueryParsing.ParseOptionalUtcStrict(GetStr(args, "fromUtc"), "fromUtc");
        var toUtc = QueryParsing.ParseOptionalUtcStrict(GetStr(args, "toUtc"), "toUtc");
        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value > toUtc.Value)
            throw new ArgumentException("fromUtc must not be later than toUtc.");

        var minDurationMs = GetOptionalDouble(args, "minDurationMs");
        if (minDurationMs is < 0)
            throw new ArgumentException("minDurationMs must be >= 0.");

        var (effectiveProj, allowedIds) = ResolveScope(caller, GetStr(args, "projectId"));
        var limit = Math.Clamp(GetInt(args, "limit", 25), 1, 100);

        if (allowedIds is { Count: 0 })
            return new PagedResult<LogEvent>([], 0, 1, limit);

        return await _eventStore.QueryEventsAsync(new EventQuery
        {
            ProjectId = effectiveProj,
            AllowedProjectIds = allowedIds,
            ServiceName = TrimOrNull(GetStr(args, "serviceName")),
            Environment = TrimOrNull(GetStr(args, "environment")),
            EventType = eventType,
            UserId = TrimOrNull(GetStr(args, "userId")),
            Release = TrimOrNull(GetStr(args, "release")),
            MinDurationMs = minDurationMs,
            TraceId = TrimOrNull(GetStr(args, "traceId")),
            Search = TrimOrNull(GetStr(args, "search")),
            MinLevel = minLevel,
            FromUtc = fromUtc,
            ToUtc = toUtc,
            Page = 1,
            PageSize = limit
        }, ct);
    }

    private async Task<object> HandleGetSurroundingLogsAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        var eventId = TrimOrNull(GetStr(args, "eventId")) ?? throw new ArgumentException("eventId is required");
        var requestedProjectId = TrimOrNull(GetStr(args, "projectId"));
        var windowSeconds = Math.Clamp(GetInt(args, "windowSeconds", 30), 1, 3600);
        var limit = Math.Clamp(GetInt(args, "limit", 15), 1, 100);

        var anchor = await _eventStore.GetEventAsync(eventId, ct)
            ?? throw new KeyNotFoundException($"Event '{eventId}' not found");

        if (!UserAuthService.CanAccessProject(caller, anchor.ProjectId))
            throw new UnauthorizedAccessException($"Access denied for event '{eventId}'.");

        if (requestedProjectId is not null && !string.Equals(anchor.ProjectId, requestedProjectId, StringComparison.OrdinalIgnoreCase))
            throw new KeyNotFoundException($"Event '{eventId}' not found in project '{requestedProjectId}'");

        var items = await _eventStore.GetSurroundingEventsAsync(anchor, windowSeconds, limit, ct);
        return new
        {
            anchorEventId = anchor.Id,
            projectId = anchor.ProjectId,
            serviceName = anchor.ServiceName,
            windowSeconds,
            count = items.Count,
            events = items
        };
    }

    private async Task<object> HandleListAlertsAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        var (effectiveProj, allowedIds) = ResolveScope(caller, GetStr(args, "projectId"));
        var includeDeliveries = GetBool(args, "includeDeliveries", true);
        var deliveryLimit = Math.Clamp(GetInt(args, "deliveryLimit", 10), 1, 50);

        if (allowedIds is { Count: 0 })
            return new { rules = Array.Empty<object>(), recentDeliveries = Array.Empty<AlertDeliveryRecord>() };

        var allRules = await _metadataStore.GetAlertRulesAsync(effectiveProj, ct);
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
        if (includeDeliveries)
        {
            var res = await _metadataStore.QueryAlertDeliveriesAsync(new AlertDeliveryQuery
            {
                ProjectId = effectiveProj,
                AllowedProjectIds = allowedIds,
                Page = 1,
                PageSize = deliveryLimit
            }, ct);
            deliveries = res.Items;
        }

        return new
        {
            rules = sanitizedRules,
            recentDeliveries = deliveries
        };
    }

    private async Task<object> HandleGetTraceTimelineAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        var traceId = GetStr(args, "traceId") ?? throw new ArgumentException("traceId is required");
        var (effectiveProj, allowedIds) = ResolveScope(caller, GetStr(args, "projectId"));

        if (allowedIds is { Count: 0 })
            return new { traceId, projectId = (string?)null, total = 0L, returned = 0, truncated = false, timeline = Array.Empty<LogEvent>() };

        const int pageSize = 200;
        const int maxTraceEvents = 1000;
        var collected = new List<LogEvent>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        long totalCount = 0;
        long? cursorMs = null;
        string? cursorId = null;

        while (collected.Count < maxTraceEvents)
        {
            var res = await _eventStore.QueryEventsAsync(new EventQuery
            {
                ProjectId = effectiveProj,
                AllowedProjectIds = allowedIds,
                TraceId = traceId,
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
            traceId,
            projectId = effectiveProj,
            total = totalCount,
            returned = items.Count,
            truncated = totalCount > items.Count,
            timeline = items
        };
    }

    private async Task<object> HandleResolveIssueAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        if (caller.Role < UserRole.Developer)
            throw new UnauthorizedAccessException("Viewer role is read-only and cannot resolve issues.");

        var issueId = GetStr(args, "issueId") ?? throw new ArgumentException("issueId is required");
        var existing = await LoadAuthorizedStackAsync(caller, issueId, GetStr(args, "projectId"), ct);

        var status = ParseResolveStatusStrict(args);
        var snoozeHoursRaw = GetInt(args, "snoozeHours", 0);
        int? snoozeHours = snoozeHoursRaw > 0 ? Math.Clamp(snoozeHoursRaw, 1, 8760) : null;
        var snoozeUntil = IssueWorkflow.ResolveSnoozeUntil(status, snoozeHours);

        await _metadataStore.UpdateStackStatusAsync(issueId, status, snoozeUntil, ct);

        var actorName = $"{(string.IsNullOrWhiteSpace(caller.DisplayName) ? caller.Username : caller.DisplayName)} (AI / MCP)";
        await _metadataStore.AddIssueActivityAsync(new IssueActivity
        {
            ProjectId = existing.ProjectId,
            IssueId = existing.Id,
            ActivityType = "status_change",
            ActorUserId = caller.Id,
            ActorName = actorName,
            Content = IssueWorkflow.FormatStatusChangeSummary(existing.Status, status, snoozeHours, viaMcp: true),
            CreatedAt = DateTimeOffset.UtcNow
        }, ct);

        var updated = await _metadataStore.GetStackAsync(issueId, ct);
        return new { ok = true, issue = updated };
    }

    private async Task<object> HandleAddIssueCommentAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        if (caller.Role < UserRole.Developer)
            throw new UnauthorizedAccessException("Viewer role is read-only and cannot add issue comments.");

        var issueId = TrimOrNull(GetStr(args, "issueId")) ?? throw new ArgumentException("issueId is required");
        var content = TrimOrNull(GetStr(args, "content")) ?? throw new ArgumentException("content is required");
        if (content.Length > 4000)
            throw new ArgumentException("content must not exceed 4000 characters.");

        var commitRef = TrimOrNull(GetStr(args, "commitRef"));
        if (commitRef is { Length: > 256 })
            throw new ArgumentException("commitRef must not exceed 256 characters.");

        var existing = await LoadAuthorizedStackAsync(caller, issueId, TrimOrNull(GetStr(args, "projectId")), ct);

        var fullContent = commitRef is null ? content : $"{content}\n\n`Commit / PR`: `{commitRef}`";
        var actorName = $"{(string.IsNullOrWhiteSpace(caller.DisplayName) ? caller.Username : caller.DisplayName)} (AI / MCP)";
        var activity = await _metadataStore.AddIssueActivityAsync(new IssueActivity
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
    }

    private static IssueStatus ParseResolveStatusStrict(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("status", out var statusEl))
            return IssueStatus.Fixed;

        if (statusEl.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"Invalid issue status value '{statusEl.GetRawText()}'. Allowed values: Open, Fixed, Ignored.");

        var raw = statusEl.GetString()?.Trim();
        return raw?.ToLowerInvariant() switch
        {
            "open" => IssueStatus.Open,
            "fixed" => IssueStatus.Fixed,
            "ignored" => IssueStatus.Ignored,
            _ => throw new ArgumentException($"Invalid issue status '{raw}'. Allowed values: Open, Fixed, Ignored.")
        };
    }

    private static object[] GetToolDefinitions() =>
    [
        Tool("list_projects", "列出当前用户有权访问的 SunLog 项目列表（返回 projectId、名称与平台信息）", new { }),
        Tool("get_dashboard_summary", "获取指定项目/环境/时间窗的线上健康快照（事件总量、错误率、环比变化、活跃异常数、Top 服务热点与高频异常）", new
        {
            projectId = new { type = "string" },
            environment = new { type = "string" },
            hours = new { type = "integer", @default = 24 }
        }),
        Tool("list_issues", "列出 SunLog 中聚合的异常 Issue（支持按项目、环境、状态、活跃态、服务名、关键字筛选与影响用户数排序）", new
        {
            projectId = new { type = "string" },
            environment = new { type = "string" },
            status = new { type = "string", @enum = new[] { "Open", "Fixed", "Ignored" } },
            activeOnly = new { type = "boolean" },
            serviceName = new { type = "string" },
            search = new { type = "string" },
            sortBy = new { type = "string", @enum = new[] { "last_seen", "occurrences", "first_seen", "affected_users" } },
            limit = new { type = "integer", @default = 20 }
        }),
        Tool("get_issue_detail", "获取指定 Issue 的完整堆栈、HTTP 上下文、用户行为面包屑、关联 Trace 时间线与团队排查笔记", new
        {
            issueId = new { type = "string" },
            projectId = new { type = "string" }
        }, ["issueId"]),
        Tool("search_logs", "按全文关键词、项目、环境、服务名、来源类型、用户、版本、耗时、时间范围、TraceId 与日志级别检索 SunLog 日志", new
        {
            projectId = new { type = "string" },
            environment = new { type = "string" },
            search = new { type = "string" },
            serviceName = new { type = "string" },
            eventType = new { type = "string", @enum = new[] { "Log", "Error", "Frontend", "Trace" } },
            userId = new { type = "string" },
            release = new { type = "string" },
            minDurationMs = new { type = "number" },
            traceId = new { type = "string" },
            minLevel = new { type = "string", @enum = new[] { "Trace", "Debug", "Info", "Warning", "Error", "Fatal" } },
            fromUtc = new { type = "string", description = "ISO-8601 UTC 开始时间，例如 2026-01-01T00:00:00Z" },
            toUtc = new { type = "string", description = "ISO-8601 UTC 结束时间" },
            limit = new { type = "integer", @default = 25 }
        }),
        Tool("get_surrounding_logs", "按日志 eventId 获取同一服务前后指定秒数窗口内的相邻上下文日志（无 TraceId 时用于定位故障前后现场）", new
        {
            eventId = new { type = "string" },
            projectId = new { type = "string" },
            windowSeconds = new { type = "integer", @default = 30 },
            limit = new { type = "integer", @default = 15 }
        }, ["eventId"]),
        Tool("get_trace_timeline", "按 TraceId（可选 projectId 隔离）获取跨前端与微服务的完整时间线关联日志", new
        {
            traceId = new { type = "string" },
            projectId = new { type = "string" }
        }, ["traceId"]),
        Tool("list_alerts", "列出当前用户有权访问项目的告警规则及近期告警推送历史（自动隐藏 Webhook 地址与加签密钥）", new
        {
            projectId = new { type = "string" },
            includeDeliveries = new { type = "boolean", @default = true },
            deliveryLimit = new { type = "integer", @default = 10 }
        }),
        Tool("resolve_issue", "更新异常 Issue 的生命周期状态（Fixed / Ignored / Open），支持定时忽略（Snooze）", new
        {
            issueId = new { type = "string" },
            projectId = new { type = "string" },
            status = new { type = "string", @enum = new[] { "Open", "Fixed", "Ignored" } },
            snoozeHours = new { type = "integer", description = "当 status=Ignored 时定时忽略的小时数（如 24）" }
        }, ["issueId"]),
        Tool("add_issue_comment", "向指定 Issue 回写 AI 根因分析、排查结论或修复 Commit / PR 摘要，记录到团队排查时间线中", new
        {
            issueId = new { type = "string" },
            projectId = new { type = "string" },
            content = new { type = "string", description = "排查结论、根因分析或修复说明（支持 Markdown）" },
            commitRef = new { type = "string", description = "可选：关联的修复 Commit SHA 或 PR 链接" }
        }, ["issueId", "content"])
    ];

    private static object Tool(string name, string description, object properties, string[]? required = null)
        => required is null
            ? new { name, description, inputSchema = new { type = "object", properties } }
            : new { name, description, inputSchema = new { type = "object", required, properties } };

    private static string? TrimOrNull(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    private static bool GetBool(JsonElement el, string prop, bool fallback)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v))
            return fallback;
        if (v.ValueKind == JsonValueKind.True) return true;
        if (v.ValueKind == JsonValueKind.False) return false;
        if (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString()?.Trim(), out var parsed))
            return parsed;
        return fallback;
    }

    private static double? GetOptionalDouble(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v) || v.ValueKind == JsonValueKind.Null)
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d))
            return double.IsFinite(d) ? d : throw new ArgumentException($"Invalid numeric value for '{prop}'.");
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString()?.Trim(), CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
            return parsed;
        throw new ArgumentException($"Invalid numeric value for '{prop}'.");
    }

    private static string? GetStr(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int GetInt(JsonElement el, string prop, int fallback)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v))
            return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i))
            return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString()?.Trim(), out var parsed))
            return parsed;
        return fallback;
    }

    private sealed class InvalidParamsException(string message) : Exception(message);
}
