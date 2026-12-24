using System.Reflection;
using PhSchool.Rules;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Documents;

namespace PhSchool.Module.Forms;

internal enum FormMedium
{
    /// <summary>An official Excel blank, which the school sends to have it filled.</summary>
    OfficialBlank,

    /// <summary>An official blank that is a Word file, which the school sends to have it filled.</summary>
    OfficialDocument,

    /// <summary>A sheet this system draws, because nobody has found the official blank. Nothing is sent.</summary>
    SchoolLayout,
}

/// <summary>One form this version can put values on. It has one of a map, a document and a layout.</summary>
/// <param name="Id">The name of its file, such as <c>sf10-jhs</c>, and with <c>-school</c> for a layout of our own.</param>
/// <param name="Source">Null when the form asks for something this version does not know of.</param>
internal sealed record OfficialForm(string Id, FormSource? Source)
{
    /// <summary>Which cell of an official blank takes which value.</summary>
    public BlankMap? Map { get; init; }

    public DocumentMap? Document { get; init; }

    public FormLayout? Layout { get; init; }

    public FormMedium Medium => Map is not null ? FormMedium.OfficialBlank : Document is not null ? FormMedium.OfficialDocument : FormMedium.SchoolLayout;

    public FormSubject? FilledFrom => Source?.Subject;

    /// <summary>The name the form goes by, such as SF10-JHS.</summary>
    public string Name => Map?.Form ?? Document?.Form ?? Layout!.Id.ToUpperInvariant();

    public string Title => Map?.Title ?? Document?.Title ?? Layout!.Title;

    public RuleSource DrawnFrom => Map?.Source ?? Document?.Source ?? Layout!.Source;

    public BlankFile? Blank => Map?.Blank ?? Document?.Blank;

    public FormShape Shape => Map is not null ? FormShape.Of(Map) : Document is not null ? FormShape.Of(Document) : FormShape.Of(Layout!);
}

/// <summary>
/// The forms this system fills, with the files each map takes. It is a service only so that the tests can add files
/// they made up. No setting reaches it: which file is the official one is not for a school to decide.
/// </summary>
internal sealed class FormCatalog(IReadOnlyList<OfficialForm> forms)
{
    public OfficialForm? Find(string id) => forms.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));
}

/// <summary>The files in <c>forms</c>, built into this module. A new map is a new file there and no code.</summary>
internal static class OfficialForms
{
    private static readonly Lazy<IReadOnlyList<OfficialForm>> Forms = new(Load);

    public static IReadOnlyList<OfficialForm> All => Forms.Value;

    public static OfficialForm? Find(string id) => All.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));

    private static List<OfficialForm> Load() =>
    [
        .. Filed("forms/maps/", (id, json) => With(new OfficialForm(id, null) { Map = BlankMap.Parse(json) }))
            .Concat(Filed("forms/documents/", (id, json) => With(new OfficialForm(id, null) { Document = DocumentMap.Parse(json) })))
            .Concat(Filed("forms/layouts/", (id, json) => With(new OfficialForm($"{id}-school", null) { Layout = FormLayout.Parse(json) })))
            .OrderBy(f => f.Id, StringComparer.Ordinal),
    ];

    private static OfficialForm With(OfficialForm form) => form with { Source = FormSource.For(form.Shape.Asked(), form.Medium) };

    private static IEnumerable<OfficialForm> Filed(string folder, Func<string, string, OfficialForm> read)
    {
        var assembly = Assembly.GetExecutingAssembly();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(folder, StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            yield return read(Path.GetFileNameWithoutExtension(name), reader.ReadToEnd());
        }
    }
}
