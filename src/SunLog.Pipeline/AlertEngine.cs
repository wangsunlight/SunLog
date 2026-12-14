using System.Collections.Concurrent;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Storage;

namespace SunLog.Pipeline;

public sealed record AlertDispatchResult(bool Success, int StatusCode, string Message);

/// <summary>
/// Intelligent alert engine supporting FirstSeen, Regression, and sliding-window SpikeRate triggers
/// with atomic in-memory + persistent cooldown deduplication, bounded memory pruning, SSRF protection,
/// and native Feishu / DingTalk / WeCom / Slack / Webhook formatters.
/// </summary>
public sealed class AlertEngine
{
    private const int MaxTrackedKeys = 10_000;

    private readonly ISunLogMetadataStore _metadataStore;
    private readonly HttpClient _httpClient;
    private readonly ILogger<AlertEngine> _logger;
    private readonly bool _allowPrivateWebhooks;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTimeOffset>> _spikeWindows = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldownMemory = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset?> _persistedScopeCooldowns = new();
    private readonly object _cooldownGate = new();
    private DateTimeOffset _lastPruneUtc = DateTimeOffset.UtcNow;

    public AlertEngine(
        ISunLogMetadataStore metadataStore,
        HttpClient httpClient,
        ILogger<AlertEngine> logger,
        bool allowPrivateWebhooks = false)
    {
        _metadataStore = metadataStore;
        _httpClient = httpClient;
        _logger = logger;
        _allowPrivateWebhooks = allowPrivateWebhooks;
    }

    public async Task EvaluateAsync(IReadOnlyList<StackUpsertResult> upserts, CancellationToken ct = default)
    {
        if (upserts.Count == 0) return;

        List<AlertRule> rules;
        try
        {
            rules = await _metadataStore.GetAlertRulesAsync(null, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load alert rules");
            return;
        }

        var enabledRules = rules.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.WebhookUrl)).ToList();
        if (enabledRules.Count == 0) return;

        var now = DateTimeOffset.UtcNow;
        MaybePruneMemory(now);

        foreach (var upsert in upserts)
        {
            var stack = upsert.Stack;

            foreach (var rule in enabledRules)
            {
                if (rule.ProjectId != "*" && !string.Equals(rule.ProjectId, stack.ProjectId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var triggered = false;
                var reason = string.Empty;

                switch (rule.TriggerType)
                {
                    case AlertTriggerType.FirstSeen when upsert.IsNew:
                        triggered = true;
                        reason = "首次出现的新异常";
                        break;

                    case AlertTriggerType.Regression when upsert.IsRegressed:
                        triggered = true;
                        reason = $"已修复异常在版本 {stack.LastRelease} 发生回归";
                        break;

                    case AlertTriggerType.SpikeRate:
                    {
                        var windowMinutes = Math.Max(1, rule.WindowMinutes);
                        var windowSpan = TimeSpan.FromMinutes(windowMinutes);
                        var eventTime = upsert.EventOccurredAt ?? stack.LastSeenAt;
                        var cutoff = now - windowSpan;

                        // Historical backfills older than the sliding window must NEVER trigger a real-time spike alert!
                        if (eventTime < cutoff)
                            break;

                        // Keyed per rule + project + stack so independent window lengths & stacks never corrupt each other
                        var windowKey = $"{rule.Id}:{stack.ProjectId}:{stack.StackHash}";
                        var queue = _spikeWindows.GetOrAdd(windowKey, _ => new ConcurrentQueue<DateTimeOffset>());
                        queue.Enqueue(eventTime);

                        // Count timestamps falling inside the active sliding window while pruning expired entries
                        var activeCount = 0;
                        foreach (var ts in queue)
                        {
                            if (ts >= cutoff) activeCount++;
                        }
                        while (queue.TryPeek(out var oldest) && oldest < cutoff)
                            queue.TryDequeue(out _);

                        if (activeCount >= Math.Max(1, rule.Threshold))
                        {
                            triggered = true;
                            reason = $"{windowMinutes} 分钟内突发达到 {activeCount} 次（阈值 {rule.Threshold}）";
                        }
                        break;
                    }
                }

                if (!triggered) continue;

                // Atomic cooldown check-and-reserve BEFORE dispatching:
                // Scoped strictly per (ruleId, projectId, stackHash) so distinct projects AND distinct issues
                // within the same project never suppress each other's alerts!
                DateTimeOffset? persistedCooldownAt = null;
                if (rule.TriggerType == AlertTriggerType.SpikeRate)
                {
                    persistedCooldownAt = await GetPersistedSpikeCooldownAsync(rule.Id, stack.ProjectId, stack.StackHash, ct);
                }

                if (!TryReserveCooldownSlot(rule, stack, now, persistedCooldownAt))
                    continue;

                await _metadataStore.MarkAlertTriggeredAsync(rule.Id, now, ct);
                if (rule.TriggerType == AlertTriggerType.SpikeRate)
                    await PersistSpikeCooldownAsync(rule.Id, stack.ProjectId, stack.StackHash, now, ct);
                _ = DispatchSilentlyAsync(rule, stack, reason);
            }
        }
    }

    private async Task<DateTimeOffset?> GetPersistedSpikeCooldownAsync(string ruleId, string projectId, string stackHash, CancellationToken ct)
    {
        var scopeKey = $"{ruleId}:{projectId}:{stackHash}";
        if (_persistedScopeCooldowns.TryGetValue(scopeKey, out var cached))
            return cached;

        DateTimeOffset? loaded = null;
        try
        {
            var raw = await _metadataStore.GetSettingAsync($"alert_cd:{scopeKey}", ct);
            if (!string.IsNullOrWhiteSpace(raw) && DateTimeOffset.TryParse(raw, out var parsed))
                loaded = parsed.ToUniversalTime();
        }
        catch
        {
            // Fall through safely
        }

        _persistedScopeCooldowns[scopeKey] = loaded;
        return loaded;
    }

    private async Task PersistSpikeCooldownAsync(string ruleId, string projectId, string stackHash, DateTimeOffset triggeredAt, CancellationToken ct)
    {
        var scopeKey = $"{ruleId}:{projectId}:{stackHash}";
        _persistedScopeCooldowns[scopeKey] = triggeredAt;
        try
        {
            await _metadataStore.SetSettingAsync($"alert_cd:{scopeKey}", triggeredAt.ToUniversalTime().ToString("O"), ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist per-issue spike cooldown for {ScopeKey}", scopeKey);
        }
    }

    private bool TryReserveCooldownSlot(AlertRule rule, IssueStack stack, DateTimeOffset now, DateTimeOffset? persistedProjectCooldownAt)
    {
        var cooldown = TimeSpan.FromMinutes(Math.Max(1, rule.CooldownMinutes));
        // Scope cooldown per (ruleId, projectId, stackHash) so one FirstSeen/Regression or project spike never silences another project or stack
        var key = $"{rule.Id}:{stack.ProjectId}:{stack.StackHash}";

        lock (_cooldownGate)
        {
            if (_cooldownMemory.TryGetValue(key, out var lastMem) && (now - lastMem) < cooldown)
                return false;

            // For SpikeRate rules, honor per-project persisted cooldown on cold restart (never cross-project!)
            if (rule.TriggerType == AlertTriggerType.SpikeRate
                && persistedProjectCooldownAt.HasValue
                && (now - persistedProjectCooldownAt.Value) < cooldown)
            {
                return false;
            }

            _cooldownMemory[key] = now;
            return true;
        }
    }

    public async Task InvalidateRuleCooldownsAsync(string ruleId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ruleId)) return;
        var prefix = $"{ruleId}:";
        RemoveKeysByPredicate(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        try { await _metadataStore.DeleteSettingsByPrefixAsync($"alert_cd:{prefix}", ct); }
        catch (Exception ex) { _logger.LogDebug(ex, "Failed to purge persisted cooldowns for rule {RuleId}", ruleId); }
    }

    public async Task InvalidateProjectCooldownsAsync(string projectId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return;
        var token = $":{projectId}:";
        RemoveKeysByPredicate(k => k.Contains(token, StringComparison.OrdinalIgnoreCase));
        // Project deletion in relational store also cleans matching alert_cd settings; clean any remaining in-memory entries.
        await Task.CompletedTask;
    }

    private void RemoveKeysByPredicate(Func<string, bool> match)
    {
        foreach (var k in _spikeWindows.Keys)
            if (match(k)) _spikeWindows.TryRemove(k, out _);

        lock (_cooldownGate)
        {
            foreach (var k in _cooldownMemory.Keys)
                if (match(k)) _cooldownMemory.TryRemove(k, out _);
        }

        foreach (var k in _persistedScopeCooldowns.Keys)
            if (match(k)) _persistedScopeCooldowns.TryRemove(k, out _);
    }

    private void MaybePruneMemory(DateTimeOffset now)
    {
        if ((now - _lastPruneUtc).TotalMinutes < 10
            && _spikeWindows.Count < MaxTrackedKeys
            && _cooldownMemory.Count < MaxTrackedKeys
            && _persistedScopeCooldowns.Count < MaxTrackedKeys)
            return;

        _lastPruneUtc = now;
        var expiry = now.AddHours(-6);

        foreach (var kvp in _spikeWindows)
        {
            while (kvp.Value.TryPeek(out var ts) && ts < expiry)
                kvp.Value.TryDequeue(out _);
            if (kvp.Value.IsEmpty)
                _spikeWindows.TryRemove(kvp.Key, out _);
        }

        lock (_cooldownGate)
        {
            foreach (var kvp in _cooldownMemory)
            {
                if (kvp.Value < expiry)
                    _cooldownMemory.TryRemove(kvp.Key, out _);
            }
        }

        foreach (var kvp in _persistedScopeCooldowns)
        {
            if (!kvp.Value.HasValue || kvp.Value.Value < expiry)
                _persistedScopeCooldowns.TryRemove(kvp.Key, out _);
        }
    }

    public async Task<AlertDispatchResult> SendTestAlertAsync(AlertRule rule, CancellationToken ct = default)
    {
        var (ok, err) = AlertWebhookGuard.ValidateUrlFormat(rule.WebhookUrl, _allowPrivateWebhooks);
        if (!ok)
            return new AlertDispatchResult(false, 0, err ?? "Webhook URL 无效");

        var sampleStack = new IssueStack
        {
            Id = "test-issue",
            ProjectId = rule.ProjectId,
            Title = "SunLog 告警通道连通性测试",
            ExceptionType = "SunLog.TestNotification",
            Culprit = "SunLog.Server.AlertEngine",
            ServiceName = "sunlog-server",
            Environment = "production",
            Level = LogEventLevel.Warning,
            TotalOccurrences = 1,
            LastRelease = "1.0.0"
        };

        return await DispatchAsync(rule, sampleStack, "手动触发的测试告警", ct);
    }

    private async Task DispatchSilentlyAsync(AlertRule rule, IssueStack stack, string reason)
    {
        try
        {
            await DispatchAsync(rule, stack, reason, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Alert webhook dispatch failed for rule {RuleId}", rule.Id);
        }
    }

    private async Task<AlertDispatchResult> DispatchAsync(AlertRule rule, IssueStack stack, string reason, CancellationToken ct)
    {
        var (valid, err) = AlertWebhookGuard.ValidateUrlFormat(rule.WebhookUrl, _allowPrivateWebhooks);
        if (!valid)
            return new AlertDispatchResult(false, 0, err ?? "Webhook URL 未通过安全校验");

        var text = $"[SunLog 告警] {rule.Name}\n原因: {reason}\n服务: {stack.ServiceName} ({stack.Environment})\n异常: {stack.Title}\n定位: {stack.Culprit}\n累计次数: {stack.TotalOccurrences} | 版本: {stack.LastRelease}";

        object payload = rule.ChannelType.ToLowerInvariant() switch
        {
            "feishu" => new
            {
                msg_type = "text",
                content = new { text }
            },
            "dingtalk" => new
            {
                msgtype = "markdown",
                markdown = new
                {
                    title = $"[SunLog] {stack.Title}",
                    text = $"### [SunLog 告警] {rule.Name}\n- **触发原因**: {reason}\n- **服务环境**: `{stack.ServiceName}` / `{stack.Environment}`\n- **异常标题**: {stack.Title}\n- **定位函数**: `{stack.Culprit}`\n- **累计发生**: {stack.TotalOccurrences} 次"
                }
            },
            "wecom" => new
            {
                msgtype = "markdown",
                markdown = new
                {
                    content = $"### [SunLog 告警] {rule.Name}\n> 原因：{reason}\n> 服务：`{stack.ServiceName}` ({stack.Environment})\n> 异常：{stack.Title}\n> 定位：`{stack.Culprit}`"
                }
            },
            "slack" => new
            {
                text
            },
            _ => new
            {
                source = "SunLog",
                rule = rule.Name,
                trigger = rule.TriggerType.ToString(),
                reason,
                issue = new
                {
                    stack.Id,
                    stack.ProjectId,
                    stack.Title,
                    stack.ExceptionType,
                    stack.Culprit,
                    stack.ServiceName,
                    stack.Environment,
                    stack.Level,
                    stack.TotalOccurrences,
                    stack.LastRelease,
                    stack.LastSeenAt
                }
            }
        };

        try
        {
            using var resp = await _httpClient.PostAsJsonAsync(rule.WebhookUrl, payload, ct);
            var ok = resp.IsSuccessStatusCode;
            return new AlertDispatchResult(ok, (int)resp.StatusCode, ok ? "告警推送成功" : $"目标 Webhook 返回非成功状态 (HTTP {(int)resp.StatusCode})");
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Alert webhook blocked by SSRF guard for rule {RuleId}", rule.Id);
            return new AlertDispatchResult(false, 0, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Alert webhook request failed for rule {RuleId}", rule.Id);
            return new AlertDispatchResult(false, 0, "告警目标连接超时或不可达，请检查 Webhook 地址与网络策略");
        }
    }
}
