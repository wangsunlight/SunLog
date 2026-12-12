namespace SunLog.Server.Contracts;

public sealed record CreateProjectRequest(
    string Name,
    string? Slug = null,
    string? Platform = null,
    int? RetentionDays = 30);

public sealed record UpdateProjectRequest(
    string? Name = null,
    string? Platform = null,
    int? RetentionDays = null);
