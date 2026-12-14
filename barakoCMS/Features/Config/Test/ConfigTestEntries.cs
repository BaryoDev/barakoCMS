using System.Text;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Core;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Features.Content;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// The entries of a case in its scratch tenant: the ones it gives, which are saved before its event, the one its event
/// saves, and what each is in when the workflows have run.
/// </summary>
/// <remarks>
/// Every entry is saved as the system actor through the content create checks, in the session of the scratch scope, so
/// it names the scratch tenant and no other. Nothing here queues a workflow: only the event of the case does that, so a
/// given entry sets the scene and fires nothing.
/// </remarks>
internal static class ConfigTestEntries
{
    private const int MaxRefusals = 10;

    /// <summary>
    /// Saves each entry <paramref name="given"/> lists, in order. The entries are held to the same bounds a stored case is:
    /// at most <see cref="ConfigTestOptions.MaxEntriesPerCase"/> of them, and no more than
    /// <see cref="ConfigTestOptions.MaxCaseBytes"/> of JSON between them. Past either, or when a save is refused, nothing
    /// more is saved and the failure says why.
    /// </summary>
    /// <returns>The id of each entry saved, by its ref, and the failure that stopped the seeding, or null.</returns>
    public static async Task<(Dictionary<string, Guid> Ids, CaseFailure? Failure)> SeedAsync(
        ScratchScope scope, TestCaseGiven? given, ConfigTestOptions limits, CancellationToken ct)
    {
        RequireScratch(scope);
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var entries = given?.Entries ?? [];
        if (entries.Count > limits.MaxEntriesPerCase)
        {
            return (ids, new CaseFailure("given.entries", $"at most {limits.MaxEntriesPerCase} entries", $"{entries.Count} entries"));
        }

        var bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(entries));
        if (bytes > ConfigTestOptions.MaxCaseBytes)
        {
            return (ids, new CaseFailure("given.entries", $"at most {ConfigTestOptions.MaxCaseBytes / 1024} KiB", $"{bytes / 1024} KiB"));
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i]?.Ref is { } repeated && ids.ContainsKey(repeated))
            {
                return (ids, new CaseFailure($"given.entries[{i}]", "a ref of its own", $"the ref '{ConfigTestText.Clean(repeated, 60)}' is used twice"));
            }

            var (saved, why) = await SeedOneAsync(scope, entries[i], ct);
            if (saved is null)
            {
                return (ids, new CaseFailure($"given.entries[{i}]", "the entry saved", why));
            }

            ids[entries[i]!.Ref ?? string.Empty] = saved.Id;
        }

        return (ids, null);
    }

    private static async Task<(barakoCMS.Models.Content? Saved, string Why)> SeedOneAsync(ScratchScope scope, TestCaseEntry? entry, CancellationToken ct)
    {
        if (entry?.Type is not { Length: > 0 } type || entry.Ref is not { Length: > 0 })
        {
            return (null, "an entry with a ref and a type is needed");
        }

        if (!TryStatus(entry.Status, out var status))
        {
            return (null, $"the status '{ConfigTestText.Clean(entry.Status, 60)}' is not a status");
        }

        // A stored case may never have met the plan (a tenant import writes it as it is), so the run holds it to the plan's rule.
        if (entry.State is { } named)
        {
            var definition = await scope.Services.GetRequiredService<IDocumentSession>()
                .Query<ContentTypeDefinition>().FirstNamedAsync(type, ct);
            if (definition?.Lifecycle is not { } lifecycle || !lifecycle.States.Contains(named, StringComparer.Ordinal))
            {
                return (null, $"'{ConfigTestText.Clean(named, 60)}' is not a lifecycle state of '{ConfigTestText.Clean(type, 60)}'");
            }
        }

        var (saved, refusals) = await SaveAsync(scope, type, entry.Data, status, ct);
        if (saved is null)
        {
            return (null, RefusalText(refusals));
        }

        if (entry.State is { } state)
        {
            // The state is set on the document, as the create does for the initial one, since no event carries it.
            saved.LifecycleState = state;
            var session = scope.Services.GetRequiredService<IDocumentSession>();
            session.Store(saved);
            await session.SaveChangesAsync(ct);
        }

        return (saved, string.Empty);
    }

    /// <summary>
    /// Refuses a scope that is not a scratch tenant's, by its slug and by the tenant its session names, before anything is
    /// written or read. The tenant id of the session, which every query here is made under.
    /// </summary>
    internal static string RequireScratch(ScratchScope scope)
    {
        var tenantId = scope.Services.GetRequiredService<IDocumentSession>().TenantId;
        if (!ScratchTenants.IsScratch(scope.Slug) || !ScratchTenants.IsScratch(TenantScopes.SlugFor(tenantId)))
        {
            throw new InvalidOperationException("Only a scratch tenant's entries are written or read for a case.");
        }

        return tenantId;
    }

    /// <summary>The status a case names, by name as the plan reads it: a number is not a status.</summary>
    private static bool TryStatus(string? text, out ContentStatus status)
    {
        status = ContentStatus.Draft;
        return text is null || (TestCaseRules.IsName<ContentStatus>(text) && Enum.TryParse(text, ignoreCase: true, out status));
    }

    /// <summary>Saves the entry as the system actor, through the checks a save faces. No entry, and why, when they refuse it.</summary>
    public static async Task<(barakoCMS.Models.Content? Saved, IReadOnlyList<string> Refusals)> SaveAsync(
        ScratchScope scope, string type, Dictionary<string, object>? data, ContentStatus status, CancellationToken ct)
    {
        RequireScratch(scope);
        var request = new ContentCreateRequest
        {
            ContentType = type,
            Data = Normalised(data),
            Status = status,
        };
        var creator = scope.Services.GetRequiredService<IContentCreator>();
        var session = scope.Services.GetRequiredService<IDocumentSession>();
        var caller = new DefaultHttpContext { User = ScheduledRunIdentity.PrincipalOf(null) };
        var refusals = await creator.CheckAsync(request, Guid.Empty, caller, batch: null, ct);
        if (refusals.Count > 0)
        {
            return (null, refusals);
        }

        var created = await creator.StageAsync(request, Guid.Empty, batch: null, ct);
        await session.SaveChangesAsync(ct);
        return (created, []);
    }

    /// <summary>
    /// Saves the entry again as the system actor, with the values <paramref name="data"/> names laid over the ones it
    /// holds, through the checks an update faces (the type's save rules, the schema, the before-save hooks). No entry, and why, when the check refuses it or the entry is gone.
    /// </summary>
    public static async Task<(barakoCMS.Models.Content? Saved, IReadOnlyList<string> Refusals)> UpdateAsync(
        ScratchScope scope, Guid id, Dictionary<string, object>? data, CancellationToken ct)
    {
        RequireScratch(scope);
        var session = scope.Services.GetRequiredService<IDocumentSession>();
        if (await session.LoadAsync<barakoCMS.Models.Content>(id, ct) is not { } current)
        {
            return (null, ["The entry is not there."]);
        }

        // The type's lock comes before the entry is read again, as an update does, so a field change that starts waits.
        await barakoCMS.Infrastructure.Jobs.FieldChanges.LockTypeSharedAsync(session, current.ContentType, ct);
        current = await session.LoadAsync<barakoCMS.Models.Content>(id, ct) ?? current;

        var merged = new Dictionary<string, object>(current.Data, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in Normalised(data))
        {
            // The indexer keeps the spelling the entry already has for a field, so a case that writes 'title' changes 'Title'.
            merged[name] = value;
        }

        var caller = ScheduledRunIdentity.PrincipalOf(null);
        var rules = await ContentSaveChecks.RunRulesAsync(
            scope.Services.GetRequiredService<IRuleEngine>(), current, merged, Guid.Empty, session, ct);
        if (rules.Refusal is { } refusal)
        {
            return (null, [refusal]);
        }

        var checkedData = await scope.Services.GetRequiredService<IContentValidatorService>()
            .ValidateAsync(current.ContentType, merged, existing: current, caller: caller);
        if (!checkedData.IsValid)
        {
            return (null, checkedData.Errors);
        }

        var hookErrors = await ContentSaveChecks.BeforeSaveErrorsAsync(
            scope.Services.GetRequiredService<IContentLifecycleRunner>(), session, current, merged, Guid.Empty, ct);
        if (hookErrors.Count > 0)
        {
            return (null, hookErrors);
        }

        var searchText = await barakoCMS.Features.Content.ContentSearchText.BuildAsync(session, current.ContentType, merged, ct);
        await scope.Services.GetRequiredService<IContentWriter>()
            .AppendAsync(current, new barakoCMS.Events.ContentUpdated(id, merged, Guid.Empty, searchText, DateTime.UtcNow), ct);
        await session.SaveChangesAsync(ct);
        return (current, []);
    }

    /// <summary>Why a save was refused, in the checks' own words, cleaned and cut, with how many were left out.</summary>
    public static string RefusalText(IReadOnlyList<string> refusals) =>
        "the save was refused: " + string.Join(" ", refusals.Take(MaxRefusals).Select(r => ConfigTestText.Clean(r, 200)))
        + (refusals.Count > MaxRefusals ? $" And {refusals.Count - MaxRefusals} more." : string.Empty);

    /// <summary>The values as a request body would carry them, so a save sees what an API call makes.</summary>
    internal static Dictionary<string, object> Normalised(Dictionary<string, object>? data) =>
        data is null
            ? []
            : JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.SerializeToElement(data)) ?? [];

    /// <summary>One entry of the scratch tenant, read fresh so what a write in another session made is seen. Null when it is not there.</summary>
    public static async Task<barakoCMS.Models.Content?> ReadFreshAsync(ScratchScope scope, Guid id, CancellationToken ct)
    {
        var tenantId = RequireScratch(scope);
        await using var read = scope.Services.GetRequiredService<IDocumentStore>().QuerySession(tenantId);
        return await read.LoadAsync<barakoCMS.Models.Content>(id, ct);
    }

    /// <summary>
    /// What each entry is in now, by ref, read fresh from the scratch tenant so what the workflows changed is seen. An
    /// entry that is no longer there is left out.
    /// </summary>
    public static async Task<Dictionary<string, EntryOutcome>> OutcomesAsync(
        ScratchScope scope, IReadOnlyDictionary<string, Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var tenantId = RequireScratch(scope);
        await using var read = scope.Services.GetRequiredService<IDocumentStore>().QuerySession(tenantId);
        var found = (await read.LoadManyAsync<barakoCMS.Models.Content>(ct, [.. ids.Values])).ToDictionary(c => c.Id);
        return ids.Where(i => found.ContainsKey(i.Value))
            .ToDictionary(i => i.Key, i => new EntryOutcome(found[i.Value].LifecycleState, found[i.Value].Status.ToString()), StringComparer.Ordinal);
    }
}
