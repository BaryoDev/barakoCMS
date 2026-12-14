using System.Text.Json;

namespace barakoCMS.Modules;

/// <summary>
/// A kind of <c>when</c> event a module adds to a test case. A case that uses it writes the kind's name in
/// <c>when.event</c> and the kind's own fields beside it. It takes no field core's own events use (<c>entry</c>,
/// <c>type</c>, <c>data</c>, <c>transition</c> and <c>now</c>).
/// </summary>
/// <remarks>
/// <para>
/// The event is raised in the scratch tenant of the run, through <see cref="IConfigTestEventContext"/> and nothing
/// else: there is no service provider, no session and no tenant in it, so core hands it no real tenant and no real
/// sender. What it saves, queues or records is captured as a save, a transition or a schedule sweep is. When it
/// returns, core drains the workflows it queued within the same bounds, and judges the case.
/// </para>
/// <para>
/// A kind that throws, or does not end within the time a case has, fails the case with a sentence core wrote. Its
/// exception text is not returned, stored or logged (core logs the type name only). Every sentence it returns is
/// cleaned of credentials and cut. The same instance raises the event for every case, possibly at once, so it keeps no
/// state of a case.
/// </para>
/// <para>
/// Core stops waiting for a call at the time a case has, a call that blocks its thread included, and ends the context then:
/// a call the event makes afterwards throws <see cref="ObjectDisposedException"/> and saves nothing. A thread the module
/// blocks and never frees stays the module's until the host restarts. The event has the time of a case to itself, the
/// kinds judged after the workflows have run share one more, and a call is not started when none of it is left or when the
/// tenant (4) or the host (16) has that many calls still going that core stopped waiting for.
/// </para>
/// </remarks>
public interface IConfigTestEvent
{
    /// <summary>
    /// Checks the fields a case gives, as a JSON object of the kind's own fields. Called when the case is planned. Return
    /// one sentence for each problem and an empty list when they are fine. No tenant, no network and no clock. It runs inline
    /// when a case is planned and has no time limit of its own, so keep it cheap.
    /// </summary>
    IReadOnlyList<string> Validate(JsonElement fields);

    /// <summary>Raises the event in the scratch tenant. Null when it was raised, and otherwise a sentence that says why it was not.</summary>
    Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct);
}

/// <summary>
/// What an event may do, and all it may do: the scratch tenant of the run, and nothing else. Calls go one at a time: a call
/// made while another is going on waits for it.
/// </summary>
public interface IConfigTestEventContext
{
    /// <summary>The kind's own fields of the case, as a JSON object.</summary>
    JsonElement Fields { get; }

    /// <summary>The id of an entry the case gave or an earlier call saved, by its ref. Null when there is none.</summary>
    Guid? EntryId(string name);

    /// <summary>
    /// Saves an entry as the system actor, through the checks a save faces, in the scratch tenant. Nothing is queued:
    /// call <see cref="QueueWorkflowsAsync"/> for that.
    /// </summary>
    /// <param name="name">The ref later calls and the case use for the entry. It may not be one in use.</param>
    /// <param name="type">The content type.</param>
    /// <param name="data">The values, as a request body would carry them.</param>
    Task<ConfigTestSaveResult> SaveEntryAsync(string name, string type, IReadOnlyDictionary<string, object?> data, CancellationToken ct);

    /// <summary>
    /// Queues the workflows that fire for <paramref name="trigger"/> on an entry of the scratch tenant, such as
    /// <c>Created</c>, <c>Updated</c> or <c>transition:Pay</c>. Core drains them when the event returns.
    /// </summary>
    Task QueueWorkflowsAsync(Guid entryId, string trigger, CancellationToken ct);

    /// <summary>
    /// Keeps an item in the capture of the run, for an expectation to read, as <see cref="barakoCMS.Core.Interfaces.IOutboundCapture.Record"/> does.
    /// False when the bounds were reached, or when the kind is over 100 characters, the item has more than 20 fields or a
    /// field name is over 100 characters. Record no credential.
    /// </summary>
    bool Record(string kind, IReadOnlyDictionary<string, string?> fields);
}

/// <summary>What saving an entry came to.</summary>
/// <param name="Id">The entry's id, or null when the save was refused.</param>
/// <param name="Refusal">Why it was refused, in the checks' own words, cleaned and cut.</param>
public sealed record ConfigTestSaveResult(Guid? Id, string? Refusal);
