using System.Net;
using System.Text;
using System.Text.Json;
using SunLog.Sdk;
using Xunit;

namespace SunLog.Tests;

public sealed class SunLogSdkAdmissionTests
{
    [Theory]
    [InlineData("{\"received\":2,\"accepted\":1,\"rejected\":0}", 1, 1, 0)]
    [InlineData("{\"received\":2,\"accepted\":2,\"rejected\":0}", 2, 0, 0)]
    [InlineData("{\"received\":2,\"accepted\":0,\"rejected\":0}", 0, 2, 0)]
    [InlineData("{\"received\":2,\"accepted\":1,\"rejected\":1}", 1, 1, 0)]
    [InlineData(null, 0, 0, 2)]
    [InlineData("not JSON", 0, 0, 2)]
    [InlineData("{\"received\":2}", 0, 0, 2)]
    [InlineData("{\"received\":2,\"accepted\":\"1\"}", 0, 0, 2)]
    [InlineData("{\"received\":2,\"accepted\":-1}", 0, 0, 2)]
    [InlineData("{\"received\":2,\"accepted\":3}", 0, 0, 2)]
    [InlineData("{\"received\":3,\"accepted\":1}", 0, 0, 2)]
    public async Task FlushAsync_TracksServerAdmissionWithoutReplayingSuccessfulPost(
        string? receipt, int admitted, int notAdmitted, int unconfirmed)
    {
        using var handler = new ReceiptHandler(receipt);
        await using var client = new SunLogClient(new SunLogClientOptions
        {
            ServerUrl = "http://localhost:5100",
            BatchSize = 2,
            FlushIntervalMs = 10_000,
            MaxRetries = 1,
            EnableGzip = false,
            HttpMessageHandler = handler
        });

        client.Info("Sample log one");
        client.Info("Sample log two");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.FlushAsync(timeout.Token);

        Assert.Equal(1, handler.PostCount);
        Assert.Equal(2, handler.EventCount);
        Assert.Equal(2L, client.SentCount);
        Assert.Equal(0L, client.DroppedCount);
        Assert.Equal((long)admitted, client.AdmittedCount);
        Assert.Equal((long)notAdmitted, client.NotAdmittedCount);
        Assert.Equal((long)unconfirmed, client.UnconfirmedAdmissionCount);
    }

    private sealed class ReceiptHandler(string? receipt) : HttpMessageHandler
    {
        public int PostCount { get; private set; }
        public int EventCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v1/ingest", request.RequestUri!.AbsolutePath);
            PostCount++;
            var json = await request.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            EventCount += doc.RootElement.GetArrayLength();

            var response = new HttpResponseMessage(HttpStatusCode.Accepted);
            if (receipt is not null)
                response.Content = new StringContent(receipt, Encoding.UTF8, "application/json");
            return response;
        }
    }
}
