using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using barakoCMS.Features.Tenants.TenantDocuments;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// Drops from a line what this host's export would have dropped from it: the properties its export policy names, and what its
/// redactor takes out of a branch or a dictionary. An archive made by an export has none of them, so for it this changes
/// nothing. A file that was edited to carry a secret (a mail key, a CDN token, the protected values of the settings) imports
/// blank, as the spec says, whatever key made the ciphertext.
/// </summary>
internal static class TenantImportRedaction
{
    /// <summary>The job warning that counts the fields an import blanked.</summary>
    public const string Blanked = "secretFieldsBlanked";

    public static ReadOnlyMemory<byte> Apply(ReadOnlyMemory<byte> json, TenantExportPolicy? export, IDictionary<string, long> warnings)
    {
        if (export is null || (export.DropFields.Count == 0 && export.Redactor is null))
        {
            return json;
        }

        long blanked = 0;
        JsonObject row;
        try
        {
            row = JsonNode.Parse(json.Span, TenantExportRedactors.CaseInsensitive, new JsonDocumentOptions { MaxDepth = TenantImportLimits.MaxRowDepth }) as JsonObject
                  ?? throw new TenantImportStopException(TenantImportMessages.BadRow);
            foreach (var name in export.DropFields)
            {
                foreach (var key in row.Select(p => p.Key).Where(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    blanked += row[key] is null ? 0 : 1;
                    row.Remove(key);
                }
            }

            blanked += export.Redactor?.Invoke(row).Count ?? 0;
        }
        catch (Exception e) when (e is not (TenantImportStopException or OperationCanceledException))
        {
            // Not the exception: a parse error can quote the line.
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }

        if (blanked == 0)
        {
            return json;
        }

        warnings[Blanked] = (warnings.TryGetValue(Blanked, out var held) ? held : 0) + blanked;
        return Encoding.UTF8.GetBytes(row.ToJsonString());
    }
}
