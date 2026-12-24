using SunLog.Core.Models;

namespace SunLog.Server.Contracts;

public sealed record BulkIssueStatusRequest(
    List<string> Ids,
    IssueStatus? Status = null,
    int? SnoozeHours = null,
    string? ProjectId = null);
