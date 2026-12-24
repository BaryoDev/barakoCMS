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
/// <param name="FilledFrom">Null when the map asks for something this version does not know of.</param>
internal sealed record OfficialForm(string Id, BlankMap Map, FormSubject? FilledFrom)
{
    /// <summary>The first step of every path the map uses, such as <c>school</c>.</summary>
    public static IReadOnlySet<string> RootsOf(BlankMap map)
    {
        var paths = map.Sheets.SelectMany(s => s.Cells).Select(c => c.Bind)
            .Concat(map.Sheets.SelectMany(s => s.Blocks).Select(b => (string?)b.List))
            .Concat(map.Repeats.Select(r => (string?)r.List));
        return Roots(paths);
    }

    /// <summary>
    /// Everything the map asks for: the first step of each path, and for a list also the first step of what it
    /// asks of each item, such as <c>boys/lrn</c>. Two forms can both list boys and want different things of them.
    /// </summary>
    public static IReadOnlySet<string> AskedBy(BlankMap map)
    {
        var lists = map.Sheets.SelectMany(s => s.Blocks).Select(b => (b.List, b.Cells)).Concat(map.Repeats.Select(r => (r.List, r.Cells)));
        var asked = new HashSet<string>(RootsOf(map), StringComparer.Ordinal);
        foreach (var (list, cells) in lists)
        {
            var ofItems = cells.Select(c => c.Bind).Where(p => p?.StartsWith('/') == false);
            asked.UnionWith(Roots(ofItems).Select(r => $"{list}/{r}"));
            asked.UnionWith(Roots(cells.Select(c => c.Bind).Where(p => p?.StartsWith('/') == true)));
        }

        return asked;
    }

    private static HashSet<string> Roots(IEnumerable<string?> paths) =>
        paths.Where(p => !string.IsNullOrEmpty(p) && p[0] != '#').Select(p => p!.TrimStart('/').Split('.')[0]).ToHashSet(StringComparer.Ordinal);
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
               select new OfficialForm(id, map, SubjectOf(OfficialForm.AskedBy(map))),
        ];
    }

    private static FormSubject? SubjectOf(IReadOnlySet<string> asked) =>
        asked.IsSubsetOf(SectionForm.Known) ? FormSubject.Section
        : asked.IsSubsetOf(LearnerForm.Known) ? FormSubject.Learner
        : null;

    private static string Read(Assembly assembly, string name)
    {
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }
}
