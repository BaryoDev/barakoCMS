using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows.Callbacks;

/// <summary>
/// A Request, Webhook or Publish step that resumes on a callback: how the runner reads its options, mints
/// the address before the send, and keeps the wait on the attempt through the send's outcome.
/// </summary>
/// <remarks>
/// The wait is an ordinary <see cref="WorkflowWait"/> of kind <see cref="WorkflowWait.CallbackKind"/> on the
/// attempt, so the step parks and resumes through the same path as a Wait step: the runner parks it, the
/// deadline claim ends it, and a resume is one write of the run. The key is the hash of the address, and
/// the address is not stored. The wait is written onto the attempt while it is still running, in its own
/// save before the request goes out, so a callback that arrives before the send records its outcome finds
/// the wait and is kept.
/// </remarks>
internal static class CallbackAttempts
{
    public const string ResumeOnParameter = "ResumeOn";
    public const string TimeoutParameter = "Timeout";
    public const string OnTimeoutParameter = "OnTimeout";
    public const string CallbackValue = "callback";

    private const int Tries = 3;

    /// <summary>The step option as the author wrote it, in any casing of the name, or null.</summary>
    public static string? Option(IReadOnlyDictionary<string, string>? parameters, string name)
    {
        if (parameters is null) return null;

        foreach (var (key, value) in parameters)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return value;
        }

        return null;
    }

    /// <summary>The step types that may resume on a callback, as the registry names them.</summary>
    public static readonly IReadOnlyList<string> ResumingTypes = ["Request", "Webhook", "Publish"];

    /// <summary>
    /// Whether a step of this type may name <c>ResumeOn</c>. The type is matched exactly, as the runner
    /// looks a step's type up, so this is the one answer everywhere it is asked.
    /// </summary>
    public static bool CanResumeOnCallback(string? actionType) =>
        ResumingTypes.Any(type => string.Equals(type, actionType, StringComparison.Ordinal));

    /// <summary>
    /// Whether a step of a type that may resume on a callback names a <c>ResumeOn</c> at all, which only
    /// <c>callback</c> may be.
    /// </summary>
    public static bool NamesResumeOn(string? actionType, IReadOnlyDictionary<string, string>? parameters) =>
        CanResumeOnCallback(actionType)
        && !string.IsNullOrWhiteSpace(Option(parameters, ResumeOnParameter));

    /// <summary>Whether a step resumes on a callback.</summary>
    public static bool WantsCallback(string? actionType, IReadOnlyDictionary<string, string>? parameters) =>
        NamesResumeOn(actionType, parameters)
        && string.Equals(Option(parameters, ResumeOnParameter)!.Trim(), CallbackValue, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Every spelling of the address and the id that a delivery row must not keep, whether the receiver
    /// echoes them back as written, with the slashes escaped as JSON may write them, or URL-encoded.
    /// </summary>
    public static IReadOnlyCollection<string> Secrets(CallbackHandoff handoff) =>
        [.. new[]
        {
            handoff.Id,
            handoff.Url,
            handoff.Url.Replace("/", "\\/", StringComparison.Ordinal),
            Uri.EscapeDataString(handoff.Url),
        }.Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The idempotency key to send with a callback address: the runner's key and a digest of the address's
    /// hash, so a send that mints a new address carries a new key. The digest is not the stored hash.
    /// </summary>
    public static string KeyFor(string key, CallbackHandoff handoff) =>
        $"{key}-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(handoff.Hash)))[..16]}";

    /// <summary>Whether the attempt holds a callback wait that a callback has already ended.</summary>
    public static bool IsResumed(WorkflowActionAttempt attempt) =>
        attempt.Wait is { Kind: WorkflowWait.CallbackKind, ResumedBy: not null };

    /// <summary>
    /// Whether the callback came in before the send was recorded: the step asks to park on the wait the
    /// attempt already holds, and a callback has ended it. The attempt then goes to Pending, not Parked.
    /// </summary>
    public static bool ResumedBeforeParking(WorkflowActionAttempt attempt, WorkflowWait asked) =>
        IsResumed(attempt) && string.Equals(attempt.Wait!.Key, asked.Key, StringComparison.Ordinal);

    /// <summary>
    /// What the attempt keeps of its callback wait once the step has an outcome other than parking. A wait
    /// no callback ever ended is dropped, so a send that is tried again mints a new address and the old
    /// one is void. A wait a callback ended stays, so the second half of the step does not send again.
    /// </summary>
    public static void Settle(WorkflowActionAttempt attempt, AttemptStatus outcome)
    {
        if (attempt.Wait is not { Kind: WorkflowWait.CallbackKind } wait) return;

        if (wait.ResumedBy is null)
        {
            attempt.Wait = null;
            return;
        }

        if (outcome == AttemptStatus.Succeeded) wait.Received = null;
    }

    /// <summary>The outcome of minting: the address, or why the step may not send.</summary>
    internal sealed record Minted(CallbackHandoff? Handoff, string? Refusal, bool Retryable)
    {
        public static Minted Refused(string refusal, bool retryable) => new(null, refusal, retryable);
    }

    /// <summary>
    /// Mints the address for one send and commits its hash and expiry on the running attempt, in a save of
    /// its own, before anything is sent. Minting again for the same attempt replaces the hash, which voids
    /// the address a lost earlier try held.
    /// </summary>
    /// <remarks>
    /// Refused, with nothing sent, when the options are wrong, the deployment has no public URL, the tenant
    /// already has as many runs waiting as it may, or the attempt no longer holds its lease.
    ///
    /// With a <paramref name="ring"/> the id is derived from it and a nonce, for a step whose message is
    /// sent later by the outbox and so cannot hold the id until then. Without one the id is random.
    /// </remarks>
    public static async Task<Minted> MintAsync(
        IDocumentStore store, IConfiguration config, string tenantId, Guid runId, int ordinal, string node,
        IReadOnlyDictionary<string, string> parameters, CancellationToken ct, bool allowPlainHttp = false, KeyRing? ring = null)
    {
        if (!WorkflowWaitLimits.TryParseTimeout(Option(parameters, TimeoutParameter), out var timeout, out var problem))
        {
            return Minted.Refused(problem!, retryable: false);
        }

        if (BaseUrl(config, allowPlainHttp) is not { } baseUrl)
        {
            return Minted.Refused(
                $"A callback address needs the deployment's public URL, and {CanonicalHost.BaseUrlKey} is not set to an absolute https URL. "
                + "(http is accepted only in Development, since the address travels in clear text.)",
                retryable: false);
        }

        var limit = WorkflowWaitLimits.MaxWaitingRuns(config);
        await using (var read = store.QuerySession(tenantId))
        {
            var waiting = await read.Query<WorkflowRun>().CountAsync(r => r.Status == RunStatus.Parked, ct);
            if (waiting >= limit)
            {
                return Minted.Refused(
                    $"This tenant already has {limit} runs waiting, the most it may have, so this step did not send.", retryable: true);
            }
        }

        var slug = TenantScopes.SlugFor(tenantId);
        var (id, nonce) = ring is null ? (CallbackIds.NewId(), (string?)null) : NewDerivedId(ring, slug, runId, ordinal);
        if (id is null)
        {
            return Minted.Refused("No key is configured to derive a callback address from.", retryable: false);
        }

        var hash = CallbackIds.Hash(id);
        var expiresAt = DateTimeOffset.UtcNow + timeout;
        var wait = new WorkflowWait
        {
            Kind = WorkflowWait.CallbackKind,
            Key = hash,
            Description = "A callback from the service this step sent its request to.",
            Deadline = expiresAt,
        };

        if (await SaveWaitAsync(store, tenantId, runId, ordinal, node, wait, ct) is { } refusal)
        {
            return Minted.Refused(refusal, retryable: true);
        }

        var handoff = new CallbackHandoff(id, hash, expiresAt, CallbackIds.UrlFor(baseUrl, slug, id))
        {
            Derived = nonce is null ? null : new DerivedCallback(nonce, CallbackIds.RouteFor(baseUrl, slug), ordinal),
        };

        return new Minted(handoff, null, false);
    }

    /// <summary>Commits the wait on the running attempt, read again after a write conflict. Null when saved, else why not.</summary>
    private static async Task<string?> SaveWaitAsync(
        IDocumentStore store, string tenantId, Guid runId, int ordinal, string node, WorkflowWait wait, CancellationToken ct)
    {
        for (var tries = 0; tries < Tries; tries++)
        {
            await using var session = store.LightweightSession(tenantId);

            var run = await session.LoadAsync<WorkflowRun>(runId, ct);
            var attempt = run?.Actions.FirstOrDefault(a => a.Ordinal == ordinal);

            if (run is null || attempt is null || attempt.Status != AttemptStatus.Running || attempt.LeasedBy != node || run.CancelledAt is not null)
            {
                return "The step no longer holds its lease, so it did not send.";
            }

            attempt.Wait = wait;
            run.Recompute();
            session.Update(run);

            try
            {
                await session.SaveChangesAsync(ct);
                return null;
            }
            catch (Exception ex) when (ConcurrencyConflict.Is(ex))
            {
                // The run was written between the read and the save. Read it again.
            }
        }

        return "The run was changing while the callback address was being saved, so the step did not send.";
    }

    private static (string? Id, string? Nonce) NewDerivedId(KeyRing ring, string tenantSlug, Guid runId, int ordinal)
    {
        var nonce = CallbackIds.NewNonce();
        return (CallbackIds.Derive(ring, tenantSlug, runId, ordinal, nonce).FirstOrDefault(), nonce);
    }

    internal static string? BaseUrl(IConfiguration config, bool allowPlainHttp)
    {
        var value = config[CanonicalHost.BaseUrlKey]?.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;

        return uri.Scheme == Uri.UriSchemeHttps || (allowPlainHttp && uri.Scheme == Uri.UriSchemeHttp) ? value!.TrimEnd('/') : null;
    }
}
