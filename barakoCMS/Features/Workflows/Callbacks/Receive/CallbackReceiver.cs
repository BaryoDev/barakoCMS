using System.Text;
using System.Text.Json;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Workflows.Callbacks.Receive;

/// <summary>What the callback route answers.</summary>
internal enum CallbackStatus
{
    /// <summary>The run was resumed by this call.</summary>
    Received,

    /// <summary>An earlier call already resumed it. Nothing changed.</summary>
    AlreadyReceived,

    /// <summary>
    /// No open wait holds the id: it was never minted, belongs to another tenant, has run out, was voided by
    /// a retry, or its run has been stopped. All of these answer the same.
    /// </summary>
    Unknown,

    /// <summary>The body is not JSON and the step reads outputs from it. The run keeps waiting.</summary>
    BadBody,

    /// <summary>An output the step reads is missing, too long or holds the id. The run keeps waiting.</summary>
    OutputRefused,

    /// <summary>Other writers kept changing the run. Nothing changed, and the call can be made again.</summary>
    Busy,
}

internal sealed record CallbackAnswer(CallbackStatus Status, string? Problem = null);

/// <summary>
/// Takes a callback posted to the address a Request step minted, and resumes the run through the same
/// resume that a Wait step's signal and deadline use.
/// </summary>
/// <remarks>
/// <para>
/// The tenant is the one in the address. It is checked against the registry, and the lookup opens a session
/// for that tenant by name, so under database tenancy it reads that tenant's partition and no other. The
/// id is shaped (exactly 43 base64url characters) and hashed, and the hash is looked up on the key every
/// parked run is found by. A malformed id is looked up as a hash of nothing, so the work done does not say
/// whether the id was well formed.
/// </para>
/// <para>
/// A malformed or unknown id, an unregistered or paused tenant and a tenant that is not shaped like one
/// are answered before the database is read, or after a read that finds nothing. The tenant slug is public
/// elsewhere (the registry and the public profile route answer for it), so the time that tells a
/// registered tenant from an unregistered one is accepted, and no dummy query is made to hide it.
/// </para>
/// <para>
/// Every way the id can be wrong answers <see cref="CallbackStatus.Unknown"/>, and the hash is compared in
/// a fixed time. Only a caller holding a live id can tell the other answers apart, and the id is never
/// stored, logged or returned.
/// </para>
/// <para>
/// Single use is the wait's own resume: it is ended once, by this call, by the deadline or by a cancel, in
/// a write of the run that only one of them wins. A call that loses because another call ended the wait
/// answers <see cref="CallbackStatus.AlreadyReceived"/>. A lost write is read again and tried again.
/// </para>
/// </remarks>
internal sealed class CallbackReceiver(
    IDocumentStore store,
    IServiceProvider services,
    ITenantDomainSource domains,
    TenancyOptions tenancy)
{
    /// <summary>The largest body read. A larger one is refused before anything else is looked at.</summary>
    public const int MaxBodyBytes = 64 * 1024;

    private const int Rounds = 4;

    /// <summary>Hashed in place of a malformed id, so the lookup is made all the same.</summary>
    private const string NoSuchId = "-----------------------------------------";

    public async Task<CallbackAnswer> ReceiveAsync(string? tenant, string? id, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var hash = CallbackIds.Hash(CallbackIds.LooksLikeId(id) ? id! : NoSuchId);
        var tenantId = CallbackIds.LooksLikeTenant(tenant) ? await TenantIdAsync(tenant!, ct) : null;
        if (tenantId is null) return new CallbackAnswer(CallbackStatus.Unknown);

        var known = CallbackIds.LooksLikeId(id);
        Dictionary<string, string>? outputs = null;
        var read = false;

        for (var round = 0; round < Rounds; round++)
        {
            var open = await FindAsync(tenantId, hash, ct);
            if (open is null) return new CallbackAnswer(CallbackStatus.Unknown);
            if (open.Used) return new CallbackAnswer(CallbackStatus.AlreadyReceived);
            if (!open.Open || !known) return new CallbackAnswer(CallbackStatus.Unknown);

            if (!read)
            {
                var (values, refusal) = await OutputsAsync(tenantId, open.Attempt, body, id!, ct);
                if (refusal is not null) return refusal;
                outputs = values;
                read = true;
            }

            if (await ResumeAsync(tenantId, open.RunId, hash, outputs, ct)) return new CallbackAnswer(CallbackStatus.Received);
        }

        return new CallbackAnswer(CallbackStatus.Busy);
    }

    /// <summary>The Marten tenant id for a handle in the address, or null for one that may not be served.</summary>
    private async Task<string?> TenantIdAsync(string handle, CancellationToken ct)
    {
        var slug = handle.ToLowerInvariant();

        // The tenant is named in the path, so the middleware never sees it. A scratch tenant is reached by nobody, and
        // in Single mode the slug would otherwise be read as a partition of its own.
        if (ScratchTenants.IsScratch(slug))
        {
            return null;
        }

        var map = await domains.GetAsync(ct);

        if (map.PausedStatus(slug) is not null) return null;
        if (tenancy.IsMulti && !map.IsActiveTenant(slug)) return null;

        return TenantScopes.TenantIdFor(slug);
    }

    private sealed record Found(Guid RunId, WorkflowActionAttempt Attempt, bool Used, bool Open);

    private async Task<Found?> FindAsync(string tenantId, string hash, CancellationToken ct)
    {
        await using var read = store.QuerySession(tenantId);

        // Both reads are made for every id, found or not, so the work done does not say which it was.
        var waiting = await read.Query<WorkflowRun>().Where(r => r.ParkedKey == hash).Take(2).ToListAsync(ct);
        var ended = await read.Query<WorkflowRun>().Where(r => r.UsedCallbackKey == hash).Take(2).ToListAsync(ct);

        foreach (var run in waiting.Concat(ended))
        {
            var attempt = run.Actions.FirstOrDefault(a => a.Wait is { Kind: WorkflowWait.CallbackKind } w && CallbackIds.SameHash(w.Key, hash));
            if (attempt?.Wait is not { } wait) continue;

            var now = DateTimeOffset.UtcNow;
            var used = wait.ResumedBy == WorkflowResume.ConditionMet;
            var open = wait.ResumedBy is null
                && run.CancelledAt is null
                && wait.Deadline > now
                && attempt.Status is AttemptStatus.Parked or AttemptStatus.Running;

            return new Found(run.Id, attempt, used, open);
        }

        return null;
    }

    /// <summary>
    /// The values the step reads out of the body, by output name, or why the call is refused. Nothing is
    /// read when the step declares no output, and then the body can be anything within the size limit.
    /// </summary>
    private async Task<(Dictionary<string, string>? Outputs, CallbackAnswer? Refusal)> OutputsAsync(
        string tenantId, WorkflowActionAttempt attempt, ReadOnlyMemory<byte> body, string id, CancellationToken ct)
    {
        var capture = await CaptureAsync(tenantId, attempt, ct);
        if (capture is null) return (null, null);

        if (capture.Paths.Count > ActionOutputs.MaxCaptured)
        {
            return (null, new CallbackAnswer(
                CallbackStatus.OutputRefused, $"The step keeps {capture.Paths.Count} outputs, and at most {ActionOutputs.MaxCaptured} are read."));
        }

        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(body.Span);
            using var _ = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            return (null, new CallbackAnswer(CallbackStatus.BadBody, "The body must be JSON."));
        }

        var (outputs, problem) = ResponseOutputs.Extract(text, capture, [id]);

        return problem is null
            ? (outputs, null)
            : (null, new CallbackAnswer(CallbackStatus.OutputRefused, problem));
    }

    /// <summary>What a Request step keeps from the body: the request's declared outputs the step captures, within the bounds.</summary>
    private async Task<ResponseCapture?> CaptureAsync(string tenantId, WorkflowActionAttempt attempt, CancellationToken ct)
    {
        // Only a Request declares outputs to read. A Webhook or a Publish step that carries capture
        // parameters resumes with none, and its body is not read.
        if (attempt.ActionType != "Request" || attempt.Capture.Count == 0)
        {
            return null;
        }

        var slug = CallbackAttempts.Option(attempt.Parameters, "Request");
        if (string.IsNullOrWhiteSpace(slug)) return null;

        await using var read = store.QuerySession(tenantId);
        var definition = await read.Query<RequestDefinition>().Live().FirstOrDefaultAsync(r => r.Slug == slug, ct);
        if (definition is null) return null;

        var kept = attempt.Capture.Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var paths = definition.Outputs?.Where(o => kept.Contains(o.Key)).ToDictionary(o => o.Key, o => o.Value, StringComparer.Ordinal);
        if (paths is not { Count: > 0 }) return null;

        var declared = ResponseCapture.From(definition)!;
        return declared with { Paths = paths, MaxValueLength = Math.Min(declared.MaxValueLength, ActionOutputs.MaxValueLength) };
    }

    /// <summary>One resume, through the one that ends a Wait step's wait, in the scope of the tenant in the address.</summary>
    private async Task<bool> ResumeAsync(string tenantId, Guid runId, string hash, Dictionary<string, string>? outputs, CancellationToken ct)
    {
        using var scope = services.CreateScopeForTenant(tenantId);
        var waits = scope.ServiceProvider.GetRequiredService<WorkflowWaits>();

        return await waits.ResumeAsync(
            runId, WorkflowResume.ConditionMet,
            // Single use is not asked of this predicate: WorkflowRun.Resume refuses a wait that has been resumed.
            w => w.Kind == WorkflowWait.CallbackKind && w.Deadline > DateTimeOffset.UtcNow
                 && CallbackIds.SameHash(w.Key, hash),
            ct,
            w => w.Received = outputs);
    }
}
