using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SunLog.Core.Models;
using SunLog.Core.Security;
using SunLog.Core.Serialization;
using SunLog.Core.Storage;

namespace SunLog.Pipeline;

public sealed record AlertDispatchResult(bool Success, int StatusCode, string Message);

/// <summary>
/// Intelligent alert engine supporting FirstSeen and sliding-window SpikeRate triggers
/// with atomic in-memory + persistent cooldown deduplication, bounded memory pruning, SSRF protection,
/// and native Feishu / DingTalk / WeCom / Slack / Webhook formatters.
/// </summary>
public sealed class AlertEngine : IDisposable
{
    public const string PublicBaseUrlSettingKey = "system.public_base_url";
    private const int MaxTrackedKeys = 10_000;
    private static readonly TimeSpan RulesCacheTtl = TimeSpan.FromSeconds(5);

    private sealed class SpikeWindowBucket
    {
        public readonly List<DateTimeOffset> Timestamps = [];
        public DateTimeOffset LastUpdatedUtc;
    }

    private sealed record CachedRules(List<AlertRule> Rules, DateTimeOffset ExpiresAtUtc);

    private readonly ISunLogMetadataStore _metadataStore;
    private readonly HttpClient _httpClient;
    private readonly ILogger<AlertEngine> _logger;
    private readonly bool _allowPrivateWebhooks;
    private readonly string? _configuredPublicBaseUrl;
    private volatile string? _runtimePublicBaseUrl;
    private volatile bool _runtimePublicBaseUrlLoaded;
    private volatile CachedRules? _rulesCache;
    private readonly ConcurrentDictionary<string, SpikeWindowBucket> _spikeWindows = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldownMemory = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset?> _persistedScopeCooldowns = new();
    private readonly object _cooldownGate = new();
    private readonly SemaphoreSlim _dispatchGate = new(16, 16);
    private readonly CancellationTokenSource _shutdownCts = new();
    private long _lastPruneUtcTicks = DateTimeOffset.UtcNow.UtcTicks;

    public AlertEngine(
        ISunLogMetadataStore metadataStore,
        HttpClient httpClient,
        ILogger<AlertEngine> logger,
        bool allowPrivateWebhooks = false,
        string? publicBaseUrl = null)
    {
        _metadataStore = metadataStore;
        _httpClient = httpClient;
        _logger = logger;
        _allowPrivateWebhooks = allowPrivateWebhooks;
        _configuredPublicBaseUrl = NormalizePublicBaseUrl(publicBaseUrl);
    }

    public void Dispose()
    {
        try { _shutdownCts.Cancel(); } catch { }
        _shutdownCts.Dispose();
        _dispatchGate.Dispose();
    }

    public void InvalidateRulesCache() => _rulesCache = null;

    public void SetRuntimePublicBaseUrl(string? url)
    {
        _runtimePublicBaseUrl = NormalizePublicBaseUrl(url);
        _runtimePublicBaseUrlLoaded = true;
    }

    public async Task<string?> ResolvePublicBaseUrlAsync(CancellationToken ct = default)
    {
        if (!_runtimePublicBaseUrlLoaded)
        {
            try
            {
                var stored = await _metadataStore.GetSettingAsync(PublicBaseUrlSettingKey, ct);
                _runtimePublicBaseUrl = NormalizePublicBaseUrl(stored);
            }
            catch
            {
                // Ignore read failure and fall back to configured value
            }
            finally
            {
                _runtimePublicBaseUrlLoaded = true;
            }
        }

        return _runtimePublicBaseUrl ?? _configuredPublicBaseUrl;
    }

    public static string? NormalizePublicBaseUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;
        return trimmed;
    }

    public static (string Timestamp, string Sign) ComputeFeishuSignature(string secret, DateTimeOffset nowUtc)
    {
        var ts = nowUtc.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var keyBytes = Encoding.UTF8.GetBytes($"{ts}\n{secret}");
        using var hmac = new HMACSHA256(keyBytes);
        var sig = Convert.ToBase64String(hmac.ComputeHash([]));
        return (ts, sig);
    }

    public static (string TimestampMs, string Sign) ComputeDingTalkSignature(string secret, DateTimeOffset nowUtc)
    {
        var ts = nowUtc.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var stringToSign = $"{ts}\n{secret}";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var sig = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign)));
        return (ts, sig);
    }

    public static string ComputeGenericWebhookSignature(string secret, byte[] bodyBytes)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return "sha256=" + Convert.ToHexStringLower(hmac.ComputeHash(bodyBytes));
    }

    public async Task EvaluateAsync(IReadOnlyList<StackUpsertResult> upserts, CancellationToken ct = default)
    {
        if (upserts.Count == 0) return;

        var now = DateTimeOffset.UtcNow;
        List<AlertRule> rules;
        var cached = _rulesCache;
        if (cached is not null && cached.ExpiresAtUtc > now)
        {
            rules = cached.Rules;
        }
        else
        {
            try
            {
                rules = await _metadataStore.GetAlertRulesAsync(null, ct);
                _rulesCache = new CachedRules(rules, now + RulesCacheTtl);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load alert rules");
                return;
            }
        }

        var enabledRules = rules.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.WebhookUrl)).ToList();
        if (enabledRules.Count == 0) return;

        var maxRetentionMinutes = Math.Max(360, enabledRules.Max(r => Math.Max(r.WindowMinutes, r.CooldownMinutes)));
        MaybePruneMemory(now, TimeSpan.FromMinutes(Math.Min(1440, maxRetentionMinutes)));

        foreach (var upsert in upserts)
        {
            var stack = upsert.Stack;

            foreach (var rule in enabledRules)
            {
                if (rule.ProjectId != "*" && !string.Equals(rule.ProjectId, stack.ProjectId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrWhiteSpace(rule.Environment)
                    && !string.Equals(rule.Environment.Trim(), stack.Environment, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (rule.MinLevel.HasValue && stack.Level < rule.MinLevel.Value)
                    continue;
                if (!string.IsNullOrWhiteSpace(rule.ServiceName)
                    && !string.Equals(rule.ServiceName.Trim(), stack.ServiceName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var triggered = false;
                var reason = string.Empty;

                switch (rule.TriggerType)
                {
                    case AlertTriggerType.FirstSeen when upsert.IsNew:
                        triggered = true;
                        reason = "首次出现的新异常";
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
                        var bucket = _spikeWindows.GetOrAdd(windowKey, _ => new SpikeWindowBucket());
                        var threshold = Math.Max(1, rule.Threshold);
                        int activeCount;
                        lock (bucket)
                        {
                            // Prune all expired timestamps first (handles out-of-order timestamps & prevents O(N^2) growth)
                            if (bucket.Timestamps.Count > 0)
                                bucket.Timestamps.RemoveAll(ts => ts < cutoff);
                            var maxKeep = Math.Max(threshold * 2, 256);
                            if (bucket.Timestamps.Count >= maxKeep)
                                bucket.Timestamps.RemoveAt(0);
                            bucket.Timestamps.Add(eventTime);
                            bucket.LastUpdatedUtc = now;
                            activeCount = bucket.Timestamps.Count;
                        }

                        if (activeCount >= threshold)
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

                // Dispatch in background with bounded concurrency; commit persistent cooldown & LastTriggeredAt on success,
                // or release the cooldown slot on failed webhook delivery so recovery alerts aren't silenced for hours.
                _ = DispatchSilentlyAsync(rule, stack, reason, now);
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
        // Scope cooldown per (ruleId, projectId, stackHash) so one alert never silences another project or stack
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
        InvalidateRulesCache();
        if (string.IsNullOrWhiteSpace(ruleId)) return;
        var prefix = $"{ruleId}:";
        RemoveKeysByPredicate(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        try { await _metadataStore.DeleteSettingsByPrefixAsync($"alert_cd:{prefix}", ct); }
        catch (Exception ex) { _logger.LogDebug(ex, "Failed to purge persisted cooldowns for rule {RuleId}", ruleId); }
    }

    public void InvalidateProjectCooldowns(string projectId)
    {
        InvalidateRulesCache();
        if (string.IsNullOrWhiteSpace(projectId)) return;
        var token = $":{projectId}:";
        RemoveKeysByPredicate(k => k.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private void ReleaseCooldownReservation(AlertRule rule, IssueStack stack, DateTimeOffset reservedAt)
    {
        var key = $"{rule.Id}:{stack.ProjectId}:{stack.StackHash}";
        lock (_cooldownGate)
        {
            if (_cooldownMemory.TryGetValue(key, out var existing) && existing == reservedAt)
                _cooldownMemory.TryRemove(key, out _);
        }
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

    private void MaybePruneMemory(DateTimeOffset now, TimeSpan retention)
    {
        var lastTicks = Interlocked.Read(ref _lastPruneUtcTicks);
        if ((now.UtcTicks - lastTicks) < TimeSpan.FromMinutes(10).Ticks
            && _spikeWindows.Count < MaxTrackedKeys
            && _cooldownMemory.Count < MaxTrackedKeys
            && _persistedScopeCooldowns.Count < MaxTrackedKeys)
            return;

        if (Interlocked.CompareExchange(ref _lastPruneUtcTicks, now.UtcTicks, lastTicks) != lastTicks)
            return;

        var expiry = now - retention;

        foreach (var kvp in _spikeWindows)
        {
            bool empty;
            lock (kvp.Value)
            {
                kvp.Value.Timestamps.RemoveAll(ts => ts < expiry);
                empty = kvp.Value.Timestamps.Count == 0 && kvp.Value.LastUpdatedUtc < expiry;
            }
            if (empty)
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
            TotalOccurrences = 1
        };

        var res = await DispatchAsync(rule, sampleStack, "手动触发的测试告警", isTest: true, ct);
        await RecordDeliverySafeAsync(rule, sampleStack, "手动触发的测试告警", res, isTest: true);
        return res;
    }

    private async Task DispatchSilentlyAsync(AlertRule rule, IssueStack stack, string reason, DateTimeOffset triggeredAt)
    {
        var token = _shutdownCts.Token;
        if (token.IsCancellationRequested)
        {
            ReleaseCooldownReservation(rule, stack, triggeredAt);
            return;
        }

        var acquired = false;
        AlertDispatchResult result;
        try
        {
            await _dispatchGate.WaitAsync(token);
            acquired = true;

            result = await DispatchAsync(rule, stack, reason, isTest: false, token);
            // Retry once on transient transport/5xx/429 failure before giving up and releasing cooldown
            if (!result.Success && (result.StatusCode == 429 || result.StatusCode >= 500 || result.StatusCode == 0)
                && !result.Message.Contains("SSRF", StringComparison.OrdinalIgnoreCase)
                && !result.Message.Contains("内网", StringComparison.OrdinalIgnoreCase)
                && !token.IsCancellationRequested)
            {
                await Task.Delay(250, token);
                result = await DispatchAsync(rule, stack, reason, isTest: false, token);
            }
        }
        catch (OperationCanceledException)
        {
            ReleaseCooldownReservation(rule, stack, triggeredAt);
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Alert webhook dispatch failed for rule {RuleId}", rule.Id);
            result = new AlertDispatchResult(false, 0, ex.Message);
        }
        finally
        {
            if (acquired)
            {
                try { _dispatchGate.Release(); } catch (ObjectDisposedException) { }
            }
        }

        if (result.Success)
        {
            try
            {
                await _metadataStore.MarkAlertTriggeredAsync(rule.Id, triggeredAt, token);
                if (rule.TriggerType == AlertTriggerType.SpikeRate)
                    await PersistSpikeCooldownAsync(rule.Id, stack.ProjectId, stack.StackHash, triggeredAt, token);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to persist alert trigger metadata for rule {RuleId}", rule.Id);
            }
        }
        else
        {
            // Release full cooldown reservation when webhook delivery failed so recovery isn't suppressed for hours
            ReleaseCooldownReservation(rule, stack, triggeredAt);
        }

        await RecordDeliverySafeAsync(rule, stack, reason, result, isTest: false);
    }

    private async Task RecordDeliverySafeAsync(
        AlertRule rule,
        IssueStack stack,
        string reason,
        AlertDispatchResult result,
        bool isTest)
    {
        try
        {
            var delivery = new AlertDeliveryRecord
            {
                RuleId = rule.Id,
                RuleName = rule.Name,
                ProjectId = isTest ? rule.ProjectId : stack.ProjectId,
                IssueId = isTest ? null : stack.Id,
                IssueTitle = stack.Title,
                ChannelType = rule.ChannelType,
                TriggerReason = reason,
                Success = result.Success,
                StatusCode = result.StatusCode,
                Message = result.Message,
                SentAt = DateTimeOffset.UtcNow
            };
            await _metadataStore.RecordAlertDeliveryAsync(delivery, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist alert delivery history for rule {RuleId}", rule.Id);
        }
    }

    private async Task<AlertDispatchResult> DispatchAsync(
        AlertRule rule,
        IssueStack stack,
        string reason,
        bool isTest,
        CancellationToken ct)
    {
        var (valid, err) = AlertWebhookGuard.ValidateUrlFormat(rule.WebhookUrl, _allowPrivateWebhooks);
        if (!valid)
            return new AlertDispatchResult(false, 0, err ?? "Webhook URL 未通过安全校验");

        var baseUrl = await ResolvePublicBaseUrlAsync(ct);
        string? issueUrl = null;
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            issueUrl = isTest
                ? $"{baseUrl}/?tab=alerts"
                : $"{baseUrl}/?tab=issues&projectId={Uri.EscapeDataString(stack.ProjectId)}&issueId={Uri.EscapeDataString(stack.Id)}";
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var channel = rule.ChannelType.ToLowerInvariant();
        var secret = string.IsNullOrWhiteSpace(rule.WebhookSecret) ? null : rule.WebhookSecret.Trim();
        var targetUrl = rule.WebhookUrl.Trim();

        var text = $"[SunLog 告警] {rule.Name}\n原因: {reason}\n服务: {stack.ServiceName} ({stack.Environment})\n异常: {stack.Title}\n定位: {stack.Culprit}\n累计次数: {stack.TotalOccurrences}";
        if (issueUrl is not null)
            text += $"\n查看详情: {issueUrl}";

        object payload;
        if (channel == "feishu")
        {
            if (secret is not null)
            {
                var (ts, sign) = ComputeFeishuSignature(secret, nowUtc);
                payload = new
                {
                    timestamp = ts,
                    sign,
                    msg_type = "text",
                    content = new { text }
                };
            }
            else
            {
                payload = new
                {
                    msg_type = "text",
                    content = new { text }
                };
            }
        }
        else if (channel == "dingtalk")
        {
            if (secret is not null)
            {
                var (ts, sign) = ComputeDingTalkSignature(secret, nowUtc);
                var sep = targetUrl.Contains('?') ? "&" : "?";
                targetUrl = $"{targetUrl}{sep}timestamp={ts}&sign={Uri.EscapeDataString(sign)}";
            }

            var md = $"### [SunLog 告警] {rule.Name}\n- **触发原因**: {reason}\n- **服务环境**: `{stack.ServiceName}` / `{stack.Environment}`\n- **异常标题**: {stack.Title}\n- **定位函数**: `{stack.Culprit}`\n- **累计发生**: {stack.TotalOccurrences} 次";
            if (issueUrl is not null)
                md += $"\n- **异常详情**: [点击前往控制台查看]({issueUrl})";

            payload = new
            {
                msgtype = "markdown",
                markdown = new
                {
                    title = $"[SunLog] {stack.Title}",
                    text = md
                }
            };
        }
        else if (channel == "wecom")
        {
            var md = $"### [SunLog 告警] {rule.Name}\n> 原因：{reason}\n> 服务：`{stack.ServiceName}` ({stack.Environment})\n> 异常：{stack.Title}\n> 定位：`{stack.Culprit}`";
            if (issueUrl is not null)
                md += $"\n> 链接：[点击查看异常详情]({issueUrl})";

            payload = new
            {
                msgtype = "markdown",
                markdown = new { content = md }
            };
        }
        else if (channel == "slack")
        {
            var slackText = issueUrl is not null
                ? $"[SunLog 告警] {rule.Name}\n原因: {reason}\n服务: {stack.ServiceName} ({stack.Environment})\n异常: {stack.Title}\n定位: {stack.Culprit}\n累计次数: {stack.TotalOccurrences}\n<{issueUrl}|查看异常详情>"
                : text;
            payload = new { text = slackText };
        }
        else
        {
            payload = new
            {
                source = "SunLog",
                rule = rule.Name,
                trigger = rule.TriggerType.ToString(),
                reason,
                issueUrl,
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
                    stack.LastSeenAt
                }
            };
        }

        try
        {
            var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(payload, SunLogJson.Default);
            using var req = new HttpRequestMessage(HttpMethod.Post, targetUrl)
            {
                Content = new ByteArrayContent(bodyBytes)
            };
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
            {
                CharSet = "utf-8"
            };
            if (channel == "webhook" && secret is not null)
                req.Headers.TryAddWithoutValidation("X-SunLog-Signature", ComputeGenericWebhookSignature(secret, bodyBytes));

            using var resp = await _httpClient.SendAsync(req, ct);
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
