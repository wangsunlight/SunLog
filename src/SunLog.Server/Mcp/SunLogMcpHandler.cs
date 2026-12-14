using System.Text.Json;
using System.Text.Json.Nodes;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;

namespace SunLog.Server.Mcp;

/// <summary>
/// Built-in Streamable HTTP Model Context Protocol (MCP) JSON-RPC 2.0 handler with strict RBAC
/// and SQL-pushed project-level access control (fails closed when caller is missing).
/// </summary>
public sealed class SunLogMcpHandler
{
    private readonly ISunLogMetadataStore _metadataStore;
    private readonly ISunLogEventStore _eventStore;
    private readonly SourceMapSymbolicator _symbolicator;
    private readonly ILogger<SunLogMcpHandler>? _logger;

    public SunLogMcpHandler(
        ISunLogMetadataStore metadataStore,
        ISunLogEventStore eventStore,
        SourceMapSymbolicator symbolicator,
        ILogger<SunLogMcpHandler>? logger = null)
    {
        _metadataStore = metadataStore;
        _eventStore = eventStore;
        _symbolicator = symbolicator;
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

        // JSON-RPC 2.0 notifications (no id, or notifications/*) receive 202 Accepted with no body
        if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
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
                        serverInfo = new { name = "sunlog-mcp", version = "1.0.0" }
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
                "list_issues" => await HandleListIssuesAsync(args, caller, ct),
                "get_issue_detail" => await HandleGetIssueDetailAsync(args, caller, ct),
                "search_logs" => await HandleSearchLogsAsync(args, caller, ct),
                "get_trace_timeline" => await HandleGetTraceTimelineAsync(args, caller, ct),
                "resolve_issue" => await HandleResolveIssueAsync(args, caller, ct),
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
            : all.Where(p => CanAccess(caller, p.Id)).ToList();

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

    private static bool CanAccess(UserAccount caller, string projectId)
        => caller.Role == UserRole.Admin
        || caller.ProjectIds.Contains(projectId, StringComparer.OrdinalIgnoreCase);

    private static (string? ProjectId, IReadOnlyCollection<string>? AllowedIds) ResolveScope(UserAccount caller, string? requestedProjectId)
    {
        if (caller.Role == UserRole.Admin)
            return (string.IsNullOrWhiteSpace(requestedProjectId) ? null : requestedProjectId, null);

        if (!string.IsNullOrWhiteSpace(requestedProjectId))
        {
            if (!CanAccess(caller, requestedProjectId))
                throw new UnauthorizedAccessException($"Access denied for project '{requestedProjectId}'.");
            return (requestedProjectId, null);
        }

        if (caller.ProjectIds.Count == 1)
            return (caller.ProjectIds[0], null);

        return (null, caller.ProjectIds);
    }

    private async Task<object> HandleListIssuesAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        var status = ParseOptionalEnumStrict<IssueStatus>(GetStr(args, "status"), "status");
        var (effectiveProj, allowedIds) = ResolveScope(caller, GetStr(args, "projectId"));
        var limit = Math.Clamp(GetInt(args, "limit", 20), 1, 100);

        if (allowedIds is { Count: 0 })
            return new PagedResult<IssueStack>([], 0, 1, limit);

        return await _metadataStore.QueryStacksAsync(new StackQuery
        {
            ProjectId = effectiveProj,
            AllowedProjectIds = allowedIds,
            Status = status,
            ServiceName = GetStr(args, "serviceName"),
            Search = GetStr(args, "search"),
            Page = 1,
            PageSize = limit
        }, ct);
    }

    private async Task<object> HandleGetIssueDetailAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        var issueId = GetStr(args, "issueId") ?? throw new ArgumentException("issueId is required");
        var projectId = GetStr(args, "projectId");

        var stack = await _metadataStore.GetStackAsync(issueId, ct)
            ?? throw new KeyNotFoundException($"Issue '{issueId}' not found");

        if (!CanAccess(caller, stack.ProjectId))
            throw new UnauthorizedAccessException($"Access denied for issue '{issueId}'.");

        if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(stack.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            throw new KeyNotFoundException($"Issue '{issueId}' not found in project '{projectId}'");

        LogEvent? sample = null;
        if (!string.IsNullOrWhiteSpace(stack.SampleEventId))
            sample = await _eventStore.GetEventAsync(stack.SampleEventId, ct);

        if (sample is not null && !string.Equals(sample.ProjectId, stack.ProjectId, StringComparison.OrdinalIgnoreCase))
            sample = null;

        var recent = await _eventStore.QueryEventsAsync(new EventQuery
        {
            ProjectId = stack.ProjectId,
            StackHash = stack.StackHash,
            Page = 1,
            PageSize = 5
        }, ct);

        sample ??= recent.Items.FirstOrDefault();
        if (sample is not null)
            sample = _symbolicator.SymbolicateEvent(sample);

        IReadOnlyList<LogEvent> traceEvents = [];
        if (!string.IsNullOrWhiteSpace(sample?.TraceId))
        {
            var tr = await _eventStore.QueryEventsAsync(new EventQuery
            {
                ProjectId = stack.ProjectId,
                TraceId = sample.TraceId,
                Page = 1,
                PageSize = 50
            }, ct);
            traceEvents = tr.Items.OrderBy(e => e.Timestamp).ToList();
        }

        return new
        {
            issue = stack,
            sampleEvent = sample,
            recentEventCount = recent.TotalCount,
            traceEvents
        };
    }

    private async Task<object> HandleSearchLogsAsync(JsonElement args, UserAccount caller, CancellationToken ct)
    {
        var minLevel = ParseOptionalEnumStrict<LogEventLevel>(GetStr(args, "minLevel"), "minLevel");
        var (effectiveProj, allowedIds) = ResolveScope(caller, GetStr(args, "projectId"));
        var limit = Math.Clamp(GetInt(args, "limit", 25), 1, 100);

        if (allowedIds is { Count: 0 })
            return new PagedResult<LogEvent>([], 0, 1, limit);

        return await _eventStore.QueryEventsAsync(new EventQuery
        {
            ProjectId = effectiveProj,
            AllowedProjectIds = allowedIds,
            ServiceName = GetStr(args, "serviceName"),
            TraceId = GetStr(args, "traceId"),
            Search = GetStr(args, "search"),
            MinLevel = minLevel,
            Page = 1,
            PageSize = limit
        }, ct);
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
                PageSize = pageSize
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
        var projectId = GetStr(args, "projectId");
        var existing = await _metadataStore.GetStackAsync(issueId, ct)
            ?? throw new KeyNotFoundException($"Issue '{issueId}' not found");

        if (!CanAccess(caller, existing.ProjectId))
            throw new UnauthorizedAccessException($"Access denied for issue '{issueId}'.");

        if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(existing.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            throw new KeyNotFoundException($"Issue '{issueId}' not found in project '{projectId}'");

        var status = ParseResolveStatusStrict(args);

        var fixedIn = status == IssueStatus.Fixed
            ? (string.IsNullOrWhiteSpace(GetStr(args, "fixedInRelease")) ? existing.LastRelease : GetStr(args, "fixedInRelease")!.Trim())
            : null;

        await _metadataStore.UpdateStackStatusAsync(issueId, status, fixedIn, ct);
        var updated = await _metadataStore.GetStackAsync(issueId, ct);
        return new { ok = true, issue = updated };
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
        Tool("list_issues", "列出 SunLog 中聚合的异常 Issue（支持按项目、状态、服务名或关键字筛选）", new
        {
            projectId = new { type = "string" },
            status = new { type = "string", @enum = new[] { "Open", "Fixed", "Ignored", "Regressed" } },
            serviceName = new { type = "string" },
            search = new { type = "string" },
            limit = new { type = "integer", @default = 20 }
        }),
        Tool("get_issue_detail", "获取指定 Issue 的完整堆栈（含 SourceMap 源码还原）、HTTP 上下文、用户行为面包屑与关联 Trace 时间线", new
        {
            issueId = new { type = "string" },
            projectId = new { type = "string" }
        }, ["issueId"]),
        Tool("search_logs", "按全文关键词、项目、服务名、TraceId 与日志级别检索 SunLog 日志", new
        {
            projectId = new { type = "string" },
            search = new { type = "string" },
            serviceName = new { type = "string" },
            traceId = new { type = "string" },
            minLevel = new { type = "string", @enum = new[] { "Trace", "Debug", "Info", "Warning", "Error", "Fatal" } },
            limit = new { type = "integer", @default = 25 }
        }),
        Tool("get_trace_timeline", "按 TraceId（可选 projectId 隔离）获取跨前端与微服务的完整时间线关联日志", new
        {
            traceId = new { type = "string" },
            projectId = new { type = "string" }
        }, ["traceId"]),
        Tool("resolve_issue", "更新异常 Issue 的生命周期状态（Fixed / Ignored / Open），支持标记修复版本号以自动检测回归", new
        {
            issueId = new { type = "string" },
            projectId = new { type = "string" },
            status = new { type = "string", @enum = new[] { "Open", "Fixed", "Ignored" } },
            fixedInRelease = new { type = "string" }
        }, ["issueId"])
    ];

    private static object Tool(string name, string description, object properties, string[]? required = null)
        => required is null
            ? new { name, description, inputSchema = new { type = "object", properties } }
            : new { name, description, inputSchema = new { type = "object", required, properties } };

    private static TEnum? ParseOptionalEnumStrict<TEnum>(string? raw, string paramName) where TEnum : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (int.TryParse(trimmed, out _) || !Enum.TryParse<TEnum>(trimmed, true, out var parsed) || !Enum.IsDefined(parsed))
            throw new ArgumentException($"Invalid {paramName} value '{raw}'. Allowed values: {string.Join(", ", Enum.GetNames<TEnum>())}.");
        return parsed;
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
