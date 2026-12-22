using System.Text.Json;
using System.Text.Json.Serialization;

namespace OwlAgents.Mcp.Infrastructure;

/// <summary>
/// SQL DATETIME2 values arrive through the HTTP API as DateTimeKind.Unspecified even though Owl
/// stores UTC. JSON Schema date-time requires an explicit offset, so MCP structured output always
/// emits those values as UTC with the trailing Z.
/// </summary>
internal sealed class UtcDateTimeJsonConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.GetDateTime();

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
        writer.WriteStringValue(utc);
    }
}
