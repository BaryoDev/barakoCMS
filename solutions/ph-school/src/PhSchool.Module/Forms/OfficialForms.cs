using System.Reflection;
using PhSchool.Rules.Forms.Blanks;

namespace PhSchool.Module.Forms;

/// <summary>What a form is about, which says whose records fill it.</summary>
internal enum FormSubject
{
    Section,
    Learner,
}

/// <summary>One official blank this version can place values on.</summary>
/// <param name="Id">The name of its map, such as <c>sf10-jhs</c>.</param>
/// <param name="Map">Which cell takes which value.</param>
/// <param name="FilledFrom">Null when the map asks for something this version keeps no record of.</param>
internal sealed record OfficialForm(string Id, BlankMap Map, FormSubject? FilledFrom)
{
    /// <summary>The first step of every path the map uses, such as <c>school</c>.</summary>
    public static IReadOnlySet<string> RootsOf(BlankMap map)
    {
        var paths = map.Sheets.SelectMany(s => s.Cells).Select(c => c.Bind)
            .Concat(map.Sheets.SelectMany(s => s.Blocks).Select(b => (string?)b.List))
            .Concat(map.Repeats.Select(r => (string?)r.List));
        return paths.Where(p => !string.IsNullOrEmpty(p) && p[0] != '#').Select(p => p!.TrimStart('/').Split('.')[0]).ToHashSet(StringComparer.Ordinal);
    }
}

/// <summary>The maps in <c>forms/maps</c>, built into this module. A new map is a new file there and no code.</summary>
internal static class OfficialForms
{
    private const string Folder = "forms/";

    private static readonly Lazy<IReadOnlyList<OfficialForm>> Maps = new(Load);

    public static IReadOnlyList<OfficialForm> All => Maps.Value;

    public static OfficialForm? Find(string id) => All.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));

    private static List<OfficialForm> Load()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return
        [
            .. from name in assembly.GetManifestResourceNames()
               where name.StartsWith(Folder, StringComparison.Ordinal)
               let map = BlankMap.Parse(Read(assembly, name))
               let id = Path.GetFileNameWithoutExtension(name)
               orderby id
               select new OfficialForm(id, map, SubjectOf(OfficialForm.RootsOf(map))),
        ];
    }

    private static FormSubject? SubjectOf(IReadOnlySet<string> roots) =>
        roots.IsSubsetOf(SectionForm.Roots) ? FormSubject.Section
        : roots.IsSubsetOf(LearnerForm.Roots) ? FormSubject.Learner
        : null;

    private static string Read(Assembly assembly, string name)
    {
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }
}
