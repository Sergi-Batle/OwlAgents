using System.Data.Common;

namespace OwlAgents.Database.Infrastructure;

public static class AgentDbHelpers
{
    public static async Task<List<string>> ReadNamesAsync(AgentDbCommand command, CancellationToken ct)
    {
        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetString(0));
        return result;
    }
    public static string Str(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? "" : reader.GetString(ordinal);
    public static string? NullStr(DbDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    public static object DbValue(string? value) => string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();
    public static (string Clause, Dictionary<string, string> Params) BuildInClause(List<string> values, string prefix)
    {
        var parameters = values.Select((value,index) => (Name: prefix+index,Value:value)).ToDictionary(x=>x.Name,x=>x.Value);
        return (string.Join(", ",parameters.Keys.Select(name=>"@"+name)),parameters);
    }
}
