using Dapper;
using SunLog.Core.Models;

namespace SunLog.Storage.Common;

internal static class DapperConfiguration
{
    // CLR initialization runs once even when the event and metadata stores start concurrently.
    static DapperConfiguration()
    {
        Map<ProjectInfo>();
        Map<UserAccount>();
        Map<UserMcpToken>();
        Map<IssueStack>();
        Map<IssueActivity>();
        Map<SavedLogView>();
        Map<AuditLogRecord>();
        Map<AlertRule>();
        Map<AlertDeliveryRecord>();
        Map<LogEvent>();

        SqlMapper.AddTypeHandler(new DapperTimestampHandler());
        SqlMapper.AddTypeHandler(new DapperJsonHandler<List<StackFrameInfo>>());
        SqlMapper.AddTypeHandler(new DapperJsonHandler<List<BreadcrumbInfo>>());
        SqlMapper.AddTypeHandler(new DapperJsonHandler<HttpContextInfo>());
        SqlMapper.AddTypeHandler(new DapperJsonHandler<Dictionary<string, string>>());
        SqlMapper.AddTypeHandler(new DapperJsonHandler<Dictionary<string, object?>>());
    }

    internal static void Initialize() { }

    // Scope snake_case matching to SunLog models. Keep the schema independent
    // of property casing, including providers which fold SQL aliases to lowercase.
    private static void Map<T>()
    {
        var properties = typeof(T).GetProperties().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        if (typeof(T) == typeof(LogEvent))
        {
            properties["EventTime"] = properties[nameof(LogEvent.Timestamp)];
            properties["ReleaseName"] = properties[nameof(LogEvent.Release)];
        }
        SqlMapper.SetTypeMap(typeof(T), new CustomPropertyTypeMap(typeof(T),
            (_, column) => properties.GetValueOrDefault(column.Replace("_", ""))!));
    }
}
