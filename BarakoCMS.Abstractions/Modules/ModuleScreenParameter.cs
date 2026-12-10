namespace barakoCMS.Modules;

/// <summary>
/// A value a person sets on a screen before it loads, sent to the screen's <see cref="ModuleScreen.Route"/>
/// as a query string value named <paramref name="Name"/>. A date range, a status, a site.
/// </summary>
/// <param name="Name">A letter, then letters, digits and underscores, at most 60 characters. Unique in the screen, ignoring case.</param>
/// <param name="Type">One of <see cref="ModuleScreenParameterType"/>.</param>
/// <param name="Label">A heading, 1 to 60 characters after trimming, or null to show the name.</param>
/// <remarks>
/// Allowed on a screen that has a <see cref="ModuleScreen.Route"/> and is not a <c>form</c>, at most 8.
/// A screen that breaks a rule is dropped with a warning. Core bounds only what the module declares:
/// the console builds the query with a URL API, and the route validates what it receives.
///
/// The route must answer a request that sends none of its parameters, with its own defaults. An older
/// console sends none, and a required parameter must not make the route fail for it.
///
/// A name can not be <c>page</c>, <c>pageSize</c>, <c>sortOrder</c>, <c>sortBy</c>, <c>skip</c>,
/// <c>take</c> or <c>access_token</c> (any case), nor the name of a <c>{placeholder}</c> in the route.
/// </remarks>
public sealed record ModuleScreenParameter(string Name, string Type, string? Label = null)
{
    /// <summary>
    /// The value sent when the person gives none, or null for none. A literal that fits <see cref="Type"/>:
    /// a default can not be "today", and a route that wants today answers a missing value with today.
    /// With <see cref="Choices"/>, it must be one of them.
    /// </summary>
    public string? Default { get; init; }

    /// <summary>
    /// A hint: the console asks for a value before it calls the route. A required parameter with no
    /// <see cref="Default"/> is allowed.
    /// </summary>
    public bool Required { get; init; }

    /// <summary>
    /// A closed list the person picks from, at most 50, only on a <c>string</c> or <c>int</c> parameter.
    /// Counted in the 200 options a screen takes. Empty means a free value.
    /// </summary>
    public IReadOnlyList<ModuleScreenOption> Choices { get; init; } = [];

    /// <summary>
    /// A GET route of this module that answers the choices at run time, in place of a fixed
    /// <see cref="Choices"/> list: the sites a tenant added, say. Only on a <c>string</c> or <c>int</c>
    /// parameter, and not together with <see cref="Choices"/>. Null by default.
    /// </summary>
    /// <remarks>
    /// The same checks as a chart's <see cref="ModuleScreen.Route"/>: under
    /// <see cref="IBarakoModule.ConsoleRoutePrefix"/>, with no <c>{placeholder}</c>, query string or
    /// fragment. The route answers a JSON array of <c>{ "value": ..., "label": "..." }</c>, at most 200
    /// entries, and answers only what the calling person may see. Core never calls it and its
    /// authorization is the module's own. A console that gets an error or a shape it can not read shows a
    /// plain input for the parameter. A <see cref="Default"/> is allowed and is not checked against the
    /// list. Not counted in the 200 options of a screen, since the list is not declared.
    /// </remarks>
    public string? ChoicesRoute { get; init; }
}

/// <summary>
/// The types of a <see cref="ModuleScreenParameter"/>. A closed set: a type outside it drops the screen.
/// </summary>
/// <remarks>
/// <c>date</c> is a calendar day written <c>yyyy-MM-dd</c>. <c>int</c> is base 10 with an optional
/// leading minus, at most 9 digits. <c>bool</c> is <c>true</c> or <c>false</c>. <c>string</c> starts with
/// a letter or digit, then letters, digits and <c>. _ : + -</c>, at most 40 characters in all. A
/// declared default or choice never holds <c>&amp; = # % /</c>, a space or a quote.
/// </remarks>
public static class ModuleScreenParameterType
{
    public const string String = "string";
    public const string Int = "int";
    public const string Date = "date";
    public const string Bool = "bool";

    /// <summary>Every parameter type, in the order above.</summary>
    public static IReadOnlyList<string> All { get; } = [String, Int, Date, Bool];
}
