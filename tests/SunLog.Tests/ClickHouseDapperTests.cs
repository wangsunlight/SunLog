using System.Net;
using SunLog.Core.Models;
using SunLog.Storage.ClickHouse;
using Xunit;

namespace SunLog.Tests;

public sealed class ClickHouseDapperTests
{
    [Fact]
    public async Task Client_BindsTypedParametersAndReadsBinaryResults()
    {
        using var handler = new ClickHouseResponses();
        using var client = new HttpClient(handler);
        var store = new ClickHouseEventStore("Host=example.invalid;Port=8123;Database=logs;Compression=false", "logs", client);

        var page = await store.QueryEventsAsync(new EventQuery
        {
            AllowedProjectIds = ["alpha", "beta"], Search = "timeout", PageSize = 1
        });
        var row = Assert.Single(page.Items);
        Assert.Equal(1, page.TotalCount);
        Assert.Equal("sample-log", row.Id);
        Assert.Equal("v2", row.Release);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000), row.Timestamp);

        var count = handler.Requests.Single(r => r.Sql.StartsWith("SELECT COUNT", StringComparison.OrdinalIgnoreCase));
        var query = handler.Requests.Single(r => r.Sql.Contains("ORDER BY"));
        foreach (var request in new[] { count, query })
        {
            Assert.Contains("FROM logs.sunlog_events", request.Sql);
            Assert.Contains("{project_id0:String}", request.Sql);
            Assert.Contains("param_project_id0=alpha", request.Parameters);
            Assert.Contains("param_project_id1=beta", request.Parameters);
            Assert.Contains("param_q=timeout", request.Parameters);
            Assert.DoesNotContain("timeout", request.Sql);
        }
        Assert.Contains("param_pageSize=1", query.Parameters);
        Assert.DoesNotContain("param_pageSize", count.Parameters);
    }

    // Exercise the actual driver, including its HTTP handshake and RowBinaryWithNamesAndTypes reader.
    private sealed class ClickHouseResponses : HttpMessageHandler
    {
        public List<(string Sql, string Parameters)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sql = await request.Content!.ReadAsStringAsync(ct);
            if (sql.Contains("version()"))
                return new(HttpStatusCode.OK) { Content = new StringContent("24.3.1.1\tUTC\n") };

            Requests.Add((sql, request.RequestUri!.Query));
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            if (sql.StartsWith("SELECT COUNT", StringComparison.OrdinalIgnoreCase))
            {
                writer.Write((byte)1);
                writer.Write("count()");
                writer.Write("UInt64");
                writer.Write(1UL);
            }
            else
            {
                writer.Write((byte)3);
                foreach (var name in new[] { "id", "EventTime", "ReleaseName", "String", "Int64", "String" })
                    writer.Write(name);
                writer.Write("sample-log");
                writer.Write(1_700_000_000_000L);
                writer.Write("v2");
            }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(buffer.ToArray()) };
        }
    }
}
