using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Storage;
using SunLog.Server.Contracts;

namespace SunLog.Server.Controllers;

[Route("api/saved-views")]
public sealed class SavedViewsController(ISunLogMetadataStore meta) : SunLogControllerBase
{
    [HttpGet]
    public async Task<IActionResult> ListViews([FromQuery] string? projectId, CancellationToken ct)
    {
        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();

        var views = await meta.GetSavedViewsAsync(CurrentUser.Id, effectivePid, allowedSet, ct);
        return Ok(views);
    }

    [HttpPost]
    public async Task<IActionResult> UpsertView([FromBody] UpsertSavedViewRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest(new { error = "无效的视图请求体" });

        var name = body.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
            return BadRequest(new { error = "视图名称不能为空且不能超过 128 个字符" });

        var queryJson = string.IsNullOrWhiteSpace(body.QueryJson) ? "{}" : body.QueryJson.Trim();
        if (queryJson.Length > 8192)
            return BadRequest(new { error = "查询条件数据过大" });

        try
        {
            using var doc = JsonDocument.Parse(queryJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return BadRequest(new { error = "queryJson 必须是有效的 JSON 对象" });
        }
        catch (JsonException)
        {
            return BadRequest(new { error = "queryJson 格式无效" });
        }

        var normalizedProjectId = string.IsNullOrWhiteSpace(body.ProjectId) ? null : body.ProjectId.Trim();
        if (normalizedProjectId is not null)
        {
            if (!CanAccessProject(normalizedProjectId))
                return ForbiddenJson("无权为该项目保存视图");
            if (await meta.GetProjectByIdAsync(normalizedProjectId, ct) is null)
                return BadRequest(new { error = $"目标项目「{normalizedProjectId}」不存在" });
        }

        if (body.IsShared && !CanWriteIssues)
            return ForbiddenJson("只读成员仅可保存个人视图，无法创建团队共享视图");
        if (body.IsShared && normalizedProjectId is null && !IsAdmin)
            return ForbiddenJson("仅超级管理员可创建跨项目的全局共享视图");

        SavedLogView? existing = null;
        if (!string.IsNullOrWhiteSpace(body.Id))
        {
            existing = await meta.GetSavedViewByIdAsync(body.Id.Trim(), ct);
            if (existing is null)
                return NotFound(new { error = "指定的查询视图不存在" });
            if (!IsAdmin && !string.Equals(existing.UserId, CurrentUser.Id, StringComparison.Ordinal))
                return ForbiddenJson("无权修改其他成员创建的查询视图");
        }

        var view = new SavedLogView
        {
            Id = existing?.Id ?? $"view-{Guid.NewGuid():N}"[..16],
            UserId = existing?.UserId ?? CurrentUser.Id,
            ProjectId = normalizedProjectId,
            Name = name,
            QueryJson = queryJson,
            IsShared = body.IsShared,
            CreatedAt = existing?.CreatedAt ?? DateTimeOffset.UtcNow
        };

        var saved = await meta.UpsertSavedViewAsync(view, ct);
        return Ok(saved);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteView(string id, CancellationToken ct)
    {
        var existing = await meta.GetSavedViewByIdAsync(id, ct);
        if (existing is null) return NotFound();

        if (!IsAdmin && !string.Equals(existing.UserId, CurrentUser.Id, StringComparison.Ordinal))
            return ForbiddenJson("仅视图创建者或管理员可删除该视图");

        await meta.DeleteSavedViewAsync(existing.Id, ct);
        return Ok(new { deleted = true, id = existing.Id });
    }
}
