using System.Text.Json;
using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;

namespace PhSchool.Module.Guards;

/// <summary>
/// The last check before anything commits, for the writes that run no hook: an erase, a schedule, a
/// status set by a workflow, a config apply, a task a workflow makes, and a change to a type's own settings.
/// </summary>
/// <remarks>
/// It refuses and never repairs. It sees what goes through a Marten session, so a statement run on
/// the database directly, and the erase or import of a whole tenant, pass it by.
/// </remarks>
internal sealed class SchoolRecordGuard : DocumentSessionListenerBase
{
    public override async Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
    {
        var pending = session.PendingChanges;
        foreach (var type in pending.AllChangedFor<ContentTypeDefinition>().Where(t => IsSchoolType(t.Name)))
        {
            if (type.IsPubliclyDeliverable || type.Lookup is not null)
            {
                throw Refused($"'{type.Name}' holds school records, so it cannot be served to anonymous callers.");
            }
        }

        foreach (var policy in pending.AllChangedFor<ContentTypeSourcingPolicy>().Where(p => p.EventSourced && IsSchoolType(p.Name)))
        {
            throw Refused($"'{policy.Name}' holds school records, so it cannot be event sourced.");
        }

        await RefuseDeletesAsync(session, [.. pending.DeletionsFor<Content>().Select(d => d.Id).OfType<Guid>()], token);

        var entries = pending.AllChangedFor<Content>().Where(c => IsSchoolType(c.ContentType)).ToList();
        foreach (var entry in entries)
        {
            RefuseMisspelled(entry);

            // A task a workflow makes runs no hook and always carries where it came from.
            if (entry.SourceRunId is not null || entry.Data.ContainsKey("SourceContentId"))
            {
                throw Refused("A workflow cannot make a school record, because none of its checks would run.");
            }
        }

        await RefusePublishingAsync(session, entries, token);
        await RefuseLedgerChangesAsync(session, entries.Where(IsLedger).ToList(), token);
        await RefuseKeptChangesAsync(session, entries.Where(GradeRecords.IsKept).ToList(), token);
        await UniqueEntries.CheckAsync(session, entries, token);
    }

    /// <summary>
    /// A school record is worked on and never published, so its publishing status stays and nothing about it is
    /// scheduled. Core applies what is due without asking anybody, and one entry refused then stops the rest.
    /// </summary>
    private static async Task RefusePublishingAsync(IDocumentSession session, List<Content> entries, CancellationToken ct)
    {
        if (entries.Exists(e => e.ScheduledPublishAt is not null || e.ScheduledUnpublishAt is not null || e.ScheduledSensitivity is not null || e.ScheduledSensitivityAt is not null))
        {
            throw Refused("Nothing about a school record can be scheduled. Send an empty schedule to take an old one off.");
        }

        var published = entries.Where(e => e.Status != ContentStatus.Draft).ToList();
        if (published.Count == 0)
        {
            return;
        }

        var stored = await CommittedAsync(session, [.. published.Select(e => e.Id)], ct);
        if (published.Exists(e => stored.GetValueOrDefault(e.Id)?.Status != e.Status))
        {
            throw Refused("A school record is not published or archived. Leave its status out.");
        }
    }

    private static async Task RefuseKeptChangesAsync(IDocumentSession session, List<Content> entries, CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return;
        }

        var stored = await CommittedAsync(session, [.. entries.Select(e => e.Id)], ct);
        foreach (var entry in entries)
        {
            var isNewOrSame = !stored.TryGetValue(entry.Id, out var before) || Fingerprint(before) == Fingerprint(entry);
            if (GradeRecords.SaveProblem(entry, isNewOrSame) is { } why)
            {
                throw Refused(why);
            }
        }
    }

    /// <summary>A ledger entry stays, and so does the enrolment that says whose it is.</summary>
    private static async Task RefuseDeletesAsync(IDocumentSession session, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0)
        {
            return;
        }

        var going = await CommittedAsync(session, ids, ct);
        if (going.Values.Any(IsLedger))
        {
            throw Refused(LedgerEntryHook.Posted);
        }

        await using var committed = session.DocumentStore.QuerySession(session.TenantId);
        if (await GradeRecords.RemovalProblemAsync(committed, [.. going.Values], ct) is { } graded)
        {
            throw Refused(graded);
        }

        foreach (var enrolment in going.Values.Where(e => e.ContentType == SchoolTypes.Enrolment))
        {
            if ((await new SchoolEntries(committed).PointingAtAsync(SchoolTypes.LedgerEntry, "Enrolment", enrolment.Id, int.MaxValue - 1, ct)).Count > 0)
            {
                throw Refused("This enrolment has ledger entries, so it cannot be removed.");
            }
        }
    }

    private static async Task RefuseLedgerChangesAsync(IDocumentSession session, List<Content> entries, CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return;
        }

        var stored = await CommittedAsync(session, [.. entries.Select(e => e.Id)], ct);
        foreach (var entry in entries)
        {
            if (stored.TryGetValue(entry.Id, out var before) && Fingerprint(before) != Fingerprint(entry))
            {
                throw Refused(LedgerEntryHook.Posted);
            }

            // LedgerPosting gives both, so an entry without them was never checked against the ledger.
            var numbered = entry.Data.GetValueOrDefault("Number") is string { Length: > 0 };
            var isPayment = entry.Data.GetValueOrDefault("Kind") as string == "payment";
            if (!entry.Data.ContainsKey("Sequence") || numbered != isPayment)
            {
                throw Refused("A ledger entry has to be posted through the entries route, which checks and numbers it.");
            }
        }
    }

    /// <summary>What is stored now. Read on a session of its own: loading on the writer's would replace the version its save is bound to.</summary>
    private static async Task<IReadOnlyDictionary<Guid, Content>> CommittedAsync(IDocumentSession session, Guid[] ids, CancellationToken ct)
    {
        await using var committed = session.DocumentStore.QuerySession(session.TenantId);
        return (await committed.LoadManyAsync<Content>(ct, ids)).ToDictionary(e => e.Id);
    }

    private static void RefuseMisspelled(Content entry)
    {
        var name = SchoolTypeDefinitions.CanonicalName(entry.ContentType);
        if (entry.ContentType != name)
        {
            throw Refused($"The content type is spelled '{name}'.");
        }

        var declared = SchoolTypeDefinitions.FieldNames(name)!;
        if (declared.FirstOrDefault(f => entry.Data.Keys.Any(k => k != f && string.Equals(k, f, StringComparison.OrdinalIgnoreCase))) is { } field)
        {
            throw Refused($"The field is spelled '{field}'.");
        }

        // An entry's own level would hide it from roles that are meant to read it, an auditor included.
        if (entry.Sensitivity != SensitivityLevel.Public)
        {
            throw Refused("A school record is shown or hidden by role and field, not entry by entry.");
        }
    }

    private static string Fingerprint(Content entry) => JsonSerializer.Serialize(new
    {
        entry.ContentType,
        entry.Status,
        entry.LifecycleState,
        entry.Sensitivity,
        entry.ScheduledPublishAt,
        entry.ScheduledUnpublishAt,
        entry.ScheduledSensitivityAt,
        entry.CreatedBy,
        Data = new SortedDictionary<string, object>(entry.Data, StringComparer.Ordinal),
    });

    private static bool IsSchoolType(string? name) => name is not null && SchoolTypeDefinitions.FieldNames(name) is not null;

    private static bool IsLedger(Content entry) =>
        string.Equals(entry.ContentType, SchoolTypes.LedgerEntry, StringComparison.OrdinalIgnoreCase);

    private static SchoolRecordRefusedException Refused(string message) => new(message);
}
