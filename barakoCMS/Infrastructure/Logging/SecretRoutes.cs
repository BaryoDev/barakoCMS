using barakoCMS.Features.Workflows.Callbacks;

namespace barakoCMS.Infrastructure.Logging;

/// <summary>
/// The routes whose path carries a credential, in one place. Each endpoint takes its route from here, and
/// <see cref="LogSafe.MaskSecrets"/> masks the credential of each one in every logged path. A route parameter
/// named in <see cref="CredentialNames"/> is a credential on any route. <c>SecretRouteTests</c> walks every
/// registered route and fails for one whose credential a logged path would still hold.
/// </summary>
internal static class SecretRoutes
{
    /// <summary>An action link: the token is the credential for one transition.</summary>
    public const string ActionLink = "/api/public/action-links/{token}";

    /// <summary>The status of a Facebook data deletion request (ExternalAuth module): the code reads the request.</summary>
    public const string FacebookDeletionStatus = "/api/auth/facebook/data-deletion/status/{code}";

    /// <summary>A workflow callback address: the id is the credential for one send. The tenant is kept in the log.</summary>
    public const string Callback = CallbackIds.RoutePrefix + "/{tenant}/{id}";

    /// <summary>The realtime hub's route. Its transport sends a per connection token in the query.</summary>
    public const string Hub = barakoCMS.Infrastructure.Realtime.RealtimeHub.Path;

    /// <summary>
    /// Query parameters that are a credential on the hub's route only. SignalR's connect, send and poll requests
    /// name the connection by <c>id</c>, which holds the connection token for the protocol version this
    /// application negotiates, and ASP.NET Core's guidance says that token must stay secret. On any other route
    /// <c>id</c> is an ordinary parameter.
    /// </summary>
    public static readonly IReadOnlySet<string> HubQueryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "id" };

    /// <summary>Each route with the name of the parameter that holds its credential.</summary>
    public static readonly IReadOnlyDictionary<string, string> Credentials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [ActionLink] = "token",
        [FacebookDeletionStatus] = "code",
        [Callback] = "id",
    };

    /// <summary>
    /// The fixed part of each route whose credential is its last segment and whose log keeps nothing after it:
    /// everything after the fixed part is written as the parameter. The callback address is masked on its own,
    /// so its tenant stays readable.
    /// </summary>
    public static readonly IReadOnlyList<(string Prefix, string Placeholder)> Tails =
    [
        (ActionLink[..ActionLink.IndexOf('{', StringComparison.Ordinal)], "{token}"),
        (FacebookDeletionStatus[..FacebookDeletionStatus.IndexOf('{', StringComparison.Ordinal)], "{code}"),
    ];

    /// <summary>
    /// The parameter names that hold a credential wherever they appear, in a route or a query. A new route
    /// that takes one of these in its path has to be added above, or the route test fails.
    /// </summary>
    public static readonly IReadOnlySet<string> CredentialNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "token", "access_token", "id_token", "refresh_token", "code", "state", "key", "api_key", "apikey",
        "secret", "signature", "sig", "otp", "password", "nonce", "credential", "jwt",
        barakoCMS.Infrastructure.Preview.PreviewToken.QueryParam,
    };
}
