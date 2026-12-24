using System.Globalization;
using System.Net;
using System.Text;
using ClickHouse.Client.ADO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using MySqlConnector;
using Npgsql;
using SunLog.Core.Models;
using SunLog.Server.Extensions;
using SunLog.Server.Storage;
using SunLog.Storage.ClickHouse;
using SunLog.Storage.Common;
using SunLog.Storage.Doris;
using SunLog.Storage.MySql;
using SunLog.Storage.PostgreSql;
using SunLog.Storage.Sqlite;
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

        var chMetaDdls = ClickHouseEventStore.BuildMetadataSchemaDdls("sunlog");
        Assert.Equal(12, chMetaDdls.Count);
        Assert.Contains(chMetaDdls, d => d.Contains("sunlog_issue_stacks") && d.Contains("ReplacingMergeTree(ver)") && d.Contains("is_deleted UInt8"));
        Assert.Contains(chMetaDdls, d => d.Contains("sunlog_users") && d.Contains("project_ids_json String"));
        Assert.Contains(chMetaDdls, d => d.Contains("sunlog_projects") && d.Contains("ReplacingMergeTree(ver)"));

        var dorisDdl = DorisEventStore.BuildCreateTableDdl("sunlog");
        Assert.Contains("UNIQUE KEY(`project_id`, `timestamp_utc`, `id`)", dorisDdl);
        Assert.Contains("\"enable_unique_key_merge_on_write\" = \"true\"", dorisDdl);
        Assert.Contains("USING INVERTED", dorisDdl);

        var dorisMetaDdls = DorisEventStore.BuildMetadataSchemaDdls("sunlog");
        Assert.Equal(12, dorisMetaDdls.Count);
        Assert.All(dorisMetaDdls, d => Assert.Contains("\"enable_unique_key_merge_on_write\" = \"true\"", d));
        Assert.Contains(dorisMetaDdls, d => d.Contains("sunlog_issue_stacks") && d.Contains("UNIQUE KEY(`project_id`, `stack_hash`)"));
        Assert.Contains(dorisMetaDdls, d => d.Contains("sunlog_users") && d.Contains("`project_ids_json` STRING NOT NULL"));
        Assert.Contains(dorisMetaDdls, d => d.Contains("sunlog_mcp_tokens") && d.Contains("UNIQUE KEY(`user_id`)"));
        Assert.Contains(dorisMetaDdls, d => d.Contains("sunlog_alert_deliveries") && d.Contains("UNIQUE KEY(`project_id`, `sent_at_ms`, `id`)"));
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
    public void MySqlAndPostgres_GenerateNativeFullTextSearchDialects()
    {
        // Verify MySQL & PostgreSQL generate native FULLTEXT / GIN tsvector SQL
        var mysqlWhere = DapperEventStore.BuildEventSearchClause("mysql", "TimeoutException payment");
        Assert.Contains("MATCH(message, exception_type) AGAINST(@ft IN BOOLEAN MODE)", mysqlWhere);

        var pgWhere = DapperEventStore.BuildEventSearchClause("postgres", "TimeoutException payment");
        Assert.Contains("to_tsvector('simple', coalesce(message,'') || ' ' || coalesce(exception_type,'')) @@ plainto_tsquery('simple', @ft)", pgWhere);
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("mysql")]
    [InlineData("postgres")]
    [InlineData("clickhouse")]
    [InlineData("doris")]
    public void StorageFactory_ResolvesAllFiveSingleDbProviders(string provider)
    {
        var (meta, evs) = StorageFactory.Create(new SunLogStorageOptions
        {
            Provider = provider,
            Sqlite = new SqliteStorageOptions { Path = ":memory:" },
            MySql = new MySqlStorageOptions { Host = "localhost", Port = 3306, Database = "sunlog", User = "root", Password = "test" },
            Postgres = new PostgresStorageOptions { Host = "localhost", Port = 5432, Database = "sunlog", User = "postgres", Password = "test" },
            ClickHouse = new ClickHouseStorageOptions { Host = "localhost", Port = 8123, Database = "sunlog", User = "default", Password = "" },
            Doris = new DorisStorageOptions { Host = "localhost", QueryPort = 9030, HttpPort = 8030, Database = "sunlog", User = "root", Password = "" }
        });

        Assert.Equal(provider, meta.ProviderName);
        Assert.Equal(provider, evs.ProviderName);
        Assert.Equal(provider, StorageFactory.DescribeTopology(meta).Provider);
        Assert.True(ReferenceEquals(meta, evs));
    }

    [Fact]
    public void DiscreteVariables_BuildValidProviderEndpoints_WithDefaultsSslAndSpecialCharPasswords()
    {
        const string trickyPassword = "p@ss;word=\"123\"";

        var mysqlConn = MySqlSunLogStorage.BuildConnectionString("mysql-host", null, "logs_db", "sunlog", trickyPassword, ssl: true);
        var mysqlCsb = new MySqlConnectionStringBuilder(mysqlConn);
        Assert.Equal("mysql-host", mysqlCsb.Server);
        Assert.Equal(3306u, mysqlCsb.Port);
        Assert.Equal("logs_db", mysqlCsb.Database);
        Assert.Equal("sunlog", mysqlCsb.UserID);
        Assert.Equal(trickyPassword, mysqlCsb.Password);
        Assert.Equal(MySqlSslMode.Required, mysqlCsb.SslMode);

        var pgConn = PostgresSunLogStorage.BuildConnectionString("pg-host", 5433, "logs_pg", "pg_user", trickyPassword, ssl: false);
        var pgCsb = new NpgsqlConnectionStringBuilder(pgConn);
        Assert.Equal("pg-host", pgCsb.Host);
        Assert.Equal(5433, pgCsb.Port);
        Assert.Equal("logs_pg", pgCsb.Database);
        Assert.Equal("pg_user", pgCsb.Username);
        Assert.Equal(trickyPassword, pgCsb.Password);
        Assert.Equal(SslMode.Disable, pgCsb.SslMode);

        var chConn = ClickHouseEventStore.BuildConnectionString("ch-host", null, "logs_ch", "ch_user", trickyPassword, ssl: true);
        var chCsb = new ClickHouseConnectionStringBuilder(chConn);
        Assert.Equal("ch-host", chCsb.Host);
        Assert.Equal((ushort)8443, chCsb.Port);
        Assert.Equal("logs_ch", chCsb.Database);
        Assert.Equal("ch_user", chCsb.Username);
        Assert.Equal(trickyPassword, chCsb.Password);
        Assert.Equal("https", chCsb.Protocol);

        var dorisConn = DorisEventStore.BuildConnectionString("doris-fe", null, "logs_doris", "doris_u", trickyPassword, ssl: false);
        var dorisCsb = new MySqlConnectionStringBuilder(dorisConn);
        Assert.Equal("doris-fe", dorisCsb.Server);
        Assert.Equal(9030u, dorisCsb.Port);
        Assert.Equal("logs_doris", dorisCsb.Database);
        Assert.Equal("doris_u", dorisCsb.UserID);
        Assert.Equal(trickyPassword, dorisCsb.Password);
        Assert.Equal(MySqlSslMode.None, dorisCsb.SslMode);

        Assert.Equal("http://doris-fe:8030", DorisEventStore.BuildStreamLoadBaseUrl("doris-fe"));
        Assert.Equal("https://[::1]:18030", DorisEventStore.BuildStreamLoadBaseUrl("::1", 18030, ssl: true));

        var sqliteConn = SqliteSunLogStorage.BuildConnectionStringFromPath("/app/data/custom.db");
        Assert.Equal("/app/data/custom.db", new SqliteConnectionStringBuilder(sqliteConn).DataSource);

        Assert.Throws<ArgumentOutOfRangeException>(() => MySqlSunLogStorage.BuildConnectionString("mysql-host", port: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => DorisEventStore.BuildStreamLoadBaseUrl("doris-fe", httpPort: 70000));
    }

    [Fact]
    public void StorageFactory_ResolvesPerDatabaseOptions_InSingleDbMode()
    {
        // MySQL dedicated options
        var mysqlOptions = new SunLogStorageOptions
        {
            Provider = "mysql",
            MySql = new MySqlStorageOptions
            {
                Host = "mysql-meta",
                Port = 3307,
                Database = "sunlog_meta",
                User = "meta_user",
                Password = "meta_password"
            }
        };
        var (mysqlMeta, mysqlEvents) = StorageFactory.Create(mysqlOptions);
        Assert.Equal("mysql", mysqlMeta.ProviderName);
        Assert.True(ReferenceEquals(mysqlMeta, mysqlEvents));
        Assert.Equal("mysql", StorageFactory.DescribeTopology(mysqlMeta).Provider);

        var resolvedMysqlCsb = new MySqlConnectionStringBuilder(StorageFactory.ResolveConnectionString(mysqlOptions));
        Assert.Equal("mysql-meta", resolvedMysqlCsb.Server);
        Assert.Equal(3307u, resolvedMysqlCsb.Port);
        Assert.Equal("sunlog_meta", resolvedMysqlCsb.Database);
        Assert.Equal("meta_user", resolvedMysqlCsb.UserID);

        // PostgreSQL dedicated options
        var pgOptions = new SunLogStorageOptions
        {
            Provider = "postgres",
            Postgres = new PostgresStorageOptions
            {
                Host = "pg-meta",
                Port = 5433,
                Database = "sunlog_pg",
                User = "pg_user",
                Password = "pg_password"
            }
        };
        var (pgMeta, pgEvents) = StorageFactory.Create(pgOptions);
        Assert.Equal("postgres", pgMeta.ProviderName);
        Assert.True(ReferenceEquals(pgMeta, pgEvents));
        var resolvedPgCsb = new NpgsqlConnectionStringBuilder(StorageFactory.ResolveConnectionString(pgOptions));
        Assert.Equal("pg-meta", resolvedPgCsb.Host);
        Assert.Equal(5433, resolvedPgCsb.Port);
        Assert.Equal("sunlog_pg", resolvedPgCsb.Database);

        // True single-DB Apache Doris mode: same instance handles both metadata and events (zero SQLite!)
        var dorisOptions = new SunLogStorageOptions
        {
            Provider = "doris",
            Doris = new DorisStorageOptions
            {
                Host = "doris-direct",
                QueryPort = 9031,
                HttpPort = 18030,
                Database = "sunlog_doris",
                User = "doris_user",
                Password = "doris_password"
            }
        };
        var (dorisMeta, dorisEvents) = StorageFactory.Create(dorisOptions);
        Assert.Equal("doris", dorisMeta.ProviderName);
        Assert.Equal("doris", dorisEvents.ProviderName);
        Assert.True(ReferenceEquals(dorisMeta, dorisEvents));
        Assert.True(dorisMeta.SupportsBatchedStackUpsert);
        Assert.Equal("doris", StorageFactory.DescribeTopology(dorisMeta).Provider);
        var resolvedDorisCsb = new MySqlConnectionStringBuilder(StorageFactory.ResolveConnectionString(dorisOptions));
        Assert.Equal("doris-direct", resolvedDorisCsb.Server);
        Assert.Equal(9031u, resolvedDorisCsb.Port);
        Assert.Equal("sunlog_doris", resolvedDorisCsb.Database);
        Assert.Equal("doris_user", resolvedDorisCsb.UserID);

        // True single-DB ClickHouse mode: same instance handles both metadata and events (zero SQLite!)
        var (chSingleMeta, chSingleEvents) = StorageFactory.Create(new SunLogStorageOptions
        {
            Provider = "clickhouse",
            ClickHouse = new ClickHouseStorageOptions
            {
                Host = "ch-direct",
                Port = 8123,
                Database = "sunlog",
                User = "default",
                Password = ""
            }
        });
        Assert.Equal("clickhouse", chSingleMeta.ProviderName);
        Assert.Equal("clickhouse", chSingleEvents.ProviderName);
        Assert.True(ReferenceEquals(chSingleMeta, chSingleEvents));
        Assert.True(chSingleMeta.SupportsBatchedStackUpsert);
        Assert.Equal("clickhouse", StorageFactory.DescribeTopology(chSingleMeta).Provider);
    }

    [Fact]
    public async Task OlapBatchStackMerge_AggregatesDeduplicatesReopensSnoozed_AndStreamsOncePerTableToDoris()
    {
        var t0 = DateTimeOffset.Parse("2026-12-15T01:00:00Z", CultureInfo.InvariantCulture);
        var t1 = t0.AddSeconds(5);
        var t2 = t0.AddSeconds(10);
        var t3 = t0.AddHours(2);

        var existingSnoozed = new IssueStack
        {
            Id = "stk-snoozed",
            ProjectId = "p1",
            StackHash = "hash-old",
            Title = "Existing timeout",
            Culprit = "PayService.Charge",
            ServiceName = "pay-api",
            Environment = "prod",
            Status = IssueStatus.Ignored,
            SnoozeUntil = t0.AddHours(1),
            FirstSeenAt = t0.AddHours(-2),
            LastSeenAt = t0.AddHours(-1),
            TotalOccurrences = 5,
            AffectedUsers = 1,
            SampleEventId = "ev-prev"
        };

        var updates = new List<StackOccurrenceUpdate>
        {
            // Already claimed -> must be skipped (null result)
            new("p1", "hash-new", "NRE", "NullReferenceException", "Order.Run", "order-api", "prod", LogEventLevel.Error, t0, "ev-already", "u1"),
            // 3 occurrences of brand-new stack across 2 distinct users (+ 1 duplicate event ID)
            new("p1", "hash-new", "NRE", "NullReferenceException", "Order.Run", "order-api", "prod", LogEventLevel.Error, t0, "ev-1", "u1"),
            new("p1", "hash-new", "NRE", "NullReferenceException", "Order.Run", "order-api", "prod", LogEventLevel.Error, t1, "ev-1", "u1"), // in-batch dup
            new("p1", "hash-new", "NRE", "NullReferenceException", "Order.Run", "order-api", "prod", LogEventLevel.Error, t1, "ev-2", "u1"), // same user
            new("p1", "hash-new", "NRE", "NullReferenceException", "Order.Run", "order-api", "prod", LogEventLevel.Error, t2, "ev-3", "u2"), // 2nd distinct user
            // Snooze-expired existing stack with already-known user u-existing + new user u-new
            new("p1", "hash-old", "Existing timeout", "TimeoutException", "PayService.Charge", "pay-api", "prod", LogEventLevel.Error, t3, "ev-4", "u-existing"),
            new("p1", "hash-old", "Existing timeout", "TimeoutException", "PayService.Charge", "pay-api", "prod", LogEventLevel.Error, t3.AddSeconds(1), "ev-5", "u-new")
        };

        var merge = DapperOlapStore.ComputeStackBatchMerge(
            updates,
            alreadyClaimedEventIds: new HashSet<string>(StringComparer.Ordinal) { "ev-already" },
            existingStacks: new Dictionary<(string, string), IssueStack> { [("p1", "hash-old")] = existingSnoozed },
            existingStackUsers: new HashSet<(string, string)> { ("stk-snoozed", "u-existing") });

        // 7 inputs -> 2 skipped duplicates (index 0 & 2), 5 claimed events collapsed into only 2 stack rows!
        Assert.Equal(7, merge.Results.Count);
        Assert.Null(merge.Results[0]);
        Assert.NotNull(merge.Results[1]);
        Assert.True(merge.Results[1]!.IsNew);
        Assert.Null(merge.Results[2]);
        Assert.NotNull(merge.Results[3]);
        Assert.False(merge.Results[3]!.IsNew);
        Assert.NotNull(merge.Results[4]);
        Assert.False(merge.Results[4]!.IsNew);

        Assert.Equal(2, merge.StacksToWrite.Count);
        var newStack = merge.StacksToWrite.Single(s => s.StackHash == "hash-new");
        Assert.Equal(3, newStack.TotalOccurrences);
        Assert.Equal(2, newStack.AffectedUsers);
        Assert.Equal("ev-3", newStack.SampleEventId);

        var reopened = merge.StacksToWrite.Single(s => s.StackHash == "hash-old");
        Assert.Equal(IssueStatus.Open, reopened.Status);
        Assert.Null(reopened.SnoozeUntil);
        Assert.Equal(7, reopened.TotalOccurrences);
        Assert.Equal(2, reopened.AffectedUsers);

        Assert.Single(merge.NewActivities);
        Assert.Equal("snooze_expired", merge.NewActivities[0].ActivityType);
        Assert.Equal(5, merge.NewStackEvents.Count);
        Assert.Equal(3, merge.NewStackUsers.Count);

        // Verify Doris commits 1 Stream Load per touched table (4 tables total, stack_events written LAST)
        var handler = new FakeDorisBatchHandler();
        using var httpClient = new HttpClient(handler);
        var doris = new DorisEventStore(
            DorisEventStore.BuildConnectionString("doris-fe", 9030, "sunlog", "root", "secret"),
            DorisEventStore.BuildStreamLoadBaseUrl("doris-fe", 8030),
            "sunlog", "root", "secret", httpClient);

        await doris.PersistStackBatchMergeAsync(merge);

        Assert.Equal(4, handler.TableLoads.Count);
        Assert.Equal(["sunlog_issue_stacks", "sunlog_stack_users", "sunlog_issue_activities", "sunlog_stack_events"],
            handler.TableLoads.Select(x => x.Table).ToArray());
        // All 4 labels are unique per table
        Assert.Equal(4, handler.TableLoads.Select(x => x.Label).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task IngestionPipeline_UsesSingleBatchedStackCall_WhenMetadataStoreSupportsBatching()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sunlog-batch-stack-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            using var sqlite = new SqliteSunLogStorage($"Data Source={Path.Combine(tempDir, "test.db")};Pooling=False");
            await sqlite.InitializeAsync();
            await TestHarness.SeedProjectAsync(sqlite);
            var batchSpy = new BatchedStackSpyMetadataStore(sqlite);
            using var alertHttp = new HttpClient();
            using var pipeline = TestHarness.CreatePipeline(batchSpy, sqlite, Path.Combine(tempDir, "wal"), alertHttp);

            pipeline.EnqueueBatch(Enumerable.Range(0, 5).Select(i => new LogEvent
            {
                Id = $"batch-err-{i}",
                ProjectId = "proj-default",
                Level = LogEventLevel.Error,
                EventType = LogEventType.Error,
                ServiceName = "checkout-api",
                ExceptionType = "InvalidOperationException",
                Message = "Payment gateway unreachable",
                UserId = i < 3 ? "usr-1" : "usr-2"
            }));

            await pipeline.FlushNowAsync();

            Assert.Equal(1, batchSpy.BatchCallCount);
            Assert.Equal(5, batchSpy.TotalUpdatesPassedToBatch);
            Assert.Equal(0, batchSpy.SingleCallCount);

            var stacks = await sqlite.QueryStacksAsync(new StackQuery { ProjectId = "proj-default" });
            var stack = Assert.Single(stacks.Items);
            Assert.Equal(5, stack.TotalOccurrences);
            Assert.Equal(2, stack.AffectedUsers);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BindStorageOptions_ReadsPerDatabaseConfigurationSectionsWithoutConnectionStrings()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SunLog:Storage:Provider"] = "mysql",
                ["SunLog:Storage:Sqlite:Path"] = "/app/data/custom.db",
                ["SunLog:Storage:MySql:Host"] = "mysql.internal",
                ["SunLog:Storage:MySql:Port"] = "3306",
                ["SunLog:Storage:MySql:Database"] = "sunlog_meta",
                ["SunLog:Storage:MySql:User"] = "sunlog",
                ["SunLog:Storage:MySql:Password"] = "mysql_secret",
                ["SunLog:Storage:MySql:Ssl"] = "true",
                ["SunLog:Storage:Postgres:Host"] = "pg.internal",
                ["SunLog:Storage:Postgres:Port"] = "5432",
                ["SunLog:Storage:Postgres:Database"] = "sunlog_pg",
                ["SunLog:Storage:Postgres:User"] = "pg_user",
                ["SunLog:Storage:ClickHouse:Host"] = "ch.internal",
                ["SunLog:Storage:ClickHouse:Port"] = "8123",
                ["SunLog:Storage:ClickHouse:Database"] = "sunlog_ch",
                ["SunLog:Storage:ClickHouse:User"] = "default",
                ["SunLog:Storage:Doris:Host"] = "doris.internal",
                ["SunLog:Storage:Doris:QueryPort"] = "9030",
                ["SunLog:Storage:Doris:HttpPort"] = "18030",
                ["SunLog:Storage:Doris:Database"] = "sunlog_logs",
                ["SunLog:Storage:Doris:User"] = "root",
                ["SunLog:Storage:Doris:Password"] = ""
            })
            .Build();

        var opts = SunLogOptionsBinder.BindStorageOptions(config);
        Assert.Equal("mysql", opts.Provider);
        Assert.Equal("/app/data/custom.db", opts.Sqlite.Path);
        Assert.Equal("mysql.internal", opts.MySql.Host);
        Assert.Equal(3306, opts.MySql.Port);
        Assert.Equal("sunlog_meta", opts.MySql.Database);
        Assert.Equal("sunlog", opts.MySql.User);
        Assert.Equal("mysql_secret", opts.MySql.Password);
        Assert.True(opts.MySql.Ssl);
        Assert.Equal("pg.internal", opts.Postgres.Host);
        Assert.Equal("ch.internal", opts.ClickHouse.Host);
        Assert.Equal("doris.internal", opts.Doris.Host);
        Assert.Equal(9030, opts.Doris.QueryPort);
        Assert.Equal(18030, opts.Doris.HttpPort);
        Assert.Equal("sunlog_logs", opts.Doris.Database);
        Assert.Equal("root", opts.Doris.User);
        Assert.Equal("", opts.Doris.Password);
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

    private sealed class FakeDorisBatchHandler : HttpMessageHandler
    {
        public List<(string Table, string Label, int RowCount)> TableLoads { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var segments = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var table = segments[^2];
            var label = request.Headers.TryGetValues("label", out var lv) ? lv.First() : "";
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var count = doc.RootElement.GetArrayLength();
            TableLoads.Add((table, label, count));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"{{\"Status\":\"Success\",\"NumberTotalRows\":{count},\"NumberLoadedRows\":{count},\"NumberFilteredRows\":0}}",
                    Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class BatchedStackSpyMetadataStore(SunLog.Core.Storage.ISunLogMetadataStore inner) : DelegatingMetadataStore(inner)
    {
        public int BatchCallCount { get; private set; }
        public int SingleCallCount { get; private set; }
        public int TotalUpdatesPassedToBatch { get; private set; }

        public override bool SupportsBatchedStackUpsert => true;

        public override Task<StackUpsertResult?> UpsertStackOccurrenceAsync(StackOccurrenceUpdate update, CancellationToken ct = default)
        {
            SingleCallCount++;
            return base.UpsertStackOccurrenceAsync(update, ct);
        }

        public override async Task<List<StackUpsertResult?>> UpsertStackOccurrencesBatchAsync(
            IReadOnlyList<StackOccurrenceUpdate> updates,
            CancellationToken ct = default)
        {
            BatchCallCount++;
            TotalUpdatesPassedToBatch += updates.Count;
            var results = new List<StackUpsertResult?>(updates.Count);
            foreach (var update in updates)
                results.Add(await base.UpsertStackOccurrenceAsync(update, ct));
            return results;
        }
    }
}
