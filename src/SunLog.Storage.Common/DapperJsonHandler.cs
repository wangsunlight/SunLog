using System.Data;
using System.Text.Json;
using Dapper;
using SunLog.Core.Serialization;

namespace SunLog.Storage.Common;

internal sealed class DapperJsonHandler<T> : SqlMapper.TypeHandler<T> where T : class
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
