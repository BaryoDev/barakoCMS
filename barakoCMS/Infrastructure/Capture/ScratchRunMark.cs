using barakoCMS.Infrastructure.Multitenancy;

namespace barakoCMS.Infrastructure.Capture;

/// <summary>
/// Which scratch tenant the code on this execution flow works for, so the one reader that cannot see a DI scope can
/// tell: <see cref="OutboundCaptureHandler"/>, which a pooled <c>HttpClient</c> handler chain holds.
/// </summary>
/// <remarks>
/// <para>
/// Armed where scratch work starts: <see cref="ScratchTenantRun"/> arms it around the delegate every scratch call
/// flows from, the workflow runner arms it around each attempt and each failure handler of a scratch tenant, and a
/// sender that is handed a tenant (the webhook, the CDN purge, the outbox transport) arms it for its own request.
/// It is a slug and only a slug. A slug that is not a scratch slug arms nothing, so a real tenant's flow never holds
/// a mark and pays one read of an <see cref="AsyncLocal{T}"/> in the handler.
/// </para>
/// <para>
/// The mark follows the execution context. Work that does not flow it has no mark: a thread started with
/// <see cref="ExecutionContext.SuppressFlow"/>, <c>UnsafeQueueUserWorkItem</c>, a timer made that way, and a hosted
/// service, which starts before any run. A request from such work is not captured by this handler. Code that can tell
/// whose tenant it works for arms the mark itself, as the senders above do, and code that cannot has to ask
/// <see cref="barakoCMS.Core.Interfaces.IOutboundCapture.Active"/> in its scope before it sends.
/// </para>
/// </remarks>
internal static class ScratchRunMark
{
    private static readonly AsyncLocal<string?> Mark = new();

    /// <summary>The scratch slug this flow works for, or null.</summary>
    public static string? Slug => Mark.Value;

    /// <summary>
    /// Marks the flow for <paramref name="slug"/> until the result is disposed. Does nothing for null and for a slug that is
    /// not a scratch slug, and then allocates nothing.
    /// </summary>
    public static Armed Arm(string? slug)
    {
        if (!ScratchTenants.IsScratch(slug))
        {
            return default;
        }

        var previous = Mark.Value;
        Mark.Value = slug;
        return new Armed(previous, true);
    }

    /// <summary>Puts back the mark the flow held before <see cref="Arm"/>.</summary>
    internal readonly struct Armed(string? previous, bool armed) : IDisposable
    {
        public void Dispose()
        {
            if (armed)
            {
                Mark.Value = previous;
            }
        }
    }
}
