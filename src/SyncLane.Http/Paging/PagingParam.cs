using System.Buffers;
using System.Text.Json;

namespace SyncLane.Http;

/// <summary>
/// Where a paging value goes in the request: a query parameter, or a place in the JSON body when its name is a path such
/// as <c>$.page.after</c>. A path is written as it is for the answer, and no query parameter starts with <c>$.</c>.
/// </summary>
internal sealed record PagingParam(string Name, RecordPath? Place)
{
    public static bool IsInBody(string? name) => name?.StartsWith("$.", StringComparison.Ordinal) == true;

    /// <summary>Adds a number: as text to the query, as a JSON number to the body.</summary>
    public PageRequest With(PageRequest page, string number) => Place is { } place
        ? page with { Body = new BodyValue(place, number) }
        : page with { Query = [.. page.Query, new(Name, number)] };
}

/// <summary>A value to write at a place in the body, as JSON text.</summary>
internal readonly record struct BodyValue(RecordPath Place, string Json)
{
    /// <summary>The body with the value in it, for a value that is the same on every page.</summary>
    public JsonElement In(JsonElement body)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            BodyWriter.Write(writer, body, value: this);

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}

/// <summary>Writes a recipe's body, with its placeholders filled in and a paging value put in its place.</summary>
internal static class BodyWriter
{
    /// <param name="writer">Where the body goes.</param>
    /// <param name="element">The body, or the part of it to write.</param>
    /// <param name="text">What to write for a string, or <c>null</c> to leave every string as it is.</param>
    /// <param name="value">The value to put in, or <c>null</c> when none lies within <paramref name="element"/>.</param>
    /// <param name="depth">How many names of the value's place lead to <paramref name="element"/>.</param>
    public static void Write(Utf8JsonWriter writer, JsonElement element, Func<string, string>? text = null, BodyValue? value = null, int depth = 0)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                WriteObject(writer, element, text, value, depth);
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    Write(writer, item, text);

                writer.WriteEndArray();
                break;

            case JsonValueKind.String when text is not null:
                writer.WriteStringValue(text(element.GetString()!));
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteObject(Utf8JsonWriter writer, JsonElement element, Func<string, string>? text, BodyValue? value, int depth)
    {
        var written = value is null;
        writer.WriteStartObject();
        foreach (var property in element.EnumerateObject())
        {
            writer.WritePropertyName(property.Name);
            if (value is not { } put || !property.NameEquals(put.Place.Names[depth]))
            {
                Write(writer, property.Value, text);
                continue;
            }

            written = true;
            if (depth + 1 < put.Place.Names.Count && property.Value.ValueKind == JsonValueKind.Object)
                Write(writer, property.Value, text, value, depth + 1);
            else
                WriteRest(writer, put, depth + 1);
        }

        if (!written)
        {
            writer.WritePropertyName(value!.Value.Place.Names[depth]);
            WriteRest(writer, value.Value, depth + 1);
        }

        writer.WriteEndObject();
    }

    /// <summary>The value, inside the objects its place names and the body does not have.</summary>
    private static void WriteRest(Utf8JsonWriter writer, BodyValue value, int depth)
    {
        for (var at = depth; at < value.Place.Names.Count; at++)
        {
            writer.WriteStartObject();
            writer.WritePropertyName(value.Place.Names[at]);
        }

        writer.WriteRawValue(value.Json);
        for (var at = depth; at < value.Place.Names.Count; at++)
            writer.WriteEndObject();
    }
}
