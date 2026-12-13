using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;
using barakoCMS.Infrastructure.Security;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>
/// How many tile fetches run at once for one user and for the host, and what a fetch past the queues is told (#1202).
/// Fetches are held open by a gate in the pipeline after the limiter, so no test waits on a clock to order them.
/// </summary>
public class DashboardTileConcurrencyTests
{
    /// <summary>The owner's numbers, written here and not read from the code, so a change to the code's constants fails these tests.</summary>
    private const int UserRuns = 4;
    private const int UserWaits = 12;
    private const int HostRuns = 20;
    private const int HostWaits = 40;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static readonly Microsoft.AspNetCore.Http.Endpoint Route = new(
        _ => Task.CompletedTask,
        new EndpointMetadataCollection(new EnableRateLimitingAttribute(RateLimitSetup.ScreenTileDataPolicy)),
        "screen-tile-data");

    /// <summary>One fetch: it is in the route once <see cref="Entered"/> is done, and leaves it when <see cref="Gate"/> opens.</summary>
    private sealed class Fetch(HttpContext context, CancellationTokenSource caller, bool throws)
    {
        public HttpContext Context { get; } = context;

        public CancellationTokenSource Caller { get; } = caller;

        public bool Throws { get; } = throws;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Done { get; set; } = Task.CompletedTask;

        public bool Running => Entered.Task.IsCompleted;

        public bool Refused => Done.IsCompleted && Context.Response.StatusCode == StatusCodes.Status429TooManyRequests;

        public bool Waiting => !Entered.Task.IsCompleted && !Done.IsCompleted;
    }

    private sealed class Rig
    {
        private const string Key = "fetch";

        private readonly RateLimitAfterAuthentication _middleware;

        public Rig(params (string Key, string Value)[] settings)
        {
            _middleware = new RateLimitAfterAuthentication(
                async context =>
                {
                    var fetch = (Fetch)context.Items[Key]!;
                    fetch.Entered.SetResult();
                    await fetch.Gate.Task;
                    if (fetch.Throws)
                    {
                        throw new InvalidOperationException("the fetch failed");
                    }
                },
                Config(settings),
                Mock.Of<IHostApplicationLifetime>(l => l.ApplicationStopped == CancellationToken.None));
        }

        /// <summary>Starts a fetch by <paramref name="user"/>. The call returns once the fetch is in the route, waiting, or answered.</summary>
        public Fetch Start(Guid user, bool throws = false)
        {
            var caller = new CancellationTokenSource();
            var context = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(RateLimitAfterAuthentication.UserClaim, user.ToString())], "test")),
                RequestAborted = caller.Token,
            };
            context.Response.Body = new MemoryStream();
            context.SetEndpoint(Route);

            var fetch = new Fetch(context, caller, throws);
            context.Items[Key] = fetch;
            fetch.Done = _middleware.InvokeAsync(context);
            return fetch;
        }

        public List<Fetch> Start(Guid user, int count) => [.. Enumerable.Range(0, count).Select(_ => Start(user))];
    }

    private static IConfiguration Config(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();

    private static async Task FinishAsync(Fetch fetch)
    {
        fetch.Gate.TrySetResult();
        await fetch.Done.WaitAsync(Bound, TestContext.Current.CancellationToken);
    }

    /// <summary>Lets the fetches finish in the order they were made, which is the order the queues serve them.</summary>
    private static async Task DrainAsync(IEnumerable<Fetch> fetches)
    {
        foreach (var fetch in fetches.Where(f => !f.Refused))
        {
            await fetch.Entered.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
            await FinishAsync(fetch);
        }
    }

    [Fact]
    public void The_numbers_are_four_and_twelve_for_a_user_and_twenty_and_forty_for_the_host()
    {
        RateLimitSetup.ScreenTileUserRunning.Should().Be(UserRuns);
        RateLimitSetup.ScreenTileUserWaiting.Should().Be(UserWaits);
        var host = TileHostCaps.Read(Config());
        host.Running.Should().Be(HostRuns, "a host that sets nothing runs twenty");
        host.Waiting.Should().Be(HostWaits, "and queues forty");
        TileHostCaps.Defaults.Should().Be(host);
        RateLimitSetup.ScreenTileBusyRetryAfterSeconds.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_fifth_fetch_by_one_user_waits_while_four_run_and_runs_when_one_finishes()
    {
        var rig = new Rig();
        var user = Guid.NewGuid();

        var running = rig.Start(user, UserRuns);
        var fifth = rig.Start(user);

        running.Should().HaveCount(UserRuns);
        running.Should().OnlyContain(f => f.Running, "four run at once");
        fifth.Waiting.Should().BeTrue("the fifth is queued, not answered and not running");

        await FinishAsync(running[0]);
        await fifth.Entered.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        fifth.Running.Should().BeTrue("it took the place the first one gave back");
        await DrainAsync(running.Skip(1).Append(fifth));
    }

    [Fact]
    public async Task Past_four_running_and_twelve_waiting_the_next_fetch_is_a_429_with_Retry_After()
    {
        var rig = new Rig();
        var user = Guid.NewGuid();

        var inQueue = rig.Start(user, UserRuns + UserWaits);
        var refused = rig.Start(user);

        inQueue.Take(UserRuns).Should().OnlyContain(f => f.Running);
        inQueue.Skip(UserRuns).Should().HaveCount(UserWaits).And.OnlyContain(f => f.Waiting, "twelve wait and none is turned away");
        refused.Refused.Should().BeTrue();
        refused.Running.Should().BeFalse();
        refused.Context.Response.Headers.RetryAfter.ToString().Should().Be(RateLimitSetup.ScreenTileBusyRetryAfterSeconds.ToString());

        await DrainAsync(inQueue);
    }

    [Fact]
    public async Task Another_user_is_not_held_by_the_first_users_fetches()
    {
        var rig = new Rig();
        var busy = rig.Start(Guid.NewGuid(), UserRuns + UserWaits);

        var other = rig.Start(Guid.NewGuid());

        busy.Skip(UserRuns).Should().OnlyContain(f => f.Waiting, "the first user is full");
        other.Running.Should().BeTrue("a user has a place of their own");

        await FinishAsync(other);
        await DrainAsync(busy);
    }

    [Fact]
    public async Task The_host_runs_twenty_and_queues_forty_and_a_fetch_past_that_is_a_429_with_Retry_After()
    {
        var rig = new Rig();
        var all = FillHost(rig);

        var refused = rig.Start(Guid.NewGuid());

        all.Take(HostRuns).Should().HaveCount(HostRuns).And.OnlyContain(f => f.Running, "twenty run at once");
        all.Skip(HostRuns).Should().HaveCount(HostWaits).And.OnlyContain(f => f.Waiting, "forty wait and none is turned away");
        refused.Refused.Should().BeTrue("the host is full although this user has no fetch of their own");
        refused.Context.Response.Headers.RetryAfter.ToString().Should().Be(RateLimitSetup.ScreenTileBusyRetryAfterSeconds.ToString());

        await DrainAsync(all);
    }

    [Fact]
    public async Task A_host_set_to_four_running_and_one_waiting_refuses_the_next_fetch_with_a_429_at_those_numbers()
    {
        var rig = new Rig((TileHostCaps.RunningKey, "4"), (TileHostCaps.WaitingKey, "1"));
        var running = new List<Fetch>();
        running.AddRange(rig.Start(Guid.NewGuid(), 2));
        running.AddRange(rig.Start(Guid.NewGuid(), 2));
        var waiting = rig.Start(Guid.NewGuid());

        var refused = rig.Start(Guid.NewGuid());

        running.Should().HaveCount(4).And.OnlyContain(f => f.Running, "four run at once, not twenty");
        waiting.Waiting.Should().BeTrue("one waits");
        refused.Refused.Should().BeTrue("the second to wait is past the queue of one");
        refused.Running.Should().BeFalse();
        refused.Context.Response.Headers.RetryAfter.ToString().Should().Be(RateLimitSetup.ScreenTileBusyRetryAfterSeconds.ToString());

        await FinishAsync(running[0]);
        await waiting.Entered.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        waiting.Running.Should().BeTrue("a place came back, so the one that waited runs");
        await DrainAsync(running.Skip(1).Append(waiting));
    }

    [Fact]
    public async Task A_host_set_to_no_queue_refuses_a_fetch_past_its_running_places()
    {
        var rig = new Rig((TileHostCaps.RunningKey, "4"), (TileHostCaps.WaitingKey, "0"));
        var running = new List<Fetch>();
        running.AddRange(rig.Start(Guid.NewGuid(), 4));

        var refused = rig.Start(Guid.NewGuid());

        running.Should().OnlyContain(f => f.Running);
        refused.Refused.Should().BeTrue("a queue of 0 is no queue");

        await DrainAsync(running);
    }

    [Fact]
    public async Task A_host_set_to_more_runs_more_at_once_than_twenty()
    {
        var rig = new Rig((TileHostCaps.RunningKey, "24"), (TileHostCaps.WaitingKey, "4"));
        var running = new List<Fetch>();
        for (var i = 0; i < 24 / UserRuns; i++)
        {
            running.AddRange(rig.Start(Guid.NewGuid(), UserRuns));
        }

        running.Should().HaveCount(24).And.OnlyContain(f => f.Running, "twenty-four run at once");

        await DrainAsync(running);
    }

    [Theory]
    [InlineData("Screens:TileFetches:HostRunning", "0")]
    [InlineData("Screens:TileFetches:HostRunning", "-1")]
    [InlineData("Screens:TileFetches:HostRunning", "1001")]
    [InlineData("Screens:TileFetches:HostRunning", "many")]
    [InlineData("Screens:TileFetches:HostWaiting", "-1")]
    [InlineData("Screens:TileFetches:HostWaiting", "10001")]
    [InlineData("Screens:TileFetches:HostWaiting", "2.5")]
    public void An_invalid_host_number_fails_at_startup_naming_the_setting(string key, string value)
    {
        var read = () => TileHostCaps.Read(Config((key, value)));
        var build = () => new Rig((key, value));

        read.Should().Throw<InvalidOperationException>().WithMessage($"*{key} is*{value}*");
        build.Should().Throw<InvalidOperationException>("the middleware reads the same settings when the pipeline is built").WithMessage($"*{key}*");
    }

    [Fact]
    public void The_least_a_host_may_run_is_what_one_user_may_run()
    {
        var below = () => TileHostCaps.Read(Config((TileHostCaps.RunningKey, (UserRuns - 1).ToString())));

        below.Should().Throw<InvalidOperationException>().WithMessage($"*{TileHostCaps.RunningKey}*");
        TileHostCaps.Read(Config((TileHostCaps.RunningKey, UserRuns.ToString()))).Running.Should().Be(UserRuns);
        RateLimitSetup.ScreenTileUserRunning.Should().Be(UserRuns, "the lower bound follows this constant");
    }

    [Fact]
    public void A_host_may_set_the_largest_numbers()
    {
        TileHostCaps.Read(Config((TileHostCaps.RunningKey, "1000"), (TileHostCaps.WaitingKey, "10000"))).Should().Be(new TileHostCaps(1000, 10000));
    }

    [Theory]
    [InlineData("Screens:TileFetches:HostRunning", "1")]
    [InlineData("Screens:TileFetches:HostWaiting", "-5")]
    public void An_invalid_host_number_stops_AddBarakoCMS_before_any_pipeline_is_built(string key, string value)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=none",
            ["JWT:Key"] = "test-super-secret-key-that-is-at-least-32-chars-long",
        };
        void Register(IDictionary<string, string?> values) => new ServiceCollection().AsDevelopmentHost().AddBarakoCMS(
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(), m => m.Discover = false);

        var control = () => Register(settings);
        control.Should().NotThrow("the same registration without the bad value is the control");

        settings[key] = value;
        var bad = () => Register(settings);

        bad.Should().Throw<InvalidOperationException>("the registration reads the setting, so the host stops at start").WithMessage($"*{key}*");
    }

    [Fact]
    public void A_host_may_set_running_to_four_and_waiting_to_zero_and_blank_keeps_the_defaults()
    {
        TileHostCaps.Read(Config((TileHostCaps.RunningKey, "4"), (TileHostCaps.WaitingKey, "0"))).Should().Be(new TileHostCaps(4, 0));
        TileHostCaps.Read(Config((TileHostCaps.RunningKey, " "), (TileHostCaps.WaitingKey, ""))).Should().Be(new TileHostCaps(HostRuns, HostWaits));
    }

    [Fact]
    public async Task A_fetch_refused_by_the_host_gives_its_place_back_to_the_user()
    {
        var rig = new Rig();
        var all = FillHost(rig);
        var user = Guid.NewGuid();

        var refused = Enumerable.Range(0, UserRuns + 1).Select(_ => rig.Start(user)).ToList();
        await DrainAsync(all);
        var next = rig.Start(user);

        refused.Should().OnlyContain(f => f.Refused, "the host was full");
        next.Running.Should().BeTrue("the refused fetches did not keep the user's places");

        await FinishAsync(next);
    }

    [Fact]
    public async Task A_thrown_fetch_frees_its_place()
    {
        var rig = new Rig();
        var user = Guid.NewGuid();

        var thrown = rig.Start(user, throws: true);
        var others = rig.Start(user, UserRuns - 1);
        var waiting = rig.Start(user);

        waiting.Waiting.Should().BeTrue("the user is at four");
        thrown.Gate.SetResult();
        var failed = async () => await thrown.Done.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await failed.Should().ThrowAsync<InvalidOperationException>();
        await waiting.Entered.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);

        waiting.Running.Should().BeTrue("the place the failed fetch held went to the one that waited");
        await DrainAsync(others.Append(waiting));
    }

    [Fact]
    public async Task A_waiting_fetch_whose_caller_leaves_frees_its_place_in_the_queue()
    {
        var rig = new Rig();
        var user = Guid.NewGuid();
        var queue = rig.Start(user, UserRuns + UserWaits);
        var leaving = queue[UserRuns + 3];

        leaving.Caller.Cancel();
        await leaving.Done.WaitAsync(Bound, TestContext.Current.CancellationToken);
        var next = rig.Start(user);

        leaving.Running.Should().BeFalse("it never ran");
        leaving.Refused.Should().BeFalse("the caller left, nobody is told anything");
        next.Waiting.Should().BeTrue("the place the caller left is free, so this one queues and is not turned away");

        var rest = queue.Where(f => f != leaving).Append(next).ToList();
        rest.Should().HaveCount(UserRuns + UserWaits);
        await DrainAsync(rest);
    }

    [Fact]
    public async Task A_fetch_waiting_at_the_host_whose_caller_leaves_gives_its_place_back_to_the_user()
    {
        var rig = new Rig();
        var running = new List<Fetch>();
        for (var i = 0; i < HostRuns / UserRuns; i++)
        {
            running.AddRange(rig.Start(Guid.NewGuid(), UserRuns));
        }

        var user = Guid.NewGuid();
        var leaving = rig.Start(user);
        leaving.Waiting.Should().BeTrue("it has the user's place and waits for the host");

        leaving.Caller.Cancel();
        await leaving.Done.WaitAsync(Bound, TestContext.Current.CancellationToken);
        await DrainAsync(running);
        var next = rig.Start(user, UserRuns);

        running.Should().HaveCount(HostRuns);
        next.Should().HaveCount(UserRuns).And.OnlyContain(f => f.Running, "all four of the user's places are free, so none waits");

        await DrainAsync(next);
    }

    [Fact]
    public async Task The_window_of_sixty_a_minute_answers_as_before_with_the_windows_Retry_After()
    {
        var rig = new Rig();
        var user = Guid.NewGuid();

        for (var i = 0; i < 60; i++)
        {
            var fetch = rig.Start(user);
            fetch.Running.Should().BeTrue("one at a time, so none waits");
            await FinishAsync(fetch);
        }

        var refused = rig.Start(user);

        refused.Refused.Should().BeTrue("the 61st in a minute");
        refused.Context.Response.Headers.RetryAfter.ToString().Should().Be("60", "the window's own wait, not the queue's");
    }

    /// <summary>Five users run four each, which is the host's twenty, and ten more users take their four places and queue at the host, which is its forty.</summary>
    private static List<Fetch> FillHost(Rig rig)
    {
        var all = new List<Fetch>();
        for (var i = 0; i < (HostRuns + HostWaits) / UserRuns; i++)
        {
            all.AddRange(rig.Start(Guid.NewGuid(), UserRuns));
        }

        return all;
    }
}
