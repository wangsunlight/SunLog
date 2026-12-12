using System.Collections.Concurrent;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using SunLog.Core.Models;
using SunLog.Core.Storage;

namespace SunLog.Pipeline;

public sealed record AlertDispatchResult(bool Success, int StatusCode, string Message);

/// <summary>
/// Intelligent alert engine supporting FirstSeen, Regression, and sliding-window SpikeRate triggers
/// with atomic in-memory + persistent cooldown deduplication (zero alert storms even within burst batches)
/// and native Feishu / DingTalk / WeCom / Slack / Webhook formatters.
/// </summary>
public sealed class AlertEngine
{
    private readonly ISunLogMetadataStore _metadataStore;
    private readonly HttpClient _httpClient;
    private readonly ILogger<AlertEngine> _logger;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTimeOffset>> _spikeWindows = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldownMemory = new();
    private readonly object _cooldownGate = new();

    public AlertEngine(ISunLogMetadataStore metadataStore, HttpClient httpClient, ILogger<AlertEngine> logger)
    {
        _metadataStore = metadataStore;
        _httpClient = httpClient;
        _logger = logger;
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

        foreach (var upsert in upserts)
        {
            var stack = upsert.Stack;
            var windowKey = $"{stack.ProjectId}:{stack.StackHash}";
            var queue = _spikeWindows.GetOrAdd(windowKey, _ => new ConcurrentQueue<DateTimeOffset>());
            queue.Enqueue(now);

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
                        var cutoff = now.AddMinutes(-Math.Max(1, rule.WindowMinutes));
                        while (queue.TryPeek(out var oldest) && oldest < cutoff)
                            queue.TryDequeue(out _);

                        if (queue.Count >= Math.Max(1, rule.Threshold))
                        {
                            triggered = true;
                            reason = $"{rule.WindowMinutes} 分钟内突发达到 {queue.Count} 次（阈值 {rule.Threshold}）";
                        }
                        break;
                }

                if (!triggered) continue;

                // Atomic cooldown check-and-reserve BEFORE dispatching (eliminates intra-batch & concurrent storms)
                if (!TryReserveCooldownSlot(rule, stack, now))
                    continue;

                await _metadataStore.MarkAlertTriggeredAsync(rule.Id, now, ct);
                _ = DispatchSilentlyAsync(rule, stack, reason);
            }
        }
    }

    private bool TryReserveCooldownSlot(AlertRule rule, IssueStack stack, DateTimeOffset now)
    {
        var cooldown = TimeSpan.FromMinutes(Math.Max(1, rule.CooldownMinutes));
        // Track cooldown at both rule+stack granularity AND honor rule-level persisted LastTriggeredAt on cold boot
        var key = $"{rule.Id}:{stack.ProjectId}:{stack.StackHash}";

        lock (_cooldownGate)
        {
            if (_cooldownMemory.TryGetValue(key, out var lastMem) && (now - lastMem) < cooldown)
                return false;

            if (_cooldownMemory.TryGetValue(rule.Id, out var lastRuleMem) && (now - lastRuleMem) < cooldown)
                return false;

            if (rule.LastTriggeredAt.HasValue && (now - rule.LastTriggeredAt.Value) < cooldown)
                return false;

            _cooldownMemory[key] = now;
            _cooldownMemory[rule.Id] = now;
            return true;
        }
    }

    public async Task<AlertDispatchResult> SendTestAlertAsync(AlertRule rule, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rule.WebhookUrl))
            return new AlertDispatchResult(false, 0, "Webhook URL 不能为空");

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
            return new AlertDispatchResult(ok, (int)resp.StatusCode, ok ? "告警推送成功" : $"目标返回 HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            return new AlertDispatchResult(false, 0, $"推送失败: {ex.Message}");
        }
    }
}
