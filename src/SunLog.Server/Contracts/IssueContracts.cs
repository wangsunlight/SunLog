using SunLog.Core.Models;

namespace SunLog.Server.Contracts;

public sealed record UpdateIssueStatusRequest(IssueStatus Status, string? FixedInRelease = null);

public sealed record BulkIssueStatusRequest(
    List<string> Ids,
    IssueStatus Status,
    string? FixedInRelease = null,
    string? ProjectId = null);
