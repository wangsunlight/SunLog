namespace SunLog.Server.Ingestion;

public sealed class PayloadTooLargeException(long maxBytes)
    : Exception($"Payload exceeds maximum allowed size of {maxBytes} bytes.");
