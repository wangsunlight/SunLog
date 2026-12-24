using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SunLog.Core.Models;

namespace SunLog.Pipeline;

/// <summary>
/// Formats channel-specific outbound webhook payloads and HMAC signatures
/// for Feishu, DingTalk, WeCom, Slack, and generic SunLog webhooks.
/// </summary>
public static class AlertPayloadFormatter
{
    public static (string TargetUrl, object Payload) BuildRequest(
        AlertRule rule,
        IssueStack stack,
        string reason,
        string? issueUrl,
        DateTimeOffset nowUtc)
    {
        var channel = rule.ChannelType.ToLowerInvariant();
        var secret = string.IsNullOrWhiteSpace(rule.WebhookSecret) ? null : rule.WebhookSecret.Trim();
        var targetUrl = rule.WebhookUrl.Trim();

        var plainText = BuildPlainText(rule, stack, reason, issueUrl);

        return channel switch
        {
            "feishu" => (targetUrl, BuildFeishuPayload(plainText, secret, nowUtc)),
            "dingtalk" => BuildDingTalkRequest(targetUrl, rule, stack, reason, issueUrl, secret, nowUtc),
            "wecom" => (targetUrl, BuildWeComPayload(rule, stack, reason, issueUrl)),
            "slack" => (targetUrl, BuildSlackPayload(rule, stack, reason, issueUrl, plainText)),
            _ => (targetUrl, BuildGenericPayload(rule, stack, reason, issueUrl))
        };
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

    private static string BuildPlainText(AlertRule rule, IssueStack stack, string reason, string? issueUrl)
    {
        var text = $"[SunLog 告警] {rule.Name}\n原因: {reason}\n服务: {stack.ServiceName} ({stack.Environment})\n异常: {stack.Title}\n定位: {stack.Culprit}\n累计次数: {stack.TotalOccurrences}";
        return issueUrl is not null ? $"{text}\n查看详情: {issueUrl}" : text;
    }

    private static object BuildFeishuPayload(string text, string? secret, DateTimeOffset nowUtc)
    {
        if (secret is null)
            return new { msg_type = "text", content = new { text } };

        var (ts, sign) = ComputeFeishuSignature(secret, nowUtc);
        return new { timestamp = ts, sign, msg_type = "text", content = new { text } };
    }

    private static (string TargetUrl, object Payload) BuildDingTalkRequest(
        string targetUrl,
        AlertRule rule,
        IssueStack stack,
        string reason,
        string? issueUrl,
        string? secret,
        DateTimeOffset nowUtc)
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

        var payload = new
        {
            msgtype = "markdown",
            markdown = new
            {
                title = $"[SunLog] {stack.Title}",
                text = md
            }
        };
        return (targetUrl, payload);
    }

    private static object BuildWeComPayload(AlertRule rule, IssueStack stack, string reason, string? issueUrl)
    {
        var md = $"### [SunLog 告警] {rule.Name}\n> 原因：{reason}\n> 服务：`{stack.ServiceName}` ({stack.Environment})\n> 异常：{stack.Title}\n> 定位：`{stack.Culprit}`";
        if (issueUrl is not null)
            md += $"\n> 链接：[点击查看异常详情]({issueUrl})";

        return new
        {
            msgtype = "markdown",
            markdown = new { content = md }
        };
    }

    private static object BuildSlackPayload(AlertRule rule, IssueStack stack, string reason, string? issueUrl, string fallbackText)
    {
        var slackText = issueUrl is not null
            ? $"[SunLog 告警] {rule.Name}\n原因: {reason}\n服务: {stack.ServiceName} ({stack.Environment})\n异常: {stack.Title}\n定位: {stack.Culprit}\n累计次数: {stack.TotalOccurrences}\n<{issueUrl}|查看异常详情>"
            : fallbackText;
        return new { text = slackText };
    }

    private static object BuildGenericPayload(AlertRule rule, IssueStack stack, string reason, string? issueUrl) => new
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
