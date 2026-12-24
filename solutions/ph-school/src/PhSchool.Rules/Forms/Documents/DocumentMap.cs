#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

using System.Text.Json;
using PhSchool.Rules.Forms.Blanks;

namespace PhSchool.Rules.Forms.Documents;

/// <summary>Where each value goes on an official blank that is a Word file.</summary>
/// <param name="PrintedSha256">
/// Of all the text the blank prints. A file with another hash is filled only when it prints exactly the same.
/// </param>
/// <param name="Capitals">Whether the form asks for capital letters.</param>
/// <param name="PrintNote">What the person who prints the form has to know, such as a font the computer needs.</param>
/// <param name="Open">What stays blank, and why.</param>
public sealed record DocumentMap(
    string Form,
    string Title,
    BlankFile Blank,
    RuleSource Source,
    string DrawnFor,
    string PrintedSha256,
    IReadOnlyList<DocumentField> Fields,
    IReadOnlyList<OpenPart> Open,
    bool Capitals = false,
    string? PrintNote = null)
{
    public static DocumentMap Parse(string json)
    {
        DocumentMap map;
        try
        {
            map = JsonSerializer.Deserialize(json, FormLayoutJson.Default.DocumentMap)
                ?? throw new FormLayoutException(["The map is empty."]);
        }
        catch (JsonException error)
        {
            throw new FormLayoutException([error.Message]);
        }

        IReadOnlyList<string> problems = map.Check();
        return problems.Count == 0 ? map : throw new FormLayoutException(problems);
    }

    public IReadOnlyList<string> Check()
    {
        List<string> problems = [];
        if (Fields.Count == 0)
        {
            problems.Add("The map has no field.");
        }

        problems.AddRange(Fields.Where(field => field.Bind.Length == 0).Select(field => $"{field} has no path."));
        problems.AddRange(Fields.Where(field => field.Kind == DocumentFieldKind.Boxes ? field.Count < 1 : field.Label.Length == 0).Select(field => $"{field} is not complete."));
        problems.AddRange(Fields.Where(field => field.Kind == DocumentFieldKind.Tick && string.IsNullOrEmpty(field.Is)).Select(field => $"{field} does not say for which value."));
        problems.AddRange(Fields.SelectMany(field => field.Paragraphs.Select(at => (at, field.Kind, field.After, field.Kind == DocumentFieldKind.Tick ? field.Nth : 0)))
            .GroupBy(place => place)
            .Where(places => places.Count() > 1)
            .Select(places => $"Paragraph {places.Key.at} is mapped twice."));
        problems.AddRange(Open.Where(open => open.Reason.Length == 0).Select(open => $"'{open.Part}' is open without a reason."));
        return problems;
    }
}

public enum DocumentFieldKind
{
    /// <summary>On a new line under the label, in the same paragraph.</summary>
    Under,

    /// <summary>On the line of the label.</summary>
    After,

    /// <summary>One letter in each of a row of boxes, each of them a paragraph of its own.</summary>
    Boxes,

    /// <summary>A mark in the place of a printed empty box.</summary>
    Tick,
}

/// <param name="At">The paragraph, counted from 0 in the order of the file, with the ones inside text boxes and tables.</param>
/// <param name="Label">All the text the paragraph prints. The field is refused when it prints another text.</param>
/// <param name="After">For <see cref="DocumentFieldKind.After"/>: the end of the words the value follows. Without it, the end of the paragraph.</param>
/// <param name="Count">For <see cref="DocumentFieldKind.Boxes"/>: how many boxes there are.</param>
/// <param name="Is">For <see cref="DocumentFieldKind.Tick"/>: the value this box stands for. A list ticks a box for each item.</param>
/// <param name="Nth">For <see cref="DocumentFieldKind.Tick"/>: which of the boxes of the paragraph, from 1.</param>
public sealed record DocumentField(
    DocumentFieldKind Kind,
    int At,
    string Bind,
    string Label = "",
    string? After = null,
    int Count = 0,
    string? Is = null,
    int Nth = 1,
    int? Fits = null,
    string? DateFormat = null)
{
    internal IEnumerable<int> Paragraphs => Enumerable.Range(At, Kind == DocumentFieldKind.Boxes ? Math.Max(Count, 0) : 1);

    public override string ToString() => $"paragraph {At}";
}

public sealed record OpenPart(string Part, string Reason);
