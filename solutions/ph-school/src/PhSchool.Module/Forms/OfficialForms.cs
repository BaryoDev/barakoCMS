using System.Reflection;
using PhSchool.Rules.Forms.Blanks;

namespace PhSchool.Module.Forms;

/// <summary>One official blank this version can place values on.</summary>
/// <param name="Id">The name of its map, such as <c>sf10-jhs</c>.</param>
/// <param name="Map">Which cell takes which value.</param>
/// <param name="Source">Null when the map asks for something this version does not know of.</param>
internal sealed record OfficialForm(string Id, BlankMap Map, FormSource? Source)
{
    public FormSubject? FilledFrom => Source?.Subject;

    /// <summary>The first step of every path the map uses, such as <c>school</c>.</summary>
    public static IReadOnlySet<string> RootsOf(BlankMap map)
    {
        var paths = map.Sheets.SelectMany(s => s.Cells).SelectMany(BlankParts.PathsOf)
            .Concat(map.Sheets.SelectMany(s => s.Blocks).Select(b => b.List))
            .Concat(map.Repeats.Select(r => r.List));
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
            var paths = cells.SelectMany(BlankParts.PathsOf).ToList();
            asked.UnionWith(Roots(paths.Where(p => p[0] != '/')).Select(r => $"{list}/{r}"));
            asked.UnionWith(Roots(paths.Where(p => p[0] == '/')));
        }

        return asked;
    }

    private static HashSet<string> Roots(IEnumerable<string> paths) => paths.Select(p => p.TrimStart('/').Split('.')[0]).ToHashSet(StringComparer.Ordinal);
}

/// <summary>
/// The forms this system fills, with the files each map takes. It is a service only so that the tests can add files
/// they made up. No setting reaches it: which file is the official one is not for a school to decide.
/// </summary>
internal sealed class FormCatalog(IReadOnlyList<OfficialForm> forms)
{
    public OfficialForm? Find(string id) => forms.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));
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
               select new OfficialForm(id, map, SourceOf(OfficialForm.AskedBy(map))),
        ];
    }

    private static FormSource? SourceOf(IReadOnlySet<string> asked) => FormSource.All.FirstOrDefault(s => asked.IsSubsetOf(s.Known));

    private static string Read(Assembly assembly, string name)
    {
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }
}
