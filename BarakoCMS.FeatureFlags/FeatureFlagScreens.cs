using barakoCMS.Modules;

namespace BarakoCMS.FeatureFlags;

/// <summary>
/// The console screens this module declares, the first-party use of <see cref="ModuleScreen"/>.
/// Every route is one of this module's own admin endpoints, and every screen asks for the capability
/// those endpoints require, so a screen shows for exactly the callers whose routes would answer.
/// Both are <see cref="ModuleScreen.DeploymentWide"/>, since the routes refuse a caller who holds
/// the capability only through a tenant membership.
/// Field names are the JSON property names the routes send and accept (camelCase, as the host's serializer writes <see cref="FlagDto"/> and reads <see cref="UpsertFlagRequest"/>), because a renderer reads them from the route's JSON.
/// </summary>
internal static class FeatureFlagScreens
{
    internal const string RoutePrefix = "/api/feature-flags";

    private const string Admin = RoutePrefix + "/admin";

    // The names the save route writes and the list route reads (the host's serializer writes enum names).
    private static readonly ModuleScreenOption[] VisibilityOptions =
    [
        new(nameof(FlagVisibility.Public), "Anyone"),
        new(nameof(FlagVisibility.SignedIn), "Signed-in callers"),
        new(nameof(FlagVisibility.Admin), "Flag managers"),
    ];

    private static readonly string[] FormFieldNames =
        ["key", "description", "enabled", "rolloutPercent", "tenantSlugs", "userEmails", "visibility"];

    internal static IReadOnlyList<ModuleScreen> All { get; } =
    [
        new ModuleScreen(ModuleScreenKind.List, "flags", "Feature flags", FeatureFlagCapabilities.ManageFeatureFlags)
        {
            Route = Admin,
            Order = 0,
            DeploymentWide = true,
            Fields =
            [
                new ModuleScreenField("key", "string"),
                new ModuleScreenField("description", "text"),
                new ModuleScreenField("enabled", "bool"),
                new ModuleScreenField("rolloutPercent", "int", "Rollout percent"),
                new ModuleScreenField("tenantSlugs", "array", "Tenant slugs"),
                new ModuleScreenField("userEmails", "array", "User emails"),
                new ModuleScreenField("visibility", "string") { Options = VisibilityOptions },
                new ModuleScreenField("updatedAt", "datetime", "Updated"),
            ],
            Links =
            [
                // Every field of the form, read from the row, so Edit opens the flag as it is and saving it changes nothing.
                new ModuleScreenLink("edit", "Edit", "flag")
                {
                    Values = FormFieldNames.Select(name => new ModuleScreenLinkValue(name, name)).ToArray(),
                },
            ],
            Actions =
            [
                new ModuleScreenAction("toggle", "Toggle", "POST", Admin + "/{key}/toggle"),
                new ModuleScreenAction("delete", "Delete", "DELETE", Admin + "/{key}"),
            ],
        },
        new ModuleScreen(ModuleScreenKind.Form, "flag", "Create or edit a flag", FeatureFlagCapabilities.ManageFeatureFlags)
        {
            Order = 1,
            DeploymentWide = true,
            Fields =
            [
                new ModuleScreenField("key", "string"),
                new ModuleScreenField("description", "text"),
                new ModuleScreenField("enabled", "bool"),
                new ModuleScreenField("rolloutPercent", "int", "Rollout percent"),
                new ModuleScreenField("tenantSlugs", "array", "Tenant slugs"),
                new ModuleScreenField("userEmails", "array", "User emails"),
                new ModuleScreenField("visibility", "string") { Options = VisibilityOptions },
            ],
            Actions = [new ModuleScreenAction("save", "Save flag", "POST", Admin)],
        },
    ];
}
