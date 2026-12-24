using System.Data.Common;
using System.Globalization;
using Dapper;
using SunLog.Storage.Common;

namespace SunLog.Storage.Doris;

public sealed partial class DorisEventStore
{
    public bool SupportsBatchedStackUpsert => true;

    private string Tbl(string name) => $"`{_database}`.`{name}`";

    private static string FormatDorisUtc(DateTimeOffset value)
        => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static string? FormatDorisUtc(DateTimeOffset? value)
        => value.HasValue ? FormatDorisUtc(value.Value) : null;

    public static IReadOnlyList<string> BuildMetadataSchemaDdls(string database = "sunlog")
    {
        var db = StorageHelpers.ValidateIdentifier(database, "Doris");
        const string props = """
            PROPERTIES (
                "replication_allocation" = "tag.location.default: 1",
                "enable_unique_key_merge_on_write" = "true"
            )
            """;

        return
        [
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_projects` (
                `id` VARCHAR(64) NOT NULL,
                `name` VARCHAR(128) NOT NULL,
                `slug` VARCHAR(128) NOT NULL,
                `platform` VARCHAR(32) NOT NULL,
                `api_key` VARCHAR(128) NOT NULL,
                `retention_days` INT NOT NULL DEFAULT "30",
                `daily_event_quota` BIGINT NOT NULL DEFAULT "0",
                `created_at` DATETIME(3) NOT NULL
            )
            UNIQUE KEY(`id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_issue_stacks` (
                `project_id` VARCHAR(64) NOT NULL,
                `stack_hash` VARCHAR(64) NOT NULL,
                `id` VARCHAR(64) NOT NULL,
                `title` VARCHAR(512) NOT NULL,
                `exception_type` VARCHAR(256) NULL,
                `culprit` VARCHAR(512) NOT NULL,
                `service_name` VARCHAR(128) NOT NULL,
                `environment` VARCHAR(64) NOT NULL,
                `status` INT NOT NULL,
                `level` INT NOT NULL,
                `first_seen_at` DATETIME(3) NOT NULL,
                `last_seen_at` DATETIME(3) NOT NULL,
                `snooze_until` DATETIME(3) NULL,
                `total_occurrences` BIGINT NOT NULL DEFAULT "1",
                `affected_users` BIGINT NOT NULL DEFAULT "0",
                `sample_event_id` VARCHAR(128) NULL
            )
            UNIQUE KEY(`project_id`, `stack_hash`)
            DISTRIBUTED BY HASH(`project_id`, `stack_hash`) BUCKETS AUTO
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_issue_activities` (
                `id` VARCHAR(64) NOT NULL,
                `project_id` VARCHAR(64) NOT NULL,
                `issue_id` VARCHAR(64) NOT NULL,
                `activity_type` VARCHAR(32) NOT NULL,
                `actor_user_id` VARCHAR(64) NULL,
                `actor_name` VARCHAR(128) NOT NULL,
                `content` STRING NOT NULL,
                `created_at` DATETIME(3) NOT NULL,
                `created_at_ms` BIGINT NOT NULL
            )
            UNIQUE KEY(`id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS AUTO
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_saved_views` (
                `id` VARCHAR(64) NOT NULL,
                `user_id` VARCHAR(64) NOT NULL,
                `project_id` VARCHAR(64) NULL,
                `name` VARCHAR(128) NOT NULL,
                `query_json` STRING NOT NULL,
                `is_shared` TINYINT NOT NULL DEFAULT "0",
                `created_at` DATETIME(3) NOT NULL,
                `created_at_ms` BIGINT NOT NULL
            )
            UNIQUE KEY(`id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_stack_users` (
                `stack_id` VARCHAR(64) NOT NULL,
                `user_key` VARCHAR(128) NOT NULL
            )
            UNIQUE KEY(`stack_id`, `user_key`)
            DISTRIBUTED BY HASH(`stack_id`, `user_key`) BUCKETS AUTO
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_stack_events` (
                `project_id` VARCHAR(64) NOT NULL,
                `event_id` VARCHAR(128) NOT NULL,
                `created_at_ms` BIGINT NOT NULL DEFAULT "0"
            )
            UNIQUE KEY(`project_id`, `event_id`)
            DISTRIBUTED BY HASH(`project_id`, `event_id`) BUCKETS AUTO
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_alert_rules` (
                `id` VARCHAR(64) NOT NULL,
                `project_id` VARCHAR(64) NOT NULL,
                `name` VARCHAR(128) NOT NULL,
                `trigger_type` INT NOT NULL,
                `window_minutes` INT NOT NULL,
                `threshold` INT NOT NULL,
                `cooldown_minutes` INT NOT NULL,
                `channel_type` VARCHAR(32) NOT NULL,
                `webhook_url` VARCHAR(1024) NOT NULL,
                `webhook_secret` VARCHAR(512) NULL,
                `environment` VARCHAR(128) NULL,
                `min_level` INT NULL,
                `service_name` VARCHAR(128) NULL,
                `enabled` TINYINT NOT NULL DEFAULT "1",
                `last_triggered_at` DATETIME(3) NULL
            )
            UNIQUE KEY(`id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_alert_deliveries` (
                `project_id` VARCHAR(64) NOT NULL,
                `sent_at_ms` BIGINT NOT NULL,
                `id` VARCHAR(64) NOT NULL,
                `rule_id` VARCHAR(64) NOT NULL,
                `rule_name` VARCHAR(128) NOT NULL,
                `issue_id` VARCHAR(64) NULL,
                `issue_title` VARCHAR(512) NULL,
                `channel_type` VARCHAR(32) NOT NULL,
                `trigger_reason` VARCHAR(256) NOT NULL,
                `success` TINYINT NOT NULL,
                `status_code` INT NOT NULL,
                `message` VARCHAR(512) NOT NULL,
                `sent_at` DATETIME(3) NOT NULL
            )
            UNIQUE KEY(`project_id`, `sent_at_ms`, `id`)
            DISTRIBUTED BY HASH(`project_id`, `id`) BUCKETS AUTO
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_users` (
                `id` VARCHAR(64) NOT NULL,
                `username` VARCHAR(64) NOT NULL,
                `display_name` VARCHAR(128) NOT NULL,
                `email` VARCHAR(256) NULL,
                `password_hash` VARCHAR(256) NOT NULL,
                `role` INT NOT NULL,
                `enabled` TINYINT NOT NULL DEFAULT "1",
                `must_change_password` TINYINT NOT NULL DEFAULT "0",
                `project_ids_json` STRING NOT NULL,
                `created_at` DATETIME(3) NOT NULL,
                `last_login_at` DATETIME(3) NULL
            )
            UNIQUE KEY(`id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_mcp_tokens` (
                `user_id` VARCHAR(64) NOT NULL,
                `id` VARCHAR(64) NOT NULL,
                `name` VARCHAR(128) NOT NULL,
                `token_hash` VARCHAR(128) NOT NULL,
                `token_prefix` VARCHAR(64) NOT NULL,
                `created_at` DATETIME(3) NOT NULL,
                `last_used_at` DATETIME(3) NULL
            )
            UNIQUE KEY(`user_id`)
            DISTRIBUTED BY HASH(`user_id`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_settings` (
                `setting_key` VARCHAR(128) NOT NULL,
                `setting_value` STRING NOT NULL
            )
            UNIQUE KEY(`setting_key`)
            DISTRIBUTED BY HASH(`setting_key`) BUCKETS 1
            {props}
            """,
            $"""
            CREATE TABLE IF NOT EXISTS `{db}`.`sunlog_audit_logs` (
                `created_at_ms` BIGINT NOT NULL,
                `id` VARCHAR(64) NOT NULL,
                `actor_user_id` VARCHAR(64) NULL,
                `actor_username` VARCHAR(64) NOT NULL,
                `action` VARCHAR(64) NOT NULL,
                `target_type` VARCHAR(32) NOT NULL,
                `target_id` VARCHAR(128) NULL,
                `project_id` VARCHAR(64) NULL,
                `summary` VARCHAR(512) NOT NULL,
                `client_ip` VARCHAR(64) NULL,
                `created_at` DATETIME(3) NOT NULL
            )
            UNIQUE KEY(`created_at_ms`, `id`)
            DISTRIBUTED BY HASH(`id`) BUCKETS AUTO
            {props}
            """
        ];
    }

    private async Task DeleteByKeysChunkedAsync(DbConnection db, string table, string keyColumn, List<string> keys, CancellationToken ct)
    {
        if (keys.Count == 0) return;
        foreach (var chunk in keys.Distinct(StringComparer.Ordinal).Chunk(200))
        {
            var f = new SqlFilter();
            f.In(keyColumn, chunk);
            await db.ExecuteAsync(Command($"DELETE FROM {Tbl(table)}{f.Where}", ct, f.Parameters));
        }
    }
}
