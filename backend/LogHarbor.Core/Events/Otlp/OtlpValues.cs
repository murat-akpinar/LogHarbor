using System.Text.Json.Nodes;
using OpenTelemetry.Proto.Common.V1;

namespace LogHarbor.Core.Events.Otlp;

/// <summary>Converts OTLP AnyValue/KeyValue trees to JSON for the properties column.</summary>
public static class OtlpValues
{
    public static JsonNode? ToJsonNode(AnyValue? value) => value?.ValueCase switch
    {
        AnyValue.ValueOneofCase.StringValue => JsonValue.Create(value.StringValue),
        AnyValue.ValueOneofCase.BoolValue => JsonValue.Create(value.BoolValue),
        AnyValue.ValueOneofCase.IntValue => JsonValue.Create(value.IntValue),
        AnyValue.ValueOneofCase.DoubleValue => ToJsonNumber(value.DoubleValue),
        AnyValue.ValueOneofCase.BytesValue => JsonValue.Create(value.BytesValue.ToBase64()),
        AnyValue.ValueOneofCase.ArrayValue => ToJsonArray(value.ArrayValue),
        AnyValue.ValueOneofCase.KvlistValue => ToJsonObject(value.KvlistValue.Values),
        // None or null: an empty AnyValue carries no information
        _ => null,
    };

    // JSON has no NaN or infinity and the serializer throws on them, which lost the whole batch
    // over one gauge; the strings are the ones the protobuf JSON mapping uses
    private static JsonNode ToJsonNumber(double value) => value switch
    {
        double.NaN => JsonValue.Create("NaN"),
        double.PositiveInfinity => JsonValue.Create("Infinity"),
        double.NegativeInfinity => JsonValue.Create("-Infinity"),
        _ => JsonValue.Create(value),
    };

    public static JsonObject ToJsonObject(IEnumerable<KeyValue> values)
    {
        var result = new JsonObject();
        foreach (var item in values)
        {
            // indexer, not Add: OTLP does not forbid duplicate keys, last one wins
            result[item.Key] = ToJsonNode(item.Value);
        }
        return result;
    }

    private static JsonArray ToJsonArray(ArrayValue array)
    {
        var result = new JsonArray();
        foreach (var item in array.Values)
        {
            result.Add(ToJsonNode(item));
        }
        return result;
    }
}
