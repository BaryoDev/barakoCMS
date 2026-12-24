using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Loading;

/// <summary>SQL that reads a field of an entry. The table is always named <c>d</c>, as Marten names it.</summary>
internal static class EntrySql
{
    private static readonly HashSet<string> Declared = [.. SchoolTypeDefinitions.Names.SelectMany(n => SchoolTypeDefinitions.FieldNames(n)!)];

    /// <summary>The value of a field as text.</summary>
    /// <remarks>The name is written out and not a parameter, so that PostgreSQL can match it to the index on that field whichever way it plans the query.</remarks>
    public static string Text(string field) => $"d.data -> 'Data' ->> '{Checked(field)}'";

    /// <summary>The value of a field as JSON, where 1 and 1.0 are the same number.</summary>
    public static string Json(string field) => $"d.data -> 'Data' -> '{Checked(field)}'";

    // Only a name this module declares is ever written into SQL, so nothing a caller sends can be.
    private static string Checked(string field) =>
        Declared.Contains(field) ? field : throw new ArgumentException("This is not a field of a school record.", nameof(field));
}
