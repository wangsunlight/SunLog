using SunLog.Core.Models;

namespace SunLog.Server.Contracts;

public sealed record UpdateIssueStatusRequest(IssueStatus? Status = null, string? FixedInRelease = null);

public sealed record BulkIssueStatusRequest(
    List<string> Ids,
    IssueStatus? Status = null,
    string? FixedInRelease = null,
    string? ProjectId = null);
