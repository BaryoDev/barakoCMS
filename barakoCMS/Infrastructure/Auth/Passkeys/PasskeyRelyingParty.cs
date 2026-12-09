using Fido2NetLib;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>
/// Builds the WebAuthn relying party this deployment is: the id a passkey is bound to and the
/// origins a browser may start a ceremony from.
/// </summary>
/// <remarks>
/// <c>Passkeys:RpId</c> and <c>Passkeys:Origins</c> set them. Left out, both come from
/// <c>App:BaseUrl</c>: the origin is that URL's scheme, host and port, and the id is its host. The
/// request's <c>Host</c> header is never used, because under the shipped <c>AllowedHosts</c> of
/// <c>*</c> the caller chooses it. With no <c>App:BaseUrl</c> and no settings, or with a setting that is
/// not a usable value, passkeys are unavailable: the routes answer 503 and the sign-in methods list
/// leaves them out. A bad value is logged once with the name of the setting, and at start by
/// <see cref="PasskeySettingsCheck"/>. A passkey is bound to the id, so changing it after people
/// registered passkeys strands them.
/// </remarks>
internal sealed class PasskeyRelyingParty(IConfiguration config, ILogger<PasskeyRelyingParty> logger)
{
    public const string RpIdKey = "Passkeys:RpId";
    public const string OriginsKey = "Passkeys:Origins";
    public const string RpNameKey = "Passkeys:RpName";
    public const string EnabledKey = "Passkeys:Enabled";

    /// <summary>How long the browser is told to wait for the person, in milliseconds.</summary>
    public const uint TimeoutMs = 120_000;

    private readonly object _gate = new();
    private string? _lastLogged;

    /// <summary>The ceremony library for this deployment, or null when no usable id and origin can be worked out.</summary>
    public IFido2? For()
    {
        var settings = Resolve(out var problems);
        Log(problems);
        if (settings is null)
        {
            return null;
        }

        try
        {
            return new Fido2(settings);
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException or InvalidOperationException)
        {
            Log([$"{OriginsKey} or {RpIdKey} was refused by the passkey library ({ex.GetType().Name}). Passkeys are off."]);
            return null;
        }
    }

    public bool IsAvailable() => For() is not null;

    /// <summary>Whether the deployment turned passkeys on for the default tenant. Tenants turn them on by naming them.</summary>
    public bool EnabledForDefaultTenant() =>
        bool.TryParse(config[EnabledKey], out var enabled) && enabled;

    /// <summary>What is wrong with the settings, for the check at start. Empty when they work or when nothing is set.</summary>
    public IReadOnlyList<string> Problems()
    {
        Resolve(out var problems);
        return problems;
    }

    private Fido2Configuration? Resolve(out List<string> problems)
    {
        problems = [];
        var baseUrl = BaseUri(problems);

        var rpId = config[RpIdKey]?.Trim();
        if (string.IsNullOrEmpty(rpId))
        {
            rpId = baseUrl?.Host;
        }
        else if (!IsHostName(rpId))
        {
            problems.Add($"{RpIdKey} is not a host name. Passkeys are off.");
            return null;
        }

        var origins = new List<string>();
        foreach (var child in config.GetSection(OriginsKey).GetChildren())
        {
            var value = child.Value?.Trim();
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (OriginOf(value) is not { } origin)
            {
                problems.Add($"{OriginsKey} has an entry that is not an https origin (scheme and host, no path). Passkeys are off.");
                return null;
            }

            origins.Add(origin);
        }

        if (origins.Count == 0 && baseUrl is not null)
        {
            origins.Add(OriginOf(baseUrl.GetLeftPart(UriPartial.Authority)) ?? string.Empty);
        }

        if (string.IsNullOrEmpty(rpId) || origins.Count == 0 || origins.Any(string.IsNullOrEmpty))
        {
            return null;
        }

        var outside = origins.FirstOrDefault(o => !IsUnder(new Uri(o).Host, rpId));
        if (outside is not null)
        {
            problems.Add($"{OriginsKey} has an origin whose host is not {RpIdKey} or a subdomain of it. Passkeys are off.");
            return null;
        }

        return new Fido2Configuration
        {
            RPID = rpId,
            RPName = config[RpNameKey] is { Length: > 0 } name ? name : config["Branding:AppName"] ?? "BarakoCMS",
            Origins = origins.ToHashSet(StringComparer.Ordinal),
            Timeout = TimeoutMs,
        };
    }

    /// <summary><c>App:BaseUrl</c> as a URI. A value that is not an absolute http or https URL is a problem, and counts as unset.</summary>
    private Uri? BaseUri(List<string> problems)
    {
        var value = config[barakoCMS.Infrastructure.Security.CanonicalHost.BaseUrlKey]?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            return uri;
        }

        problems.Add($"{barakoCMS.Infrastructure.Security.CanonicalHost.BaseUrlKey} is not an absolute http or https URL. Passkeys are off.");
        return null;
    }

    /// <summary>
    /// The origin a value names (scheme, host and port), or null when it is not one. A browser only
    /// runs passkeys on https, with <c>localhost</c> the one exception, so anything else is refused here.
    /// </summary>
    internal static string? OriginOf(string value)
    {
        if (!Uri.TryCreate(value.TrimEnd('/'), UriKind.Absolute, out var uri)
            || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        var secure = uri.Scheme == Uri.UriSchemeHttps;
        var local = uri.Scheme == Uri.UriSchemeHttp && uri.Host is "localhost";
        return secure || local ? uri.GetLeftPart(UriPartial.Authority) : null;
    }

    private static bool IsHostName(string value) =>
        Uri.CheckHostName(value) == UriHostNameType.Dns && !value.Contains('/') && !value.Contains(':');

    private static bool IsUnder(string host, string rpId) =>
        string.Equals(host, rpId, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + rpId, StringComparison.OrdinalIgnoreCase);

    private void Log(IReadOnlyList<string> problems)
    {
        if (problems.Count == 0)
        {
            return;
        }

        var text = string.Join(" ", problems);
        lock (_gate)
        {
            if (_lastLogged == text)
            {
                return;
            }

            _lastLogged = text;
        }

        logger.LogWarning("{Problem}", text);
    }
}

/// <summary>Logs, once at start, a passkey setting that makes passkeys unavailable. Never fatal, like <see cref="RefreshRetryWindowCheck"/>.</summary>
internal sealed class PasskeySettingsCheck(PasskeyRelyingParty relyingParty, ILogger<PasskeySettingsCheck> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var problem in relyingParty.Problems())
        {
            logger.LogWarning("{Problem}", problem);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
