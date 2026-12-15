using System.Text.Json;
using barakoCMS.Core.Interfaces;

namespace barakoCMS.Modules;

/// <summary>
/// A kind of expected outcome a module adds to the <c>expect</c> part of a test case. A case that uses it carries the
/// kind's key in <c>expect</c>, with any JSON value.
/// </summary>
/// <remarks>
/// <para>
/// Core calls <see cref="Validate"/> when the case is planned and <see cref="JudgeAsync"/> once the event and the
/// workflows it started have ended, in a scratch tenant. Neither gets a service, a session or a tenant: a kind is
/// handed the value of the case, and what the run did, and answers in plain data.
/// </para>
/// <para>
/// A kind that throws, or does not end within the time a case has, fails the case with a sentence core wrote. Its
/// exception text is not returned, stored or logged (core logs the type name only). Every sentence a kind returns is
/// cleaned of credentials and cut before it is kept, and a kind may return at most 10 differences.
/// </para>
/// <para>
/// The same instance judges every case of every run, possibly at once, so it keeps no state of a case.
/// </para>
/// </remarks>
public interface IConfigTestExpectation
{
    /// <summary>
    /// Checks the value a case gives under this kind. Called when a document with the case is planned or applied, and
    /// when a run reads it. Return one sentence for each problem and an empty list when the value is fine. No tenant,
    /// no network and no clock: the answer depends on the value alone. It runs inline when a case is planned and has no time
    /// limit of its own, so keep it cheap.
    /// </summary>
    IReadOnlyList<string> Validate(JsonElement value);

    /// <summary>Judges the value against what the run did. Return the differences, and an empty list when the case got what it expected.</summary>
    Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct);
}

/// <summary>One difference between what a case expected and what the run did.</summary>
/// <param name="Expected">What the case expected, in a sentence.</param>
/// <param name="Actual">What happened instead, in a sentence.</param>
/// <param name="Path">Where in the kind's value the difference is, such as <c>[0].count</c>. Left out when it is the value as a whole.</param>
public sealed record ConfigTestDifference(string Expected, string Actual, string? Path = null);

/// <summary>What a case did, as far as a kind may read it. Every text is cleaned and cut by core before it gets here.</summary>
/// <param name="Captured">What the run would have sent or stored, oldest first, as the capture kept it: emails, SMS, requests and the items a module's own event recorded, then the entries, messages and builds the case left.</param>
/// <param name="Runs">The workflow runs the case started.</param>
/// <param name="Entries">What each entry the case gave or saved is in, by its ref.</param>
public sealed record ConfigTestJudgement(
    IReadOnlyList<CapturedOutbound> Captured,
    IReadOnlyList<ConfigTestRunSummary> Runs,
    IReadOnlyDictionary<string, ConfigTestEntryState> Entries);

/// <summary>A workflow run a case started.</summary>
/// <param name="Workflow">The workflow's name.</param>
/// <param name="Status">How the run ended, such as <c>Succeeded</c>.</param>
/// <param name="Steps">Its steps, in order.</param>
public sealed record ConfigTestRunSummary(string Workflow, string Status, IReadOnlyList<ConfigTestStepSummary> Steps);

/// <summary>One step of a workflow run.</summary>
/// <param name="Type">The action's type.</param>
/// <param name="Status">How the step ended.</param>
/// <param name="Error">Why the step failed, when it did.</param>
public sealed record ConfigTestStepSummary(string Type, string Status, string? Error);

/// <summary>Where an entry of a case is, once the workflows have run.</summary>
/// <param name="State">Its lifecycle state, when its type has one.</param>
/// <param name="Status">Its status, such as <c>Draft</c>.</param>
public sealed record ConfigTestEntryState(string? State, string Status);
