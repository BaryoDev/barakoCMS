using barakoCMS.Models;

namespace PhSchool.Module.ContentTypes;

/// <summary>Short builders, so a type definition reads as a list of its fields.</summary>
internal static class FieldShapes
{
    public const string DayPattern = "^[0-9]{4}-[0-9]{2}-[0-9]{2}$";

    public static FieldDefinition Text(string name, int maxLength = 200, string? pattern = null)
    {
        var field = Of(name, "string");
        field.ValidationRules["maxLength"] = maxLength;
        if (pattern is not null)
        {
            field.ValidationRules["pattern"] = pattern;
        }

        return field;
    }

    public static FieldDefinition Whole(string name, int min, int max)
    {
        var field = Of(name, "int");
        field.ValidationRules["min"] = min;
        field.ValidationRules["max"] = max;
        return field;
    }

    public static FieldDefinition Number(string name, decimal min)
    {
        var field = Of(name, "decimal");
        field.ValidationRules["min"] = min;
        return field;
    }

    public static FieldDefinition Number(string name, decimal min, decimal max)
    {
        var field = Number(name, min);
        field.ValidationRules["max"] = max;
        return field;
    }

    public static FieldDefinition Pesos(string name, decimal min)
    {
        var field = Of(name, "money");
        field.Currency = "PHP";
        field.Scale = 2;
        field.ValidationRules["min"] = min;
        return field;
    }

    public static FieldDefinition Date(string name) => Of(name, "date");

    public static FieldDefinition UserId(string name) => Of(name, "uuid");

    public static FieldDefinition Reference(string name, string type)
    {
        var field = Of(name, "reference");
        field.ReferenceType = type;
        return field;
    }

    public static FieldDefinition YesNo(string name) => Of(name, "bool");

    public static FieldDefinition Choice(string name, params IEnumerable<string> values)
    {
        var field = Of(name, "choice");
        field.Options = [.. values.Select(v => new FieldOption { Value = v, Label = $"{char.ToUpperInvariant(v[0])}{v[1..].Replace('-', ' ')}" })];
        return field;
    }

    public static FieldDefinition Required(this FieldDefinition field)
    {
        field.IsRequired = true;
        return field;
    }

    /// <summary>Only these roles see the value. For everyone else the field is left out.</summary>
    public static FieldDefinition OnlyFor(this FieldDefinition field, params SeededRole[] roles)
    {
        field.Sensitivity = SensitivityLevel.Sensitive;
        field.Mask = FieldMask.Remove;
        field.VisibleToRoles = [.. roles.Select(r => r.Id.ToString())];
        return field;
    }

    public static UniquenessRule OneEach(string name, params string[] fields) => new() { Name = name, Fields = [.. fields] };

    private static FieldDefinition Of(string name, string type) => new() { Name = name, DisplayName = Spaced(name), Type = type };

    private static string Spaced(string name) =>
        string.Concat(name.Select((c, i) => i > 0 && char.IsUpper(c) ? $" {char.ToLowerInvariant(c)}" : c.ToString()));
}
