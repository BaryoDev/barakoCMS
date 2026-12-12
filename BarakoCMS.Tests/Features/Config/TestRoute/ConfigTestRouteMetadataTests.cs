using System.Security.Claims;
using barakoCMS.Features.Config.Test;
using barakoCMS.Infrastructure.Filters;
using barakoCMS.Infrastructure.Security;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>The route's rate limit is its own and counted per signed-in user, and a test is never replayed from a stored answer.</summary>
[Collection("Integration2")]
public class ConfigTestRouteMetadataTests
{
    private readonly IntegrationTestFixture _fixture;

    public ConfigTestRouteMetadataTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static readonly Microsoft.AspNetCore.Http.Endpoint Route = new(
        _ => Task.CompletedTask,
        new EndpointMetadataCollection(new EnableRateLimitingAttribute(RateLimitSetup.ConfigTestPolicy)),
        "config-test");

    private static HttpContext Request(Guid user)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(RateLimitAfterAuthentication.UserClaim, user.ToString())], "test")),
        };
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(Route);
        return context;
    }

    [Fact]
    public void The_route_carries_its_own_rate_limit_and_the_window_is_6_a_minute()
    {
        var routes = _fixture.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.TrimStart('/') == "api/config/test")
            .ToList();

        routes.Should().ContainSingle().Which.Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName.Should().Be(RateLimitSetup.ConfigTestPolicy);
        RateLimitSetup.ConfigTest.Should().Be(new RateLimitWindow(6, 60, 0));
    }

    [Fact]
    public async Task A_user_past_the_window_is_refused_and_another_user_is_not()
    {
        var passed = 0;
        var middleware = new RateLimitAfterAuthentication(
            _ => { passed++; return Task.CompletedTask; },
            new ConfigurationBuilder().Build(),
            Mock.Of<IHostApplicationLifetime>(l => l.ApplicationStopped == CancellationToken.None));

        var first = Guid.NewGuid();
        for (var i = 0; i < RateLimitSetup.ConfigTest.PermitLimit; i++)
        {
            await middleware.InvokeAsync(Request(first));
        }

        var refused = Request(first);
        await middleware.InvokeAsync(refused);
        var other = Request(Guid.NewGuid());
        await middleware.InvokeAsync(other);

        passed.Should().Be(RateLimitSetup.ConfigTest.PermitLimit + 1);
        refused.Response.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
        other.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public void A_test_is_never_replayed_from_a_stored_answer()
    {
        typeof(barakoCMS.Features.Config.Test.Endpoint).IsDefined(typeof(NoIdempotentReplayAttribute), inherit: true)
            .Should().BeTrue("a replay would show the result of a run that did not happen now");
    }
}
