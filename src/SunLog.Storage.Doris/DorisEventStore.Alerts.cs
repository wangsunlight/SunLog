using Dapper;
using SunLog.Core.Models;
using SunLog.Storage.Common;
using SunLog.Storage.Doris.Rows;

namespace SunLog.Storage.Doris;

public sealed partial class DorisEventStore
{
    private const string AlertRuleSelectCols =
        "id AS Id, project_id AS ProjectId, name AS Name, trigger_type AS TriggerType, window_minutes AS WindowMinutes, " +
        "threshold AS Threshold, cooldown_minutes AS CooldownMinutes, channel_type AS ChannelType, webhook_url AS WebhookUrl, " +
        "webhook_secret AS WebhookSecret, environment AS Environment, min_level AS MinLevel, service_name AS ServiceName, " +
        "CAST(enabled AS INT) AS Enabled, last_triggered_at AS LastTriggeredAt";

    private const string AlertDeliverySelectCols =
        "id AS Id, rule_id AS RuleId, rule_name AS RuleName, project_id AS ProjectId, issue_id AS IssueId, " +
        "issue_title AS IssueTitle, channel_type AS ChannelType, trigger_reason AS TriggerReason, " +
        "CAST(success AS INT) AS Success, status_code AS StatusCode, message AS Message, sent_at AS SentAt";

    public async Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var where = string.IsNullOrWhiteSpace(projectId) ? "" : "WHERE project_id = '*' OR project_id = @projectId";
        var rows = await db.QueryAsync<DorisAlertRuleRow>(Command(
            $"SELECT {AlertRuleSelectCols} FROM {Tbl("sunlog_alert_rules")} {where} ORDER BY name",
            ct, new { projectId }));
        return rows.Select(r => r.ToAlertRule()).ToList();
    }

    public async Task<AlertRule?> GetAlertRuleByIdAsync(string ruleId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var row = await db.QueryFirstOrDefaultAsync<DorisAlertRuleRow>(Command(
            $"SELECT {AlertRuleSelectCols} FROM {Tbl("sunlog_alert_rules")} WHERE id = @ruleId LIMIT 1",
            ct, new { ruleId }));
        return row?.ToAlertRule();
    }

    public async Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_alert_rules")} (
                id, project_id, name, trigger_type, window_minutes, threshold,
                cooldown_minutes, channel_type, webhook_url, webhook_secret,
                environment, min_level, service_name, enabled, last_triggered_at)
            VALUES (
                @Id, @ProjectId, @Name, @TriggerType, @WindowMinutes, @Threshold,
                @CooldownMinutes, @ChannelType, @WebhookUrl, @WebhookSecret,
                @Environment, @MinLevel, @ServiceName, @Enabled, @LastTriggeredAt)
            """, ct, new
        {
            Id = StorageHelpers.Truncate(rule.Id, 64)!,
            ProjectId = StorageHelpers.Truncate(rule.ProjectId, 64)!,
            Name = StorageHelpers.Truncate(rule.Name, 128)!,
            TriggerType = (int)rule.TriggerType,
            rule.WindowMinutes,
            rule.Threshold,
            rule.CooldownMinutes,
            ChannelType = StorageHelpers.Truncate(rule.ChannelType, 32)!,
            WebhookUrl = StorageHelpers.Truncate(rule.WebhookUrl, 1024)!,
            WebhookSecret = StorageHelpers.Truncate(rule.WebhookSecret, 512),
            Environment = StorageHelpers.Truncate(rule.Environment, 128),
            MinLevel = rule.MinLevel.HasValue ? (int?)rule.MinLevel.Value : null,
            ServiceName = StorageHelpers.Truncate(rule.ServiceName, 128),
            Enabled = rule.Enabled ? 1 : 0,
            LastTriggeredAt = FormatDorisUtc(rule.LastTriggeredAt)
        }));
    }

    public async Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"DELETE FROM {Tbl("sunlog_alert_rules")} WHERE id = @ruleId", ct, new { ruleId }));
    }

    public async Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command(
            $"UPDATE {Tbl("sunlog_alert_rules")} SET last_triggered_at = @at WHERE id = @ruleId",
            ct, new { at = FormatDorisUtc(triggeredAt), ruleId }));
    }

    public async Task RecordAlertDeliveryAsync(AlertDeliveryRecord record, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_alert_deliveries")} (
                project_id, sent_at_ms, id, rule_id, rule_name, issue_id, issue_title, channel_type,
                trigger_reason, success, status_code, message, sent_at)
            VALUES (
                @ProjectId, @SentAtMs, @Id, @RuleId, @RuleName, @IssueId, @IssueTitle, @ChannelType,
                @TriggerReason, @Success, @StatusCode, @Message, @SentAt)
            """, ct, new
        {
            ProjectId = StorageHelpers.Truncate(record.ProjectId, 64)!,
            SentAtMs = record.SentAt.ToUnixTimeMilliseconds(),
            Id = StorageHelpers.Truncate(record.Id, 64)!,
            RuleId = StorageHelpers.Truncate(record.RuleId, 64)!,
            RuleName = StorageHelpers.Truncate(record.RuleName, 128)!,
            IssueId = StorageHelpers.Truncate(record.IssueId, 64),
            IssueTitle = StorageHelpers.Truncate(record.IssueTitle, 512),
            ChannelType = StorageHelpers.Truncate(record.ChannelType, 32)!,
            TriggerReason = StorageHelpers.Truncate(record.TriggerReason, 256)!,
            Success = record.Success ? 1 : 0,
            record.StatusCode,
            Message = StorageHelpers.Truncate(record.Message, 512)!,
            SentAt = FormatDorisUtc(record.SentAt)
        }));
    }

    public async Task<PagedResult<AlertDeliveryRecord>> QueryAlertDeliveriesAsync(AlertDeliveryQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 100);
        if (query.AllowedProjectIds is { Count: 0 }) return new([], 0, page, size);

        var filter = new SqlFilter();
        filter.Projects(query.ProjectId, query.AllowedProjectIds);
        filter.Equal("rule_id", query.RuleId);
        if (query.Success.HasValue)
            filter.Add($"success = {filter.Bind("success", query.Success.Value ? 1 : 0)}");

        await using var db = await OpenAsync(ct);
        var raw = await ReadPageAsync<DorisAlertDeliveryRow>(db, AlertDeliverySelectCols, Tbl("sunlog_alert_deliveries"), filter, "sent_at_ms DESC, id DESC", page, size, ct);
        return new(raw.Items.Select(r => r.ToRecord()).ToList(), raw.TotalCount, raw.Page, raw.PageSize);
    }

    public async Task<long> PurgeAlertDeliveriesOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.ExecuteAsync(Command(
            $"DELETE FROM {Tbl("sunlog_alert_deliveries")} WHERE sent_at_ms < @cutoff",
            ct, new { cutoff = cutoffUtc.ToUnixTimeMilliseconds() }));
    }

    public async Task RecordAuditLogAsync(AuditLogRecord record, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await db.ExecuteAsync(Command($"""
            INSERT INTO {Tbl("sunlog_audit_logs")} (
                created_at_ms, id, actor_user_id, actor_username, action, target_type, target_id, project_id, summary, client_ip, created_at)
            VALUES (
                @CreatedAtMs, @Id, @ActorUserId, @ActorUsername, @Action, @TargetType, @TargetId, @ProjectId, @Summary, @ClientIp, @CreatedAt)
            """, ct, new
        {
            CreatedAtMs = record.CreatedAt.ToUnixTimeMilliseconds(),
            Id = StorageHelpers.Truncate(record.Id, 64)!,
            ActorUserId = StorageHelpers.Truncate(record.ActorUserId, 64),
            ActorUsername = StorageHelpers.Truncate(record.ActorUsername, 64)!,
            Action = StorageHelpers.Truncate(record.Action, 64)!,
            TargetType = StorageHelpers.Truncate(record.TargetType, 32)!,
            TargetId = StorageHelpers.Truncate(record.TargetId, 128),
            ProjectId = StorageHelpers.Truncate(record.ProjectId, 64),
            Summary = StorageHelpers.Truncate(record.Summary, 512)!,
            ClientIp = StorageHelpers.Truncate(record.ClientIp, 64),
            CreatedAt = FormatDorisUtc(record.CreatedAt)
        }));
    }

    public async Task<PagedResult<AuditLogRecord>> QueryAuditLogsAsync(AuditLogQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 100);
        var filter = new SqlFilter();
        filter.Equal("action", query.Action);
        filter.Equal("actor_username", query.ActorUsername);
        filter.Equal("project_id", query.ProjectId);

        const string cols = "id, actor_user_id, actor_username, action, target_type, target_id, project_id, summary, client_ip, created_at";
        await using var db = await OpenAsync(ct);
        return await ReadPageAsync<AuditLogRecord>(db, cols, Tbl("sunlog_audit_logs"), filter, "created_at_ms DESC, id DESC", page, size, ct);
    }

    public async Task<long> PurgeAuditLogsOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.ExecuteAsync(Command(
            $"DELETE FROM {Tbl("sunlog_audit_logs")} WHERE created_at_ms < @cutoff",
            ct, new { cutoff = cutoffUtc.ToUnixTimeMilliseconds() }));
    }
}
