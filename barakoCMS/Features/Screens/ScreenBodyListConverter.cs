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
/// <para>
/// A request body is read as a stream, so the reader is never a final block and <c>Utf8JsonReader.Skip</c> throws on it.
/// The serializer hands a converter the whole value it reads, so <c>TrySkip</c> always finishes here. If it ever does not,
/// the read fails as bad JSON rather than reading the rest of the body from the wrong place.
/// </para>
/// </remarks>
internal sealed class ScreenBodyListConverter<T>(int limit) : JsonConverter<List<T>>
    where T : class
{
    public override List<T>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            StepOver(ref reader);
            return [null!];
        }

        var items = new List<T>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (items.Count > limit)
            {
                StepOver(ref reader);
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
        StepOver(ref reader);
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

    private static void StepOver(ref Utf8JsonReader reader)
    {
        if (!reader.TrySkip())
        {
            throw new JsonException("The body ended inside a tiles or parameters value.");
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
