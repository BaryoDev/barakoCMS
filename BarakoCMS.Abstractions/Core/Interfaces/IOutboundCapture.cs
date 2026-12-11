namespace barakoCMS.Core.Interfaces;

/// <summary>
/// What a scratch tenant's scopes record instead of sending.
/// </summary>
/// <remarks>
/// <para>
/// <b>The scope's tenant decides.</b> <see cref="Active"/> is true when the tenant of the scope is a
/// scratch tenant (<c>ScratchTenants.IsScratch</c>), and also when the tenant of the scope cannot be
/// read, because nothing may leave the process for a tenant that is not known. A caller cannot turn it
/// on or off. A scope made by <c>CreateScopeForTenant</c> for a scratch slug is capturing from its first
/// resolve.
/// </para>
/// <para>
/// <b>What core swaps.</b> The email service, the SMS service, the connector sender and fetcher and
/// the file store resolve to a capturing implementation in a scratch scope. Every other scope gets
/// the registered service, the same instance as before. A module that sends from its own code, with
/// its own client, is not covered: it asks <see cref="Active"/> and calls <see cref="Record"/> instead
/// of sending.
/// </para>
/// <para>
/// <b>Bounded.</b> A capture holds at most <see cref="OutboundCaptureLimits.MaxItems"/> items and
/// <see cref="OutboundCaptureLimits.MaxBytes"/> bytes of text. An item that would pass either is cut or
/// dropped and <see cref="Truncated"/> turns true. Nothing throws at the bound. The canned answers are
/// counted apart: at most <see cref="OutboundCaptureLimits.MaxResponses"/> of them, each body cut at
/// <see cref="OutboundCaptureLimits.MaxFieldBytes"/>, and none of it counts against the bytes of the items.
/// </para>
/// <para>
/// <b>Never a secret.</b> Core records no credential, no authorization header and no API key. A module
/// that records its own items leaves them out as well.
/// </para>
/// <para>
/// <b>Per run.</b> A run is one scratch tenant. Every scope the run opens for that tenant reads and writes
/// the same items, answers and bounds, so what an earlier scope of the run recorded is still there for a
/// later one. A scratch scope opened with no run behind it keeps its own. Another tenant, and another run,
/// never reads them.
/// </para>
/// </remarks>
public interface IOutboundCapture
{
    /// <summary>
    /// True when this scope must not send anything out of the process: its tenant is a scratch tenant,
    /// or cannot be read.
    /// </summary>
    bool Active { get; }

    /// <summary>The tenant slug of the scope, or <c>unknown</c> when it could not be read.</summary>
    string Tenant { get; }

    /// <summary>
    /// Keeps one item, when <see cref="Active"/>. Returns false when nothing was kept: the scope is not
    /// capturing, or the bounds were reached. Never throws.
    /// </summary>
    /// <param name="kind">What was captured, such as <c>email</c>, <c>sms</c>, <c>request</c>, <c>fetch</c> or <c>file</c>.</param>
    /// <param name="fields">The text of the item. Null values are kept as null.</param>
    bool Record(string kind, IReadOnlyDictionary<string, string?> fields);

    /// <summary>What was captured so far, oldest first. A copy: later items do not change it.</summary>
    IReadOnlyList<CapturedOutbound> Items { get; }

    /// <summary>True once an item was dropped or cut at a bound.</summary>
    bool Truncated { get; }

    /// <summary>
    /// Sets the answer a captured request gets back, for the request or connector named by
    /// <paramref name="key"/>. Does nothing when the scope is not capturing.
    /// </summary>
    void SetResponse(string key, CannedResponse response);

    /// <summary>
    /// The answer set for <paramref name="key"/>, or 200 with an empty body when none was set.
    /// </summary>
    CannedResponse ResponseFor(string key);
}

/// <summary>One thing a capturing scope was asked to send.</summary>
/// <param name="Kind">What it is: <c>email</c>, <c>sms</c>, <c>request</c>, <c>fetch</c>, <c>file</c> or a module's own.</param>
/// <param name="Tenant">The slug of the scope that recorded it.</param>
/// <param name="Fields">The text of it, by name. Bodies and values are cut at <see cref="OutboundCaptureLimits.MaxFieldBytes"/>.</param>
public sealed record CapturedOutbound(string Kind, string Tenant, IReadOnlyDictionary<string, string?> Fields);

/// <summary>What a captured request answers: a status and a body.</summary>
public sealed record CannedResponse(int Status, string? Body)
{
    /// <summary>The answer when none was set: 200 and an empty body.</summary>
    public static CannedResponse Default { get; } = new(200, string.Empty);
}

/// <summary>The bounds of one capture, which is one run's.</summary>
public static class OutboundCaptureLimits
{
    /// <summary>Most items one capture keeps. The next one is dropped and <see cref="IOutboundCapture.Truncated"/> turns true.</summary>
    public const int MaxItems = 100;

    /// <summary>The default most UTF-8 bytes of text, over every field of every item. A field that would pass it is cut to what is left.</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>Most UTF-8 bytes of one field, so one body cannot use the whole budget. A longer one is cut.</summary>
    public const int MaxFieldBytes = 64 * 1024;

    /// <summary>Most canned answers one capture holds, outside <see cref="MaxBytes"/>. Another key is ignored.</summary>
    public const int MaxResponses = 50;
}
