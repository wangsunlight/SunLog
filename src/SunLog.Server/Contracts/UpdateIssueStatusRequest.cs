using SunLog.Core.Models;

namespace SunLog.Server.Contracts;

public sealed record UpdateIssueStatusRequest(
    IssueStatus? Status = null,
    int? SnoozeHours = null);
