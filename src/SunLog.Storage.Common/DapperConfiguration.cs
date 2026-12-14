using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using SunLog.Core.Models;
using SunLog.Core.Serialization;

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

        SqlMapper.AddTypeHandler(new TimestampHandler());
        SqlMapper.AddTypeHandler(new JsonHandler<List<StackFrameInfo>>());
        SqlMapper.AddTypeHandler(new JsonHandler<List<BreadcrumbInfo>>());
        SqlMapper.AddTypeHandler(new JsonHandler<HttpContextInfo>());
        SqlMapper.AddTypeHandler(new JsonHandler<Dictionary<string, string>>());
        SqlMapper.AddTypeHandler(new JsonHandler<Dictionary<string, object?>>());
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

    private sealed class TimestampHandler : SqlMapper.TypeHandler<DateTimeOffset>
    {
        public override DateTimeOffset Parse(object value) => value switch
        {
            DateTimeOffset dto => dto,
            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
            long ms => DateTimeOffset.FromUnixTimeMilliseconds(ms),
            string text => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
            _ => throw new DataException($"Unexpected timestamp type {value.GetType().Name}")
        };

        public override void SetValue(IDbDataParameter parameter, DateTimeOffset value)
            => parameter.Value = value.UtcDateTime;
    }

    private sealed class JsonHandler<T> : SqlMapper.TypeHandler<T> where T : class
    {
        public override T? Parse(object value)
        {
            var json = (string)value;
            return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<T>(json, SunLogJson.Default);
        }

        public override void SetValue(IDbDataParameter parameter, T? value)
        {
            parameter.DbType = DbType.String;
            parameter.Value = value is null ? DBNull.Value : JsonSerializer.Serialize(value, SunLogJson.Default);
        }
    }
}
