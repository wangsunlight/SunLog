using System.Net;
using System.Text;
using SunLog.Core.Models;
using SunLog.Server.Storage;
using SunLog.Storage.ClickHouse;
using SunLog.Storage.Common;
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
        Assert.Contains("FULLTEXT KEY ft_message (message, exception_type) WITH PARSER ngram", mysqlDdl);

        var pgDdl = PostgresSunLogStorage.BuildSchemaDdl();
        Assert.Contains("JSONB", pgDdl);
        Assert.Contains("USING GIN", pgDdl);

        var chDdl = ClickHouseEventStore.BuildCreateTableDdl("sunlog");
        Assert.Contains("ENGINE = ReplacingMergeTree", chDdl);
        Assert.Contains("PARTITION BY toYYYYMMDD(timestamp_utc)", chDdl);
        Assert.Contains("ORDER BY (project_id, timestamp_ms, id)", chDdl);
        Assert.Contains("tokenbf_v1", chDdl);

        var dorisDdl = DorisEventStore.BuildCreateTableDdl("sunlog");
        Assert.Contains("UNIQUE KEY(`project_id`, `timestamp_utc`, `id`)", dorisDdl);
        Assert.Contains("\"enable_unique_key_merge_on_write\" = \"true\"", dorisDdl);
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
        Assert.Equal("0", handler.Requests[1].MaxFilterRatioHeader);
        Assert.Contains("Doris stream load contract verification", handler.Requests[1].Body);
    }

    [Fact]
    public async Task DorisStreamLoad_AutoDerivesEndpointDatabaseAndCredentialsFromConnectionString()
    {
        var handler = new FakeDorisRedirectHandler();
        using var httpClient = new HttpClient(handler);
        var doris = new DorisEventStore(
            mysqlQueryConnectionString: "Server=doris-fe;Port=9030;Database=prod_logs;Uid=doris_admin;Pwd=doris_secret;",
            httpClient: httpClient);

        await doris.WriteBatchAsync([new LogEvent { Id = "doris-auto-1", ProjectId = "proj-default", Message = "auto-derived" }]);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("http://doris-fe:8030/api/prod_logs/sunlog_events/_stream_load", handler.Requests[0].Uri);
        var expectedAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes("doris_admin:doris_secret"));
        Assert.Equal(expectedAuth, handler.Requests[0].AuthParam);
        Assert.Equal(expectedAuth, handler.Requests[1].AuthParam);
    }

    [Fact]
    public async Task DorisStreamLoad_RejectsPartialRowLoad_AndAcceptsIdempotentExistingFinishedLabel()
    {
        var partialHandler = new CustomResponseHandler(
            "{\"Status\":\"Success\",\"NumberTotalRows\":2,\"NumberLoadedRows\":1,\"NumberFilteredRows\":1}");
        using var partialClient = new HttpClient(partialHandler);
        var dorisPartial = new DorisEventStore(
            "Server=127.0.0.1;Port=9030;Database=sunlog;Uid=root;",
            "http://doris-fe:8030", "sunlog", "root", "", partialClient);

        await Assert.ThrowsAsync<InvalidOperationException>(() => dorisPartial.WriteBatchAsync(
        [
            new LogEvent { Id = "doris-p-1", ProjectId = "proj-default", Message = "ok" },
            new LogEvent { Id = "doris-p-2", ProjectId = "proj-default", Message = "filtered" }
        ]));

        var labelExistsHandler = new CustomResponseHandler(
            "{\"Status\":\"Label Already Exists\",\"ExistingJobStatus\":\"FINISHED\"}");
        using var idempClient = new HttpClient(labelExistsHandler);
        var dorisIdemp = new DorisEventStore(
            "Server=127.0.0.1;Port=9030;Database=sunlog;Uid=root;",
            "http://doris-fe:8030", "sunlog", "root", "", idempClient);

        await dorisIdemp.WriteBatchAsync([new LogEvent { Id = "doris-idemp-1", ProjectId = "proj-default", Message = "retry" }]);
    }

    [Fact]
    public void StorageFactory_SameProviderDistinctConnections_IsReportedAsHybrid_AndFullTextDialectsAreUsed()
    {
        var (meta, evs) = StorageFactory.Create(new SunLogStorageOptions
        {
            Provider = "postgres",
            EventProvider = "postgres",
            ConnectionString = "Host=meta-db;Database=sunlog_meta;Username=u;Password=p",
            EventConnectionString = "Host=event-db;Database=sunlog_events;Username=u;Password=p"
        });

        Assert.False(ReferenceEquals(meta, evs));
        var topo = StorageFactory.DescribeTopology(meta, evs);
        Assert.True(topo.IsHybridMode);

        var (singleMeta, singleEvs) = StorageFactory.Create(new SunLogStorageOptions
        {
            Provider = "postgres",
            EventProvider = "postgres",
            ConnectionString = "Host=shared-db;Database=sunlog;Username=u;Password=p",
            EventConnectionString = "Host=shared-db;Database=sunlog;Username=u;Password=p"
        });
        Assert.True(ReferenceEquals(singleMeta, singleEvs));
        Assert.False(StorageFactory.DescribeTopology(singleMeta, singleEvs).IsHybridMode);

        // Verify MySQL & PostgreSQL generate native FULLTEXT / GIN tsvector SQL
        var mysqlWhere = DapperEventStore.BuildEventSearchClause("mysql", "TimeoutException payment");
        Assert.Contains("MATCH(message, exception_type) AGAINST(@ft IN BOOLEAN MODE)", mysqlWhere);

        var pgWhere = DapperEventStore.BuildEventSearchClause("postgres", "TimeoutException payment");
        Assert.Contains("to_tsvector('simple', coalesce(message,'') || ' ' || coalesce(exception_type,'')) @@ plainto_tsquery('simple', @ft)", pgWhere);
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
        public List<(string Uri, string? AuthScheme, string? AuthParam, string? FormatHeader, string? MaxFilterRatioHeader, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var format = request.Headers.TryGetValues("format", out var fv) ? fv.FirstOrDefault() : null;
            var maxFilter = request.Headers.TryGetValues("max_filter_ratio", out var mf) ? mf.FirstOrDefault() : null;
            Requests.Add((request.RequestUri!.ToString(), request.Headers.Authorization?.Scheme, request.Headers.Authorization?.Parameter, format, maxFilter, body));

            if (request.RequestUri.Host == "doris-fe")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
                redirect.Headers.Location = new Uri($"http://doris-be:8040{request.RequestUri.AbsolutePath}");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"Status\":\"Success\",\"NumberTotalRows\":1,\"NumberLoadedRows\":1,\"NumberFilteredRows\":0}", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class CustomResponseHandler(string jsonResponse) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonResponse, Encoding.UTF8, "application/json")
            });
    }
}
