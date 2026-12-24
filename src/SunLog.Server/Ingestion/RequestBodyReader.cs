using System.Buffers;
using System.IO.Compression;
using System.Text;

namespace SunLog.Server.Ingestion;

/// <summary>
/// Reads HTTP request bodies (with optional Gzip decompression) while enforcing an incremental byte ceiling
/// on the decompressed output to defend against Gzip bombs and chunked body DoS.
/// </summary>
public static class RequestBodyReader
{
    public static async Task<string> ReadTextAsync(HttpRequest request, long maxBytes, CancellationToken ct)
    {
        var limit = Math.Max(1024, maxBytes);
        Stream source = request.Body;
        GZipStream? gzip = null;
        try
        {
            var encoding = request.Headers.ContentEncoding.ToString();
            if (encoding.Contains("gzip", StringComparison.OrdinalIgnoreCase))
            {
                gzip = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
                source = gzip;
            }

            using var ms = new MemoryStream();
            var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > limit)
                        throw new PayloadTooLargeException(limit);
                    ms.Write(buffer, 0, read);
                }

                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        finally
        {
            if (gzip is not null)
                await gzip.DisposeAsync();
        }
    }
}
