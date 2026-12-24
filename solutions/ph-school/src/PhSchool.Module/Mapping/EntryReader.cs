using System.Globalization;
using barakoCMS.Models;
using PhSchool.Rules;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Mapping;

/// <summary>Reads one entry's fields as typed values. A value it cannot read is an error, never a default.</summary>
public sealed class EntryReader
{
    private readonly IReadOnlyDictionary<string, object> _data;

    public EntryReader(Content entry, string expectedType)
        : this(entry.Id, entry.ContentType, entry.Data)
    {
        if (entry.ContentType != expectedType)
        {
            throw Unreadable("ContentType", $"is not '{expectedType}'");
        }
    }

    public EntryReader(Guid entryId, string contentType, IReadOnlyDictionary<string, object> data)
    {
        EntryId = entryId;
        ContentType = contentType;
        _data = data;
    }

    public Guid EntryId { get; }

    public string ContentType { get; }

    public string RequiredText(string field) => Text(field) ?? throw Missing(field);

    /// <summary>Null when the field is absent, null or blank.</summary>
    public string? Text(string field) => Value(field) switch
    {
        null => null,
        string s when string.IsNullOrWhiteSpace(s) => null,
        string s => s,
        _ => throw Unreadable(field, "is not text"),
    };

    public int RequiredInt(string field) => Int(field) ?? throw Missing(field);

    public int? Int(string field) => Value(field) switch
    {
        null => null,
        long n when n is >= int.MinValue and <= int.MaxValue => (int)n,
        int n => n,
        _ => throw Unreadable(field, "is not a whole number"),
    };

    public decimal RequiredDecimal(string field) => Decimal(field) ?? throw Missing(field);

    /// <summary>A double is refused: the value has already lost digits.</summary>
    public decimal? Decimal(string field) => Value(field) switch
    {
        null => null,
        decimal d => d,
        long n => n,
        int n => n,
        _ => throw Unreadable(field, "is not an exact number"),
    };

    public Centavos RequiredPesos(string field) => Pesos(field) ?? throw Missing(field);

    public Centavos? Pesos(string field)
    {
        if (Decimal(field) is not { } pesos)
        {
            return null;
        }

        try
        {
            return Centavos.FromPesos(pesos);
        }
        catch (Exception e) when (e is ArgumentException or OverflowException)
        {
            throw Unreadable(field, "is not an amount in pesos and centavos");
        }
    }

    public DateOnly RequiredDate(string field) => Date(field) ?? throw Missing(field);

    public DateOnly? Date(string field) => Text(field) switch
    {
        null => null,
        { } s when TryDate(s, out var date) => date,
        _ => throw Unreadable(field, "is not a date written yyyy-MM-dd"),
    };

    public Guid RequiredReference(string field) => Reference(field) ?? throw Missing(field);

    public Guid? Reference(string field) => Text(field) switch
    {
        null => null,
        { } s when Guid.TryParse(s, out var id) && id != Guid.Empty => id,
        _ => throw Unreadable(field, "is not an entry id"),
    };

    public GradeLevel RequiredGradeLevel(string field)
    {
        var level = RequiredInt(field);
        return level is >= 0 and <= 12 ? new GradeLevel(level) : throw Unreadable(field, "is not a grade level from 0 to 12");
    }

    public T RequiredChoice<T>(string field, IReadOnlyDictionary<string, T> choices)
        where T : struct => Choice(field, choices) ?? throw Missing(field);

    public T? Choice<T>(string field, IReadOnlyDictionary<string, T> choices)
        where T : struct => Text(field) switch
        {
            null => null,
            { } s when choices.TryGetValue(s, out var choice) => choice,
            _ => throw Unreadable(field, $"is none of {string.Join(", ", choices.Keys)}"),
        };

    public bool RequiredYesNo(string field) => YesNo(field) ?? throw Missing(field);

    public bool? YesNo(string field) => Value(field) switch
    {
        null => null,
        bool b => b,
        _ => throw Unreadable(field, "is not true or false"),
    };

    /// <summary>Whether both hold the same value. Numbers compare by value and text ignores case, as ids do.</summary>
    internal bool SameAs(EntryReader other, string field) => string.Equals(Written(field), other.Written(field), StringComparison.OrdinalIgnoreCase);

    public EntryValueException Unreadable(string field, string problem) => new(EntryId, ContentType, field, problem);

    internal static bool TryDate(string text, out DateOnly date) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private EntryValueException Missing(string field) => Unreadable(field, "is missing");

    private string Written(string field) => Convert.ToString(Value(field), CultureInfo.InvariantCulture) ?? string.Empty;

    private object? Value(string field)
    {
        var held = _data.Where(p => string.Equals(p.Key, field, StringComparison.OrdinalIgnoreCase)).ToList();
        return held.Count > 1 ? throw Unreadable(field, "is stored under two spellings") : held.FirstOrDefault().Value;
    }
}
