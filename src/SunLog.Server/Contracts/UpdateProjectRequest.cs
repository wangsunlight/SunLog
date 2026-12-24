namespace SunLog.Server.Contracts;

public sealed record UpdateProjectRequest(
    string? Name = null,
    string? Platform = null,
    int? RetentionDays = null,
    long? DailyEventQuota = null);
