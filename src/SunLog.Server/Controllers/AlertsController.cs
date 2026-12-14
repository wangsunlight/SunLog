using Microsoft.AspNetCore.Mvc;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Storage;
using SunLog.Pipeline;
using SunLog.Server.Contracts;

namespace SunLog.Server.Controllers;

[Route("api/alerts")]
public sealed class AlertsController(
    ISunLogMetadataStore meta,
    SunLogSecurityOptions securityOptions,
    AlertEngine alertEngine) : SunLogControllerBase
{
    private static readonly HashSet<string> AllowedChannels = new(StringComparer.OrdinalIgnoreCase)
    {
        "feishu", "dingtalk", "wecom", "slack", "webhook"
    };

    [HttpGet]
    public async Task<IActionResult> ListAlerts([FromQuery] string? projectId, CancellationToken ct)
    {
        if (!IsAdmin && !string.IsNullOrWhiteSpace(projectId) && projectId != "*" && !CanAccessProject(projectId))
            return ForbiddenJson();

        var rules = await meta.GetAlertRulesAsync(projectId, ct);
        if (IsAdmin) return Ok(rules);

        var user = CurrentUser;
        if (user.ProjectIds.Count == 0)
            return Ok(Array.Empty<AlertRule>());

        var filtered = rules
            .Where(r => r.ProjectId == "*" || CanAccessProject(r.ProjectId))
            .Select(r => user.Role == UserRole.Viewer || r.ProjectId == "*"
                ? r with { WebhookUrl = MaskWebhookUrl(r.WebhookUrl) }
                : r)
            .ToList();
        return Ok(filtered);
    }

    [HttpPost]
    public async Task<IActionResult> UpsertAlert([FromBody] UpsertAlertRuleRequest? req, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();
        if (req is null || string.IsNullOrWhiteSpace(req.Name))
            return BadRequest(new { error = "告警规则名称不能为空" });

        var trimmedName = req.Name.Trim();
        if (trimmedName.Length > 128)
            return BadRequest(new { error = "告警规则名称不能超过 128 个字符" });

        if (!Enum.IsDefined(req.TriggerType))
            return BadRequest(new { error = "无效的告警触发条件" });

        if (req.WindowMinutes is < 1 or > 1440)
            return BadRequest(new { error = "统计窗口需在 1 ~ 1440 分钟之间" });
        if (req.Threshold is < 1 or > 100_000)
            return BadRequest(new { error = "触发阈值需在 1 ~ 100000 之间" });
        if (req.CooldownMinutes is < 1 or > 1440)
            return BadRequest(new { error = "冷却时间需在 1 ~ 1440 分钟之间" });

        var channel = string.IsNullOrWhiteSpace(req.ChannelType) ? "webhook" : req.ChannelType.Trim().ToLowerInvariant();
        if (!AllowedChannels.Contains(channel))
            return BadRequest(new { error = "不支持的通知渠道类型" });

        var (urlValid, urlErr) = AlertWebhookGuard.ValidateUrlFormat(req.WebhookUrl, securityOptions.AllowPrivateAlertWebhooks);
        if (!urlValid)
            return BadRequest(new { error = urlErr ?? "Webhook 地址无效" });

        var targetProj = string.IsNullOrWhiteSpace(req.ProjectId) ? "*" : req.ProjectId.Trim();
        if (targetProj != "*" && !CanAccessProject(targetProj))
            return ForbiddenJson();
        if (targetProj == "*" && !IsAdmin)
            return ForbiddenJson();

        if (targetProj != "*")
        {
            var project = await meta.GetProjectByIdAsync(targetProj, ct);
            if (project is null)
                return BadRequest(new { error = $"目标项目「{targetProj}」不存在" });
        }

        AlertRule? existing = null;
        if (!string.IsNullOrWhiteSpace(req.Id))
        {
            var allRules = await meta.GetAlertRulesAsync(null, ct);
            existing = allRules.FirstOrDefault(r => r.Id == req.Id);
            if (existing is null)
                return NotFound(new { error = "告警规则不存在" });
            if (existing.ProjectId == "*" && !IsAdmin)
                return ForbiddenJson("仅超级管理员可修改全局告警规则");
            if (existing.ProjectId != "*" && !CanAccessProject(existing.ProjectId))
                return ForbiddenJson();
        }

        var rule = new AlertRule
        {
            Id = existing?.Id ?? $"alr-{Guid.NewGuid():N}"[..12],
            ProjectId = targetProj,
            Name = trimmedName,
            TriggerType = req.TriggerType,
            WindowMinutes = req.WindowMinutes,
            Threshold = req.Threshold,
            CooldownMinutes = req.CooldownMinutes,
            ChannelType = channel,
            WebhookUrl = req.WebhookUrl!.Trim(),
            Enabled = req.Enabled,
            LastTriggeredAt = existing?.LastTriggeredAt
        };

        await meta.UpsertAlertRuleAsync(rule, ct);
        return Ok(rule);
    }

    [HttpPatch("{id}/toggle")]
    public async Task<IActionResult> ToggleAlert(string id, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();

        var rules = await meta.GetAlertRulesAsync(null, ct);
        var existing = rules.FirstOrDefault(r => r.Id == id);
        if (existing is null) return NotFound();
        if (existing.ProjectId == "*" && !IsAdmin) return ForbiddenJson("仅超级管理员可启停全局告警规则");
        if (existing.ProjectId != "*" && !CanAccessProject(existing.ProjectId)) return ForbiddenJson();

        var toggled = existing with { Enabled = !existing.Enabled };
        await meta.UpsertAlertRuleAsync(toggled, ct);
        return Ok(toggled);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteAlert(string id, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();

        var rules = await meta.GetAlertRulesAsync(null, ct);
        var existing = rules.FirstOrDefault(r => r.Id == id);
        if (existing is null) return NoContent();
        if (existing.ProjectId == "*" && !IsAdmin) return ForbiddenJson("仅超级管理员可删除全局告警规则");
        if (existing.ProjectId != "*" && !CanAccessProject(existing.ProjectId)) return ForbiddenJson();

        await meta.DeleteAlertRuleAsync(id, ct);
        await alertEngine.InvalidateRuleCooldownsAsync(id, ct);
        return NoContent();
    }

    [HttpPost("{id}/test")]
    public async Task<IActionResult> TestAlert(string id, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();

        var rules = await meta.GetAlertRulesAsync(null, ct);
        var rule = rules.FirstOrDefault(r => r.Id == id);
        if (rule is null) return NotFound();
        if (rule.ProjectId == "*" && !IsAdmin) return ForbiddenJson("仅超级管理员可测试全局告警规则");
        if (rule.ProjectId != "*" && !CanAccessProject(rule.ProjectId)) return ForbiddenJson();

        var res = await alertEngine.SendTestAlertAsync(rule, ct);
        return Ok(res);
    }

    private static string MaskWebhookUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "https://••••(已隐藏)";
        return $"{uri.Scheme}://{uri.Host}/••••(只读隐藏)";
    }
}
