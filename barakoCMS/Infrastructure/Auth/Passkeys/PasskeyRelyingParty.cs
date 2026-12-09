using Fido2NetLib;
using barakoCMS.Infrastructure.Security;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>
/// Builds the WebAuthn relying party this deployment is: the id a passkey is bound to and the
/// origins a browser may start a ceremony from.
/// </summary>
/// <remarks>
/// <c>Passkeys:RpId</c> and <c>Passkeys:Origins</c> set them. Left out, both come from the public URL
/// the deployment already knows (<c>App:BaseUrl</c>, or the request host when <c>AllowedHosts</c> names
/// the hosts): the origin is that URL's scheme, host and port, and the id is its host. With neither
/// set and no public URL, passkeys are not available and the sign-in methods list leaves them out.
/// A passkey is bound to the id, so changing it after people registered passkeys strands them.
/// </remarks>
internal sealed class PasskeyRelyingParty(IConfiguration config)
{
    public const string RpIdKey = "Passkeys:RpId";
    public const string OriginsKey = "Passkeys:Origins";
    public const string RpNameKey = "Passkeys:RpName";

    /// <summary>How long the browser is told to wait for the person, in milliseconds.</summary>
    public const uint TimeoutMs = 120_000;

    /// <summary>The ceremony settings for this request, or null when no id or origin can be worked out.</summary>
    public IFido2? For(HttpRequest request) => Resolve(request) is { } settings ? new Fido2(settings) : null;

    public bool IsAvailable(HttpRequest request) => Resolve(request) is not null;

    private Fido2Configuration? Resolve(HttpRequest request)
    {
        var origins = config.GetSection(OriginsKey).GetChildren()
            .Select(c => c.Value?.Trim().TrimEnd('/'))
            .Where(o => !string.IsNullOrEmpty(o))
            .Select(o => o!)
            .ToList();
        var rpId = config[RpIdKey]?.Trim();

        if (origins.Count == 0 || string.IsNullOrEmpty(rpId))
        {
            var derived = PublicUri(request);
            if (derived is null)
            {
                return null;
            }

            if (origins.Count == 0)
            {
                origins.Add(derived.GetLeftPart(UriPartial.Authority));
            }

            if (string.IsNullOrEmpty(rpId))
            {
                rpId = derived.Host;
            }
        }

        return new Fido2Configuration
        {
            RPID = rpId,
            RPName = config[RpNameKey] is { Length: > 0 } name ? name : config["Branding:AppName"] ?? "BarakoCMS",
            Origins = origins.ToHashSet(StringComparer.Ordinal),
            Timeout = TimeoutMs,
        };
    }

    private Uri? PublicUri(HttpRequest request)
    {
        try
        {
            var baseUrl = CanonicalHost.BaseUrl(config, request);
            return baseUrl is not null && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ? uri : null;
        }
        catch (InvalidOperationException)
        {
            // A configured value that is not an absolute URL. Other features say so; here it means no passkeys.
            return null;
        }
    }
}
