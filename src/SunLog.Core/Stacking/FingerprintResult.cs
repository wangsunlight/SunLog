using SunLog.Core.Models;

namespace SunLog.Core.Stacking;

public sealed record FingerprintResult(
    string StackHash,
    string Title,
    string Culprit,
    List<StackFrameInfo> ParsedFrames
);
