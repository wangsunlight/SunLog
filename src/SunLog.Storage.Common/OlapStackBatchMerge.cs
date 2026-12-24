using SunLog.Core.Models;

namespace SunLog.Storage.Common;

public sealed record OlapStackBatchMerge(
    List<IssueStack> StacksToWrite,
    List<(string EventId, string ProjectId, long CreatedAtMs)> NewStackEvents,
    List<(string StackId, string UserKey)> NewStackUsers,
    List<IssueActivity> NewActivities,
    List<StackUpsertResult?> Results
);
