using System.Globalization;
using System.Text.Json;

namespace PhSchool.GradeRunner;

/// <summary>
/// Reads one JSON object. A field nobody asked for is refused, so a misspelled name is not silently ignored.
/// </summary>
internal sealed class CaseInput
{
    private readonly Dictionary<string, JsonElement> _fields = new(StringComparer.Ordinal);
    private readonly HashSet<string> _known = new(StringComparer.Ordinal);
    private readonly string _where;

    public CaseInput(JsonElement element, string where)
    {
        _where = where;
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new InputException($"{where} must be an object.");
        }

        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (!_fields.TryAdd(property.Name, property.Value))
            {
                throw new InputException($"{where} has '{property.Name}' twice.");
            }
        }
    }

    public bool Has(string name) => Find(name) is { ValueKind: not JsonValueKind.Null };

    public bool IsText(string name) => Find(name) is { ValueKind: JsonValueKind.String };

    public string Text(string name) => TextOrNull(name) ?? throw Missing(name);

    public string? TextOrNull(string name) => Find(name) switch
    {
        null or { ValueKind: JsonValueKind.Null } => null,
        { ValueKind: JsonValueKind.String } text => text.GetString(),
        _ => throw Wrong(name, "text"),
    };

    public decimal Number(string name) => NumberOrNull(name) ?? throw Missing(name);

    public decimal? NumberOrNull(string name) => Find(name) is JsonElement value ? NumberIn(value, name) : null;

    public int Whole(string name) => WholeOrNull(name) ?? throw Missing(name);

    public int? WholeOrNull(string name) => NumberOrNull(name) switch
    {
        null => null,
        decimal value when decimal.Truncate(value) == value && Math.Abs(value) <= 1_000_000 => (int)value,
        _ => throw Wrong(name, "a whole number"),
    };

    public bool? FlagOrNull(string name) => Find(name) switch
    {
        null or { ValueKind: JsonValueKind.Null } => null,
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        _ => throw Wrong(name, "true or false"),
    };

    public DateOnly? DateOrNull(string name) => TextOrNull(name) switch
    {
        null => null,
        string text when DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date) => date,
        _ => throw Wrong(name, "a date written yyyy-MM-dd"),
    };

    public TValue? ChoiceOrNull<TValue>(string name)
        where TValue : struct, Enum
    {
        if (TextOrNull(name) is not string text)
        {
            return null;
        }

        foreach (TValue value in Enum.GetValues<TValue>())
        {
            if (string.Equals(value.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        throw Wrong(name, "one of " + string.Join(", ", Enum.GetNames<TValue>().Select(Output.Camel)));
    }

    public CaseInput? ObjectOrNull(string name) => Has(name) ? new CaseInput(Find(name)!.Value, $"{_where}.{name}") : null;

    /// <summary>A number or a null for each item.</summary>
    public IReadOnlyList<decimal?> Numbers(string name) => [.. Items(name).Select(item => NumberIn(item, name))];

    public IReadOnlyList<string> Texts(string name) =>
    [
        .. Items(name).Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : throw Wrong(name, "a list of texts")),
    ];

    public IReadOnlyList<CaseInput> Objects(string name) =>
        [.. Items(name).Select((item, i) => new CaseInput(item, $"{_where}.{name}[{i}]"))];

    /// <summary>Called when everything was read.</summary>
    public void RefuseTheRest()
    {
        List<string> unknown = [.. _fields.Keys.Where(name => !_known.Contains(name))];
        if (unknown.Count > 0)
        {
            throw new InputException(
                $"{_where} has a field that does not belong here: {string.Join(", ", unknown)}. It may have: {string.Join(", ", _known.Order())}.");
        }
    }

    public InputException Missing(string name) => new($"{_where} needs '{name}'.");

    private InputException Wrong(string name, string expected) => new($"{_where}.{name} must be {expected}.");

    private JsonElement? Find(string name)
    {
        _known.Add(name);
        return _fields.TryGetValue(name, out JsonElement value) ? value : null;
    }

    private decimal? NumberIn(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.Number when value.TryGetDecimal(out decimal number) => number,
        _ => throw Wrong(name, "a number"),
    };

    private IReadOnlyList<JsonElement> Items(string name) => Find(name) switch
    {
        null or { ValueKind: JsonValueKind.Null } => throw Missing(name),
        { ValueKind: JsonValueKind.Array } list => [.. list.EnumerateArray()],
        _ => throw Wrong(name, "a list"),
    };
}
