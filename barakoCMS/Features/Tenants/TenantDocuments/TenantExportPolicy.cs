using barakoCMS.Modules;

namespace barakoCMS.Features.Tenants.TenantDocuments;

/// <summary>
/// What a tenant export does with one source, declared beside the source so a source added later
/// cannot reach an archive by accident.
/// </summary>
/// <param name="Mode">Include, IncludeProjected or Exclude.</param>
/// <param name="Reason">Why the rows are left out, or the note shown in the manifest. Required for an exclusion.</param>
/// <param name="DropFields">Top level properties left out of every stored row, by name, compared without regard to case.</param>
/// <param name="Redactor">Edits a parsed document in place and answers the labels of what it took out, for what a dropped property name cannot reach: values inside a dictionary or a branch. Null for none.</param>
/// <param name="OnRequest">True when the rows are written only when the request asks for them (the audit log). The reason says why they are left out otherwise.</param>
internal sealed record TenantExportPolicy(
    TenantExportMode Mode,
    string? Reason,
    IReadOnlyList<string> DropFields,
    bool OnRequest = false,
    Func<System.Text.Json.Nodes.JsonObject, IReadOnlyCollection<string>>? Redactor = null)
{
    public static TenantExportPolicy Include(params string[] dropFields) => new(TenantExportMode.Include, null, dropFields);

    public static TenantExportPolicy Projected(string note) => new(TenantExportMode.IncludeProjected, note, []);

    public static TenantExportPolicy Exclude(string reason) => new(TenantExportMode.Exclude, reason, []);

    /// <summary>Written only when the request says so, and counted under notExported with <paramref name="reason"/> otherwise.</summary>
    public static TenantExportPolicy IncludeOnRequest(string reason) => new(TenantExportMode.Include, reason, [], OnRequest: true);

    /// <summary>Written as stored, with <paramref name="redactor"/> applied to every row and <paramref name="dropFields"/> left out.</summary>
    public static TenantExportPolicy Redacted(
        Func<System.Text.Json.Nodes.JsonObject, IReadOnlyCollection<string>> redactor, params string[] dropFields) =>
        new(TenantExportMode.Include, null, dropFields, Redactor: redactor);

    /// <summary>Whether the rows are written for a request that did or did not ask for the optional sources.</summary>
    public bool Writes(bool requested) => Mode != TenantExportMode.Exclude && (!OnRequest || requested);

    /// <summary>The reason the rows are not written, for the manifest.</summary>
    public string NotWrittenReason => Reason ?? "left out by policy";

    /// <summary>Checks a declaration where it is made, so a typo or a missing reason fails at startup and not in the middle of an export.</summary>
    internal static TenantExportPolicy Validated(Type? documentType, TenantExportMode mode, string? reason, IReadOnlyList<string> dropFields)
    {
        if (mode == TenantExportMode.Exclude && string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("An exclusion from a tenant export needs a reason.", nameof(reason));
        }

        if (mode != TenantExportMode.Include && dropFields.Count > 0)
        {
            throw new ArgumentException("Fields are dropped from a document that is written as stored, so only Include takes dropFields.", nameof(dropFields));
        }

        foreach (var name in dropFields)
        {
            if (string.IsNullOrWhiteSpace(name)
                || documentType is not null && documentType.GetProperty(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase) is null)
            {
                throw new ArgumentException($"'{name}' is not a property of {documentType?.FullName ?? "the source"}, so it cannot be dropped from an export.", nameof(dropFields));
            }
        }

        return new TenantExportPolicy(mode, reason, [.. dropFields.Distinct(StringComparer.OrdinalIgnoreCase)]);
    }
}
