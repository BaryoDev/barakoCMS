namespace PhSchool.Module.Loading;

/// <summary>Finding and sorting names in the database, where a page of a list is cut.</summary>
internal static class NameSql
{
    // Capitals too: a database made without a language leaves them as they are in lower().
    private const string Accented = "àáâãäåçèéêëìíîïòóôõöùúûüýÀÁÂÃÄÅÇÈÉÊËÌÍÎÏÒÓÔÕÖÙÚÛÜÝ";
    private const string Plain = "aaaaaaceeeeiiiiooooouuuuyaaaaaaceeeeiiiiooooouuuuy";

    private const string Name =
        "concat_ws(' ', concat(d.data -> 'Data' ->> 'LastName', ','), d.data -> 'Data' ->> 'FirstName', d.data -> 'Data' ->> 'MiddleName', d.data -> 'Data' ->> 'NameExtension')";

    /// <summary>The order of <see cref="Rules.Model.FilipinoNameOrder"/>: ñ is a letter after n, and a shorter word comes first.</summary>
    public const string Sorted =
        "replace(replace(translate(lower(" + Name + "), '" + Accented + "Ñ -,', '" + Plain + "ñ\"\"!'), '!\"', '!'), 'ñ', 'n~') collate \"C\"";

    /// <summary>Whether a name has a part in it. For a person who types, ñ is found by n and an accent does not matter.</summary>
    public const string HasPart =
        "strpos(translate(lower(" + Name + "), '" + Accented + "ñÑ', '" + Plain + "nn'), translate(lower(?), '" + Accented + "ñÑ', '" + Plain + "nn')) > 0";
}
