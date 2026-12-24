namespace SunLog.Core.Models;

public sealed record StackUpsertResult(
    IssueStack Stack,
    bool IsNew,
    DateTimeOffset? EventOccurredAt = null
);
