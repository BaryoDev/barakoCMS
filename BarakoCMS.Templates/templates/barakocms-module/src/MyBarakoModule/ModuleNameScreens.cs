using barakoCMS.Modules;

namespace MyBarakoModule;

/// <summary>
/// The console screens this module asks for. Each route and action path is one of this module's own
/// endpoints, and each screen asks for the capability that endpoint requires, so a screen shows for
/// exactly the callers whose route would answer. Field names are the JSON property names the routes
/// send and accept (camelCase), because a renderer reads them from the route's JSON.
/// </summary>
internal static class ModuleNameScreens
{
    internal const string RoutePrefix = "/api/modulename";

    private const string Notes = RoutePrefix + "/notes";

    internal static IReadOnlyList<ModuleScreen> All { get; } =
    [
        new ModuleScreen(ModuleScreenKind.List, "notes", "Notes", ModuleNameCapabilities.ReadNotes)
        {
            Route = Notes,
            Order = 0,
            Fields =
            [
                new ModuleScreenField("title", "string"),
                new ModuleScreenField("createdAt", "datetime", "Created"),
            ],
        },
        new ModuleScreen(ModuleScreenKind.Form, "note", "New note", ModuleNameCapabilities.WriteNotes)
        {
            Order = 1,
            Fields = [new ModuleScreenField("title", "string")],
            Actions = [new ModuleScreenAction("save", "Save note", "POST", Notes)],
        },
    ];
}
