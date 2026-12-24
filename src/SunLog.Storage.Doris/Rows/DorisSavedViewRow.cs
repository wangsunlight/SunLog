using SunLog.Core.Models;

namespace SunLog.Storage.Doris.Rows;

internal sealed class DorisSavedViewRow
{
    public string Id { get; init; } = string.Empty;
    public string UserId { get; init; } = string.Empty;
    public string? ProjectId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string QueryJson { get; init; } = "{}";
    public int IsShared { get; init; }
    public DateTimeOffset CreatedAt { get; init; }

    public SavedLogView ToSavedView() => new()
    {
        Id = Id, UserId = UserId, ProjectId = ProjectId, Name = Name,
        QueryJson = QueryJson, IsShared = IsShared != 0, CreatedAt = CreatedAt
    };
}
