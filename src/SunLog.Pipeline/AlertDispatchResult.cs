namespace SunLog.Pipeline;

public sealed record AlertDispatchResult(bool Success, int StatusCode, string Message);
