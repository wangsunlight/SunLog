using Microsoft.Data.Sqlite;
using SunLog.Core.Models;
using SunLog.Storage.Sqlite;
using Xunit;

namespace SunLog.Tests;

public sealed class SqliteCompatibilityFallbackTests
{
    [Fact]
    public async Task Initialize_FallsBackToDelete_WhenWalFailsDuringSchemaExecution()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sunlog-fallback-del-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteSunLogStorage($"Data Source={path};Cache=Shared;Pooling=False");
            store.BeforeSchemaApplyForTest = profile =>
            {
                if (profile.Name == "wal")
                    throw new SqliteException("SQLite Error 10: 'disk I/O error'.", 10, 5386); // SQLITE_IOERR_SHMMAP
            };

            await store.InitializeAsync();

            Assert.Equal("delete", store.ActiveProfileName);
            Assert.Equal("DELETE", store.ActiveJournalMode);
            Assert.Null(store.ActiveVfs);
            Assert.NotNull(store.FallbackReason);
            Assert.Contains("5386", store.FallbackReason);

            // Verify real writes + FTS5 search work under the fallback profile
            await store.WriteBatchAsync([new LogEvent { Id = "ev-1", ProjectId = "proj-default", Message = "bind mount works" }]);
            var page = await store.QueryEventsAsync(new EventQuery { Search = "mount" });
            Assert.Equal("ev-1", Assert.Single(page.Items).Id);

            // Re-initializing the same store stays on the resolved fallback profile and preserves diagnostics
            await store.InitializeAsync();
            Assert.Equal("delete", store.ActiveProfileName);
            Assert.NotNull(store.FallbackReason);
        }
        finally
        {
            CleanupSqliteFiles(path);
        }
    }

    [Fact]
    public async Task Initialize_FallsBackToTruncate_WhenWalAndDeleteBothFail()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sunlog-fallback-trunc-{Guid.NewGuid():N}.db");
        try
        {
            using var store = new SqliteSunLogStorage($"Data Source={path};Cache=Shared;Pooling=False");
            store.BeforeSchemaApplyForTest = profile =>
            {
                if (profile.Name == "wal")
                    throw new SqliteException("SQLite Error 10: 'disk I/O error'.", 10, 5386);
                if (profile.Name == "delete")
                    throw new SqliteException("SQLite Error 10: 'disk I/O error'.", 10, 2570); // SQLITE_IOERR_DELETE
            };

            await store.InitializeAsync();

            Assert.Equal("truncate", store.ActiveProfileName);
            Assert.Equal("TRUNCATE", store.ActiveJournalMode);
            Assert.NotNull(store.FallbackReason);

            await store.SetSettingAsync("probe", "ok");
            Assert.Equal("ok", await store.GetSettingAsync("probe"));
        }
        finally
        {
            CleanupSqliteFiles(path);
        }
    }

    [Fact]
    public async Task Initialize_TransitionsExistingWalDatabaseBackToDeleteWithoutDataLoss()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sunlog-wal-to-del-{Guid.NewGuid():N}.db");
        try
        {
            // First create and populate a real WAL-mode database on disk
            using (var walStore = new SqliteSunLogStorage($"Data Source={path};Pooling=False"))
            {
                await walStore.InitializeAsync();
                Assert.Equal("WAL", walStore.ActiveJournalMode);
                await walStore.UpsertProjectAsync(new ProjectInfo
                {
                    Id = "proj-keep",
                    Name = "Preserved Project",
                    Slug = "preserved",
                    ApiKey = "sl_preserved_key"
                });
                await walStore.WriteBatchAsync([new LogEvent { Id = "ev-keep", ProjectId = "proj-keep", Message = "must survive fallback" }]);
            }

            // Reopen the existing WAL DB simulating a mount where WAL -shm mmap is rejected
            using var fallbackStore = new SqliteSunLogStorage($"Data Source={path};Cache=Shared;Pooling=False");
            fallbackStore.BeforeSchemaApplyForTest = profile =>
            {
                if (profile.Name == "wal")
                    throw new SqliteException("SQLite Error 10: 'disk I/O error'.", 10, 5386);
            };

            await fallbackStore.InitializeAsync();

            Assert.Equal("delete", fallbackStore.ActiveProfileName);
            Assert.Equal("DELETE", fallbackStore.ActiveJournalMode);
            Assert.NotNull(await fallbackStore.GetProjectByIdAsync("proj-keep"));
            Assert.Equal("must survive fallback", (await fallbackStore.GetEventAsync("ev-keep"))?.Message);
        }
        finally
        {
            CleanupSqliteFiles(path);
        }
    }

    [Fact]
    public async Task Initialize_DoesNotSwallowNonCompatibilitySqliteErrors()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sunlog-readonly-{Guid.NewGuid():N}.db");
        var attempts = new List<string>();
        try
        {
            using var store = new SqliteSunLogStorage($"Data Source={path};Pooling=False");
            store.BeforeSchemaApplyForTest = profile =>
            {
                attempts.Add(profile.Name);
                throw new SqliteException("SQLite Error 8: 'attempt to write a readonly database'.", 8, 8);
            };

            var ex = await Assert.ThrowsAsync<SqliteException>(() => store.InitializeAsync());
            Assert.Equal(8, ex.SqliteErrorCode);
            Assert.Equal(["wal"], attempts);
        }
        finally
        {
            CleanupSqliteFiles(path);
        }
    }

    [Fact]
    public void BuildInitializationProfiles_IncludesUnixDotfileLadderOnLinux_AndRespectsExplicitVfs()
    {
        var linuxProfiles = SqliteSunLogStorage.BuildInitializationProfiles(isInMemory: false, isWindows: false, hasExplicitVfs: false);
        Assert.Equal(
            ["wal", "delete", "truncate", "unix-dotfile/delete", "unix-dotfile/truncate", "unix-dotfile/memory"],
            linuxProfiles.Select(p => p.Name));

        var explicitVfsProfiles = SqliteSunLogStorage.BuildInitializationProfiles(isInMemory: false, isWindows: false, hasExplicitVfs: true);
        Assert.DoesNotContain(explicitVfsProfiles, p => p.Vfs is not null);
        Assert.Equal(["wal", "delete", "truncate", "memory/nosync"], explicitVfsProfiles.Select(p => p.Name));

        var walProfile = linuxProfiles.Single(p => p.Name == "wal");
        var builtWal = new SqliteConnectionStringBuilder(
            SqliteSunLogStorage.BuildConnectionString(
                "Data Source=/app/data/sunlog.db;Cache=Shared",
                walProfile,
                isInMemory: false));
        Assert.Equal(SqliteCacheMode.Default, builtWal.Cache);
        Assert.True(string.IsNullOrEmpty(builtWal.Vfs));

        var dotfileProfile = linuxProfiles.Single(p => p.Name == "unix-dotfile/delete");
        var built = new SqliteConnectionStringBuilder(
            SqliteSunLogStorage.BuildConnectionString(
                "Data Source=/app/data/sunlog.db;Cache=Shared",
                dotfileProfile,
                isInMemory: false));
        Assert.Equal("unix-dotfile", built.Vfs);
        Assert.Equal(SqliteCacheMode.Default, built.Cache);
        Assert.Equal("/app/data/sunlog.db", built.DataSource);
    }

    [Fact]
    public async Task Initialize_InMemoryDatabaseWithSharedCache_PreservesSharedCache()
    {
        var connStr = $"Data Source=sunlog-mem-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        using var anchor = new SqliteConnection(connStr);
        await anchor.OpenAsync();

        using var store = new SqliteSunLogStorage(connStr);
        await store.InitializeAsync();

        Assert.Equal("memory", store.ActiveProfileName);
        Assert.Null(store.FallbackReason);
        Assert.Contains(await store.GetProjectsAsync(), p => p.Id == "proj-default");
    }

    private static void CleanupSqliteFiles(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            try
            {
                if (File.Exists(path + suffix))
                    File.Delete(path + suffix);
            }
            catch
            {
                // Best effort test temp cleanup
            }
        }
    }
}
