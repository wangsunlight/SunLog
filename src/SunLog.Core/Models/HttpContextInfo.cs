namespace SunLog.Core.Models;

public sealed record HttpContextInfo
{
    public string? Method { get; init; }
    public string? Url { get; init; }
    public int? StatusCode { get; init; }
    public string? ClientIp { get; init; }
    public string? UserAgent { get; init; }
    public string? RequestBody { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
}
