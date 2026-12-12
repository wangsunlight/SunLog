using System.Net;
using System.Text;
using SunLog.Core.Models;
using SunLog.Server.Storage;
using SunLog.Storage.ClickHouse;
using SunLog.Storage.Doris;
using SunLog.Storage.MySql;
using SunLog.Storage.PostgreSql;
using Xunit;

namespace SunLog.Tests;

public sealed class MultiStorageContractTests
{
    [Fact]
    public void AllFiveProviders_GenerateValidProductionSchemaDdl()
    {
        var mysqlDdl = MySqlSunLogStorage.BuildSchemaDdl();
        Assert.Contains("ENGINE=InnoDB", mysqlDdl);
        Assert.Contains("FULLTEXT KEY", mysqlDdl);

        var pgDdl = PostgresSunLogStorage.BuildSchemaDdl();
        Assert.Contains("JSONB", pgDdl);
        Assert.Contains("USING GIN", pgDdl);

        var chDdl = ClickHouseEventStore.BuildCreateTableDdl("sunlog");
        Assert.Contains("ENGINE = MergeTree", chDdl);
        Assert.Contains("PARTITION BY toYYYYMMDD(timestamp_utc)", chDdl);
        Assert.Contains("tokenbf_v1", chDdl);

        var dorisDdl = DorisEventStore.BuildCreateTableDdl("sunlog");
        Assert.Contains("DUPLICATE KEY(`project_id`, `timestamp_utc`, `event_type`, `level`)", dorisDdl);
        Assert.Contains("USING INVERTED", dorisDdl);
    }

    [Fact]
    public async Task DorisStreamLoad_Handles307RedirectAndSendsJsonArrayWithAuth()
    {
        var handler = new FakeDorisRedirectHandler();
        using var httpClient = new HttpClient(handler);
        var doris = new DorisEventStore(
            mysqlQueryConnectionString: "Server=127.0.0.1;Port=9030;Database=sunlog;Uid=root;",
            streamLoadBaseUrl: "http://doris-fe:8030",
            database: "sunlog",
            user: "root",
            password: "secret",
            httpClient: httpClient);

        await doris.WriteBatchAsync(
        [
            new LogEvent
            {
                Id = "doris-ev-1",
                ProjectId = "proj-default",
                Level = LogEventLevel.Error,
                ServiceName = "billing-api",
                Message = "Doris stream load contract verification"
            }
        ]);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("http://doris-fe:8030/api/sunlog/sunlog_events/_stream_load", handler.Requests[0].Uri);
        Assert.Equal("http://doris-be:8040/api/sunlog/sunlog_events/_stream_load", handler.Requests[1].Uri);
        Assert.Equal("Basic", handler.Requests[1].AuthScheme);
        Assert.Equal("json", handler.Requests[1].FormatHeader);
        Assert.Contains("Doris stream load contract verification", handler.Requests[1].Body);
    }

    [Theory]
    [InlineData("sqlite", null, "sqlite", "sqlite")]
    [InlineData("mysql", null, "mysql", "mysql")]
    [InlineData("postgres", null, "postgres", "postgres")]
    [InlineData("postgres", "clickhouse", "postgres", "clickhouse")]
    [InlineData("mysql", "doris", "mysql", "doris")]
    [InlineData("clickhouse", null, "sqlite", "clickhouse")]
    [InlineData("doris", null, "sqlite", "doris")]
    public void StorageFactory_ResolvesSingleAndHybridModes(
        string provider,
        string? eventProvider,
        string expectedMeta,
        string expectedEvent)
    {
        var (meta, evs) = StorageFactory.Create(new SunLogStorageOptions
        {
            Provider = provider,
            EventProvider = eventProvider,
            ConnectionString = provider == "sqlite"
                ? "Data Source=:memory:"
                : "Server=localhost;Database=sunlog;Uid=root;Pwd=test;",
            EventConnectionString = "Host=localhost;Port=8123;Database=sunlog",
            DorisStreamLoadUrl = "http://localhost:8030"
        });

        Assert.Equal(expectedMeta, meta.ProviderName);
        Assert.Equal(expectedEvent, evs.ProviderName);
    }

    private sealed class FakeDorisRedirectHandler : HttpMessageHandler
    {
        public List<(string Uri, string? AuthScheme, string? FormatHeader, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var format = request.Headers.TryGetValues("format", out var fv) ? fv.FirstOrDefault() : null;
            Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.Scheme, format, body));

            if (request.RequestUri.Host == "doris-fe")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                redirect.Headers.Location = new Uri("http://doris-be:8040/api/sunlog/sunlog_events/_stream_load");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"Status\":\"Success\",\"NumberLoadedRows\":1}", Encoding.UTF8, "application/json")
            };
        }
    }
}
