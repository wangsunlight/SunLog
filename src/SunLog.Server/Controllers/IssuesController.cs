using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Server.Contracts;
using SunLog.Server.Services;

namespace SunLog.Server.Controllers;

[Route("api/issues")]
public sealed class IssuesController(
    ISunLogMetadataStore meta,
    ISunLogEventStore events) : SunLogControllerBase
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
        if (ValidatePagination(page, pageSize, 100) is { } pageErr) return pageErr;

        if (!TryParseOptionalEnum<IssueStatus>(status, out var parsedStatus))
            return BadRequest(new { error = $"无效的异常状态筛选参数 status: '{status}'" });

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
        var (stack, err) = await LoadAuthorizedStackAsync(id, projectId, ct);
        if (err is not null) return err;

        var detail = await IssueWorkflow.LoadDetailAsync(meta, events, stack!, recentLimit: 15, activitiesLimit: 100, ct);
        return Ok(new
        {
            issue = detail.Issue,
            sampleEvent = detail.SampleEvent,
            recentEvents = detail.RecentEvents,
            traceEvents = detail.TraceEvents,
            activities = detail.Activities
        });
    }

    [HttpGet("{id}/histogram")]
    public async Task<IActionResult> GetIssueHistogram(
        string id,
        [FromQuery] string? projectId,
        [FromQuery] int? hours,
        CancellationToken ct)
    {
        if (ValidateHours(hours) is { } hoursErr) return hoursErr;

        var (stack, err) = await LoadAuthorizedStackAsync(id, projectId, ct);
        if (err is not null) return err;

        var h = hours ?? 24;
        var bucketMinutes = h <= 24 ? 60 : h <= 72 ? 180 : 360;
        var now = DateTimeOffset.UtcNow;

        var buckets = await events.GetHistogramAsync(new HistogramQuery
        {
            ProjectId = stack!.ProjectId,
            StackHash = stack.StackHash,
            FromUtc = now.AddHours(-h),
            ToUtc = now,
            BucketMinutes = bucketMinutes
        }, ct);

        return Ok(buckets);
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
            return BadRequest(new { error = "请提供有效的异常状态（open / fixed / ignored）" });
        if (body.SnoozeHours.HasValue && (body.SnoozeHours.Value < 1 || body.SnoozeHours.Value > 8760))
            return BadRequest(new { error = "定时忽略时长 snoozeHours 必须在 1~8760 小时之间" });

        var (existing, err) = await LoadAuthorizedStackAsync(id, projectId, ct);
        if (err is not null) return err;

        var snoozeUntil = IssueWorkflow.ResolveSnoozeUntil(status, body.SnoozeHours);
        await meta.UpdateStackStatusAsync(id, status, snoozeUntil, ct);

        await meta.AddIssueActivityAsync(new IssueActivity
        {
            ProjectId = existing!.ProjectId,
            IssueId = existing.Id,
            ActivityType = "status_change",
            ActorUserId = CurrentUser.Id,
            ActorName = CurrentActorName,
            Content = IssueWorkflow.FormatStatusChangeSummary(existing.Status, status, body.SnoozeHours),
            CreatedAt = DateTimeOffset.UtcNow
        }, ct);

        var updated = await meta.GetStackAsync(id, ct);
        return Ok(updated);
    }

    [HttpPost("bulk-status")]
    public async Task<IActionResult> BulkUpdateStatus([FromBody] BulkIssueStatusRequest? body, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();
        if (body?.Status is not { } status || !Enum.IsDefined(status))
            return BadRequest(new { error = "请提供有效的批量异常状态（open / fixed / ignored）" });
        if (body.SnoozeHours.HasValue && (body.SnoozeHours.Value < 1 || body.SnoozeHours.Value > 8760))
            return BadRequest(new { error = "定时忽略时长 snoozeHours 必须在 1~8760 小时之间" });
        if (body.Ids is null || body.Ids.Count == 0)
            return BadRequest(new { error = "请至少选择一条异常" });

        var actorName = CurrentActorName;
        var snoozeUntil = IssueWorkflow.ResolveSnoozeUntil(status, body.SnoozeHours);
        var updated = 0;
        foreach (var id in body.Ids.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).Take(100))
        {
            var existing = await meta.GetStackAsync(id, ct);
            if (existing is null || !CanAccessProject(existing.ProjectId))
                continue;
            if (!string.IsNullOrWhiteSpace(body.ProjectId) && !string.Equals(existing.ProjectId, body.ProjectId, StringComparison.OrdinalIgnoreCase))
                continue;

            await meta.UpdateStackStatusAsync(id, status, snoozeUntil, ct);
            await meta.AddIssueActivityAsync(new IssueActivity
            {
                ProjectId = existing.ProjectId,
                IssueId = existing.Id,
                ActivityType = "status_change",
                ActorUserId = CurrentUser.Id,
                ActorName = actorName,
                Content = IssueWorkflow.FormatStatusChangeSummary(existing.Status, status, body.SnoozeHours),
                CreatedAt = DateTimeOffset.UtcNow
            }, ct);
            updated++;
        }

        return Ok(new { updated, status });
    }

    [HttpGet("{id}/activities")]
    public async Task<IActionResult> ListActivities(string id, [FromQuery] string? projectId, CancellationToken ct)
    {
        var (existing, err) = await LoadAuthorizedStackAsync(id, projectId, ct);
        if (err is not null) return err;

        var list = await meta.GetIssueActivitiesAsync(existing!.Id, 100, ct);
        return Ok(list);
    }

    [HttpPost("{id}/comments")]
    public async Task<IActionResult> AddComment(
        string id,
        [FromQuery] string? projectId,
        [FromBody] CreateIssueCommentRequest? body,
        CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();
        var content = body?.Content?.Trim();
        if (string.IsNullOrWhiteSpace(content))
            return BadRequest(new { error = "评论内容不能为空" });
        if (content.Length > 4000)
            return BadRequest(new { error = "评论内容不能超过 4000 个字符" });

        var (existing, err) = await LoadAuthorizedStackAsync(id, projectId, ct);
        if (err is not null) return err;

        var activity = await meta.AddIssueActivityAsync(new IssueActivity
        {
            ProjectId = existing!.ProjectId,
            IssueId = existing.Id,
            ActivityType = "comment",
            ActorUserId = CurrentUser.Id,
            ActorName = CurrentActorName,
            Content = content,
            CreatedAt = DateTimeOffset.UtcNow
        }, ct);

        return Created($"/api/issues/{existing.Id}/activities", activity);
    }

    [HttpDelete("{id}/comments/{activityId}")]
    public async Task<IActionResult> DeleteComment(string id, string activityId, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();
        var (existing, err) = await LoadAuthorizedStackAsync(id, null, ct);
        if (err is not null) return err;

        var activity = await meta.GetIssueActivityByIdAsync(activityId, ct);
        if (activity is null || !string.Equals(activity.IssueId, existing!.Id, StringComparison.Ordinal))
            return NotFound();
        if (activity.ActivityType is not ("comment" or "ai_note"))
            return BadRequest(new { error = "系统自动记录的时间线事件不可删除" });
        if (!IsAdmin && !string.Equals(activity.ActorUserId, CurrentUser.Id, StringComparison.Ordinal))
            return ForbiddenJson("仅评论作者或管理员可删除该笔记");

        await meta.DeleteIssueActivityAsync(activity.Id, ct);
        return Ok(new { deleted = true, id = activity.Id });
    }

    private string CurrentActorName
        => string.IsNullOrWhiteSpace(CurrentUser.DisplayName) ? CurrentUser.Username : CurrentUser.DisplayName;

    private async Task<(IssueStack? Stack, IActionResult? Error)> LoadAuthorizedStackAsync(
        string id,
        string? projectId,
        CancellationToken ct)
    {
        var stack = await meta.GetStackAsync(id, ct);
        if (stack is null) return (null, NotFound());
        if (!CanAccessProject(stack.ProjectId)) return (null, ForbiddenJson());
        if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(stack.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
            return (null, NotFound());
        return (stack, null);
    }
}
