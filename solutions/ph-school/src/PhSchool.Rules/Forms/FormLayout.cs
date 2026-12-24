#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhSchool.Rules.Forms;

/// <summary>
/// A school form described as data. A sheet describes one page. When a list is longer than one page
/// holds, the page is drawn again below with a page break between.
/// </summary>
/// <param name="ComparedWithOfficialBlank">
/// Stays false until a person has compared the drawn form with the official blank and settled every difference.
/// </param>
/// <param name="Open">What nobody has confirmed about this layout, in words for the person who uses it.</param>
public sealed record FormLayout(
    string Id,
    string Title,
    RuleSource Source,
    IReadOnlyList<SheetLayout> Sheets,
    IReadOnlyDictionary<string, CellStyle>? Styles = null,
    bool ComparedWithOfficialBlank = false,
    IReadOnlyList<string>? Open = null)
{
    public IReadOnlyDictionary<string, CellStyle> Styles { get; init; } =
        Styles ?? new Dictionary<string, CellStyle>();

    public IReadOnlyList<string> Open { get; init; } = Open ?? [];

    /// <summary>Reads and checks a layout. A property name the engine does not know is refused.</summary>
    public static FormLayout Parse(string json)
    {
        FormLayout layout;
        try
        {
            layout = JsonSerializer.Deserialize(json, FormLayoutJson.Default.FormLayout)
                ?? throw new FormLayoutException(["The layout is empty."]);
        }
        catch (JsonException error)
        {
            throw new FormLayoutException([error.Message]);
        }

        layout.ThrowIfInvalid();
        return layout;
    }

    public string ToJson() => JsonSerializer.Serialize(this, FormLayoutJson.Default.FormLayout);

    /// <summary>Every mistake in the layout itself, or an empty list.</summary>
    public IReadOnlyList<string> Check() => new FormLayoutCheck(this).Run();

    internal void ThrowIfInvalid()
    {
        IReadOnlyList<string> problems = Check();
        if (problems.Count > 0)
        {
            throw new FormLayoutException(problems);
        }
    }
}

/// <param name="PageRows">Rows in one page. Left out, it is the last row the page uses.</param>
/// <param name="Merges">Ranges outside a block. A block carries its own.</param>
/// <param name="StyledRanges">Styles laid under the cells, for example the grid of a table.</param>
public sealed record SheetLayout(
    string Name,
    PageSetup Page,
    IReadOnlyList<ColumnLayout>? Columns = null,
    IReadOnlyList<RowLayout>? Rows = null,
    IReadOnlyList<CellLayout>? Cells = null,
    IReadOnlyList<string>? Merges = null,
    IReadOnlyList<StyledRange>? StyledRanges = null,
    IReadOnlyList<BlockLayout>? Blocks = null,
    int? PageRows = null,
    double? DefaultRowHeight = null)
{
    public IReadOnlyList<ColumnLayout> Columns { get; init; } = Columns ?? [];

    public IReadOnlyList<RowLayout> Rows { get; init; } = Rows ?? [];

    public IReadOnlyList<CellLayout> Cells { get; init; } = Cells ?? [];

    public IReadOnlyList<string> Merges { get; init; } = Merges ?? [];

    public IReadOnlyList<StyledRange> StyledRanges { get; init; } = StyledRanges ?? [];

    public IReadOnlyList<BlockLayout> Blocks { get; init; } = Blocks ?? [];
}

/// <param name="Columns">One column (<c>B</c>) or several (<c>D:AH</c>).</param>
public sealed record ColumnLayout(string Columns, double Width);

/// <param name="On">A row left off a page is taken out, and the rows below move up.</param>
public sealed record RowLayout(int Row, double? Height = null, PagePart On = PagePart.Every);

public sealed record StyledRange(string Range, string Style);

/// <summary>
/// One cell, with at most one of <c>Text</c>, <c>Bind</c>, <c>Template</c> and <c>Total</c>.
/// </summary>
/// <param name="Bind">
/// A path in the data. In a block it starts at the item, or at the whole data when it begins with <c>/</c>.
/// <c>#index</c> is the running number of the item, <c>#page</c> and <c>#pages</c> count the pages.
/// </param>
/// <param name="Template">Text with paths in braces: <c>Page {#page} of {#pages}</c>. A doubled brace is a brace.</param>
/// <param name="Style">Style names separated by spaces. A later one wins.</param>
/// <param name="DateFormat">How a date is written, <c>yyyy-MM-dd</c> when left out. A date becomes text.</param>
/// <param name="Fits">How many characters show when the form is printed. A longer value is written and reported.</param>
/// <param name="Printed">
/// The text an official blank already has in the cell, with gaps to fill in. The template then says the same words
/// with values in the gaps, and the printed text stays when there is no value at all.
/// </param>
/// <param name="Replaces">
/// What an official blank prints where the value goes, such as the word NAME, or <c>#index</c> for the number of
/// the row. The value takes its place, and it stays when there is no value.
/// </param>
/// <param name="Across">Repeats the cell to the right, with <c>*</c> in a path counting 0, 1, 2 and so on.</param>
public sealed record CellLayout(
    string At,
    string? Text = null,
    string? Bind = null,
    string? Template = null,
    TotalLayout? Total = null,
    string? Style = null,
    string? DateFormat = null,
    int Across = 1,
    PagePart On = PagePart.Every,
    int? Fits = null,
    string? Printed = null,
    string? Replaces = null);

/// <summary>A sum or a count over the items of one or more blocks.</summary>
/// <param name="Field">The path in each item to add up. Left out for a count of the items.</param>
public sealed record TotalLayout(
    IReadOnlyList<string> Blocks,
    string? Field = null,
    TotalScope Scope = TotalScope.Page);

public enum TotalScope
{
    /// <summary>The items on this page.</summary>
    Page,

    /// <summary>The items on this page and the pages before it.</summary>
    ToThisPage,

    /// <summary>Every item.</summary>
    All,
}

/// <summary>
/// Rows repeated for each item of a list. The cells, merges and styled ranges are written with the
/// addresses of the first item.
/// </summary>
/// <param name="KeepEmptyRows">Draws the unused rows of a page, as a printed blank has. False takes them out.</param>
public sealed record BlockLayout(
    string Name,
    string List,
    int FirstRow,
    int ItemsPerPage,
    IReadOnlyList<CellLayout> Cells,
    int RowsPerItem = 1,
    IReadOnlyList<string>? Merges = null,
    IReadOnlyList<StyledRange>? StyledRanges = null,
    bool KeepEmptyRows = true)
{
    public IReadOnlyList<string> Merges { get; init; } = Merges ?? [];

    public IReadOnlyList<StyledRange> StyledRanges { get; init; } = StyledRanges ?? [];

    [JsonIgnore]
    public int LastRow => FirstRow + (ItemsPerPage * RowsPerItem) - 1;
}

/// <summary>Which pages a cell or a row is drawn on. The only page of a short form is both first and last.</summary>
public enum PagePart
{
    Every,
    First,

    /// <summary>Every page after the first.</summary>
    Continued,
    Last,

    /// <summary>Every page before the last.</summary>
    BeforeLast,
}

public sealed class FormLayoutException(IReadOnlyList<string> problems)
    : Exception("The form layout is not valid: " + string.Join(" ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(FormLayout))]
[JsonSerializable(typeof(Blanks.BlankMap))]
[JsonSerializable(typeof(Documents.DocumentMap))]
internal sealed partial class FormLayoutJson : JsonSerializerContext;
