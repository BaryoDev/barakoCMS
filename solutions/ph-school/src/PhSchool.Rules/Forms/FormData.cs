using System.Globalization;

namespace PhSchool.Rules.Forms;

/// <summary>What a form is filled with: a plain tree of objects, lists and values.</summary>
public abstract record FormData
{
    private protected FormData()
    {
    }

    public static FormData Blank { get; } = new FormBlank();

    public static FormData Text(string? value) => string.IsNullOrEmpty(value) ? Blank : new FormText(value);

    public static FormData Number(decimal? value) => value is decimal number ? new FormNumber(number) : Blank;

    public static FormData Date(DateOnly? value) => value is DateOnly date ? new FormDate(date) : Blank;

    public static FormList List(IEnumerable<FormData> items) => new([.. items]);

    public static FormObject Object(params (string Name, FormData Value)[] fields) =>
        new(fields.ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal));

    /// <summary>
    /// Follows a dotted path such as <c>school.name</c> or <c>days.0.mark</c>. Null means the path does
    /// not exist, which is a mistake in a layout and not the same as a value that is blank. An item past the
    /// end of a list is blank, because a form has more rows than most lists fill.
    /// </summary>
    public FormData? Find(string path)
    {
        FormData? here = this;
        foreach (string step in path.Split('.'))
        {
            here = here switch
            {
                FormObject o => o.Fields.GetValueOrDefault(step),
                FormList list when int.TryParse(step, NumberStyles.None, CultureInfo.InvariantCulture, out int index) =>
                    index < list.Items.Count ? list.Items[index] : Blank,
                FormBlank => here,
                _ => null,
            };
        }

        return here;
    }
}

public sealed record FormObject(IReadOnlyDictionary<string, FormData> Fields) : FormData;

public sealed record FormList(IReadOnlyList<FormData> Items) : FormData;

public sealed record FormText(string Value) : FormData;

public sealed record FormNumber(decimal Value) : FormData;

public sealed record FormDate(DateOnly Value) : FormData;

public sealed record FormBlank : FormData;
