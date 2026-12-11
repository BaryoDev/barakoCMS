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
/// <para>Registered on the HTTP serializer only (<c>ScreenBodyListConverter.All</c>), so the config reader keeps its strict reading and its refusal by name.</para>
/// <para>
/// What it builds is bounded, since it runs before any permission check and a list or form reads none of it: at most one
/// item past the dashboard's limit, enough for the check to say there are too many, and an item only from an object of at
/// most <see cref="ScreenLimits.BodyItemBytes"/> bytes of JSON. Everything else is stepped over without building anything.
/// </para>
/// </remarks>
internal sealed class ScreenBodyListConverter<T>(int limit) : JsonConverter<List<T>>
    where T : class
{
    public override List<T>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return [null!];
        }

        var items = new List<T>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (items.Count > limit)
            {
                reader.Skip();
                continue;
            }

            items.Add(ItemOf(ref reader, options));
        }

        return items;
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

    private static T ItemOf(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        var item = reader;
        reader.Skip();
        if (item.TokenType != JsonTokenType.StartObject || reader.BytesConsumed - item.TokenStartIndex > ScreenLimits.BodyItemBytes)
        {
            return null!;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(ref item, options)!;
        }
        catch (JsonException)
        {
            return null!;
        }
    }
}

/// <summary>The converters the HTTP serializer reads a screen save body's tiles and parameters with.</summary>
internal static class ScreenBodyListConverter
{
    public static JsonConverter[] All =>
    [
        new ScreenBodyListConverter<ScreenTileBody>(ScreenLimits.TilesPerDashboard),
        new ScreenBodyListConverter<ScreenParameterBody>(ScreenLimits.ParametersPerDashboard),
    ];
}
