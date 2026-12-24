namespace SunLog.Server.Contracts;

public sealed record UpsertSavedViewRequest(
    string? Id = null,
    string? ProjectId = null,
    string? Name = null,
    string? QueryJson = null,
    bool IsShared = false);
