using barakoCMS.Features.Settings.TenantSettingsSections;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// The rules of <c>PUT /api/tenant-settings/{section}</c>, applied to the values of an imported settings row, because a
/// value is read as stored: a URL a module calls, a mailbox it sends from. The kind and length rules are the route's own
/// (<see cref="TenantSettingsValues"/>), not a copy. A value that breaks one fails the job with one fixed sentence, which
/// holds none of the value. A value of a key no enabled module declares, or one a tenant may not override, is never read,
/// so it is left out and counted.
/// </summary>
internal static class TenantImportSettingsRules
{
    /// <summary>The job warning that counts values left out because no enabled module declares them for a tenant.</summary>
    public const string Dropped = "settingsValuesDropped";

    public static void Check(TenantSettings row, ModuleCatalogue? catalogue, IDictionary<string, long> warnings)
    {
        var values = row.Values ?? [];
        if (values.Count == 0)
        {
            return;
        }

        // Without the host's modules a value cannot be judged, and one is not let through by guessing.
        var declared = (catalogue ?? throw new TenantImportStopException(TenantImportMessages.SettingsValue)).Entries
            .Where(e => e.Enabled)
            .SelectMany(e => e.SettingsSections)
            .SelectMany(section => section.Keys
                .Where(k => k.TenantOverridable && !k.Secret)
                .Select(k => (Id: TenantSettings.ValueKey(section.Name, k.Key), Key: k)))
            .GroupBy(d => d.Id)
            .ToDictionary(g => g.Key, g => g.First().Key, StringComparer.Ordinal);

        long dropped = 0;
        foreach (var (id, value) in values.ToList())
        {
            if (value is null || value.Length > TenantSettingsValues.MaxLength)
            {
                throw new TenantImportStopException(TenantImportMessages.SettingsValue);
            }

            if (!declared.TryGetValue(id, out var key))
            {
                values.Remove(id);
                dropped++;
            }
            else if (!TenantSettingsValues.Acceptable(key.Kind, value))
            {
                throw new TenantImportStopException(TenantImportMessages.SettingsValue);
            }
        }

        if (dropped > 0)
        {
            warnings[Dropped] = (warnings.TryGetValue(Dropped, out var held) ? held : 0) + dropped;
        }
    }
}
