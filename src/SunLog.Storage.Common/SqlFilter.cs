using Dapper;

namespace SunLog.Storage.Common;

/// <summary>Predicate fragments come from the store. Values always travel as parameters.</summary>
public sealed class SqlFilter(bool clickHouse = false)
{
    private readonly List<string> _predicates = [];
    public DynamicParameters Parameters { get; } = new();
    public string Where => _predicates.Count == 0 ? "" : " WHERE " + string.Join(" AND ", _predicates);

    public void Add(string predicate) => _predicates.Add(predicate);

    public string Bind(string name, object value)
    {
        Parameters.Add(name, value);
        if (!clickHouse) return "@" + name;
        var type = value switch
        {
            int => "Int32",
            long => "Int64",
            double => "Float64",
            string => "String",
            _ => throw new ArgumentException($"Unsupported ClickHouse parameter type {value.GetType().Name}")
        };
        return $"{{{name}:{type}}}";
    }

    public void Equal(string column, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            Add($"{column} = {Bind(column, value)}");
    }

    public void In(string column, IEnumerable<string> values)
    {
        var names = values.Select((value, index) => Bind($"{column}{index}", value)).ToArray();
        Add(names.Length == 0 ? "1 = 0" : $"{column} IN ({string.Join(", ", names)})");
    }

    public void Projects(string? projectId, IReadOnlyCollection<string>? scope)
    {
        // When both are present they must intersect. An empty scope never means "all".
        Equal("project_id", projectId);
        if (scope is not null)
            In("project_id", scope.Distinct(StringComparer.OrdinalIgnoreCase));
    }
}
