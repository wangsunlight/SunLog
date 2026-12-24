namespace SunLog.Core.Models;

public sealed record StackFrameInfo
{
    public string Function { get; init; } = string.Empty;
    public string? FileName { get; init; }
    public int? LineNumber { get; init; }
    public int? ColumnNumber { get; init; }
    public bool InApp { get; init; } = true;
}
