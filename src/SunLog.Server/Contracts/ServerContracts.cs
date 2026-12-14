using SunLog.Core.Models;

namespace SunLog.Server.Contracts;

public sealed record LoginRequest(string Username, string Password);
public sealed record ChangePasswordRequest(string OldPassword, string NewPassword);
public sealed record CreateMcpTokenRequest(string? Name);

public sealed record CreateProjectRequest(
    string Name,
    string? Slug = null,
    string? Platform = null,
    int? RetentionDays = 30);

public sealed record UpdateProjectRequest(
    string? Name = null,
    string? Platform = null,
    int? RetentionDays = null);

public sealed record UpdateIssueStatusRequest(IssueStatus? Status = null, string? FixedInRelease = null);

public sealed record BulkIssueStatusRequest(
    List<string> Ids,
    IssueStatus? Status = null,
    string? FixedInRelease = null,
    string? ProjectId = null);

public sealed record UpsertAlertRuleRequest(
    string? Id = null,
    string? ProjectId = "*",
    string? Name = null,
    AlertTriggerType TriggerType = AlertTriggerType.FirstSeen,
    int WindowMinutes = 5,
    int Threshold = 10,
    int CooldownMinutes = 15,
    string? ChannelType = "webhook",
    string? WebhookUrl = null,
    bool Enabled = true);

public sealed record CreateUserRequest(
    string Username,
    string Password,
    string? DisplayName,
    string? Email,
    UserRole Role = UserRole.Developer,
    bool? Enabled = true,
    List<string>? ProjectIds = null);

public sealed record UpdateUserRequest(
    string? DisplayName,
    string? Email,
    UserRole? Role,
    bool? Enabled,
    List<string>? ProjectIds);

public sealed record ResetPasswordRequest(string NewPassword);
