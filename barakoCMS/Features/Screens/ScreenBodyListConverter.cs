using System.Text.Json;
using System.Text.Json.Serialization;

namespace barakoCMS.Features.Screens;

/// <summary>
/// Reads the <c>tiles</c> or <c>parameters</c> of a save body without ever failing the binding. Before dashboards the save
/// routes had neither member and skipped it whatever its JSON, so a list or form that carries one of any shape still saves.
/// A value that is not an array reads as one unreadable item, and an item that is not an object, or whose members do not
/// have their types, reads as null. A dashboard's shape check refuses a null item, and a list or form never reads them.
/// </summary>
/// <remarks>
/// Registered on the HTTP serializer only, so the config reader keeps its strict reading and its refusal by name.
/// </remarks>
internal sealed class ScreenBodyListConverter<T> : JsonConverter<List<T>>
    where T : class
{
    public override List<T>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var value = document.RootElement;
        if (value.ValueKind != JsonValueKind.Array)
        {
            return [null!];
        }

        return [.. value.EnumerateArray().Select(item => ItemOf(item, options))];
    }

    public override void Write(Utf8JsonWriter writer, List<T> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value)
        {
            JsonSerializer.Serialize(writer, item, options);
        }

        writer.WriteEndArray();
    }

    private static T ItemOf(JsonElement item, JsonSerializerOptions options)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null!;
        }

        try
        {
            return item.Deserialize<T>(options)!;
        }
        catch (JsonException)
        {
            return null!;
        }
    }
}
