using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Stacking;
using SunLog.Core.Storage;
using SunLog.Server.Contracts;

namespace SunLog.Server.Controllers;

[Route("api/issues")]
public sealed class IssuesController(
    ISunLogMetadataStore meta,
    ISunLogEventStore events,
    SourceMapSymbolicator symbolicator) : SunLogControllerBase
{
    [HttpGet]
    public async Task<IActionResult> ListIssues(
        [FromQuery] string? projectId,
        [FromQuery] string? status,
        [FromQuery] bool? activeOnly,
        [FromQuery] string? serviceName,
        [FromQuery] string? environment,
        [FromQuery] string? search,
        [FromQuery] string? sortBy,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        CancellationToken ct)
    {
        if (page.HasValue && page.Value < 1)
            return BadRequest(new { error = "页码 page 必须为大于等于 1 的整数" });
        if (pageSize.HasValue && (pageSize.Value < 1 || pageSize.Value > 100))
            return BadRequest(new { error = "每页数量 pageSize 必须在 1~100 之间" });

        IssueStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            var trimmedStatus = status.Trim();
            if (int.TryParse(trimmedStatus, out _) || !Enum.TryParse<IssueStatus>(trimmedStatus, true, out var st) || !Enum.IsDefined(st))
                return BadRequest(new { error = $"无效的异常状态筛选参数 status: '{status}'" });
            parsedStatus = st;
        }

        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();
        if (allowedSet is { Count: 0 })
            return Ok(new PagedResult<IssueStack>([], 0, page ?? 1, pageSize ?? 30));

        var res = await meta.QueryStacksAsync(new StackQuery
        {
            ProjectId = effectivePid,
            AllowedProjectIds = effectivePid is null ? allowedSet : null,
            Status = parsedStatus,
            ActiveOnly = activeOnly == true,
            ServiceName = serviceName,
            Environment = environment,
            Search = search,
            SortBy = string.IsNullOrWhiteSpace(sortBy) ? "last_seen" : sortBy,
            Page = page ?? 1,
            PageSize = pageSize ?? 30
        }, ct);

        return Ok(res);
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetIssueDetail(string id, [FromQuery] string? projectId, CancellationToken ct)
    {
        var stack = await meta.GetStackAsync(id, ct);
        if (stack is null) return NotFound();

        if (!CanAccessProject(stack.ProjectId))
            return ForbiddenJson();

        if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(stack.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            return NotFound();

        LogEvent? sample = null;
        if (!string.IsNullOrWhiteSpace(stack.SampleEventId))
            sample = await events.GetEventAsync(stack.SampleEventId, ct);

        if (sample is not null && !string.Equals(sample.ProjectId, stack.ProjectId, StringComparison.OrdinalIgnoreCase))
            sample = null;

        var recent = await events.QueryEventsAsync(new EventQuery
        {
            ProjectId = stack.ProjectId,
            StackHash = stack.StackHash,
            Page = 1,
            PageSize = 15
        }, ct);

        sample ??= recent.Items.FirstOrDefault();
        if (sample is not null)
            sample = symbolicator.SymbolicateEvent(sample);

        IReadOnlyList<LogEvent> traceEvents = [];
        if (!string.IsNullOrWhiteSpace(sample?.TraceId))
        {
            var tr = await events.QueryEventsAsync(new EventQuery
            {
                ProjectId = stack.ProjectId,
                TraceId = sample.TraceId,
                Page = 1,
                PageSize = 50
            }, ct);
            traceEvents = tr.Items.OrderBy(e => e.Timestamp).ToList();
        }

        return Ok(new
        {
            issue = stack,
            sampleEvent = sample,
            recentEvents = recent.Items,
            traceEvents
        });
    }

    [HttpPatch("{id}/status")]
    public async Task<IActionResult> UpdateStatus(
        string id,
        [FromQuery] string? projectId,
        [FromBody] UpdateIssueStatusRequest? body,
        CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();
        if (body?.Status is not { } status || !Enum.IsDefined(status))
            return BadRequest(new { error = "请提供有效的异常状态（open / fixed / ignored / regressed）" });

        var existing = await meta.GetStackAsync(id, ct);
        if (existing is null) return NotFound();
        if (!CanAccessProject(existing.ProjectId))
            return ForbiddenJson();
        if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(existing.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            return NotFound();

        var fixedVer = status == IssueStatus.Fixed
            ? (string.IsNullOrWhiteSpace(body.FixedInRelease) ? existing.LastRelease : body.FixedInRelease.Trim())
            : null;
        await meta.UpdateStackStatusAsync(id, status, fixedVer, ct);
        var updated = await meta.GetStackAsync(id, ct);
        return Ok(updated);
    }

    [HttpPost("bulk-status")]
    public async Task<IActionResult> BulkUpdateStatus([FromBody] BulkIssueStatusRequest? body, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();
        if (body?.Status is not { } status || !Enum.IsDefined(status))
            return BadRequest(new { error = "请提供有效的批量异常状态（open / fixed / ignored / regressed）" });

        if (body.Ids is null || body.Ids.Count == 0)
            return BadRequest(new { error = "请至少选择一条异常" });

        var updated = 0;
        foreach (var id in body.Ids.Take(100))
        {
            var existing = await meta.GetStackAsync(id, ct);
            if (existing is null || !CanAccessProject(existing.ProjectId))
                continue;
            if (!string.IsNullOrWhiteSpace(body.ProjectId) && !string.Equals(existing.ProjectId, body.ProjectId, StringComparison.OrdinalIgnoreCase))
                continue;

            var fixedVer = status == IssueStatus.Fixed
                ? (string.IsNullOrWhiteSpace(body.FixedInRelease) ? existing.LastRelease : body.FixedInRelease.Trim())
                : null;
            await meta.UpdateStackStatusAsync(id, status, fixedVer, ct);
            updated++;
        }

        return Ok(new { updated, status });
    }
}
