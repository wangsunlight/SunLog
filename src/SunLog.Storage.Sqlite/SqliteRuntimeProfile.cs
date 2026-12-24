namespace SunLog.Storage.Sqlite;

internal sealed record SqliteRuntimeProfile(
    string Name,
    string? Vfs,
    bool DisableSharedCache,
    string JournalMode,
    string SynchronousMode,
    bool ResetWalBeforeOpen);
