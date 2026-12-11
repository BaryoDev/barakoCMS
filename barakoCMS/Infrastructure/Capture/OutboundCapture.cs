using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Multitenancy;

namespace barakoCMS.Infrastructure.Capture;

/// <summary>
/// The capture of one scope. It is on when the scope's tenant is a scratch tenant, and also when the tenant cannot
/// be read, so a scope that cannot say whose it is sends nothing.
/// </summary>
/// <remarks>
/// The tenant is read from the scope's <see cref="TenantContext"/>, each time it is asked. Nothing a caller holds
/// switches it. A scratch scope is made by <c>CreateScopeForTenant</c>, which names the slug before anything else
/// resolves, and the HTTP edge refuses a scratch slug, so the slug a seam was resolved under is the one it is used
/// under.
/// </remarks>
internal sealed class OutboundCapture : IOutboundCapture
{
    /// <summary>What <see cref="Tenant"/> says when the tenant of the scope cannot be read.</summary>
    internal const string UnknownTenant = "unknown";

    private readonly TenantContext? _tenant;
    private readonly object _gate = new();
    private readonly List<CapturedOutbound> _items = [];
    private readonly Dictionary<string, CannedResponse> _responses = new(StringComparer.Ordinal);
    private int _bytes;
    private bool _truncated;

    internal OutboundCapture(TenantContext? tenant) => _tenant = tenant;

    /// <summary>The capture for the scope <paramref name="services"/> belongs to. A tenant that cannot be resolved leaves it capturing.</summary>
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

        return new OutboundCapture(tenant);
    }

    public bool Active => _tenant?.Slug is not { } slug || ScratchTenants.IsScratch(slug);

    public string Tenant => _tenant?.Slug ?? UnknownTenant;

    public IReadOnlyList<CapturedOutbound> Items
    {
        get
        {
            lock (_gate)
            {
                return [.. _items];
            }
        }
    }

    public bool Truncated
    {
        get
        {
            lock (_gate)
            {
                return _truncated;
            }
        }
    }

    public bool Record(string kind, IReadOnlyDictionary<string, string?> fields)
    {
        if (!Active)
        {
            return false;
        }

        var tenant = Tenant;

        lock (_gate)
        {
            if (_items.Count >= OutboundCaptureLimits.MaxItems || _bytes >= OutboundCaptureLimits.MaxBytes)
            {
                _truncated = true;
                return false;
            }

            var kept = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (name, value) in fields ?? new Dictionary<string, string?>())
            {
                var room = Math.Min(OutboundCaptureLimits.MaxFieldBytes, OutboundCaptureLimits.MaxBytes - _bytes);
                var text = value is null ? null : CutTo(value, room);
                _truncated |= text is not null && text.Length < value!.Length;
                _bytes += text is null ? 0 : Encoding.UTF8.GetByteCount(text);
                kept[name] = text;
            }

            _items.Add(new CapturedOutbound(string.IsNullOrWhiteSpace(kind) ? "unknown" : kind, tenant, kept));
            return true;
        }
    }

    public void SetResponse(string key, CannedResponse response)
    {
        if (!Active || string.IsNullOrEmpty(key) || response is null)
        {
            return;
        }

        lock (_gate)
        {
            if (_responses.Count >= OutboundCaptureLimits.MaxResponses && !_responses.ContainsKey(key))
            {
                return;
            }

            _responses[key] = response with { Body = response.Body is null ? null : CutTo(response.Body, OutboundCaptureLimits.MaxFieldBytes) };
        }
    }

    public CannedResponse ResponseFor(string key)
    {
        lock (_gate)
        {
            return key is not null && _responses.TryGetValue(key, out var response) ? response : CannedResponse.Default;
        }
    }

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
