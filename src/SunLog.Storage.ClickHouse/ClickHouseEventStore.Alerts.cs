using System.Data.Common;
using Dapper;
using SunLog.Core.Models;
using SunLog.Storage.ClickHouse.Rows;
using SunLog.Storage.Common;

namespace SunLog.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    private const string AlertRuleSelectCols =
        "id AS Id, project_id AS ProjectId, name AS Name, trigger_type AS TriggerType, window_minutes AS WindowMinutes, " +
        "threshold AS Threshold, cooldown_minutes AS CooldownMinutes, channel_type AS ChannelType, webhook_url AS WebhookUrl, " +
        "nullIf(webhook_secret, '') AS WebhookSecret, nullIf(environment, '') AS Environment, min_level AS MinLevel, " +
        "nullIf(service_name, '') AS ServiceName, enabled AS Enabled, nullIf(last_triggered_at_ms, 0) AS LastTriggeredAt";

    private static readonly string[] AlertRuleWriteCols =
    [
        "id", "project_id", "name", "trigger_type", "window_minutes", "threshold", "cooldown_minutes",
        "channel_type", "webhook_url", "webhook_secret", "environment", "min_level", "service_name",
        "enabled", "last_triggered_at_ms", "ver", "is_deleted"
    ];

    private const string AlertDeliverySelectCols =
        "id AS Id, rule_id AS RuleId, rule_name AS RuleName, project_id AS ProjectId, nullIf(issue_id, '') AS IssueId, " +
        "nullIf(issue_title, '') AS IssueTitle, channel_type AS ChannelType, trigger_reason AS TriggerReason, " +
        "success AS Success, status_code AS StatusCode, message AS Message, sent_at_ms AS SentAt";

    private static readonly string[] AlertDeliveryWriteCols =
    [
        "id", "rule_id", "rule_name", "project_id", "issue_id", "issue_title", "channel_type",
        "trigger_reason", "success", "status_code", "message", "sent_at_ms"
    ];

    private const string AuditLogSelectCols =
        "id, nullIf(actor_user_id, '') AS actor_user_id, actor_username, action, target_type, " +
        "nullIf(target_id, '') AS target_id, nullIf(project_id, '') AS project_id, summary, " +
        "nullIf(client_ip, '') AS client_ip, created_at_ms AS created_at";

    private static readonly string[] AuditLogWriteCols =
    [
        "id", "actor_user_id", "actor_username", "action", "target_type", "target_id",
        "project_id", "summary", "client_ip", "created_at_ms"
    ];

    private Task WriteAlertRuleRowsAsync(DbConnection db, IReadOnlyList<AlertRule> rules, bool isDeleted, CancellationToken ct)
    {
        var ver = NextMonotonicVersion();
        var del = (byte)(isDeleted ? 1 : 0);
        var rows = rules.Select(r => new object[]
        {
            r.Id, r.ProjectId, r.Name, (int)r.TriggerType, r.WindowMinutes, r.Threshold, r.CooldownMinutes,
            r.ChannelType, r.WebhookUrl, r.WebhookSecret ?? string.Empty, r.Environment ?? string.Empty,
            r.MinLevel.HasValue ? (int)r.MinLevel.Value : -1, r.ServiceName ?? string.Empty,
            (byte)(r.Enabled ? 1 : 0), r.LastTriggeredAt?.ToUnixTimeMilliseconds() ?? 0L, ver, del
        }).ToList();
        return BulkInsertAsync(db, "sunlog_alert_rules", AlertRuleWriteCols, rows, ct);
    }

    public async Task<List<AlertRule>> GetAlertRulesAsync(string? projectId = null, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        if (!string.IsNullOrWhiteSpace(projectId))
            f.Add($"(project_id = '*' OR project_id = {f.Bind("pid", projectId)})");
        await using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<ChAlertRuleRow>(Command(
            $"SELECT {AlertRuleSelectCols} FROM {TblFinal("sunlog_alert_rules")}{f.Where} ORDER BY name", ct, f.Parameters));
        return rows.Select(r => r.ToAlertRule()).ToList();
    }

    public async Task<AlertRule?> GetAlertRuleByIdAsync(string ruleId, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add("is_deleted = 0");
        f.Add($"id = {f.Bind("ruleId", ruleId)}");
        await using var db = await OpenAsync(ct);
        var row = await db.QueryFirstOrDefaultAsync<ChAlertRuleRow>(Command(
            $"SELECT {AlertRuleSelectCols} FROM {TblFinal("sunlog_alert_rules")}{f.Where} LIMIT 1", ct, f.Parameters));
        return row?.ToAlertRule();
    }

    public async Task UpsertAlertRuleAsync(AlertRule rule, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await WriteAlertRuleRowsAsync(db, [rule], isDeleted: false, ct);
    }

    public async Task DeleteAlertRuleAsync(string ruleId, CancellationToken ct = default)
    {
        var existing = await GetAlertRuleByIdAsync(ruleId, ct);
        if (existing is null) return;
        await using var db = await OpenAsync(ct);
        await WriteAlertRuleRowsAsync(db, [existing], isDeleted: true, ct);
    }

    public async Task MarkAlertTriggeredAsync(string ruleId, DateTimeOffset triggeredAt, CancellationToken ct = default)
    {
        await MetaGate.WaitAsync(ct);
        try
        {
            var existing = await GetAlertRuleByIdAsync(ruleId, ct);
            if (existing is null) return;
            await using var db = await OpenAsync(ct);
            await WriteAlertRuleRowsAsync(db, [existing with { LastTriggeredAt = triggeredAt }], isDeleted: false, ct);
        }
        finally
        {
            MetaGate.Release();
        }
    }

    public async Task RecordAlertDeliveryAsync(AlertDeliveryRecord record, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await BulkInsertAsync(db, "sunlog_alert_deliveries", AlertDeliveryWriteCols,
        [
            [
                record.Id, record.RuleId, StorageHelpers.Truncate(record.RuleName, 128)!,
                record.ProjectId, record.IssueId ?? string.Empty,
                StorageHelpers.Truncate(record.IssueTitle, 512) ?? string.Empty,
                record.ChannelType, StorageHelpers.Truncate(record.TriggerReason, 256)!,
                (byte)(record.Success ? 1 : 0), record.StatusCode,
                StorageHelpers.Truncate(record.Message, 512)!, record.SentAt.ToUnixTimeMilliseconds()
            ]
        ], ct);
    }

    public async Task<PagedResult<AlertDeliveryRecord>> QueryAlertDeliveriesAsync(AlertDeliveryQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 100);
        if (query.AllowedProjectIds is { Count: 0 }) return new([], 0, page, size);

        var filter = new SqlFilter(clickHouse: true);
        filter.Projects(query.ProjectId, query.AllowedProjectIds);
        filter.Equal("rule_id", query.RuleId);
        if (query.Success.HasValue)
            filter.Add($"success = {filter.Bind("success", query.Success.Value ? 1 : 0)}");

        await using var db = await OpenAsync(ct);
        var raw = await ReadPageAsync<ChAlertDeliveryRow>(db, AlertDeliverySelectCols, Tbl("sunlog_alert_deliveries"), filter, "sent_at_ms DESC, id DESC", page, size, ct);
        return new(raw.Items.Select(r => r.ToRecord()).ToList(), raw.TotalCount, raw.Page, raw.PageSize);
    }

    public async Task<long> PurgeAlertDeliveriesOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add($"sent_at_ms < {f.Bind("cutoff", cutoffUtc.ToUnixTimeMilliseconds())}");
        await using var db = await OpenAsync(ct);
        var count = await db.ExecuteScalarAsync<long>(Command($"SELECT count() FROM {Tbl("sunlog_alert_deliveries")}{f.Where}", ct, f.Parameters));
        if (count > 0)
            await db.ExecuteAsync(Command($"ALTER TABLE {Tbl("sunlog_alert_deliveries")} DELETE{f.Where}", ct, f.Parameters));
        return count;
    }

    public async Task RecordAuditLogAsync(AuditLogRecord record, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        await BulkInsertAsync(db, "sunlog_audit_logs", AuditLogWriteCols,
        [
            [
                record.Id, record.ActorUserId ?? string.Empty,
                StorageHelpers.Truncate(record.ActorUsername, 64)!,
                StorageHelpers.Truncate(record.Action, 64)!,
                StorageHelpers.Truncate(record.TargetType, 32)!,
                StorageHelpers.Truncate(record.TargetId, 128) ?? string.Empty,
                StorageHelpers.Truncate(record.ProjectId, 64) ?? string.Empty,
                StorageHelpers.Truncate(record.Summary, 512)!,
                StorageHelpers.Truncate(record.ClientIp, 64) ?? string.Empty,
                record.CreatedAt.ToUnixTimeMilliseconds()
            ]
        ], ct);
    }

    public async Task<PagedResult<AuditLogRecord>> QueryAuditLogsAsync(AuditLogQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 100);
        var filter = new SqlFilter(clickHouse: true);
        filter.Equal("action", query.Action);
        filter.Equal("actor_username", query.ActorUsername);
        filter.Equal("project_id", query.ProjectId);

        await using var db = await OpenAsync(ct);
        return await ReadPageAsync<AuditLogRecord>(db, AuditLogSelectCols, Tbl("sunlog_audit_logs"), filter, "created_at_ms DESC, id DESC", page, size, ct);
    }

    public async Task<long> PurgeAuditLogsOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken ct = default)
    {
        var f = new SqlFilter(clickHouse: true);
        f.Add($"created_at_ms < {f.Bind("cutoff", cutoffUtc.ToUnixTimeMilliseconds())}");
        await using var db = await OpenAsync(ct);
        var count = await db.ExecuteScalarAsync<long>(Command($"SELECT count() FROM {Tbl("sunlog_audit_logs")}{f.Where}", ct, f.Parameters));
        if (count > 0)
            await db.ExecuteAsync(Command($"ALTER TABLE {Tbl("sunlog_audit_logs")} DELETE{f.Where}", ct, f.Parameters));
        return count;
    }
}
