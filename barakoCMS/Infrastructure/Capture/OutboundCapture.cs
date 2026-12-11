using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Multitenancy;

namespace barakoCMS.Infrastructure.Capture;

/// <summary>
/// The capture a scope sees. It is on when the scope's tenant is a scratch tenant, and also when the tenant cannot
/// be read, so a scope that cannot say whose it is sends nothing.
/// </summary>
/// <remarks>
/// The tenant is read from the scope's <see cref="TenantContext"/>, each time it is asked. Nothing a caller holds
/// switches it. A scratch scope is made by <c>CreateScopeForTenant</c>, which names the slug before anything else
/// resolves, and the HTTP edge refuses a scratch slug, so the slug a seam was resolved under is the one it is used
/// under. What it holds lives in a <see cref="CaptureState"/>: the one <see cref="OutboundCaptureRegistry"/> keeps for
/// the slug while a run is open, so every scope of the run shares it, and otherwise one this scope owns.
/// </remarks>
internal sealed class OutboundCapture : IOutboundCapture
{
    /// <summary>What <see cref="Tenant"/> says when the tenant of the scope cannot be read.</summary>
    internal const string UnknownTenant = "unknown";

    private readonly TenantContext? _tenant;
    private readonly CaptureState _state;

    internal OutboundCapture(TenantContext? tenant, CaptureState? state = null)
    {
        _tenant = tenant;
        _state = state ?? new CaptureState();
    }

    /// <summary>
    /// The capture for the scope <paramref name="services"/> belongs to. A tenant that cannot be resolved leaves it
    /// capturing. A scratch slug with a run open takes the run's state, and any other scope keeps its own.
    /// </summary>
    public static OutboundCapture For(IServiceProvider services)
    {
        TenantContext? tenant;

        try
        {
            tenant = services.GetService(typeof(TenantContext)) as TenantContext;
        }
        catch (Exception)
        {
            tenant = null;
        }

        var shared = tenant?.Slug is { } slug && ScratchTenants.IsScratch(slug)
            ? services.GetService(typeof(OutboundCaptureRegistry)) is OutboundCaptureRegistry registry ? registry.Find(slug) : null
            : null;

        return new OutboundCapture(tenant, shared);
    }

    public bool Active => _tenant?.Slug is not { } slug || ScratchTenants.IsScratch(slug);

    public string Tenant => _tenant?.Slug ?? UnknownTenant;

    public IReadOnlyList<CapturedOutbound> Items => _state.Items;

    public bool Truncated => _state.Truncated;

    public bool Record(string kind, IReadOnlyDictionary<string, string?> fields)
    {
        if (!Active)
        {
            return false;
        }

        return _state.Add(string.IsNullOrWhiteSpace(kind) ? "unknown" : kind, Tenant, fields);
    }

    public void SetResponse(string key, CannedResponse response)
    {
        if (!Active || string.IsNullOrEmpty(key) || response is null)
        {
            return;
        }

        _state.SetResponse(key, response);
    }

    public CannedResponse ResponseFor(string key) => _state.ResponseFor(key);

    /// <summary>Forgets the items, the answers and the flag, so the next case of a run starts from nothing.</summary>
    internal void Reset() => _state.Reset();

    /// <summary>The longest start of <paramref name="text"/> that is at most <paramref name="maxBytes"/> UTF-8 bytes and splits no character.</summary>
    internal static string CutTo(string text, int maxBytes)
    {
        if (maxBytes <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxBytes / 3 || Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var bytes = 0;
        var end = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > maxBytes)
            {
                break;
            }

            end += rune.Utf16SequenceLength;
        }

        return text[..end];
    }
}
