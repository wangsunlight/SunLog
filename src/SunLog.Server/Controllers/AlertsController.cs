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
        if (IsAdmin)
            return Ok(rules.Select(MaskRuleSecret).ToList());

        var user = CurrentUser;
        if (user.ProjectIds.Count == 0)
            return Ok(Array.Empty<AlertRule>());

        var filtered = rules
            .Where(r => r.ProjectId == "*" || CanAccessProject(r.ProjectId))
            .Select(r =>
            {
                var masked = MaskRuleSecret(r);
                return user.Role == UserRole.Viewer || r.ProjectId == "*"
                    ? masked with { WebhookUrl = MaskWebhookUrl(r.WebhookUrl) }
                    : masked;
            })
            .ToList();
        return Ok(filtered);
    }

    [HttpGet("deliveries")]
    public async Task<IActionResult> ListDeliveries(
        [FromQuery] string? projectId,
        [FromQuery] string? ruleId,
        [FromQuery] bool? success,
        [FromQuery] int? page,
        [FromQuery] int? pageSize,
        CancellationToken ct)
    {
        if (ValidatePagination(page, pageSize, 100) is { } err) return err;

        var (allowed, effectivePid, allowedSet) = ResolveProjectScope(projectId);
        if (!allowed) return ForbiddenJson();
        if (allowedSet is { Count: 0 })
            return Ok(new PagedResult<AlertDeliveryRecord>([], 0, page ?? 1, pageSize ?? 30));

        var result = await meta.QueryAlertDeliveriesAsync(new AlertDeliveryQuery
        {
            ProjectId = effectivePid,
            AllowedProjectIds = effectivePid is null ? allowedSet : null,
            RuleId = string.IsNullOrWhiteSpace(ruleId) ? null : ruleId.Trim(),
            Success = success,
            Page = page ?? 1,
            PageSize = pageSize ?? 30
        }, ct);

        return Ok(result);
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

        var env = string.IsNullOrWhiteSpace(req.Environment) ? null : req.Environment.Trim();
        if (env is { Length: > 64 })
            return BadRequest(new { error = "环境筛选长度不能超过 64 个字符" });

        var service = string.IsNullOrWhiteSpace(req.ServiceName) ? null : req.ServiceName.Trim();
        if (service is { Length: > 128 })
            return BadRequest(new { error = "服务名筛选长度不能超过 128 个字符" });

        if (req.MinLevel.HasValue && !Enum.IsDefined(req.MinLevel.Value))
            return BadRequest(new { error = "无效的最低日志级别筛选" });

        var incomingSecret = string.IsNullOrWhiteSpace(req.WebhookSecret) ? null : req.WebhookSecret.Trim();
        if (incomingSecret is { Length: > 256 })
            return BadRequest(new { error = "加签密钥长度不能超过 256 个字符" });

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
            var (loaded, loadErr) = await LoadAuthorizedRuleAsync(req.Id, "仅超级管理员可修改全局告警规则", ct);
            if (loadErr is not null) return loadErr;
            existing = loaded;
        }

        var effectiveSecret = req.ClearWebhookSecret
            ? null
            : (incomingSecret is not null && !IsMaskedSecret(incomingSecret)
                ? incomingSecret
                : existing?.WebhookSecret);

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
            WebhookSecret = effectiveSecret,
            Environment = env,
            MinLevel = req.MinLevel,
            ServiceName = service,
            Enabled = req.Enabled,
            LastTriggeredAt = existing?.LastTriggeredAt
        };

        await meta.UpsertAlertRuleAsync(rule, ct);
        if (existing is not null)
            await alertEngine.InvalidateRuleCooldownsAsync(rule.Id, ct);
        else
            alertEngine.InvalidateRulesCache();
        await RecordAuditAsync(meta, existing is null ? "alert.create" : "alert.update", "alert", rule.Id, rule.ProjectId == "*" ? null : rule.ProjectId,
            $"{(existing is null ? "新建" : "更新")}告警规则「{rule.Name}」（渠道：{rule.ChannelType}，范围：{rule.ProjectId}）", ct);
        return Ok(MaskRuleSecret(rule));
    }

    [HttpPatch("{id}/toggle")]
    public async Task<IActionResult> ToggleAlert(string id, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();

        var (existing, err) = await LoadAuthorizedRuleAsync(id, "仅超级管理员可启停全局告警规则", ct);
        if (err is not null) return err;

        var toggled = existing! with { Enabled = !existing.Enabled };
        await meta.UpsertAlertRuleAsync(toggled, ct);
        alertEngine.InvalidateRulesCache();
        await RecordAuditAsync(meta, "alert.toggle", "alert", toggled.Id, toggled.ProjectId == "*" ? null : toggled.ProjectId,
            $"{(toggled.Enabled ? "启用" : "停用")}告警规则「{toggled.Name}」", ct);
        return Ok(MaskRuleSecret(toggled));
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeleteAlert(string id, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();

        var existing = await meta.GetAlertRuleByIdAsync(id, ct);
        if (existing is null) return NoContent();
        if (existing.ProjectId == "*" && !IsAdmin) return ForbiddenJson("仅超级管理员可删除全局告警规则");
        if (existing.ProjectId != "*" && !CanAccessProject(existing.ProjectId)) return ForbiddenJson();

        await meta.DeleteAlertRuleAsync(id, ct);
        await alertEngine.InvalidateRuleCooldownsAsync(id, ct);
        await RecordAuditAsync(meta, "alert.delete", "alert", existing.Id, existing.ProjectId == "*" ? null : existing.ProjectId,
            $"删除告警规则「{existing.Name}」", ct);
        return NoContent();
    }

    [HttpPost("{id}/test")]
    public async Task<IActionResult> TestAlert(string id, CancellationToken ct)
    {
        if (!CanWriteIssues) return ForbiddenJson();

        var (rule, err) = await LoadAuthorizedRuleAsync(id, "仅超级管理员可测试全局告警规则", ct);
        if (err is not null) return err;

        var res = await alertEngine.SendTestAlertAsync(rule!, ct);
        return Ok(res);
    }

    private async Task<(AlertRule? Rule, IActionResult? Error)> LoadAuthorizedRuleAsync(
        string id,
        string globalDeniedMessage,
        CancellationToken ct)
    {
        var existing = await meta.GetAlertRuleByIdAsync(id, ct);
        if (existing is null)
            return (null, NotFound(new { error = "告警规则不存在" }));
        if (existing.ProjectId == "*" && !IsAdmin)
            return (null, ForbiddenJson(globalDeniedMessage));
        if (existing.ProjectId != "*" && !CanAccessProject(existing.ProjectId))
            return (null, ForbiddenJson());
        return (existing, null);
    }

    private const string MaskedSecretPlaceholder = "••••••(已配置)";

    private static AlertRule MaskRuleSecret(AlertRule rule)
        => string.IsNullOrWhiteSpace(rule.WebhookSecret)
            ? rule with { WebhookSecret = null }
            : rule with { WebhookSecret = MaskedSecretPlaceholder };

    private static bool IsMaskedSecret(string value)
        => string.Equals(value, MaskedSecretPlaceholder, StringComparison.Ordinal);

    private static string MaskWebhookUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "https://••••(已隐藏)";
        return $"{uri.Scheme}://{uri.Host}/••••(只读隐藏)";
    }
}
