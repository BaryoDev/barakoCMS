using Fido2NetLib;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>
/// Builds the WebAuthn relying party this deployment is: the id a passkey is bound to and the
/// origins a browser may start a ceremony from.
/// </summary>
/// <remarks>
/// <c>Passkeys:RpId</c> and <c>Passkeys:Origins</c> set them. Left out, both come from
/// <c>App:BaseUrl</c>: the origin is that URL's scheme, host and port, and the id is its host. Hosts are
/// used in their ASCII form, lower case, with an internationalised name as punycode, since that is how a
/// browser reports them. The request's <c>Host</c> header is never used, because under the shipped
/// <c>AllowedHosts</c> of <c>*</c> the caller chooses it. With no <c>App:BaseUrl</c> and no settings, or with a setting that is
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

    /// <summary>The id and origins this deployment uses, or null when passkeys are unavailable. Logs a problem as <see cref="For"/> does.</summary>
    internal Fido2Configuration? Settings()
    {
        var settings = Resolve(out var problems);
        Log(problems);
        return settings;
    }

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
            if (baseUrl is { HostNameType: not UriHostNameType.Dns })
            {
                problems.Add($"{barakoCMS.Infrastructure.Security.CanonicalHost.BaseUrlKey} names an IP address, and a passkey id "
                    + $"must be a host name. Set {RpIdKey} or use a host name in {barakoCMS.Infrastructure.Security.CanonicalHost.BaseUrlKey}. Passkeys are off.");
                return null;
            }

            rpId = baseUrl?.IdnHost;
        }
        else if (AsciiHostName(rpId) is { } ascii)
        {
            rpId = ascii;
        }
        else
        {
            problems.Add($"{RpIdKey} is not a host name. Passkeys are off.");
            return null;
        }

        if (Origins(baseUrl, problems) is not { } origins)
        {
            return null;
        }

        if (string.IsNullOrEmpty(rpId) || origins.Count == 0)
        {
            return null;
        }

        var outside = origins.FirstOrDefault(o => !IsUnder(new Uri(o).IdnHost, rpId));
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

    /// <summary>
    /// The origins from <c>Passkeys:Origins</c>, else from <c>App:BaseUrl</c>, else empty. Null, with the
    /// problem added, when an entry or the public URL is not an origin a browser runs passkeys on.
    /// </summary>
    private List<string>? Origins(Uri? baseUrl, List<string> problems)
    {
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
            if (OriginOf(baseUrl.GetLeftPart(UriPartial.Authority)) is not { } origin)
            {
                problems.Add($"{barakoCMS.Infrastructure.Security.CanonicalHost.BaseUrlKey} is plain http on a host that is not localhost, "
                    + $"and a browser runs passkeys only on https. Set an https {barakoCMS.Infrastructure.Security.CanonicalHost.BaseUrlKey} "
                    + $"or {OriginsKey}. Passkeys are off.");
                return null;
            }

            origins.Add(origin);
        }

        return origins;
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
        var local = uri.Scheme == Uri.UriSchemeHttp && uri.IdnHost is "localhost";
        if (!secure && !local)
        {
            return null;
        }

        // The browser reports the origin with the host in its ASCII (punycode) form, lower case.
        var host = uri.HostNameType == UriHostNameType.Dns ? uri.IdnHost : uri.Host;
        var port = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        return $"{uri.Scheme}://{host}{port}";
    }

    /// <summary>
    /// The host name in the form a browser compares the id against: ASCII (punycode for an
    /// internationalised name) and lower case. Null when the value is not a host name.
    /// </summary>
    internal static string? AsciiHostName(string value)
    {
        if (value.Contains('/') || value.Contains(':'))
        {
            return null;
        }

        string ascii;
        try
        {
            ascii = new System.Globalization.IdnMapping().GetAscii(value).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }

        return Uri.CheckHostName(ascii) == UriHostNameType.Dns ? ascii : null;
    }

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

/// <summary>
/// Logs, once at start, a passkey setting that makes passkeys unavailable. Never fatal, like <see cref="RefreshRetryWindowCheck"/>.
/// Also binds the relying party to the host's document store for <see cref="PasskeyPolicy"/>.
/// </summary>
internal sealed class PasskeySettingsCheck(
    PasskeyRelyingParty relyingParty, Marten.IDocumentStore store, ILogger<PasskeySettingsCheck> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        PasskeyPolicy.Bind(store, relyingParty);
        foreach (var problem in relyingParty.Problems())
        {
            logger.LogWarning("{Problem}", problem);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
