namespace SunLog.Server.Contracts;

public sealed record CreateProjectRequest(
    string Name,
    string? Slug = null,
    string? Platform = null,
    int? RetentionDays = 30,
    long? DailyEventQuota = null);
