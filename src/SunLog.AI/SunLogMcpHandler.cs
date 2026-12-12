using System.Text.Json;
using System.Text.Json.Nodes;
using SunLog.Core.Models;
using SunLog.Core.Serialization;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;

namespace SunLog.AI;

/// <summary>
/// Built-in Streamable HTTP Model Context Protocol (MCP) JSON-RPC 2.0 handler.
/// Pure observability protocol bridge (zero external LLM calls): allows Cursor, Claude Code,
/// Antigravity, and Windsurf to query SunLog issues, SourceMap-symbolicated stack traces,
/// FTS5 logs, and project-isolated distributed traces directly from the developer's IDE.
/// </summary>
public sealed class SunLogMcpHandler
{
    private readonly ISunLogMetadataStore _metadataStore;
    private readonly ISunLogEventStore _eventStore;
    private readonly SourceMapSymbolicator _symbolicator;

    public SunLogMcpHandler(
        ISunLogMetadataStore metadataStore,
        ISunLogEventStore eventStore,
        SourceMapSymbolicator symbolicator)
    {
        _metadataStore = metadataStore;
        _eventStore = eventStore;
        _symbolicator = symbolicator;
    }

    public async Task<object?> HandleJsonRpcAsync(JsonElement request, CancellationToken ct = default)
    {
        var id = request.TryGetProperty("id", out var idEl) ? JsonNode.Parse(idEl.GetRawText()) : null;
        var method = request.TryGetProperty("method", out var mEl) ? mEl.GetString() ?? "" : "";
        var hasParams = request.TryGetProperty("params", out var paramsEl);

        if (method == "notifications/initialized")
            return null;

        try
        {
            object result = method switch
            {
                "initialize" => new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { tools = new { listChanged = false } },
                    serverInfo = new { name = "sunlog-mcp", version = "1.0.0" }
                },
                "ping" => new { },
                "tools/list" => new { tools = GetToolDefinitions() },
                "tools/call" when hasParams => await ExecuteToolAsync(paramsEl, ct),
                _ => throw new InvalidOperationException($"Unsupported MCP method: {method}")
            };

            return new { jsonrpc = "2.0", id, result };
        }
        catch (Exception ex)
        {
            return new
            {
                jsonrpc = "2.0",
                id,
                error = new { code = -32603, message = ex.Message }
            };
        }
    }

    private async Task<object> ExecuteToolAsync(JsonElement paramsEl, CancellationToken ct)
    {
        var toolName = paramsEl.GetProperty("name").GetString() ?? string.Empty;
        var args = paramsEl.TryGetProperty("arguments", out var argsEl) ? argsEl : default;

        object data = toolName switch
        {
            "list_issues" => await HandleListIssuesAsync(args, ct),
            "get_issue_detail" => await HandleGetIssueDetailAsync(args, ct),
            "search_logs" => await HandleSearchLogsAsync(args, ct),
            "get_trace_timeline" => await HandleGetTraceTimelineAsync(args, ct),
            "resolve_issue" => await HandleResolveIssueAsync(args, ct),
            _ => throw new ArgumentException($"Unknown SunLog MCP tool: {toolName}")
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

    private async Task<object> HandleListIssuesAsync(JsonElement args, CancellationToken ct)
    {
        var statusStr = GetStr(args, "status");
        IssueStatus? status = Enum.TryParse<IssueStatus>(statusStr, true, out var st) ? st : null;
        var query = new StackQuery
        {
            ProjectId = GetStr(args, "projectId"),
            Status = status,
            ServiceName = GetStr(args, "serviceName"),
            Search = GetStr(args, "search"),
            Page = 1,
            PageSize = Math.Clamp(GetInt(args, "limit", 20), 1, 100)
        };
        return await _metadataStore.QueryStacksAsync(query, ct);
    }

    private async Task<object> HandleGetIssueDetailAsync(JsonElement args, CancellationToken ct)
    {
        var issueId = GetStr(args, "issueId") ?? throw new ArgumentException("issueId is required");
        var projectId = GetStr(args, "projectId");

        var stack = await _metadataStore.GetStackAsync(issueId, ct)
            ?? throw new KeyNotFoundException($"Issue '{issueId}' not found");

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

    private async Task<object> HandleSearchLogsAsync(JsonElement args, CancellationToken ct)
    {
        var levelStr = GetStr(args, "minLevel");
        LogEventLevel? minLevel = Enum.TryParse<LogEventLevel>(levelStr, true, out var lv) ? lv : null;
        var q = new EventQuery
        {
            ProjectId = GetStr(args, "projectId"),
            ServiceName = GetStr(args, "serviceName"),
            TraceId = GetStr(args, "traceId"),
            Search = GetStr(args, "search"),
            MinLevel = minLevel,
            Page = 1,
            PageSize = Math.Clamp(GetInt(args, "limit", 25), 1, 100)
        };
        return await _eventStore.QueryEventsAsync(q, ct);
    }

    private async Task<object> HandleGetTraceTimelineAsync(JsonElement args, CancellationToken ct)
    {
        var traceId = GetStr(args, "traceId") ?? throw new ArgumentException("traceId is required");
        var projectId = GetStr(args, "projectId");
        var res = await _eventStore.QueryEventsAsync(new EventQuery
        {
            ProjectId = projectId,
            TraceId = traceId,
            Page = 1,
            PageSize = 100
        }, ct);

        return new
        {
            traceId,
            projectId,
            total = res.TotalCount,
            timeline = res.Items.OrderBy(e => e.Timestamp).ToList()
        };
    }

    private async Task<object> HandleResolveIssueAsync(JsonElement args, CancellationToken ct)
    {
        var issueId = GetStr(args, "issueId") ?? throw new ArgumentException("issueId is required");
        var projectId = GetStr(args, "projectId");
        var existing = await _metadataStore.GetStackAsync(issueId, ct)
            ?? throw new KeyNotFoundException($"Issue '{issueId}' not found");

        if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(existing.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            throw new KeyNotFoundException($"Issue '{issueId}' not found in project '{projectId}'");

        var statusStr = GetStr(args, "status") ?? "Fixed";
        var status = Enum.TryParse<IssueStatus>(statusStr, true, out var st) ? st : IssueStatus.Fixed;
        var fixedIn = GetStr(args, "fixedInRelease");

        await _metadataStore.UpdateStackStatusAsync(issueId, status, fixedIn, ct);
        var updated = await _metadataStore.GetStackAsync(issueId, ct);
        return new { ok = true, issue = updated };
    }

    private static object[] GetToolDefinitions() =>
    [
        new
        {
            name = "list_issues",
            description = "列出 SunLog 中聚合的异常 Issue（支持按项目、状态、服务名或关键字筛选）",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    projectId = new { type = "string" },
                    status = new { type = "string", @enum = new[] { "Open", "Fixed", "Ignored", "Regressed" } },
                    serviceName = new { type = "string" },
                    search = new { type = "string" },
                    limit = new { type = "integer", @default = 20 }
                }
            }
        },
        new
        {
            name = "get_issue_detail",
            description = "获取指定 Issue 的完整堆栈（含 SourceMap 源码还原）、HTTP 上下文、用户行为面包屑与关联 Trace 时间线",
            inputSchema = new
            {
                type = "object",
                required = new[] { "issueId" },
                properties = new
                {
                    issueId = new { type = "string" },
                    projectId = new { type = "string" }
                }
            }
        },
        new
        {
            name = "search_logs",
            description = "按全文关键词、项目、服务名、TraceId 与日志级别检索 SunLog 日志",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    projectId = new { type = "string" },
                    search = new { type = "string" },
                    serviceName = new { type = "string" },
                    traceId = new { type = "string" },
                    minLevel = new { type = "string", @enum = new[] { "Trace", "Debug", "Info", "Warning", "Error", "Fatal" } },
                    limit = new { type = "integer", @default = 25 }
                }
            }
        },
        new
        {
            name = "get_trace_timeline",
            description = "按 TraceId（可选 projectId 隔离）获取跨前端与微服务的完整时间线关联日志",
            inputSchema = new
            {
                type = "object",
                required = new[] { "traceId" },
                properties = new
                {
                    traceId = new { type = "string" },
                    projectId = new { type = "string" }
                }
            }
        },
        new
        {
            name = "resolve_issue",
            description = "更新异常 Issue 的生命周期状态（Fixed / Ignored / Open），支持标记修复版本号以自动检测回归",
            inputSchema = new
            {
                type = "object",
                required = new[] { "issueId" },
                properties = new
                {
                    issueId = new { type = "string" },
                    projectId = new { type = "string" },
                    status = new { type = "string", @enum = new[] { "Open", "Fixed", "Ignored" } },
                    fixedInRelease = new { type = "string" }
                }
            }
        }
    ];

    private static string? GetStr(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int GetInt(JsonElement el, string prop, int fallback)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt32(out var i)
            ? i
            : fallback;
}
