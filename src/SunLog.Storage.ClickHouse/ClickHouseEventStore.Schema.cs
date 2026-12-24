using System.Data.Common;
using ClickHouse.Client.ADO;
using ClickHouse.Client.Copy;
using SunLog.Storage.Common;

namespace SunLog.Storage.ClickHouse;

public sealed partial class ClickHouseEventStore
{
    public bool SupportsBatchedStackUpsert => true;

    private string Tbl(string name) => $"{_database}.{name}";
    private string TblFinal(string name) => $"{_database}.{name} FINAL";

    public static IReadOnlyList<string> BuildMetadataSchemaDdls(string database = "sunlog")
    {
        var db = StorageHelpers.ValidateIdentifier(database, "ClickHouse");
        return
        [
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_projects (
                id String,
                name String,
                slug String,
                platform String,
                api_key String,
                retention_days Int32,
                daily_event_quota Int64,
                created_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_issue_stacks (
                project_id LowCardinality(String),
                stack_hash String,
                id String,
                title String,
                exception_type String,
                culprit String,
                service_name LowCardinality(String),
                environment LowCardinality(String),
                status Int32,
                level Int32,
                first_seen_at_ms Int64,
                last_seen_at_ms Int64,
                snooze_until_ms Int64,
                total_occurrences Int64,
                affected_users Int64,
                sample_event_id String,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY (project_id, stack_hash)
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_issue_activities (
                id String,
                project_id LowCardinality(String),
                issue_id String,
                activity_type LowCardinality(String),
                actor_user_id String,
                actor_name String,
                content String,
                created_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_saved_views (
                id String,
                user_id String,
                project_id String,
                name String,
                query_json String,
                is_shared UInt8,
                created_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_stack_users (
                stack_id String,
                user_key String
            )
            ENGINE = ReplacingMergeTree
            ORDER BY (stack_id, user_key)
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_stack_events (
                project_id LowCardinality(String),
                event_id String,
                created_at_ms Int64
            )
            ENGINE = ReplacingMergeTree
            ORDER BY (project_id, event_id)
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_alert_rules (
                id String,
                project_id LowCardinality(String),
                name String,
                trigger_type Int32,
                window_minutes Int32,
                threshold Int32,
                cooldown_minutes Int32,
                channel_type LowCardinality(String),
                webhook_url String,
                webhook_secret String,
                environment String,
                min_level Int32,
                service_name String,
                enabled UInt8,
                last_triggered_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_alert_deliveries (
                id String,
                rule_id String,
                rule_name String,
                project_id LowCardinality(String),
                issue_id String,
                issue_title String,
                channel_type LowCardinality(String),
                trigger_reason String,
                success UInt8,
                status_code Int32,
                message String,
                sent_at_ms Int64
            )
            ENGINE = MergeTree
            ORDER BY (project_id, sent_at_ms, id)
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_users (
                id String,
                username String,
                display_name String,
                email String,
                password_hash String,
                role Int32,
                enabled UInt8,
                must_change_password UInt8,
                project_ids_json String,
                created_at_ms Int64,
                last_login_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_mcp_tokens (
                user_id String,
                id String,
                name String,
                token_hash String,
                token_prefix String,
                created_at_ms Int64,
                last_used_at_ms Int64,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY user_id
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_settings (
                setting_key String,
                setting_value String,
                ver Int64,
                is_deleted UInt8
            )
            ENGINE = ReplacingMergeTree(ver)
            ORDER BY setting_key
            """,
            $"""
            CREATE TABLE IF NOT EXISTS {db}.sunlog_audit_logs (
                id String,
                actor_user_id String,
                actor_username String,
                action LowCardinality(String),
                target_type LowCardinality(String),
                target_id String,
                project_id String,
                summary String,
                client_ip String,
                created_at_ms Int64
            )
            ENGINE = MergeTree
            ORDER BY (created_at_ms, id)
            """
        ];
    }

    private async Task BulkInsertAsync(
        DbConnection conn,
        string tableName,
        string[] columns,
        List<object[]> rows,
        CancellationToken ct)
    {
        if (rows.Count == 0) return;
        using var bulk = new ClickHouseBulkCopy((ClickHouseConnection)conn)
        {
            DestinationTableName = Tbl(tableName),
            BatchSize = Math.Max(1000, rows.Count),
            ColumnNames = columns
        };
        await bulk.InitAsync();
        await bulk.WriteToServerAsync(rows, ct);
    }
}
