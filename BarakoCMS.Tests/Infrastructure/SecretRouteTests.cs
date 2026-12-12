using barakoCMS.Infrastructure.Logging;
using barakoCMS.Infrastructure.Security;
using FluentAssertions;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Infrastructure;

/// <summary>
/// Walks every route the running host registers, core and modules, and fails for one whose path takes a
/// credential that a logged path would still hold. A credential is a parameter named in
/// read as a credential name by <c>CredentialNames.IsQueryCredential</c>, or the parameter <see cref="SecretRoutes.Credentials"/> names
/// for its route. So a new route with a <c>{token}</c> or <c>{code}</c> in its path fails here until the mask
/// covers it, and the shared list cannot keep a route the host no longer serves.
/// </summary>
/// <remarks>
/// The walk finds a credential by the name of a path parameter, so a credential in a parameter with another name, or in a
/// query an endpoint reads, is not found here and stays a reviewer's check.
/// </remarks>
[Collection("Integration1")]
public class SecretRouteTests(IntegrationTestFixture fixture)
{
    /// <summary>
    /// Routes whose parameter has a credential's name but holds none, each with the reason. A flag's key is
    /// the flag's name, set by an administrator and served to every caller.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> NotCredentials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["api/feature-flags/admin/{key}/toggle"] = "a feature flag's name",
        ["api/feature-flags/admin/{key}"] = "a feature flag's name",
        ["ofrep/v1/evaluate/flags/{key}"] = "a feature flag's name, sent by a client that asks for its value",
    };

    private IReadOnlyList<RoutePattern> Routes() =>
        fixture.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern)
            .Where(pattern => pattern.RawText is not null)
            .ToList();

    private static string Template(RoutePattern pattern) => pattern.RawText!.TrimStart('/');

    private static bool IsCredential(RoutePattern pattern, string name) =>
        !NotCredentials.ContainsKey(Template(pattern))
        && (CredentialNames.IsQueryCredential(name)
            || (SecretRoutes.Credentials.TryGetValue("/" + Template(pattern), out var declared)
                && string.Equals(declared, name, StringComparison.OrdinalIgnoreCase)));

    /// <summary>A path the route matches, each parameter filled with a value of its own.</summary>
    private static (string Path, IReadOnlyDictionary<string, string> Values) Sample(RoutePattern pattern)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var segments = pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternSeparatorPart separator => separator.Content,
            RoutePatternParameterPart parameter => values[parameter.Name] = "v" + Guid.NewGuid().ToString("N"),
            _ => string.Empty,
        })));

        return ("/" + string.Join('/', segments), values);
    }

    [Fact]
    public void Every_route_that_takes_a_credential_in_its_path_has_it_masked_in_a_logged_path()
    {
        var checkedCredentials = 0;
        var leaks = new List<string>();

        foreach (var pattern in Routes())
        {
            var (path, values) = Sample(pattern);
            foreach (var parameter in pattern.Parameters.Where(p => IsCredential(pattern, p.Name)))
            {
                checkedCredentials++;
                var value = values[parameter.Name];
                foreach (var logged in new[] { LogSafe.Path(path), LogSafe.MaskSecrets(path), LogSafe.MaskSecrets("/base" + path), LogSafe.MaskSecrets(path + "?x=1") })
                {
                    if (logged!.Contains(value, StringComparison.Ordinal))
                    {
                        leaks.Add($"{pattern.RawText} {{{parameter.Name}}}: {logged}");
                    }
                }
            }
        }

        leaks.Should().BeEmpty("a route that carries a credential in its path is added to SecretRoutes, which the log mask reads");
        checkedCredentials.Should().BeGreaterThanOrEqualTo(SecretRoutes.Credentials.Count,
            "otherwise the walk found nothing to check, which is how a structural test stops testing without failing");
    }

    [Fact]
    public void Every_route_the_shared_list_names_is_one_the_host_serves()
    {
        var served = Routes().Select(Template).ToHashSet(StringComparer.OrdinalIgnoreCase);

        SecretRoutes.Credentials.Keys.Select(t => t.TrimStart('/')).Should().BeSubsetOf(served);
        NotCredentials.Keys.Should().BeSubsetOf(served, "a reviewed exception for a route that is gone is removed");
    }
}
