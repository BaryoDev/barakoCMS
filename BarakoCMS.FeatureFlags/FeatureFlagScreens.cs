using barakoCMS.Modules;

namespace BarakoCMS.FeatureFlags;

/// <summary>
/// The console screens this module declares, the first-party use of <see cref="ModuleScreen"/>.
/// Every route is one of this module's own admin endpoints, and every screen asks for the capability
/// those endpoints require, so a screen shows for exactly the callers whose routes would answer.
/// Field names are the properties of <see cref="FlagDto"/> and <see cref="UpsertFlagRequest"/>.
/// </summary>
internal static class FeatureFlagScreens
{
    internal const string RoutePrefix = "/api/feature-flags";

    private const string Admin = RoutePrefix + "/admin";

    internal static IReadOnlyList<ModuleScreen> All { get; } =
    [
        new ModuleScreen(ModuleScreenKind.List, "flags", "Feature flags", FeatureFlagCapabilities.ManageFeatureFlags)
        {
            Route = Admin,
            Order = 0,
            Fields =
            [
                new ModuleScreenField("Key", "string"),
                new ModuleScreenField("Description", "text"),
                new ModuleScreenField("Enabled", "bool"),
                new ModuleScreenField("RolloutPercent", "int", "Rollout percent"),
                new ModuleScreenField("Visibility", "string"),
                new ModuleScreenField("UpdatedAt", "datetime", "Updated"),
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
            Fields =
            [
                new ModuleScreenField("Key", "string"),
                new ModuleScreenField("Description", "text"),
                new ModuleScreenField("Enabled", "bool"),
                new ModuleScreenField("RolloutPercent", "int", "Rollout percent"),
                new ModuleScreenField("TenantSlugs", "array", "Tenant slugs"),
                new ModuleScreenField("UserEmails", "array", "User emails"),
                new ModuleScreenField("Visibility", "string"),
            ],
            Actions = [new ModuleScreenAction("save", "Save flag", "POST", Admin)],
        },
    ];
}
