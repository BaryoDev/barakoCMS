using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Features.Workflows.Outbox;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Connectors;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.Http.Headers;
using System.Security.Claims;
using barakoCMS.Infrastructure.Auth;
using Serilog.Core;
using Serilog.Events;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1267, slice 1: a Request step with <c>ResumeOn: callback</c> sends, parks, and the run resumes
/// when the outside service posts to the one-time address minted for that send.
/// </summary>
/// <remarks>
/// A host of the class's own carries a public URL and a stub provider. The hosted runners are stopped
/// while a test drives its own, so what a run looks like after a drain is not a race with them. The
/// route is anonymous, so most of these tests are hostile input: an id that is not an id, an id of
/// another tenant, one that ran out, one a retry voided, and a body that is too big, not JSON or asks
/// for too much. No test prints or compares a raw id, only hashes of what came back.
/// </remarks>
[Collection("Integration2")]
public class WorkflowCallbackTests(IntegrationTestFixture fixture)
{
    private const string PublicUrl = "https://cms.example.test";
    private const string Route = "/api/workflow-callbacks";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WorkflowStopHarness _harness = new(fixture);
    private WebApplicationFactory<Program>? _host;
    private readonly CapturingMartenLogger _sql = new(keepRaw: false);
    private readonly ConflictListener _conflict = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _logs = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _senderLog = new();

    private WebApplicationFactory<Program> Host => _host ??= fixture.WithWebHostBuilder(b =>
    {
        b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = PublicUrl }));
        b.ConfigureServices(services =>
        {
            services.AddHttpClient("ExternalApi").ConfigurePrimaryHttpMessageHandler(() => new OAuthProviderStub());
            // A Webhook step checks its host before it sends, and the stub hosts are not in DNS.
            services.AddSingleton(new OutboundAddressGuard(resolve: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") })));
            // Serilog owns logging in the host and reads sinks from the container, so a plain
            // ILoggerProvider never sees a line.
            services.AddSingleton<ILogEventSink>(new CapturingSink(_logs));
            services.ConfigureMarten(options =>
            {
                options.Logger(_sql);
                options.Listeners.Add(_conflict);
            });
        });
    });

    /// <summary>A client of the stub host. The fixture gives each client its own address, so none shares a rate limit bucket.</summary>
    private HttpClient Client() => Host.CreateClient();

    private IDocumentStore Store => fixture.Services.GetRequiredService<IDocumentStore>();

    // ---- The route: what a callback does -----------------------------------------------------------

    [Fact]
    public async Task A_callback_resumes_the_run_once_and_the_next_step_reads_what_it_carried()
    {
        var (type, entry) = await StoreTicketAsync();
        var request = await StoreRequestAsync(("plan", "$.plan"));
        var (run, id) = await SeedParkedAsync(entry, type, request, capture: ["plan"]);

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var res = await PostAsync("default", id, "{\"plan\":\"ship it\"}");
            res.StatusCode.Should().Be(HttpStatusCode.OK);

            var resumed = await _harness.LoadRunAsync(run.Id);
            resumed.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
            resumed.Actions[0].Wait!.Received.Should().Contain("plan", "ship it");
            resumed.Status.Should().Be(RunStatus.Pending, "the runner is offered the second half of the step");

            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded);
        done.Actions[0].Outputs.Should().Contain("plan", "ship it");
        done.Actions[0].Wait!.Received.Should().BeNull("the values are on the outputs, not kept twice");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task A_repeat_post_answers_200_and_changes_nothing()
    {
        var (type, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, type);

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
            var first = await _harness.LoadRunAsync(run.Id);

            (await PostAsync("default", id, "{\"x\":1}")).StatusCode.Should().Be(HttpStatusCode.OK, "a sender that retries after a lost answer stops");
            var second = await _harness.LoadRunAsync(run.Id);
            second.Actions[0].Wait!.ResumedAt.Should().Be(first.Actions[0].Wait!.ResumedAt);
            second.Actions[0].Wait!.Received.Should().BeEquivalentTo(first.Actions[0].Wait!.Received);

            await DriveAsync();
            (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK, "still 200 once the run has finished");
            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1, "the run went on once");
    }

    [Fact]
    public async Task Two_posts_at_once_and_two_replicas_resume_the_run_once()
    {
        var (type, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, type);
        var other = fixture.CreateClient();

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var posts = Enumerable.Range(0, 6).Select(i => (i % 2 == 0 ? Client() : other).PostAsync(
                $"{Route}/default/{id}", new StringContent("{}", Encoding.UTF8, "application/json"), Ct));
            var answers = await Task.WhenAll(posts);

            answers.Should().OnlyContain(a => a.StatusCode == HttpStatusCode.OK, "the one that won and the ones that came after it all hear 200");
            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task A_callback_and_the_deadline_racing_end_the_wait_once()
    {
        var (_, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, "ticket");
        var hash = CallbackIds.Hash(id);

        using var scopes = Enumerable.Range(0, 6).Select(_ => fixture.Services.CreateScope()).ToList().AsDisposable();
        var calls = scopes.Items.Select((scope, i) => scope.ServiceProvider.GetRequiredService<WorkflowWaits>().ResumeAsync(
            run.Id, i % 2 == 0 ? WorkflowResume.ConditionMet : WorkflowResume.TimedOut,
            w => w.Kind == WorkflowWait.CallbackKind && w.ResumedBy is null && CallbackIds.SameHash(w.Key, hash), Ct));

        var landed = await Task.WhenAll(calls);

        landed.Count(won => won).Should().Be(1, "one write of the run is the claim, and only one of them lands");
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().NotBeNull();
    }

    [Fact]
    public async Task A_callback_that_arrives_before_the_send_is_recorded_ends_the_wait_and_the_step_goes_on_once()
    {
        var (type, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, type, shape: a =>
        {
            a.Status = AttemptStatus.Running;
            a.LeasedBy = "some-node";
            a.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        });

        (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK, "the wait is on the running attempt already");

        var stored = await _harness.LoadRunAsync(run.Id);
        stored.Actions[0].Status.Should().Be(AttemptStatus.Running, "the send has not finished, and it still holds the step");
        stored.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);

        (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK, "a repeat while the step still runs changes nothing");
    }

    [Fact]
    public async Task The_deadline_takes_the_onTimeout_branch_and_a_late_callback_is_refused()
    {
        var (type, entry) = await StoreTicketAsync();
        var address = $"cbk-timeout-{Guid.NewGuid():N}@example.com";
        var onTimeout = JsonSerializer.Serialize(new[]
        {
            new { Type = "Email", Parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" } },
        });
        WorkflowRun run = null!;
        string id = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            (run, id) = await SeedParkedAsync(entry, type, shape: a =>
            {
                a.Parameters["OnTimeout"] = onTimeout;
                a.Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1);
            });
            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut);
        Host.Services.GetRequiredService<RecordingEmailService>().Messages.Count(m => m.To == address).Should().Be(1, "the timeout branch sends once");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);

        (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the wait ended at the deadline");
    }

    [Fact]
    public async Task A_deadline_with_no_onTimeout_fails_the_step_for_good()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            (run, _) = await SeedParkedAsync(entry, type, shape: a => a.Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1));
            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        done.Actions[0].Error.Should().Contain("did not arrive");
    }

    // ---- The route: hostile input ------------------------------------------------------------------

    [Fact]
    public async Task An_id_that_is_not_an_id_answers_the_same_404_as_an_id_that_was_never_minted()
    {
        var never = await AnswerOfAsync("default", CallbackIds.NewId());
        var separator = await AnswerOfAsync("default", "a%2Fb");
        var twoKb = await AnswerOfAsync("default", new string('A', 2048));
        var notBase64 = await AnswerOfAsync("default", "%21%21%21%21not%20base64%21%21%21%21");
        var shortId = await AnswerOfAsync("default", "abc");

        never.Status.Should().Be(HttpStatusCode.NotFound);
        new[] { separator, twoKb, notBase64, shortId, never }.Select(a => a.Hash).Distinct()
            .Should().HaveCount(1, "the status and the body are the same whatever was wrong with the id");
    }

    [Fact]
    public async Task Unknown_expired_foreign_and_voided_ids_answer_the_same_404()
    {
        var (type, entry) = await StoreTicketAsync();
        var tenant = "cbk-" + Guid.NewGuid().ToString("n")[..8];
        var (_, expired) = await SeedParkedAsync(entry, type, deadline: DateTimeOffset.UtcNow.AddMinutes(-5));
        var (_, foreign) = await SeedParkedAsync(entry, type, tenant: tenant);
        var (_, voided) = await SeedParkedAsync(entry, type, shape: a =>
        {
            a.Status = AttemptStatus.Pending;
            a.Wait = null;
        });

        var answers = new[]
        {
            await AnswerOfAsync("default", CallbackIds.NewId()),
            await AnswerOfAsync("default", expired),
            await AnswerOfAsync("default", foreign),
            await AnswerOfAsync("default", voided),
            await AnswerOfAsync("a-tenant-that-does-not-exist", CallbackIds.NewId()),
        };

        answers.Select(a => a.Status).Should().OnlyContain(s => s == HttpStatusCode.NotFound);
        answers.Select(a => a.Hash).Distinct().Should().HaveCount(1, "no case can be told from another by what comes back");
    }

    [Fact]
    public async Task An_id_of_another_tenant_does_not_resume_that_tenants_run_from_this_one()
    {
        var (type, entry) = await StoreTicketAsync();
        var tenant = "cbk-" + Guid.NewGuid().ToString("n")[..8];
        var (run, id) = await SeedParkedAsync(entry, type, tenant: tenant);

        (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await LoadAsync(run.Id, tenant)).Actions[0].Wait!.ResumedBy.Should().BeNull("the other tenant's wait did not move");

        (await PostAsync(tenant, id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK, "the same id at its own tenant is the right one");
    }

    [Fact]
    public async Task An_expired_id_answers_404_and_leaves_the_wait_for_the_deadline_claim()
    {
        var (type, entry) = await StoreTicketAsync();

        // The hosted runner claims a wait past its deadline within seconds, so it is stopped before the seed and null is exact.
        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var (run, id) = await SeedParkedAsync(entry, type, deadline: DateTimeOffset.UtcNow.AddSeconds(-5));

            (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

            var stored = await _harness.LoadRunAsync(run.Id);
            var wait = stored.Actions[0].Wait!;
            wait.ResumedBy.Should().BeNull("only the deadline ends it now");
            wait.ResumedAt.Should().BeNull();
            wait.Received.Should().BeNull("no output was taken from the call");
            stored.Actions[0].Status.Should().Be(AttemptStatus.Parked);
            stored.Status.Should().Be(RunStatus.Parked, "the call did not move the run on");
            WorkflowStopHarness.TimesRun(stored.Actions[1]).Should().Be(0);
        });
    }

    [Fact]
    public async Task An_id_looked_up_in_the_wrong_cases_takes_about_as_long_as_one_that_was_never_minted()
    {
        var (type, entry) = await StoreTicketAsync();
        var (_, expired) = await SeedParkedAsync(entry, type, deadline: DateTimeOffset.UtcNow.AddMinutes(-5), tenant: "cbk-timing");
        await PostAsync("cbk-timing", expired, "{}");

        async Task<double> MedianMsAsync(string tenant, Func<string> id)
        {
            var times = new List<double>();
            for (var i = 0; i < 12; i++)
            {
                var path = $"{Route}/{tenant}/{id()}";
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                using var res = await Client().PostAsync(path, new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
                times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }

            return times.Order().ElementAt(times.Count / 2);
        }

        var unknown = await MedianMsAsync("cbk-timing-a", CallbackIds.NewId);
        var knownButExpired = await MedianMsAsync("cbk-timing", () => expired);

        Math.Abs(unknown - knownButExpired).Should().BeLessThan(150, "an early return that skipped the lookup would show here");
    }

    [Fact]
    public async Task A_body_that_is_not_JSON_is_refused_when_the_step_reads_outputs_and_the_run_keeps_waiting()
    {
        var (type, entry) = await StoreTicketAsync();
        var request = await StoreRequestAsync(("plan", "$.plan"));
        var (run, id) = await SeedParkedAsync(entry, type, request, capture: ["plan"]);

        (await PostAsync("default", id, "this is { not json")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PostAsync("default", id, "{\"other\":1}")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, "the output is not there");
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull("a refused call does not use the address up");

        (await PostAsync("default", id, "{\"plan\":\"ok\"}")).StatusCode.Should().Be(HttpStatusCode.OK, "the next one can");
    }

    [Fact]
    public async Task A_body_over_64_KB_answers_413_and_the_run_keeps_waiting()
    {
        var (type, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, type);
        var big = "{\"pad\":\"" + new string('x', 64 * 1024) + "\"}";

        (await PostAsync("default", id, big)).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();

        (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_body_over_64_KB_with_no_length_up_front_answers_413_too()
    {
        var (type, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, type);
        var big = Encoding.UTF8.GetBytes("{\"pad\":\"" + new string('x', 70 * 1024) + "\"}");

        using var content = new StreamContent(new OneWayStream(big));
        content.Headers.ContentType = new("application/json");
        using var res = await Client().PostAsync($"{Route}/default/{id}", content, Ct);

        res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();
    }

    [Fact]
    public async Task A_step_that_keeps_more_than_20_outputs_is_refused_and_the_run_keeps_waiting()
    {
        var (type, entry) = await StoreTicketAsync();
        var outputs = Enumerable.Range(0, 21).Select(i => ($"o{i}", $"$.o{i}")).ToArray();
        var request = await StoreRequestAsync(outputs);
        var (run, id) = await SeedParkedAsync(entry, type, request, capture: [.. outputs.Select(o => o.Item1)]);
        var body = "{" + string.Join(",", Enumerable.Range(0, 21).Select(i => $"\"o{i}\":\"v\"")) + "}";

        (await PostAsync("default", id, body)).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();
    }

    [Fact]
    public async Task An_output_over_2000_characters_is_refused_and_the_run_keeps_waiting()
    {
        var (type, entry) = await StoreTicketAsync();
        var request = await StoreRequestAsync(("plan", "$.plan"));
        var (run, id) = await SeedParkedAsync(entry, type, request, capture: ["plan"]);

        (await PostAsync("default", id, "{\"plan\":\"" + new string('x', 2001) + "\"}")).StatusCode
            .Should().Be(HttpStatusCode.UnprocessableEntity);
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();

        (await PostAsync("default", id, "{\"plan\":\"" + new string('x', 2000) + "\"}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_output_that_holds_the_id_is_refused()
    {
        var (type, entry) = await StoreTicketAsync();
        var request = await StoreRequestAsync(("plan", "$.plan"));
        var (run, id) = await SeedParkedAsync(entry, type, request, capture: ["plan"]);

        (await PostAsync("default", id, $"{{\"plan\":\"{id}\"}}")).StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();
    }

    [Fact]
    public async Task A_cancelled_run_answers_404_and_stays_cancelled()
    {
        var (type, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, type, shape: null, cancelled: true);

        (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull();
    }

    [Fact]
    public async Task The_answer_is_never_cached_and_a_get_is_not_the_route()
    {
        var (type, entry) = await StoreTicketAsync();
        var (_, id) = await SeedParkedAsync(entry, type);

        using var posted = await Client().PostAsync($"{Route}/default/{id}", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
        posted.Headers.CacheControl!.NoStore.Should().BeTrue();

        using var got = await Client().GetAsync($"{Route}/default/{id}", Ct);
        got.StatusCode.Should().BeOneOf(HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed);
    }

    // ---- Send, park, resume, and what is never stored ----------------------------------------------

    [Fact]
    public async Task A_request_step_sends_parks_and_resumes_and_the_id_is_stored_nowhere()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, slug) = await StoreProviderAsync(echo: true, ("plan", "$.plan"));
        WorkflowRun run = null!;
        string id = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedRequestRunAsync(entry, type, slug, capture: ["plan"]);
            await DriveAsync();

            var parked = await _harness.LoadRunAsync(run.Id);
            parked.Status.Should().Be(RunStatus.Parked, parked.Actions[0].Error);
            parked.Actions[0].Wait!.Kind.Should().Be(WorkflowWait.CallbackKind);
            parked.Actions[0].Wait!.Key.Should().HaveLength(CallbackIds.HashLength);
            parked.Actions[0].LeasedBy.Should().BeNull("a parked step holds no lease");
            parked.Actions[1].Status.Should().Be(AttemptStatus.Pending, "nothing after the step is offered");

            var call = OAuthProviderStub.CallsTo(host).Should().ContainSingle().Subject;
            using var sent = JsonDocument.Parse(call.Body!);
            var url = new Uri(sent.RootElement.GetProperty("callback").GetString()!);
            url.AbsoluteUri.Should().StartWith($"{PublicUrl}{Route}/default/");
            id = url.Segments[^1];
            CallbackIds.Hash(id).Should().Be(parked.Actions[0].Wait!.Key, "what is stored is the hash of what was sent");

            await AssertNothingHoldsAsync(run.Id, id);

            (await PostAsync("default", id, "{\"plan\":\"ship it\"}")).StatusCode.Should().Be(HttpStatusCode.OK);
            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("plan", "ship it");
        OAuthProviderStub.CallsTo(host).Should().HaveCount(1, "the second half of the step does not send again");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
        await AssertNothingHoldsAsync(run.Id, id);
    }

    [Fact]
    public async Task A_send_that_is_tried_again_mints_a_new_address_and_voids_the_old_one()
    {
        var (type, entry) = await StoreTicketAsync();
        var calls = 0;
        var (host, slug) = await StoreProviderAsync(
            echo: false, outputs: [], answer: () => ++calls == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedRequestRunAsync(entry, type, slug);
            await DriveAsync();
            await _harness.MakeDueAsync(run.Id);
            await DriveAsync();
        });

        var sent = OAuthProviderStub.CallsTo(host);
        sent.Should().HaveCount(2, "the first send failed and was tried again");

        string IdOf(ProviderCall call)
        {
            using var doc = JsonDocument.Parse(call.Body!);
            return doc.RootElement.GetProperty("callback").GetString()!.Split('/')[^1];
        }

        var first = IdOf(sent[0]);
        var second = IdOf(sent[1]);
        CallbackIds.Hash(first).Should().NotBe(CallbackIds.Hash(second));

        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.Key.Should().Be(CallbackIds.Hash(second));
        (await PostAsync("default", first, "{}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the address of the lost try is void");
        (await PostAsync("default", second, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_step_with_no_public_url_does_not_send()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, slug) = await StoreProviderAsync(echo: false, outputs: []);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedRequestRunAsync(entry, type, slug);
            var runner = _harness.NewRunnerWith(new() { ["App:BaseUrl"] = "" });
            while (await runner.RunOnceAsync(Ct) && await IsDueAsync(run.Id)) { }
        });

        OAuthProviderStub.CallsTo(host).Should().BeEmpty("a step that cannot say where the answer goes does not ask the question");
        var stored = await _harness.LoadRunAsync(run.Id);
        stored.Actions[0].Error.Should().Contain("App:BaseUrl");
    }

    [Fact]
    public async Task A_tenant_at_its_cap_of_waiting_runs_does_not_mint_or_send()
    {
        var tenant = "cbk-" + Guid.NewGuid().ToString("n")[..8];
        var (_, entry) = await StoreTicketAsync();
        await SeedParkedAsync(entry, "ticket", tenant: tenant);
        var running = await _harness.SeedRunAsync(
            Guid.NewGuid(), entry, [new WorkflowActionAttempt { ActionType = "Request", Status = AttemptStatus.Running, LeasedBy = "n", LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) }],
            tenant: tenant);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:BaseUrl"] = PublicUrl,
            [WorkflowWaitLimits.MaxWaitingRunsKey] = "1",
        }).Build();

        var refused = await CallbackAttempts.MintAsync(Store, config, tenant, running.Id, 0, "n", new Dictionary<string, string> { ["Timeout"] = "1h" }, Ct);

        refused.Handoff.Should().BeNull();
        refused.Retryable.Should().BeTrue("a place may open");
        refused.Refusal.Should().Contain("runs waiting");
        (await LoadAsync(running.Id, tenant)).Actions[0].Wait.Should().BeNull("nothing was written");

        var other = await CallbackAttempts.MintAsync(Store, config, "cbk-" + Guid.NewGuid().ToString("n")[..8], running.Id, 0, "n", new Dictionary<string, string> { ["Timeout"] = "1h" }, Ct);
        other.Handoff.Should().BeNull("the run is not in that tenant, so there is nothing to hold the address");
    }

    [Fact]
    public async Task A_minted_address_is_saved_as_a_hash_with_its_deadline_before_anything_is_sent()
    {
        var (_, entry) = await StoreTicketAsync();
        var running = await _harness.SeedRunAsync(
            Guid.NewGuid(), entry, [new WorkflowActionAttempt { ActionType = "Request", Status = AttemptStatus.Running, LeasedBy = "n", LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) }]);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = PublicUrl }).Build();

        var minted = await CallbackAttempts.MintAsync(
            Store, config, StorageConstants.DefaultTenantId, running.Id, 0, "n",
            new Dictionary<string, string> { ["Timeout"] = "2h" }, Ct);

        minted.Handoff.Should().NotBeNull(minted.Refusal);
        var stored = await _harness.LoadRunAsync(running.Id);
        stored.Actions[0].Wait!.Key.Should().Be(CallbackIds.Hash(minted.Handoff!.Id));
        stored.Actions[0].Wait!.Deadline.Should().BeCloseTo(DateTimeOffset.UtcNow.AddHours(2), TimeSpan.FromMinutes(1));
        stored.ParkedKey.Should().Be(stored.Actions[0].Wait!.Key, "the address is found by the key every wait is found by");
        JsonSerializer.Serialize(stored).Should().NotContain(minted.Handoff.Id);
    }

    [Theory]
    [InlineData("30s")]
    [InlineData("31d")]
    [InlineData("soon")]
    public async Task A_timeout_outside_the_bounds_does_not_mint(string timeout)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = PublicUrl }).Build();

        var minted = await CallbackAttempts.MintAsync(
            Store, config, StorageConstants.DefaultTenantId, Guid.NewGuid(), 0, "n",
            new Dictionary<string, string> { ["Timeout"] = timeout }, Ct);

        minted.Handoff.Should().BeNull();
        minted.Retryable.Should().BeFalse("trying again would be refused the same");
    }

    [Fact]
    public async Task A_second_resume_of_a_callback_wait_the_step_still_holds_changes_nothing()
    {
        var (type, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, type, shape: a =>
        {
            a.Status = AttemptStatus.Running;
            a.LeasedBy = "some-node";
            a.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        });
        var hash = CallbackIds.Hash(id);

        async Task<bool> ResumeAsync(string value)
        {
            using var scope = fixture.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<WorkflowWaits>().ResumeAsync(
                run.Id, WorkflowResume.ConditionMet, w => w.Kind == WorkflowWait.CallbackKind && CallbackIds.SameHash(w.Key, hash), Ct,
                w => w.Received = new() { ["plan"] = value });
        }

        (await ResumeAsync("first")).Should().BeTrue();
        (await ResumeAsync("second")).Should().BeFalse("the step is still running and holds the wait, which has been ended once");

        var wait = (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!;
        wait.Received.Should().Contain("plan", "first");
        wait.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
    }

    // ---- Save-time checks ---------------------------------------------------------------------------

    [Fact]
    public async Task Save_accepts_a_request_that_resumes_on_a_callback_and_refuses_what_does_not_fit()
    {
        var ok = await ErrorsAsync(Workflow(Request(("ResumeOn", "callback"), ("Timeout", "2h"))));
        ok.Should().NotContain(e => e.Contains("ResumeOn") || e.Contains("Timeout"));

        (await ErrorsAsync(Workflow(Request(("ResumeOn", "poll"))))).Should().Contain(e => e.Contains("ResumeOn"));
        (await ErrorsAsync(Workflow(Request(("Timeout", "2h"))))).Should().Contain(e => e.Contains("Timeout"));
        (await ErrorsAsync(Workflow(Request(("OnTimeout", "[]"))))).Should().Contain(e => e.Contains("OnTimeout"));
        (await ErrorsAsync(Workflow(Request(("ResumeOn", "callback"), ("Timeout", "30s"))))).Should().Contain(e => e.Contains("Timeout"));
        (await ErrorsAsync(Workflow(Request(("ResumeOn", "callback"), ("Timeout", "45d"))))).Should().Contain(e => e.Contains("Timeout"));
    }

    [Fact]
    public async Task A_request_that_resumes_on_a_callback_cannot_be_inside_a_branch_or_an_undo()
    {
        var inner = JsonSerializer.Serialize(new[]
        {
            new { Type = "Request", Parameters = new Dictionary<string, string> { ["Request"] = "x", ["ResumeOn"] = "callback" } },
        });
        var branch = new WorkflowAction
        {
            Type = "Conditional",
            Parameters = new() { ["Condition"] = "true", ["ThenActions"] = inner },
        };
        var undo = Request(("ResumeOn", "callback"));
        var withUndo = new WorkflowAction { Type = "Email", Parameters = new() { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" }, Compensate = new WorkflowCompensation { Type = "Request", Parameters = undo.Parameters } };

        (await ErrorsAsync(Workflow(branch))).Should().Contain(e => e.Contains("callback") && e.Contains("branch"));
        (await ErrorsAsync(Workflow(withUndo))).Should().Contain(e => e.Contains("ResumeOn") && e.Contains("compensation"));
    }

    [Fact]
    public async Task The_onTimeout_branch_of_a_request_is_checked_exactly_like_a_waits()
    {
        static string Branch(params object[] children) => JsonSerializer.Serialize(children);
        var wait = new { Type = "Wait", Parameters = new Dictionary<string, string> { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "1h" } };
        var callback = new { Type = "Request", Parameters = new Dictionary<string, string> { ["Request"] = "x", ["ResumeOn"] = "callback", ["Timeout"] = "1h" } };
        var withPolicy = new { Type = "Email", OnFailure = "Halt", Parameters = new Dictionary<string, string> { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" } };
        var nested = new
        {
            Type = "Conditional",
            Parameters = new Dictionary<string, string> { ["Condition"] = "{{status}} == Published", ["ThenActions"] = Branch(wait) },
        };
        var deep = new
        {
            Type = "Conditional",
            Parameters = new Dictionary<string, string> { ["Condition"] = "{{status}} == Published", ["ThenActions"] = Branch(nested) },
        };

        foreach (var branch in new[] { Branch(wait), Branch(callback), Branch(withPolicy), Branch(nested), Branch(deep), Branch(nested, withPolicy) })
        {
            var onWait = new Dictionary<string, string> { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "1h", ["OnTimeout"] = branch };
            var onRequest = new Dictionary<string, string> { ["Request"] = "any-request", ["ResumeOn"] = "callback", ["Timeout"] = "1h", ["OnTimeout"] = branch };

            var forWait = (await ErrorsAsync(Workflow(new WorkflowAction { Type = "Wait", Parameters = onWait }))).Where(e => e.Contains("OnTimeout")).Order().ToList();
            var forRequest = (await ErrorsAsync(Workflow(new WorkflowAction { Type = "Request", Parameters = onRequest }))).Where(e => e.Contains("OnTimeout")).Order().ToList();

            forWait.Should().NotBeEmpty("each of these branches is refused under a Wait: {0}", branch);
            forRequest.Should().Equal(forWait, "the same branch gets the same refusals under a Request that resumes on a callback: {0}", branch);
        }
    }

    // ---- A Webhook step -------------------------------------------------------------------------------

    [Fact]
    public async Task A_webhook_step_sends_parks_and_resumes_once_on_a_post()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StoreReceiver(echo: false);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedWebhookRunAsync(entry, type, url);
            await DriveAsync();

            var parked = await _harness.LoadRunAsync(run.Id);
            parked.Status.Should().Be(RunStatus.Parked, parked.Actions[0].Error);
            parked.Actions[0].Wait!.Kind.Should().Be(WorkflowWait.CallbackKind);
            parked.Actions[0].Wait!.Key.Should().HaveLength(CallbackIds.HashLength);
            parked.Actions[0].LeasedBy.Should().BeNull("a parked step holds no lease");
            parked.Actions[1].Status.Should().Be(AttemptStatus.Pending, "nothing after the step is offered");

            var call = OAuthProviderStub.CallsTo(host).Should().ContainSingle().Subject;
            var (id, address) = CallbackIn(call.Body!);
            address.Should().Be($"{PublicUrl}{Route}/default/{id}");
            CallbackIds.Hash(id).Should().Be(parked.Actions[0].Wait!.Key, "what is stored is the hash of what was sent");

            (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK, "a repeat answers 200");
            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().BeNullOrEmpty("a webhook declares no outputs to read");
        OAuthProviderStub.CallsTo(host).Should().HaveCount(1, "the second half of the step does not send again");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task A_webhook_deadline_takes_the_onTimeout_branch_and_a_late_callback_is_refused()
    {
        var (type, entry) = await StoreTicketAsync();
        var address = $"cbk-hook-timeout-{Guid.NewGuid():N}@example.com";
        var onTimeout = JsonSerializer.Serialize(new[]
        {
            new { Type = "Email", Parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" } },
        });
        WorkflowRun run = null!;
        string id = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            (run, id) = await SeedParkedAsync(entry, type, shape: a =>
            {
                a.ActionType = "Webhook";
                a.Parameters = new() { ["Url"] = "https://unused.example/hook", ["ResumeOn"] = "callback", ["OnTimeout"] = onTimeout };
                a.Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1);
            });
            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut);
        Host.Services.GetRequiredService<RecordingEmailService>().Messages.Count(m => m.To == address).Should().Be(1, "the timeout branch sends once");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);

        (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the wait ended at the deadline");
    }

    [Fact]
    public async Task A_webhook_deadline_with_no_onTimeout_fails_the_step_for_good()
    {
        var (type, entry) = await StoreTicketAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            (run, _) = await SeedParkedAsync(entry, type, shape: a =>
            {
                a.ActionType = "Webhook";
                a.Parameters = new() { ["Url"] = "https://unused.example/hook", ["ResumeOn"] = "callback" };
                a.Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1);
            });
            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        done.Actions[0].Error.Should().Contain("did not arrive");
    }

    [Fact]
    public async Task A_repeat_post_to_a_webhook_step_answers_200_and_changes_nothing()
    {
        var (type, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, type, shape: a =>
        {
            a.ActionType = "Webhook";
            a.Parameters = new() { ["Url"] = "https://unused.example/hook", ["ResumeOn"] = "callback" };
        });

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
            var first = await _harness.LoadRunAsync(run.Id);

            (await PostAsync("default", id, "{\"x\":1}")).StatusCode.Should().Be(HttpStatusCode.OK);
            var second = await _harness.LoadRunAsync(run.Id);
            second.Actions[0].Wait!.ResumedAt.Should().Be(first.Actions[0].Wait!.ResumedAt);

            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1, "the run went on once");
    }

    [Fact]
    public async Task The_delivery_row_and_the_delivery_list_show_no_id_or_url_when_the_receiver_echoes_both()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StoreReceiver(echo: true);
        var workflow = Guid.NewGuid();
        WorkflowRun run = null!;
        string id = null!;
        string address = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedWebhookRunAsync(entry, type, url, workflowId: workflow);
            await DriveAsync();

            var call = OAuthProviderStub.CallsTo(host).Should().ContainSingle().Subject;
            (id, address) = CallbackIn(call.Body!);

            (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
            await DriveAsync();
        });

        var forms = new[] { id, address, address.Replace("/", "\\/"), Uri.EscapeDataString(address) };

        await using var session = Store.QuerySession();
        var rows = await session.Query<WebhookDelivery>().Where(d => d.RunId == run.Id).ToListAsync(Ct);
        var row = rows.Should().ContainSingle().Subject;
        row.ResponseBody.Should().Contain(ConnectorDeliveryRedaction.Marker, "the receiver echoed the address and the row says so without it");
        row.RequestHeaders.Should().NotBeEmpty();

        var admin = await _harness.AdminAsync();
        var listed = await (await admin.GetAsync($"/api/webhook-deliveries?workflowId={workflow}", Ct)).Content.ReadAsStringAsync(Ct);
        listed.Should().Contain(ConnectorDeliveryRedaction.Marker, "the list shows the response body to a caller who may read it");

        var held = new Dictionary<string, string>
        {
            ["the stored row"] = JsonSerializer.Serialize(row),
            ["the delivery list"] = listed,
            ["the run"] = JsonSerializer.Serialize(await _harness.LoadRunAsync(run.Id)),
            ["the log"] = string.Join('\n', _logs),
        };

        foreach (var (where, text) in held)
        {
            foreach (var form in forms)
            {
                text.Contains(form, StringComparison.Ordinal).Should().BeFalse("{0} must not hold the id or the url", where);
            }
        }
    }

    [Fact]
    public async Task A_webhook_step_without_resumeOn_sends_the_body_and_header_names_it_always_did()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StoreReceiver(echo: false);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedWebhookRunAsync(entry, type, url, resume: false);
            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);

        var call = OAuthProviderStub.CallsTo(host).Should().ContainSingle().Subject;
        using var sent = JsonDocument.Parse(call.Body!);
        sent.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal(
            "event", "tenant", "contentId", "contentType", "status", "data", "createdAt", "updatedAt");

        await using var session = Store.QuerySession();
        var content = (await session.LoadAsync<barakoCMS.Models.Content>(entry, Ct))!;
        var today = JsonSerializer.Serialize(new
        {
            @event = sent.RootElement.GetProperty("event").GetString(),
            tenant = "default",
            contentId = content.Id,
            contentType = content.ContentType,
            status = content.Status.ToString(),
            data = sent.RootElement.GetProperty("data"),
            createdAt = content.CreatedAt,
            updatedAt = content.UpdatedAt,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        call.Body.Should().Be(today, "the body is the one a webhook sent before a step could resume on a callback");

        (await DeliveryHeaderNamesAsync(run.Id)).Should().BeEquivalentTo(WebhookHeaderNames);
        (await IdempotencyKeysAsync(run.Id)).Should().Equal(new[] { $"{run.Id:N}-0" }, "the key is the runner's, as it always was");
    }

    [Fact]
    public async Task A_webhook_step_with_resumeOn_adds_the_callback_field_last_and_no_header()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StoreReceiver(echo: false);
        WorkflowRun run = null!;
        WorkflowRun erased = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedWebhookRunAsync(entry, type, url);
            erased = await SeedWebhookRunAsync(entry, type, url, shape: r => r.TriggerEvent = WorkflowEvents.Deleted);
            await DriveAsync();
        });

        var calls = OAuthProviderStub.CallsTo(host);
        calls.Should().HaveCount(2);

        var names = calls.Select(call =>
        {
            using var sent = JsonDocument.Parse(call.Body!);
            var callback = sent.RootElement.GetProperty("callback");
            callback.EnumerateObject().Select(p => p.Name).Should().Equal("url", "id");
            return sent.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        }).ToList();

        names.Should().ContainSingle(n => n.Count == 9).Which.Should().Equal(
            "event", "tenant", "contentId", "contentType", "status", "data", "createdAt", "updatedAt", "callback");
        names.Should().ContainSingle(n => n.Count == 5).Which.Should().Equal("event", "tenant", "contentId", "contentType", "callback");

        (await DeliveryHeaderNamesAsync(run.Id)).Should().BeEquivalentTo(WebhookHeaderNames, "no header carries the address");
        (await DeliveryHeaderNamesAsync(erased.Id)).Should().BeEquivalentTo(WebhookHeaderNames);
    }

    [Fact]
    public async Task A_webhook_send_that_is_tried_again_mints_a_new_address_and_key_and_voids_the_old_one()
    {
        var (type, entry) = await StoreTicketAsync();
        var calls = 0;
        var (host, url) = StoreReceiver(echo: false, status: () => ++calls == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedWebhookRunAsync(entry, type, url);
            await DriveAsync();
            await _harness.MakeDueAsync(run.Id);
            await DriveAsync();
        });

        var sent = OAuthProviderStub.CallsTo(host);
        sent.Should().HaveCount(2, "the first send failed and was tried again");

        var first = CallbackIn(sent[0].Body!).Id;
        var second = CallbackIn(sent[1].Body!).Id;
        CallbackIds.Hash(first).Should().NotBe(CallbackIds.Hash(second));

        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.Key.Should().Be(CallbackIds.Hash(second));
        (await PostAsync("default", first, "{}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the address of the lost try is void");
        (await PostAsync("default", second, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var keys = await IdempotencyKeysAsync(run.Id);
        keys.Should().HaveCount(2);
        keys.Should().OnlyHaveUniqueItems("a receiver that dedupes on the key must see a new key with the new address");
        keys.Should().AllSatisfy(k => System.Text.RegularExpressions.Regex.IsMatch(k, $"^{run.Id:N}-0-[0-9a-f]{{16}}$").Should().BeTrue());
        keys.Should().NotContain(k => k.Contains(CallbackIds.Hash(first)) || k.Contains(CallbackIds.Hash(second)), "the stored hash is not sent");
    }

    [Fact]
    public async Task A_signed_webhook_that_resumes_on_a_callback_verifies_over_the_body_with_the_callback_field()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StoreReceiver(echo: false);
        var secret = "whsec_cb_" + Guid.NewGuid().ToString("N");
        var protectedSecret = fixture.Services.GetRequiredService<ISecretProtector>().Protect(secret);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedWebhookRunAsync(entry, type, url, protectedSecret: protectedSecret);
            await DriveAsync();
        });

        var call = OAuthProviderStub.CallsTo(host).Should().ContainSingle().Subject;
        call.Body.Should().Contain("\"callback\":{");

        var timestamp = call.Headers![WebhookSigning.TimestampHeader];
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var material = Encoding.UTF8.GetBytes(timestamp + ".").Concat(Encoding.UTF8.GetBytes(call.Body!)).ToArray();
        call.Headers[WebhookSigning.SignatureHeader].Should().Be("sha256=" + Convert.ToHexStringLower(hmac.ComputeHash(material)));

        (await _harness.LoadRunAsync(run.Id)).Status.Should().Be(RunStatus.Parked);
    }

    [Fact]
    public async Task A_child_webhook_secret_in_the_onTimeout_of_a_webhook_is_stored_encrypted_and_read_back_redacted()
    {
        var secret = "whsec_child_" + Guid.NewGuid().ToString("N");
        var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await fixture.StoredUserTokenAsync("SuperAdmin"));

        var onTimeout = JsonSerializer.Serialize(new[]
        {
            new { Type = "Webhook", Parameters = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/child", ["Secret"] = secret } },
        });

        var response = await client.PostAsJsonAsync("/api/workflows", new
        {
            name = "cbk-child-" + Guid.NewGuid().ToString("N")[..12],
            triggerContentType = "article",
            triggerEvent = "Published",
            actions = new[]
            {
                new
                {
                    type = "Webhook",
                    parameters = new Dictionary<string, string>
                    {
                        ["Url"] = "https://hooks.example.com/x", ["ResumeOn"] = "callback", ["Timeout"] = "1h", ["OnTimeout"] = onTimeout,
                    },
                },
            },
        }, Ct);

        var body = await response.Content.ReadAsStringAsync(Ct);
        response.IsSuccessStatusCode.Should().BeTrue("got {0}: {1}", response.StatusCode, body);
        body.Should().NotContain(secret);

        using var created = JsonDocument.Parse(body);
        var id = created.RootElement.GetProperty("id").GetGuid();
        using var returned = JsonDocument.Parse(created.RootElement.GetProperty("actions")[0].GetProperty("parameters").GetProperty("OnTimeout").GetString()!);
        returned.RootElement[0].GetProperty("SecretSet").GetBoolean().Should().BeTrue();
        returned.RootElement[0].GetProperty("Parameters").TryGetProperty("Secret", out _).Should().BeFalse("a boolean stands in for the value");

        await using var session = Store.QuerySession();
        var json = await session.Json.FindByIdAsync<WorkflowDefinition>(id, Ct);
        json.Should().NotContain(secret);
        var stored = await session.LoadAsync<WorkflowDefinition>(id, Ct);
        using var storedBranch = JsonDocument.Parse(stored!.Actions.Single().Parameters["OnTimeout"]);
        fixture.Services.GetRequiredService<ISecretProtector>()
            .Unprotect(storedBranch.RootElement[0].GetProperty("Parameters").GetProperty("Secret").GetString()!)
            .Should().Be(secret);
    }

    [Fact]
    public void Saving_a_webhook_needs_the_rights_of_its_onTimeout_children_whether_or_not_it_resumes_on_a_callback()
    {
        var child = JsonSerializer.Serialize(new[]
        {
            new { Type = "CreateContent", Parameters = new Dictionary<string, string> { ["ContentType"] = "ticket" } },
        });

        WorkflowSaveRights.Needs(Workflow(Webhook(("ResumeOn", "callback"), ("Timeout", "1h"), ("OnTimeout", child))))
            .Should().ContainSingle(n => n.Type == "ticket" && n.Action == "create");
        WorkflowSaveRights.Needs(Workflow(Webhook(("OnTimeout", child))))
            .Should().ContainSingle(n => n.Type == "ticket" && n.Action == "create",
                "the rights walk reads the branch like the secret walk does, and the save refuses the parameter anyway");
        WorkflowSaveRights.Needs(Workflow(Webhook(("ResumeOn", "callback"), ("Timeout", "1h"))))
            .Should().BeEmpty("a Webhook with no OnTimeout carries no children to ask for");
    }

    [Theory]
    [InlineData("Webhook")]
    [InlineData("webhook")]
    [InlineData("WEBHOOK")]
    [InlineData("Request")]
    [InlineData("request")]
    public void A_secret_in_an_onTimeout_under_a_webhook_or_request_is_protected_whether_or_not_it_names_resumeOn(string carrier)
    {
        var secret = "whsec_failclosed_" + Guid.NewGuid().ToString("N");
        var protector = fixture.Services.GetRequiredService<ISecretProtector>();
        var onTimeout = JsonSerializer.Serialize(new[]
        {
            new { Type = "Webhook", Parameters = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/child", ["Secret"] = secret } },
        });
        var workflow = Workflow(new WorkflowAction { Type = carrier, Parameters = new() { ["Url"] = "https://hooks.example.com/x", ["OnTimeout"] = onTimeout } });

        WebhookSigning.ProtectSecrets(workflow, protector).Should().BeTrue();

        var stored = workflow.Actions[0].Parameters["OnTimeout"];
        stored.Should().NotContain(secret);
        using var branch = JsonDocument.Parse(stored);
        protector.Unprotect(branch.RootElement[0].GetProperty("Parameters").GetProperty("Secret").GetString()!).Should().Be(secret);

        WebhookSigning.WithoutSecret(carrier, workflow.Actions[0].Parameters)["OnTimeout"].Should().NotContain("Secret\":\"");
    }

    [Fact]
    public async Task A_webhook_that_resumes_on_a_callback_is_refused_inside_any_branch_at_any_depth()
    {
        static string Branch(params object[] children) => JsonSerializer.Serialize(children);
        var hook = new { Type = "Webhook", Parameters = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/x", ["ResumeOn"] = "callback", ["Timeout"] = "1h" } };
        var conditional = new
        {
            Type = "Conditional",
            Parameters = new Dictionary<string, string> { ["Condition"] = "{{status}} == Published", ["ThenActions"] = Branch(hook) },
        };
        var deep = new
        {
            Type = "Conditional",
            Parameters = new Dictionary<string, string> { ["Condition"] = "{{status}} == Published", ["ElseActions"] = Branch(conditional) },
        };

        var inWait = new WorkflowAction
        {
            Type = "Wait",
            Parameters = new() { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "1h", ["OnTimeout"] = Branch(hook) },
        };
        var inWebhook = Webhook(("ResumeOn", "callback"), ("Timeout", "1h"), ("OnTimeout", Branch(hook)));
        var inRequest = Request(("ResumeOn", "callback"), ("Timeout", "1h"), ("OnTimeout", Branch(hook)));
        var inDeep = new WorkflowAction { Type = "Conditional", Parameters = deep.Parameters };

        foreach (var parent in new[] { inWait, inWebhook, inRequest, inDeep })
        {
            (await ErrorsAsync(Workflow(parent))).Should().Contain(
                e => e.Contains("Webhook that resumes on a callback") && e.Contains("branch"), "under a {0}", parent.Type);
        }
    }

    // ---- Webhook save-time checks -------------------------------------------------------------------

    [Fact]
    public async Task Save_accepts_a_webhook_that_resumes_on_a_callback_and_refuses_what_does_not_fit()
    {
        var ok = await ErrorsAsync(Workflow(Webhook(("ResumeOn", "callback"), ("Timeout", "2h"))));
        ok.Should().NotContain(e => e.Contains("ResumeOn") || e.Contains("Timeout"));

        (await ErrorsAsync(Workflow(Webhook(("ResumeOn", "poll"))))).Should().Contain(e => e.Contains("ResumeOn"));
        (await ErrorsAsync(Workflow(Webhook(("Timeout", "2h"))))).Should().Contain(e => e.Contains("Timeout") && e.Contains("Webhook"));
        (await ErrorsAsync(Workflow(Webhook(("OnTimeout", "[]"))))).Should().Contain(e => e.Contains("OnTimeout"));
        (await ErrorsAsync(Workflow(Webhook(("ResumeOn", "callback"), ("Timeout", "30s"))))).Should().Contain(e => e.Contains("Timeout"));
        (await ErrorsAsync(Workflow(Webhook(("ResumeOn", "callback"), ("Timeout", "45d"))))).Should().Contain(e => e.Contains("Timeout"));
    }

    [Fact]
    public async Task A_webhook_that_resumes_on_a_callback_cannot_be_inside_a_branch_or_an_undo()
    {
        var inner = JsonSerializer.Serialize(new[]
        {
            new { Type = "Webhook", Parameters = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/x", ["ResumeOn"] = "callback" } },
        });
        var branch = new WorkflowAction
        {
            Type = "Conditional",
            Parameters = new() { ["Condition"] = "true", ["ThenActions"] = inner },
        };
        var undo = Webhook(("ResumeOn", "callback"));
        var withUndo = new WorkflowAction { Type = "Email", Parameters = new() { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" }, Compensate = new WorkflowCompensation { Type = "Webhook", Parameters = undo.Parameters } };

        (await ErrorsAsync(Workflow(branch))).Should().Contain(e => e.Contains("Webhook that resumes on a callback") && e.Contains("branch"));
        (await ErrorsAsync(Workflow(withUndo))).Should().Contain(e => e.Contains("ResumeOn") && e.Contains("compensation"));
    }

    [Fact]
    public async Task The_onTimeout_branch_of_a_webhook_is_checked_exactly_like_a_waits()
    {
        static string Branch(params object[] children) => JsonSerializer.Serialize(children);
        var wait = new { Type = "Wait", Parameters = new Dictionary<string, string> { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "1h" } };
        var callback = new { Type = "Webhook", Parameters = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/x", ["ResumeOn"] = "callback", ["Timeout"] = "1h" } };
        var withPolicy = new { Type = "Email", OnFailure = "Halt", Parameters = new Dictionary<string, string> { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" } };

        foreach (var branch in new[] { Branch(wait), Branch(callback), Branch(withPolicy) })
        {
            var onWait = new Dictionary<string, string> { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "1h", ["OnTimeout"] = branch };
            var onWebhook = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/x", ["ResumeOn"] = "callback", ["Timeout"] = "1h", ["OnTimeout"] = branch };

            var forWait = (await ErrorsAsync(Workflow(new WorkflowAction { Type = "Wait", Parameters = onWait }))).Where(e => e.Contains("OnTimeout")).Order().ToList();
            var forWebhook = (await ErrorsAsync(Workflow(new WorkflowAction { Type = "Webhook", Parameters = onWebhook }))).Where(e => e.Contains("OnTimeout")).Order().ToList();

            forWait.Should().NotBeEmpty("each of these branches is refused under a Wait: {0}", branch);
            forWebhook.Should().Equal(forWait, "the same branch gets the same refusals under a Webhook that resumes on a callback: {0}", branch);
        }
    }

    // ---- A Publish step -------------------------------------------------------------------------------

    [Fact]
    public async Task A_publish_step_stores_its_message_with_the_wait_sends_the_address_and_resumes_once_on_a_post()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StorePublishReceiver(echo: false);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedPublishRunAsync(entry, type, url);
            await DriveAsync();

            // One read, before any sender has run: the wait and the message were stored together.
            await using var read = Store.QuerySession();
            var parked = (await read.LoadAsync<WorkflowRun>(run.Id, Ct))!;
            var stored = await read.Query<OutboxMessage>().Where(m => m.RunId == run.Id).ToListAsync(Ct);

            parked.Status.Should().Be(RunStatus.Parked, parked.Actions[0].Error);
            parked.Actions[0].Wait!.Kind.Should().Be(WorkflowWait.CallbackKind);
            parked.Actions[0].LeasedBy.Should().BeNull("a parked step holds no lease");
            parked.Actions[1].Status.Should().Be(AttemptStatus.Pending, "nothing after the step is offered");
            var message = stored.Should().ContainSingle().Subject;
            message.Status.Should().Be(OutboxStatus.Pending);
            message.Callback!.Hash.Should().Be(parked.Actions[0].Wait!.Key, "the message names the address the wait waits on");
            OAuthProviderStub.CallsTo(host).Should().BeEmpty("nothing is sent until the sender runs");

            (await SendDueAsync()).Should().Be(1);

            var call = OAuthProviderStub.CallsTo(host).Should().ContainSingle().Subject;
            var (id, address) = PublishAddressIn(call.Body!);
            address.Should().Be($"{PublicUrl}{Route}/default/{id}");
            CallbackIds.Hash(id).Should().Be(parked.Actions[0].Wait!.Key, "what is stored is the hash of what was sent");
            id.Should().Be(ExpectedId(message), "the sender derived the id the runner minted");
            call.Headers!.Keys.Should().BeEquivalentTo(PublishHeaderNames, "no header carries the address");

            (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK, "a repeat answers 200");
            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().BeNullOrEmpty("a published message declares no outputs to read");
        OAuthProviderStub.CallsTo(host).Should().HaveCount(1, "the second half of the step does not send again");
        (await MessagesOfAsync(run.Id)).Should().ContainSingle().Which.Status.Should().Be(OutboxStatus.Delivered);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task A_publish_deadline_takes_the_onTimeout_branch_and_a_late_callback_is_refused()
    {
        var (type, entry) = await StoreTicketAsync();
        var address = $"cbk-publish-timeout-{Guid.NewGuid():N}@example.com";
        var onTimeout = JsonSerializer.Serialize(new[]
        {
            new { Type = "Email", Parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" } },
        });
        WorkflowRun run = null!;
        string id = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            (run, id) = await SeedParkedAsync(entry, type, shape: a =>
            {
                a.ActionType = "Publish";
                a.Parameters = new() { ["Url"] = "https://unused.example/in", ["ResumeOn"] = "callback", ["OnTimeout"] = onTimeout };
                a.Wait!.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1);
            });
            await DriveAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut);
        Host.Services.GetRequiredService<RecordingEmailService>().Messages.Count(m => m.To == address).Should().Be(1, "the timeout branch sends once");
        (await MessagesOfAsync(run.Id)).Should().BeEmpty("the second half of a step that waited stages no message");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);

        (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the wait ended at the deadline");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, OutboxStatus.Delivered)]
    [InlineData(HttpStatusCode.BadRequest, OutboxStatus.DeadLettered)]
    public async Task No_stored_message_holds_the_id_or_the_address_while_pending_after_delivery_or_after_dead_letter(
        HttpStatusCode answer, OutboxStatus expected)
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StorePublishReceiver(echo: false, status: () => answer);
        WorkflowRun run = null!;
        string id = null!;
        string address = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedPublishRunAsync(entry, type, url);
            await DriveAsync();

            var pending = (await MessagesOfAsync(run.Id)).Should().ContainSingle().Subject;
            pending.Status.Should().Be(OutboxStatus.Pending);
            id = ExpectedId(pending);
            address = $"{PublicUrl}{Route}/default/{id}";
            AssertHoldsNone(await MessagesOfAsync(run.Id), id, address, "a pending message");

            await SendDueAsync();
        });

        var sent = (await MessagesOfAsync(run.Id)).Should().ContainSingle().Subject;
        sent.Status.Should().Be(expected);
        sent.Attempts.Should().Be(1);
        AssertHoldsNone([sent], id, address, $"a {expected} message");
        sent.Body.Should().Contain(sent.Callback!.UrlHole, "the stored body still holds the stand-ins, so what was signed was not written back");
        OAuthProviderStub.CallsTo(host).Should().ContainSingle();
        PublishAddressIn(OAuthProviderStub.CallsTo(host)[0].Body!).Id.Should().Be(id, "the message that was sent did hold the id");

        if (expected == OutboxStatus.DeadLettered)
        {
            (await _harness.LoadRunAsync(run.Id)).Status.Should().Be(RunStatus.Parked, "a dead-lettered message leaves the run waiting for its deadline");
        }
    }

    [Fact]
    public async Task A_redelivery_after_an_error_sends_the_same_id_and_the_same_body_bytes()
    {
        var (type, entry) = await StoreTicketAsync();
        var calls = 0;
        var (host, url) = StorePublishReceiver(echo: false, status: () => ++calls == 1 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedPublishRunAsync(entry, type, url);
            await DriveAsync();
            (await SendDueAsync()).Should().Be(0, "the receiver answered 500");
            (await SendDueAsync(DateTimeOffset.UtcNow.AddMinutes(2))).Should().Be(1);
        });

        var sent = OAuthProviderStub.CallsTo(host);
        sent.Should().HaveCount(2);
        sent[1].Body.Should().Be(sent[0].Body, "the second send is the first, byte for byte");
        PublishAddressIn(sent[1].Body!).Should().Be(PublishAddressIn(sent[0].Body!));
        sent[1].Headers![WebhookSigning.DeliveryHeader].Should().Be(sent[0].Headers![WebhookSigning.DeliveryHeader]);
        sent[1].Headers!["Idempotency-Key"].Should().Be(sent[0].Headers!["Idempotency-Key"], "a redelivery is the same message");

        var message = (await MessagesOfAsync(run.Id)).Should().ContainSingle().Subject;
        message.Status.Should().Be(OutboxStatus.Delivered);
        message.Attempts.Should().Be(2);
        (await PostAsync("default", PublishAddressIn(sent[0].Body!).Id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_publish_step_run_again_stores_a_new_message_sends_a_new_id_and_voids_the_old_one()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StorePublishReceiver(echo: false);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedPublishRunAsync(entry, type, url);
            await DriveAsync();
            (await SendDueAsync()).Should().Be(1);
            (await MessagesOfAsync(run.Id)).Should().ContainSingle().Which.Status.Should().Be(OutboxStatus.Delivered);

            // The step is run again after its wait is over, as a retry of a step does.
            await using (var session = Store.LightweightSession())
            {
                var stored = (await session.LoadAsync<WorkflowRun>(run.Id, Ct))!;
                stored.Actions[0].Status = AttemptStatus.Pending;
                stored.Actions[0].Wait = null;
                stored.Actions[0].NextAttemptAt = null;
                stored.Recompute();
                session.Update(stored);
                await session.SaveChangesAsync(Ct);
            }

            await DriveAsync();
            (await SendDueAsync()).Should().Be(1, "the new message is not the old one, which is already delivered");
        });

        var messages = await MessagesOfAsync(run.Id);
        messages.Should().HaveCount(2, "a message known by the step's key alone would have been skipped as already stored");
        messages.Select(m => m.Id).Should().OnlyHaveUniqueItems();
        messages.Should().OnlyContain(m => m.Status == OutboxStatus.Delivered);

        var sent = OAuthProviderStub.CallsTo(host);
        sent.Should().HaveCount(2);
        var first = PublishAddressIn(sent[0].Body!).Id;
        var second = PublishAddressIn(sent[1].Body!).Id;
        CallbackIds.Hash(first).Should().NotBe(CallbackIds.Hash(second));
        sent[1].Headers!["Idempotency-Key"].Should().NotBe(sent[0].Headers!["Idempotency-Key"], "a new message carries a new key");

        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.Key.Should().Be(CallbackIds.Hash(second));
        (await PostAsync("default", first, "{}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "the address of the first send is void");
        (await PostAsync("default", second, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_stored_message_the_delivery_rows_and_the_delivery_list_hold_no_id_or_url_when_the_receiver_echoes_both()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StorePublishReceiver(echo: true, status: () => HttpStatusCode.BadRequest);
        var workflow = Guid.NewGuid();
        WorkflowRun run = null!;
        string id = null!;
        string address = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedPublishRunAsync(entry, type, url, workflowId: workflow);
            await DriveAsync();
            await SendDueAsync();

            (id, address) = PublishAddressIn(OAuthProviderStub.CallsTo(host).Should().ContainSingle().Subject.Body!);
            (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
            await DriveAsync();
        });

        await using var session = Store.QuerySession();
        var rows = await session.Query<WebhookDelivery>().Where(d => d.RunId == run.Id).ToListAsync(Ct);
        var row = rows.Should().ContainSingle().Subject;
        row.Event.Should().Be("Publish");
        row.ResponseStatus.Should().Be(400, "the receiver refused, so the sender dead-lettered the message and wrote a log line");

        var admin = await _harness.AdminAsync();
        var listed = await (await admin.GetAsync($"/api/webhook-deliveries?workflowId={workflow}", Ct)).Content.ReadAsStringAsync(Ct);
        listed.Should().Contain(row.Id.ToString(), "the list shows the row the sender wrote");

        _logs.Should().NotBeEmpty("the host wrote log lines, so the check below looked at something");
        _senderLog.Should().Contain(l => l.Contains("dead-lettered"), "the sender wrote a line for this message, so its log is not empty");

        var held = new Dictionary<string, string>
        {
            ["the stored message"] = JsonSerializer.Serialize(await MessagesOfAsync(run.Id)),
            ["the stored row"] = JsonSerializer.Serialize(row),
            ["the delivery list"] = listed,
            ["the run"] = JsonSerializer.Serialize(await _harness.LoadRunAsync(run.Id)),
            ["the log"] = string.Join('\n', _logs),
            ["the sender log"] = string.Join('\n', _senderLog),
        };

        foreach (var (where, text) in held)
        {
            foreach (var form in new[] { id, address, address.Replace("/", "\\/"), Uri.EscapeDataString(address) })
            {
                text.Contains(form, StringComparison.Ordinal).Should().BeFalse("{0} must not hold the id or the url", where);
            }
        }
    }

    [Fact]
    public async Task A_publish_step_without_resumeOn_stores_and_sends_the_message_it_always_did()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StorePublishReceiver(echo: false);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedPublishRunAsync(entry, type, url, resume: false, payload: "{\"name\":\"{{data.Name}}\"}");
            await DriveAsync();
            await SendDueAsync();
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        var message = (await MessagesOfAsync(run.Id)).Should().ContainSingle().Subject;
        message.Callback.Should().BeNull();
        message.Id.Should().Be(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("publish:" + done.Actions[0].IdempotencyKey))[..16]));

        var call = OAuthProviderStub.CallsTo(host).Should().ContainSingle().Subject;
        call.Body.Should().Be(message.Body, "the bytes sent are the bytes stored");
        call.Headers!.Keys.Should().BeEquivalentTo(PublishHeaderNames);
        call.Headers["Idempotency-Key"].Should().Be(message.Id.ToString());
        call.Headers[WebhookSigning.DeliveryHeader].Should().Be(message.Id.ToString());
        using var body = JsonDocument.Parse(call.Body!);
        body.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("messageId", "topic", "messageType", "tenant", "createdAt", "payload");
        body.RootElement.GetProperty("payload").EnumerateObject().Select(p => p.Name).Should().Equal("name");
    }

    [Fact]
    public async Task A_signed_publish_that_resumes_on_a_callback_verifies_over_the_filled_body()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StorePublishReceiver(echo: false);
        var secret = "whsec_cbp_" + Guid.NewGuid().ToString("N");
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedPublishRunAsync(
                entry, type, url, protectedSecret: fixture.Services.GetRequiredService<ISecretProtector>().Protect(secret));
            await DriveAsync();
            await SendDueAsync();
        });

        var call = OAuthProviderStub.CallsTo(host).Should().ContainSingle().Subject;
        var (id, _) = PublishAddressIn(call.Body!);
        id.Should().NotBeNullOrEmpty("the signed bytes are the ones that hold the id");

        var timestamp = call.Headers![WebhookSigning.TimestampHeader];
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var material = Encoding.UTF8.GetBytes(timestamp + ".").Concat(Encoding.UTF8.GetBytes(call.Body!)).ToArray();
        call.Headers[WebhookSigning.SignatureHeader].Should().Be("sha256=" + Convert.ToHexStringLower(hmac.ComputeHash(material)));
        (await _harness.LoadRunAsync(run.Id)).Status.Should().Be(RunStatus.Parked);
    }

    [Fact]
    public async Task A_message_stored_before_the_change_is_sent_unchanged()
    {
        var id = Guid.NewGuid();
        var oldBody = "{\"messageId\":\"" + id + "\",\"topic\":\"articles\",\"messageType\":\"article.published\",\"payload\":{\"title\":\"hello\"}}";
        var oldShape = JsonSerializer.Serialize(new
        {
            id,
            tenant = "default",
            contentType = "article",
            contentId = Guid.NewGuid(),
            topic = "articles",
            messageType = "article.published",
            url = "https://old.example/in",
            body = oldBody,
            createdAt = DateTimeOffset.UtcNow,
            status = 0,
            attempts = 0,
            nextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        oldShape.Should().NotContain("callback", "a message of the old shape has no such member");
        var message = JsonSerializer.Deserialize<OutboxMessage>(oldShape, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        await using (var session = Store.LightweightSession())
        {
            session.Store(message);
            await session.SaveChangesAsync(Ct);
        }

        var sent = new List<OutboxMessage>();
        var transport = new RecordingTransport(m =>
        {
            sent.Add(m);
            return OutboxSendResult.Ok(200, 1);
        });

        await using (var session = Store.LightweightSession())
        {
            await SenderWith(transport, null).DeliverDueAsync(session, DateTimeOffset.UtcNow, Ct);
        }

        sent.Should().ContainSingle(m => m.Id == id).Which.Body.Should().Be(oldBody, "it is sent as it was stored, with no key needed");
        await using var read = Store.QuerySession();
        (await read.LoadAsync<OutboxMessage>(id, Ct))!.Status.Should().Be(OutboxStatus.Delivered);
    }

    [Fact]
    public async Task A_message_whose_hash_no_key_matches_is_dead_lettered_with_a_reason_that_names_nothing_secret()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StorePublishReceiver(echo: false);
        WorkflowRun run = null!;
        var calls = 0;
        var elsewhere = new SecretProtector(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Secrets:Key"] = "another-deployments-key-material-0123456789" }).Build());

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedPublishRunAsync(entry, type, url);
            await DriveAsync();
        });
        var pending = (await MessagesOfAsync(run.Id)).Should().ContainSingle().Subject;
        var id = ExpectedId(pending);

        await using (var session = Store.LightweightSession())
        {
            await SenderWith(new RecordingTransport(_ =>
            {
                calls++;
                return OutboxSendResult.Ok(200, 1);
            }), elsewhere).DeliverDueAsync(session, DateTimeOffset.UtcNow, Ct);
        }

        calls.Should().Be(0, "nothing is sent that the address could not be made for");
        OAuthProviderStub.CallsTo(host).Should().BeEmpty();
        var dead = (await MessagesOfAsync(run.Id)).Should().ContainSingle().Subject;
        dead.Status.Should().Be(OutboxStatus.DeadLettered);
        dead.LastError.Should().NotBeNullOrEmpty();
        dead.LastError.Should().NotContain(id).And.NotContain(dead.Callback!.Hash).And.NotContain(dead.Callback.Nonce);

        await using var read = Store.QuerySession();
        var rows = await read.Query<WebhookDelivery>().Where(d => d.RunId == run.Id).ToListAsync(Ct);
        rows.Should().ContainSingle().Which.Error.Should().Be(dead.LastError);
    }

    // ---- Publish save-time checks -------------------------------------------------------------------

    [Fact]
    public async Task Save_accepts_a_publish_that_resumes_on_a_callback_and_refuses_what_does_not_fit()
    {
        var plain = "{\"name\":\"{{data.Name}}\"}";
        var ok = await ErrorsAsync(Workflow(Publish(PublishCallbackPayload, ("ResumeOn", "callback"), ("Timeout", "2h"))));
        ok.Should().NotContain(e => e.Contains("ResumeOn") || e.Contains("Timeout") || e.Contains("Payload"));

        (await ErrorsAsync(Workflow(Publish(plain, ("ResumeOn", "poll"))))).Should().Contain(e => e.Contains("ResumeOn"));
        (await ErrorsAsync(Workflow(Publish(plain, ("Timeout", "2h"))))).Should().Contain(e => e.Contains("Timeout") && e.Contains("Publish"));
        (await ErrorsAsync(Workflow(Publish(plain, ("OnTimeout", "[]"))))).Should().Contain(e => e.Contains("OnTimeout"));
        (await ErrorsAsync(Workflow(Publish(plain, ("ResumeOn", "callback"), ("Timeout", "30s"))))).Should().Contain(e => e.Contains("Timeout"));
        (await ErrorsAsync(Workflow(Publish(plain, ("ResumeOn", "callback"), ("Timeout", "45d"))))).Should().Contain(e => e.Contains("Timeout"));
    }

    [Fact]
    public async Task A_publish_payload_may_name_the_address_only_when_the_step_resumes_on_a_callback()
    {
        (await ErrorsAsync(Workflow(Publish(PublishCallbackPayload)))).Should().Contain(
            e => e.Contains("Payload") && e.Contains("callback.url") && e.Contains("ResumeOn"), "a step with no ResumeOn has no address to send");

        var withResume = ("ResumeOn", "callback");
        var withTimeout = ("Timeout", "1h");
        foreach (var refused in new[] { "{{callback.id|upper}}", "{{callback.x}}", "{{callback}}", "{{= callback.url}}" })
        {
            var errors = await ErrorsAsync(Workflow(Publish("{\"x\":\"" + refused + "\"}", withResume, withTimeout)));

            errors.Should().Contain(
                e => e.Contains("Payload") && e.Contains("callback.url") && e.Contains("callback.id"), "{0} is refused with a message that names the allowed names", refused);
        }
    }

    [Fact]
    public async Task A_publish_that_resumes_on_a_callback_cannot_be_inside_a_branch_or_an_undo()
    {
        var inner = JsonSerializer.Serialize(new[]
        {
            new
            {
                Type = "Publish",
                Parameters = new Dictionary<string, string>
                {
                    ["Url"] = "https://hooks.example.com/x", ["Topic"] = "t", ["MessageType"] = "m", ["Payload"] = "{\"x\":\"{{id}}\"}", ["ResumeOn"] = "callback",
                },
            },
        });
        var branch = new WorkflowAction
        {
            Type = "Conditional",
            Parameters = new() { ["Condition"] = "true", ["ThenActions"] = inner },
        };
        var undo = Publish("{\"x\":\"{{id}}\"}", ("ResumeOn", "callback"));
        var withUndo = new WorkflowAction { Type = "Email", Parameters = new() { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" }, Compensate = new WorkflowCompensation { Type = "Publish", Parameters = undo.Parameters } };

        (await ErrorsAsync(Workflow(branch))).Should().Contain(e => e.Contains("Publish that resumes on a callback") && e.Contains("branch"));
        (await ErrorsAsync(Workflow(withUndo))).Should().Contain(e => e.Contains("ResumeOn") && e.Contains("compensation"));
    }

    [Fact]
    public async Task The_onTimeout_branch_of_a_publish_is_checked_exactly_like_a_waits()
    {
        static string Branch(params object[] children) => JsonSerializer.Serialize(children);
        var wait = new { Type = "Wait", Parameters = new Dictionary<string, string> { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "1h" } };
        var callback = new { Type = "Webhook", Parameters = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/x", ["ResumeOn"] = "callback", ["Timeout"] = "1h" } };
        var withPolicy = new { Type = "Email", OnFailure = "Halt", Parameters = new Dictionary<string, string> { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" } };

        foreach (var branch in new[] { Branch(wait), Branch(callback), Branch(withPolicy) })
        {
            var onWait = new Dictionary<string, string> { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "1h", ["OnTimeout"] = branch };
            var forWait = (await ErrorsAsync(Workflow(new WorkflowAction { Type = "Wait", Parameters = onWait }))).Where(e => e.Contains("OnTimeout")).Order().ToList();
            var forPublish = (await ErrorsAsync(Workflow(Publish(
                PublishCallbackPayload, ("ResumeOn", "callback"), ("Timeout", "1h"), ("OnTimeout", branch))))).Where(e => e.Contains("OnTimeout")).Order().ToList();

            forWait.Should().NotBeEmpty("each of these branches is refused under a Wait: {0}", branch);
            forPublish.Should().Equal(forWait, "the same branch gets the same refusals under a Publish that resumes on a callback: {0}", branch);
        }
    }

    // ---- The address does not go over cleartext ------------------------------------------------------

    private static string Http(string url) => url.Replace("https://", "http://", StringComparison.Ordinal);

    [Fact]
    public async Task A_step_that_resumes_on_a_callback_is_refused_an_http_url_at_save_for_all_three_step_types()
    {
        var (_, httpSlug) = await StoreProviderAsync(echo: false, [], null, plainHttp: true);
        var (_, httpsSlug) = await StoreProviderAsync(echo: false, outputs: []);
        var resume = (Name: "ResumeOn", Value: "callback");
        var timeout = (Name: "Timeout", Value: "1h");

        var cases = new (string Type, WorkflowAction Http, WorkflowAction Https, string Field)[]
        {
            ("Publish", Publish(PublishCallbackPayload, resume, timeout, ("Url", "http://hooks.example.com/x")),
                Publish(PublishCallbackPayload, resume, timeout, ("Url", "https://hooks.example.com/x")), "Url"),
            ("Webhook", Webhook(resume, timeout, ("Url", "http://hooks.example.com/x")),
                Webhook(resume, timeout, ("Url", "https://hooks.example.com/x")), "Url"),
            ("Request", Request(resume, timeout, ("Request", httpSlug)), Request(resume, timeout, ("Request", httpsSlug)), "Request"),
        };

        foreach (var c in cases)
        {
            (await ErrorsAsync(Workflow(c.Http))).Should().Contain(
                e => e.StartsWith($"actions[0].parameters.{c.Field}:", StringComparison.Ordinal) && e.Contains(WebhookSigning.InsecureCallbackUrlReason),
                "a {0} that resumes on a callback is refused an http address", c.Type);
            (await ErrorsAsync(Workflow(c.Https))).Should().NotContain(e => e.Contains("https URL"), "a {0} with an https address is accepted", c.Type);
        }

        // No ResumeOn, no secret: no address goes out, so the old rule stands and http is accepted.
        (await ErrorsAsync(Workflow(Webhook(("Url", "http://hooks.example.com/x"))))).Should().NotContain(e => e.Contains("https URL"));
        (await ErrorsAsync(Workflow(Publish("{\"x\":\"{{id}}\"}", ("Url", "http://hooks.example.com/x"))))).Should().NotContain(e => e.Contains("https URL"));
    }

    [Fact]
    public async Task The_opt_in_lets_a_step_that_resumes_on_a_callback_use_an_http_url()
    {
        var (_, httpSlug) = await StoreProviderAsync(echo: false, [], null, plainHttp: true);
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        var optedIn = new WorkflowSchemaValidator(
            services.GetRequiredService<IWorkflowPluginRegistry>(),
            services.GetRequiredService<IQuerySession>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [WebhookSigning.AllowInsecureSignedUrlsKey] = "true" }).Build(),
            services.GetRequiredService<WorkflowTriggerRegistry>(),
            services.GetRequiredService<WorkflowExecutors>());
        var resume = (Name: "ResumeOn", Value: "callback");
        var timeout = (Name: "Timeout", Value: "1h");

        foreach (var action in new[]
        {
            Publish(PublishCallbackPayload, resume, timeout, ("Url", "http://hooks.example.com/x")),
            Webhook(resume, timeout, ("Url", "http://hooks.example.com/x")),
            Request(resume, timeout, ("Request", httpSlug)),
        })
        {
            var result = await optedIn.ValidateAsync(Workflow(action), Ct);

            result.Errors.Should().NotContain(e => e.Message.Contains("https URL"), "{0} may use http when the deployment opted in", action.Type);
        }
    }

    [Fact]
    public async Task A_publish_that_resumes_on_a_callback_is_not_sent_to_an_http_url_and_is_dead_lettered()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StorePublishReceiver(echo: false);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedPublishRunAsync(entry, type, Http(url));
            await DriveAsync();
            await SendDueAsync();
        });

        OAuthProviderStub.CallsTo(host).Should().BeEmpty("no request was made");
        var dead = (await MessagesOfAsync(run.Id)).Should().ContainSingle().Subject;
        dead.Status.Should().Be(OutboxStatus.DeadLettered);
        dead.Attempts.Should().Be(1);
        dead.LastError.Should().Be(WebhookSigning.InsecureCallbackUrlReason);
        dead.Body.Should().Contain(dead.Callback!.UrlHole, "the stored body still holds the stand-ins");
        (await _harness.LoadRunAsync(run.Id)).Status.Should().Be(RunStatus.Parked, "the run waits for its deadline");
    }

    [Fact]
    public async Task A_webhook_that_resumes_on_a_callback_is_not_sent_to_an_http_url()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, url) = StoreReceiver(echo: false);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedWebhookRunAsync(entry, type, Http(url));
            await DriveAsync();
        });

        OAuthProviderStub.CallsTo(host).Should().BeEmpty("no request was made");
        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        done.Actions[0].Error.Should().Contain(WebhookSigning.InsecureCallbackUrlReason);
        done.Actions[0].Wait.Should().BeNull("a refused send leaves no wait behind");
    }

    [Fact]
    public async Task A_request_that_resumes_on_a_callback_is_not_sent_to_an_http_connector()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, slug) = await StoreProviderAsync(echo: false, [], null, plainHttp: true);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedRequestRunAsync(entry, type, slug);
            await DriveAsync();
        });

        OAuthProviderStub.CallsTo(host).Should().BeEmpty("no request was made");
        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Failed);
        done.Actions[0].Error.Should().Contain(WebhookSigning.InsecureCallbackUrlReason);
        done.Actions[0].Wait.Should().BeNull("a refused send leaves no wait behind");
    }

    // ---- What a callback body is read for ------------------------------------------------------------

    [Theory]
    [InlineData("Publish")]
    [InlineData("Webhook")]
    public async Task A_step_other_than_a_request_resumes_with_no_outputs_even_when_it_carries_capture_parameters(string type)
    {
        var (ticket, entry) = await StoreTicketAsync();
        var request = await StoreRequestAsync(("plan", "$.plan"));
        var (run, id) = await SeedParkedAsync(entry, ticket, request, capture: ["plan"], shape: a => a.ActionType = type);

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var res = await PostAsync("default", id, "this is not json");

            res.StatusCode.Should().Be(HttpStatusCode.OK, "the body of a {0} step is not read", type);
            var resumed = await _harness.LoadRunAsync(run.Id);
            resumed.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
            resumed.Actions[0].Wait!.Received.Should().BeNullOrEmpty();
        });
    }

    // ---- A message that cannot be filled ------------------------------------------------------------

    [Fact]
    public async Task A_message_with_a_reference_built_by_hand_that_is_incomplete_is_dead_lettered_once_with_a_reason()
    {
        var now = DateTimeOffset.UtcNow;
        var message = new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Tenant = "default",
            RunId = Guid.NewGuid(),
            Url = "https://receiver.example/in",
            Body = "{}",
            CreatedAt = now,
            NextAttemptAt = now.AddMinutes(-1),
            Callback = new OutboxCallback
            {
                Nonce = CallbackIds.NewNonce(),
                Hash = CallbackIds.Hash(CallbackIds.NewId()),
                ExpiresAt = now.AddHours(1),
                Route = string.Empty,
                UrlHole = string.Empty,
                IdHole = string.Empty,
            },
        };
        await using (var session = Store.LightweightSession())
        {
            session.Store(message);
            await session.SaveChangesAsync(Ct);
        }

        var sent = new List<Guid>();
        var transport = new RecordingTransport(m =>
        {
            sent.Add(m.Id);
            return OutboxSendResult.Ok(200, 1);
        });

        await using (var session = Store.LightweightSession())
        {
            await SenderWith(transport, Host.Services.GetRequiredService<ISecretProtector>()).DeliverDueAsync(session, now, Ct);
        }

        sent.Should().NotContain(message.Id, "nothing is sent for a reference that cannot be filled");
        await using var read = Store.QuerySession();
        var stored = (await read.LoadAsync<OutboxMessage>(message.Id, Ct))!;
        stored.Status.Should().Be(OutboxStatus.DeadLettered);
        stored.Attempts.Should().Be(1, "it is dead-lettered once and not picked up again");
        stored.LastError.Should().Contain("incomplete");
    }

    // ---- Branch gate ------------------------------------------------------------------------------

    [Fact]
    public async Task A_publish_without_resumeOn_is_not_read_for_branches_and_one_with_it_is()
    {
        var wait = JsonSerializer.Serialize(new[]
        {
            new { Type = "Wait", Parameters = new Dictionary<string, string> { ["Until"] = "EntryState", ["State"] = "Approved", ["Timeout"] = "1h" } },
        });
        var plain = "{\"x\":\"{{id}}\"}";

        var without = await ErrorsAsync(Workflow(Publish(plain, ("ThenActions", wait))));
        var with = await ErrorsAsync(Workflow(Publish(plain, ("ThenActions", wait), ("ResumeOn", "callback"), ("Timeout", "1h"))));

        without.Should().NotContain(e => e.Contains("ThenActions"), "a Publish that never had branches is not read for them now");
        with.Should().Contain(e => e.Contains("ThenActions"), "once it names ResumeOn its branches are read, and a Wait cannot be inside one");
    }

    // ---- Logs, idempotency keys, rate limit, tenants, the lookup ------------------------------------

    [Fact]
    public async Task The_id_is_in_no_log_event_for_a_200_a_404_a_413_a_trailing_slash_an_upper_case_path_or_a_refused_bearer()
    {
        var (type, entry) = await StoreTicketAsync();
        var big = "{\"pad\":\"" + new string('x', 64 * 1024) + "\"}";
        var ids = new List<string>();

        async Task<string> NewIdAsync()
        {
            var (_, id) = await SeedParkedAsync(entry, type);
            ids.Add(id);
            return id;
        }

        async Task<HttpStatusCode> PostToAsync(string path, string body, string? bearer = null)
        {
            using var client = Client();
            if (bearer is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var res = await client.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"), Ct);
            return res.StatusCode;
        }

        (await PostToAsync($"{Route}/default/{await NewIdAsync()}", "{}")).Should().Be(HttpStatusCode.OK);

        var unknown = CallbackIds.NewId();
        ids.Add(unknown);
        (await PostToAsync($"{Route}/default/{unknown}", "{}")).Should().Be(HttpStatusCode.NotFound);

        (await PostToAsync($"{Route}/default/{await NewIdAsync()}", big)).Should().Be(HttpStatusCode.RequestEntityTooLarge);
        await PostToAsync($"{Route}/default/{await NewIdAsync()}/", "{}");
        await PostToAsync($"/API/Workflow-Callbacks/default/{await NewIdAsync()}", "{}");

        // A bearer minted for another tenant is refused by the tenant check, which logs a warning with the path.
        var token = Host.Services.GetRequiredService<IJwtMinter>().Mint(
            Host.Services.GetRequiredService<IConfiguration>()["JWT:Audience"],
            DateTime.UtcNow.AddMinutes(5),
            [
                new Claim("UserId", Guid.NewGuid().ToString()),
                new Claim("Username", "someone"),
                new Claim("tenant", "another-tenant"),
                new Claim(ClaimTypes.Role, "User"),
            ]);
        var refused = await PostToAsync($"{Route}/default/{await NewIdAsync()}", "{}", token);
        refused.Should().Be(HttpStatusCode.Forbidden);

        var lines = _logs.ToList();
        lines.Should().Contain(l => l.Contains("Tenant access denied") && l.Contains("/api/workflow-callbacks/default/{id}"), "the refused bearer is logged with the masked path");
        lines.Should().Contain(l => l.Contains("HTTP POST /api/workflow-callbacks/default/{id} responded 200"), "the request log names the route and not the id");
        lines.Should().Contain(l => l.Contains("/api/workflow-callbacks/default/{id}") && l.Contains("404"));
        lines.Should().Contain(l => l.Contains("/api/workflow-callbacks/default/{id}") && l.Contains("413"));
        foreach (var id in ids)
        {
            lines.Should().NotContain(l => l.Contains(id, StringComparison.Ordinal), "no log message or property holds an id");
        }
    }

    [Fact]
    public async Task An_idempotency_key_does_not_store_the_id_or_turn_a_repeat_into_a_409()
    {
        var (type, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, type);
        var key = "cbk-" + Guid.NewGuid().ToString("N");

        async Task<HttpStatusCode> PostKeyedAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Route}/default/{id}")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Idempotency-Key", key);
            using var res = await Client().SendAsync(request, Ct);
            return res.StatusCode;
        }

        (await PostKeyedAsync()).Should().Be(HttpStatusCode.OK);
        (await PostKeyedAsync()).Should().Be(HttpStatusCode.OK, "the route answers a repeat itself");

        await using var session = Store.QuerySession();
        var records = await session.Query<IdempotencyRecord>().Where(r => r.Path.Contains(id)).ToListAsync(Ct);
        records.Should().BeEmpty("the filter leaves this route alone, so the path is not stored");
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
    }

    [Fact]
    public async Task Calls_over_the_limit_are_refused_with_a_429_whatever_slug_they_name()
    {
        var host = fixture.WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new Dictionary<string, string?> { [$"{RateLimitSetup.Section}:Global:PermitLimit"] = "100000" })));
        using var client = host.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 125; i++)
        {
            using var res = await client.PostAsync(
                $"{Route}/slug-{i}/{CallbackIds.NewId()}", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
            statuses.Add(res.StatusCode);
        }

        statuses.Take(100).Should().OnlyContain(s => s == HttpStatusCode.NotFound);
        statuses.Should().Contain(HttpStatusCode.TooManyRequests, "varying the slug did not get past the limit");
    }

    [Fact]
    public async Task A_paused_tenant_answers_like_an_unknown_id()
    {
        var (type, entry) = await StoreTicketAsync();
        var tenant = "cbk-" + Guid.NewGuid().ToString("n")[..8];
        await using (var session = Store.LightweightSession())
        {
            session.Store(new Tenant { Id = Guid.NewGuid(), Slug = tenant, Name = tenant, Status = TenantStatus.Suspended });
            await session.SaveChangesAsync(Ct);
        }

        Host.Services.GetRequiredService<ITenantDomainSource>().Invalidate();
        var (run, id) = await SeedParkedAsync(entry, type, tenant: tenant);

        var paused = await AnswerOfAsync(tenant, id);
        var unknown = await AnswerOfAsync("default", CallbackIds.NewId());

        paused.Status.Should().Be(HttpStatusCode.NotFound);
        paused.Hash.Should().Be(unknown.Hash);
        // The callback route is tenantless, so the tenant middleware does not refuse a paused tenant here
        // (and logs no "Refused" line): the receiver answers, and the request log holds the masked path.
        _logs.ToList().Should().Contain(l => l.Contains($"HTTP POST /api/workflow-callbacks/{tenant}/{{id}} responded 404"), "the request log names the route and not the id");
        _logs.ToList().Should().NotContain(l => l.Contains(id, StringComparison.Ordinal));
        (await LoadAsync(run.Id, tenant)).Actions[0].Wait!.ResumedBy.Should().BeNull();
    }

    [Fact]
    public async Task A_malformed_id_runs_the_same_lookups_as_one_that_was_never_minted()
    {
        async Task<(int Waiting, int Ended)> LookupsOfAsync(string id)
        {
            var before = Counts();
            (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            var after = Counts();
            return (after.Waiting - before.Waiting, after.Ended - before.Ended);
        }

        var never = await LookupsOfAsync(CallbackIds.NewId());
        var malformed = await LookupsOfAsync("not-an-id");
        var twoKb = await LookupsOfAsync(new string('A', 2048));

        never.Ended.Should().Be(1, "the id is looked up on both keys");
        never.Waiting.Should().Be(1);
        malformed.Should().Be(never, "a malformed id is hashed and looked up all the same");
        twoKb.Should().Be(never);
    }

    [Fact]
    public async Task A_write_that_loses_to_another_writer_is_read_again_and_answers_200_never_404_or_500()
    {
        var (type, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, type);
        _conflict.Arm(() => Host.Services.GetRequiredService<IDocumentStore>(), run.Id, times: 1);

        var res = await PostAsync("default", id, "{}");

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        _conflict.Fired.Should().Be(1, "the first write was made to lose");
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
    }

    [Fact]
    public async Task A_run_that_keeps_changing_answers_503_with_a_retry_hint_and_the_next_call_still_works()
    {
        var (type, entry) = await StoreTicketAsync();
        var (run, id) = await SeedParkedAsync(entry, type);
        _conflict.Arm(() => Host.Services.GetRequiredService<IDocumentStore>(), run.Id, times: int.MaxValue);

        var busy = await PostAsync("default", id, "{}");

        busy.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        busy.Headers.RetryAfter.Should().NotBeNull();
        (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().BeNull("nothing changed");

        _conflict.Disarm();
        (await PostAsync("default", id, "{}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_waiting_run_survives_a_host_restart_and_resumes_once_there()
    {
        var (type, entry) = await StoreTicketAsync();
        var (host, slug) = await StoreProviderAsync(echo: false, outputs: []);
        WorkflowRun run = null!;
        string id = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            // Seeded here because the step is due, and the hosted runner claims anything due.
            run = await SeedRequestRunAsync(entry, type, slug);
            await DriveAsync();
            (await _harness.LoadRunAsync(run.Id)).Status.Should().Be(RunStatus.Parked);
            id = IdSentTo(host, 0);
        });

        // A host started after the run was parked: same database, nothing in memory from before.
        var restarted = fixture.WithWebHostBuilder(_ => { });
        using var client = restarted.CreateClient();

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            using var first = await client.PostAsync($"{Route}/default/{id}", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
            using var again = await client.PostAsync($"{Route}/default/{id}", new StringContent("{}", Encoding.UTF8, "application/json"), Ct);
            first.StatusCode.Should().Be(HttpStatusCode.OK);
            again.StatusCode.Should().Be(HttpStatusCode.OK);

            var services = restarted.Services;
            var runner = new WorkflowRunner(
                services, services.GetRequiredService<ILogger<WorkflowRunner>>(), services.GetRequiredService<IConfiguration>(),
                services.GetRequiredService<WorkflowMetrics>());
            while (await runner.RunOnceAsync(Ct))
            {
            }
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
        OAuthProviderStub.CallsTo(host).Should().HaveCount(1, "the restarted host did not send again");
    }

    [Fact]
    public async Task A_plain_http_public_url_is_refused_outside_development()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "http://cms.example.test" }).Build();
        var (_, entry) = await StoreTicketAsync();
        var running = await _harness.SeedRunAsync(
            Guid.NewGuid(), entry, [new WorkflowActionAttempt { ActionType = "Request", Status = AttemptStatus.Running, LeasedBy = "n", LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) }]);
        var parameters = new Dictionary<string, string> { ["Timeout"] = "1h" };

        var refused = await CallbackAttempts.MintAsync(Store, config, StorageConstants.DefaultTenantId, running.Id, 0, "n", parameters, Ct);
        refused.Handoff.Should().BeNull();
        refused.Retryable.Should().BeFalse();
        refused.Refusal.Should().Contain("https");

        var allowed = await CallbackAttempts.MintAsync(
            Store, config, StorageConstants.DefaultTenantId, running.Id, 0, "n", parameters, Ct, allowPlainHttp: true);
        allowed.Handoff.Should().NotBeNull(allowed.Refusal);
        allowed.Handoff!.Url.Should().StartWith("http://cms.example.test/");
    }

    // ---- Variables and the dry run -------------------------------------------------------------------

    [Fact]
    public async Task The_variables_list_names_the_callback_address_and_where_it_exists()
    {
        var admin = await _harness.AdminAsync();

        var res = await admin.GetAsync("/api/workflows/variables?contentType=ticket", Ct);

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var variables = (await res.Content.ReadFromJsonAsync<TemplateVariableCollection>(Ct))!.SystemVariables;
        variables.Should().NotBeEmpty();
        foreach (var name in new[] { "{{callback.url}}", "{{callback.id}}" })
        {
            var listed = variables.Where(v => v.Name == name).ToList();
            listed.Should().HaveCount(1, name);
            listed[0].Description.Should().Contain("Request step that has ResumeOn callback");
        }
    }

    [Fact]
    public async Task A_dry_run_of_a_callback_request_shows_stand_ins_and_stores_nothing()
    {
        var (_, entry) = await StoreTicketAsync();
        var (_, request) = await StoreProviderAsync(echo: false);
        await AddHeaderAsync(request, "X-Callback-Id", "{{callback.id}}");
        var admin = await _harness.AdminAsync();

        var res = await admin.PostAsync($"/api/requests/{request}/dry-run/{entry}?resumeOn=callback", null, Ct);

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = JsonDocument.Parse(await res.Content.ReadAsStringAsync(Ct)).RootElement;
        preview.GetProperty("wouldSend").GetBoolean().Should().BeTrue(preview.ToString());
        preview.GetProperty("body").GetString().Should().Contain(
            "\"callback\":\"https://{App:BaseUrl}/api/workflow-callbacks/{tenant}/{callback-id}\"");
        preview.GetProperty("headers").GetProperty("X-Callback-Id").GetString().Should().Be("{callback-id}");
        preview.GetProperty("note").GetString().Should().Contain("App:BaseUrl", "this host names no public URL, which a real send would refuse");

        await using var session = Store.QuerySession();
        (await session.Query<WorkflowRun>().CountAsync(r => r.ContentId == entry, Ct)).Should().Be(0, "a dry run stores no run");
    }

    [Fact]
    public async Task A_dry_run_without_resumeOn_leaves_the_callback_holes_as_written()
    {
        var (_, entry) = await StoreTicketAsync();
        var (_, request) = await StoreProviderAsync(echo: false);
        var admin = await _harness.AdminAsync();

        var res = await admin.PostAsync($"/api/requests/{request}/dry-run/{entry}", null, Ct);

        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var preview = JsonDocument.Parse(await res.Content.ReadAsStringAsync(Ct)).RootElement;
        preview.GetProperty("body").GetString().Should().Contain("{{callback.url}}", "a plain Request is not given an address");
        (preview.TryGetProperty("note", out var note) ? note.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_dry_run_with_another_resumeOn_is_refused()
    {
        var (_, entry) = await StoreTicketAsync();
        var (_, request) = await StoreProviderAsync(echo: false);
        var admin = await _harness.AdminAsync();

        var res = await admin.PostAsync($"/api/requests/{request}/dry-run/{entry}?resumeOn=poll", null, Ct);

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync(Ct)).Should().Contain("resumeOn must be 'callback'");
    }

    [Fact]
    public async Task Each_listed_callback_variable_resolves_in_a_callback_send_and_in_its_dry_run()
    {
        var listed = (await (await _harness.AdminAsync()).GetFromJsonAsync<TemplateVariableCollection>("/api/workflows/variables", Ct))!
            .SystemVariables.Where(v => v.Name.StartsWith("{{callback.", StringComparison.Ordinal)).Select(v => v.Name).ToList();
        listed.Should().BeEquivalentTo(TemplateVariableExtractor.CallbackVariables);

        var (_, entry) = await StoreTicketAsync();
        var (_, request) = await StoreProviderAsync(echo: false);
        var admin = await _harness.AdminAsync();
        var handoff = new CallbackHandoff("an-id", "a-hash", DateTimeOffset.UtcNow.AddHours(1), "https://cms.example.test/api/workflow-callbacks/default/an-id");

        foreach (var name in listed)
        {
            await SetBodyAsync(request, "{\"v\":\"" + name + "\"}");

            var preview = JsonDocument.Parse(await (await admin.PostAsync($"/api/requests/{request}/dry-run/{entry}?resumeOn=callback", null, Ct))
                .Content.ReadAsStringAsync(Ct)).RootElement;
            preview.GetProperty("body").GetString().Should().NotContain("{{", name);

            using var scope = fixture.Services.CreateScope();
            var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
            var definition = await session.Query<RequestDefinition>().FirstAsync(r => r.Slug == request, Ct);
            var connector = await session.Query<Connector>().FirstAsync(c => c.Slug == definition.ConnectorSlug, Ct);
            var content = await session.LoadAsync<Content>(entry, Ct);
            var composer = (ICallbackRequestComposer)scope.ServiceProvider.GetRequiredService<IRequestComposer>();

            var sent = await composer.ComposeAsync(definition, connector, content!, null, handoff, Ct);

            sent.Ok.Should().BeTrue(sent.Refusal);
            sent.Body.Should().Be("{\"v\":\"" + (name == "{{callback.url}}" ? handoff.Url : handoff.Id) + "\"}");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    public async Task A_dry_run_posted_as_json_with_an_empty_or_object_body_still_answers_with_the_preview(string body)
    {
        var (_, entry) = await StoreTicketAsync();
        var (_, request) = await StoreProviderAsync(echo: false);
        var admin = await _harness.AdminAsync();

        var res = await admin.PostAsync(
            $"/api/requests/{request}/dry-run/{entry}", new StringContent(body, Encoding.UTF8, "application/json"), Ct);

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        JsonDocument.Parse(await res.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("wouldSend").GetBoolean().Should().BeTrue();
    }

    // ---- Helpers -------------------------------------------------------------------------------------

    private static WorkflowAction Request(params (string Name, string Value)[] parameters)
    {
        var all = new Dictionary<string, string> { ["Request"] = "any-request" };
        foreach (var (name, value) in parameters) all[name] = value;
        return new WorkflowAction { Type = "Request", Parameters = all };
    }

    private static WorkflowAction Webhook(params (string Name, string Value)[] parameters)
    {
        var all = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/x" };
        foreach (var (name, value) in parameters)
        {
            all[name] = value;
        }

        return new WorkflowAction { Type = "Webhook", Parameters = all };
    }

    /// <summary>The header names a webhook delivery has always carried, as its row records them.</summary>
    private static readonly string[] WebhookHeaderNames =
        [WebhookSigning.DeliveryHeader, WebhookSigning.TimestampHeader, WebhookSigning.TenantHeader, "Idempotency-Key", "Content-Type"];

    /// <summary>A pretend receiver of a webhook, which answers 200 and can echo what it was sent in its body and a header.</summary>
    private static (string Host, string Url) StoreReceiver(bool echo, Func<HttpStatusCode>? status = null)
    {
        var host = $"hook{Guid.NewGuid().ToString("n")[..10]}.example";
        OAuthProviderStub.Route(host, (call, _) =>
        {
            if (!echo)
            {
                return Task.FromResult(OAuthProviderStub.Json(status?.Invoke() ?? HttpStatusCode.OK, "{}"));
            }

            var (id, address) = CallbackIn(call.Body!);
            var body = "{\"echo\":" + JsonSerializer.Serialize(call.Body)
                + ",\"url\":\"" + address + "\",\"id\":\"" + id + "\""
                + ",\"escaped\":\"" + address.Replace("/", "\\/") + "\",\"encoded\":\"" + Uri.EscapeDataString(address) + "\"}";
            var answer = OAuthProviderStub.Json(HttpStatusCode.OK, body);
            answer.Headers.TryAddWithoutValidation("X-Echo-Callback", address);
            return Task.FromResult(answer);
        });

        return (host, $"https://{host}/hook");
    }

    /// <summary>The id and the whole address a webhook body carries in its <c>callback</c> field.</summary>
    private static (string Id, string Url) CallbackIn(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var callback = doc.RootElement.GetProperty("callback");
        return (callback.GetProperty("id").GetString()!, callback.GetProperty("url").GetString()!);
    }

    /// <summary>A run whose first step is a Webhook, and then the counting step.</summary>
    private async Task<WorkflowRun> SeedWebhookRunAsync(
        Guid entry, string type, string url, bool resume = true, Guid? workflowId = null, Action<WorkflowRun>? shape = null,
        string? protectedSecret = null)
    {
        var step = WorkflowStopHarness.Waiting("Webhook", due: true);
        step.Parameters = new() { ["Url"] = url };
        if (protectedSecret is not null)
        {
            step.Parameters["Secret"] = protectedSecret;
        }

        if (resume)
        {
            step.Parameters["ResumeOn"] = "callback";
            step.Parameters["Timeout"] = "1h";
        }

        return await _harness.SeedRunAsync(
            workflowId ?? Guid.NewGuid(), entry, [step, WorkflowStopHarness.Waiting(due: true)],
            shape: r =>
            {
                r.ContentType = type;
                shape?.Invoke(r);
            });
    }

    /// <summary>The Idempotency-Key each of a run's webhook deliveries carried, oldest first.</summary>
    private async Task<List<string>> IdempotencyKeysAsync(Guid runId)
    {
        await using var session = Store.QuerySession();
        var rows = await session.Query<WebhookDelivery>().Where(d => d.RunId == runId).OrderBy(d => d.CreatedAt).ToListAsync(Ct);
        return [.. rows.Select(r => r.RequestHeaders["Idempotency-Key"])];
    }

    /// <summary>The names of the headers the row of a run's webhook delivery recorded.</summary>
    private async Task<List<string>> DeliveryHeaderNamesAsync(Guid runId)
    {
        await using var session = Store.QuerySession();
        var row = (await session.Query<WebhookDelivery>().Where(d => d.RunId == runId).ToListAsync(Ct)).Should().ContainSingle().Subject;
        return [.. row.RequestHeaders.Keys];
    }

    /// <summary>The header names a published message has always carried, as the stub reads them off the request.</summary>
    private static readonly string[] PublishHeaderNames =
    [
        WebhookSigning.DeliveryHeader, "Idempotency-Key", WebhookSigning.TimestampHeader, WebhookSigning.TenantHeader,
        SignedHttpOutboxTransport.TopicHeader, SignedHttpOutboxTransport.MessageTypeHeader,
    ];

    private const string PublishCallbackPayload = "{\"name\":\"{{data.Name}}\",\"notify\":\"{{callback.url}}\",\"callbackId\":\"{{callback.id}}\"}";

    private static WorkflowAction Publish(string payload, params (string Name, string Value)[] parameters)
    {
        var all = new Dictionary<string, string>
        {
            ["Url"] = "https://hooks.example.com/x",
            ["Topic"] = "tickets",
            ["MessageType"] = "ticket.created",
            ["Payload"] = payload,
        };
        foreach (var (name, value) in parameters)
        {
            all[name] = value;
        }

        return new WorkflowAction { Type = "Publish", Parameters = all };
    }

    /// <summary>A pretend receiver of a published message, which can echo what it was sent in its body and a header.</summary>
    private static (string Host, string Url) StorePublishReceiver(bool echo, Func<HttpStatusCode>? status = null)
    {
        var host = $"pub{Guid.NewGuid().ToString("n")[..10]}.example";
        OAuthProviderStub.Route(host, (call, _) =>
        {
            var code = status?.Invoke() ?? HttpStatusCode.OK;
            if (!echo)
            {
                return Task.FromResult(OAuthProviderStub.Json(code, "{}"));
            }

            var (id, address) = PublishAddressIn(call.Body!);
            var body = "{\"echo\":" + JsonSerializer.Serialize(call.Body)
                + ",\"url\":\"" + address + "\",\"id\":\"" + id + "\""
                + ",\"escaped\":\"" + address.Replace("/", "\\/") + "\",\"encoded\":\"" + Uri.EscapeDataString(address) + "\"}";
            var answer = OAuthProviderStub.Json(code, body);
            answer.Headers.TryAddWithoutValidation("X-Echo-Callback", address);
            return Task.FromResult(answer);
        });

        return (host, $"https://{host}/in");
    }

    /// <summary>The id and the whole address a published message carries in the properties its payload put them in.</summary>
    private static (string Id, string Url) PublishAddressIn(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var payload = doc.RootElement.GetProperty("payload");
        return (payload.GetProperty("callbackId").GetString()!, payload.GetProperty("notify").GetString()!);
    }

    /// <summary>A run whose first step is a Publish, and then the counting step.</summary>
    private async Task<WorkflowRun> SeedPublishRunAsync(
        Guid entry, string type, string url, bool resume = true, Guid? workflowId = null, string payload = PublishCallbackPayload,
        string? protectedSecret = null)
    {
        var step = WorkflowStopHarness.Waiting("Publish", due: true);
        step.Parameters = new() { ["Url"] = url, ["Topic"] = "tickets", ["MessageType"] = "ticket.created", ["Payload"] = payload };
        if (protectedSecret is not null)
        {
            step.Parameters["Secret"] = protectedSecret;
        }

        if (resume)
        {
            step.Parameters["ResumeOn"] = "callback";
            step.Parameters["Timeout"] = "1h";
        }

        return await _harness.SeedRunAsync(
            workflowId ?? Guid.NewGuid(), entry, [step, WorkflowStopHarness.Waiting(due: true)], shape: r => r.ContentType = type);
    }

    private async Task<List<OutboxMessage>> MessagesOfAsync(Guid runId)
    {
        await using var session = Store.QuerySession();
        return [.. await session.Query<OutboxMessage>().Where(m => m.RunId == runId).OrderBy(m => m.CreatedAt).ToListAsync(Ct)];
    }

    /// <summary>The id a message's address has, derived the way the sender derives it, which is not stored anywhere.</summary>
    private string ExpectedId(OutboxMessage message)
    {
        var ring = ((IKeyRingProtector)Host.Services.GetRequiredService<ISecretProtector>()).Ring;
        var callback = message.Callback!;
        return CallbackIds.Derive(ring, message.Tenant, message.RunId!.Value, callback.Ordinal, callback.Nonce).First();
    }

    private OutboxSender SenderWith(IOutboxTransport transport, ISecretProtector? protector) =>
        new(Store, transport, Host.Services.GetRequiredService<IConfiguration>(), new QueueLogger<OutboxSender>(_senderLog), protector);

    /// <summary>One pass of the outbox sender over the default tenant, through the host's own transport.</summary>
    private async Task<int> SendDueAsync(DateTimeOffset? now = null)
    {
        var sender = SenderWith(Host.Services.GetRequiredService<IOutboxTransport>(), Host.Services.GetRequiredService<ISecretProtector>());
        await using var session = Store.LightweightSession();
        return await sender.DeliverDueAsync(session, now ?? DateTimeOffset.UtcNow, Ct);
    }

    private static void AssertHoldsNone(IEnumerable<OutboxMessage> messages, string id, string address, string what)
    {
        var list = messages.ToList();
        var text = JsonSerializer.Serialize(list);
        list.Should().NotBeEmpty();
        foreach (var message in list)
        {
            text.Should().Contain(message.Callback!.UrlHole, "the text searched holds the stored body, so the check looked at a message");
        }

        foreach (var form in new[] { id, address, address.Replace("/", "\\/"), Uri.EscapeDataString(address) })
        {
            text.Contains(form, StringComparison.Ordinal).Should().BeFalse("{0} must not hold the id or the address", what);
        }
    }

    /// <summary>A logger that keeps every line it is given, with its properties and exception, as text.</summary>
    private sealed class QueueLogger<T>(System.Collections.Concurrent.ConcurrentQueue<string> lines) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(' ', pairs.Select(p => $"{p.Key}={p.Value}"))
                : string.Empty;
            lines.Enqueue($"{formatter(state, exception)} {properties} {exception}");
        }
    }

    private sealed class RecordingTransport(Func<OutboxMessage, OutboxSendResult> send) : IOutboxTransport
    {
        public Task<OutboxSendResult> SendAsync(OutboxMessage message, CancellationToken ct) => Task.FromResult(send(message));
    }

    private static WorkflowDefinition Workflow(WorkflowAction action) => new()
    {
        Name = $"cbk-{Guid.NewGuid():N}"[..20],
        TriggerContentType = "ticket",
        TriggerEvent = WorkflowEvents.Created,
        Actions = [action],
    };

    private async Task<List<string>> ErrorsAsync(WorkflowDefinition workflow)
    {
        using var scope = fixture.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowSchemaValidator>().ValidateAsync(workflow, Ct);
        return [.. result.Errors.Select(e => $"{e.Field}: {e.Message}")];
    }

    private async Task<HttpResponseMessage> PostAsync(string tenant, string id, string body) =>
        await Client().PostAsync($"{Route}/{tenant}/{id}", new StringContent(body, Encoding.UTF8, "application/json"), Ct);

    /// <summary>The status and a hash of the whole answer, so cases are compared and no id is ever printed.</summary>
    private async Task<(HttpStatusCode Status, string Hash)> AnswerOfAsync(string tenant, string id)
    {
        using var res = await PostAsync(tenant, id, "{}");
        var body = await res.Content.ReadAsByteArrayAsync(Ct);
        var shape = $"{(int)res.StatusCode}|{Convert.ToHexString(SHA256.HashData(body))}";

        return (res.StatusCode, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(shape))));
    }

    /// <summary>Runs a runner of the test's own on the stub host until the work it can find is done.</summary>
    private async Task DriveAsync()
    {
        var runner = new WorkflowRunner(
            Host.Services,
            Host.Services.GetRequiredService<ILogger<WorkflowRunner>>(),
            Host.Services.GetRequiredService<IConfiguration>(),
            Host.Services.GetRequiredService<WorkflowMetrics>());

        for (var i = 0; i < 20 && await runner.RunOnceAsync(Ct); i++)
        {
        }
    }

    private async Task<bool> IsDueAsync(Guid runId)
    {
        var run = await _harness.LoadRunAsync(runId);
        return run.Status is RunStatus.Pending or RunStatus.Running;
    }

    private async Task<WorkflowRun> LoadAsync(Guid runId, string tenant)
    {
        await using var session = Store.QuerySession(tenant);
        return (await session.LoadAsync<WorkflowRun>(runId, Ct))!;
    }

    /// <summary>
    /// A run of a Request step parked on a callback with this id, and then the counting step. The id is
    /// returned so the test can post to it, and only its hash is in the run.
    /// </summary>
    private async Task<(WorkflowRun Run, string Id)> SeedParkedAsync(
        Guid entry, string type, string? request = null, string[]? capture = null, string? tenant = null,
        DateTimeOffset? deadline = null, Action<WorkflowActionAttempt>? shape = null, bool cancelled = false)
    {
        var id = CallbackIds.NewId();
        var step = new WorkflowActionAttempt
        {
            ActionType = "Request",
            Status = AttemptStatus.Parked,
            Attempts = 1,
            Parameters = new() { ["Request"] = request ?? "any-request", ["ResumeOn"] = "callback" },
            Capture = capture is null ? [] : [.. capture],
            Wait = new WorkflowWait
            {
                Kind = WorkflowWait.CallbackKind,
                Key = CallbackIds.Hash(id),
                Description = "A callback from the service this step sent its request to.",
                Deadline = deadline ?? DateTimeOffset.UtcNow.AddHours(1),
                ParkedAt = DateTimeOffset.UtcNow,
            },
        };
        shape?.Invoke(step);

        var run = await _harness.SeedRunAsync(
            Guid.NewGuid(), entry, [step, WorkflowStopHarness.Waiting(due: true)],
            cancelledAt: cancelled ? DateTimeOffset.UtcNow : null, shape: r => r.ContentType = type, tenant: tenant);

        return (run, id);
    }

    /// <summary>A run whose first step is a Request that resumes on a callback and has not been sent.</summary>
    private async Task<WorkflowRun> SeedRequestRunAsync(Guid entry, string type, string request, string[]? capture = null)
    {
        var step = WorkflowStopHarness.Waiting("Request", due: true);
        step.Parameters = new() { ["Request"] = request, ["ResumeOn"] = "callback", ["Timeout"] = "1h" };
        step.Capture = capture is null ? [] : [.. capture];

        return await _harness.SeedRunAsync(
            Guid.NewGuid(), entry, [step, WorkflowStopHarness.Waiting(due: true)], shape: r => r.ContentType = type);
    }

    /// <summary>A request definition on a connector that is not reached, for a step that only reads its outputs.</summary>
    private async Task<string> StoreRequestAsync(params (string Name, string Path)[] outputs)
    {
        var slug = "creq" + Guid.NewGuid().ToString("n")[..10];
        await using var session = Store.LightweightSession();
        session.Store(new RequestDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Callback request",
            Slug = slug,
            ConnectorSlug = "unused",
            Method = "POST",
            PathTemplate = "/start",
            Outputs = outputs.ToDictionary(o => o.Name, o => o.Path),
        });
        await session.SaveChangesAsync(Ct);
        return slug;
    }

    private async Task SetBodyAsync(string requestSlug, string body)
    {
        await using var session = Store.LightweightSession();
        var request = await session.Query<RequestDefinition>().FirstAsync(r => r.Slug == requestSlug, Ct);
        request.BodyTemplate = body;
        session.Store(request);
        await session.SaveChangesAsync(Ct);
    }

    private async Task AddHeaderAsync(string requestSlug, string name, string template)
    {
        await using var session = Store.LightweightSession();
        var request = await session.Query<RequestDefinition>().FirstAsync(r => r.Slug == requestSlug, Ct);
        request.HeaderTemplates[name] = template;
        session.Store(request);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>A connector and a request that post the callback address in the body, to a stub provider.</summary>
    private async Task<(string Host, string RequestSlug)> StoreProviderAsync(
        bool echo, params (string Name, string Path)[] outputs) => await StoreProviderAsync(echo, outputs, null);

    private async Task<(string Host, string RequestSlug)> StoreProviderAsync(
        bool echo, (string Name, string Path)[] outputs, Func<HttpStatusCode>? answer, bool plainHttp = false)
    {
        var host = $"cbk{Guid.NewGuid().ToString("n")[..10]}.example";
        OAuthProviderStub.Route(host, (call, _) =>
        {
            var status = answer?.Invoke() ?? HttpStatusCode.OK;
            var body = echo ? "{\"echo\":" + JsonSerializer.Serialize(call.Body) + "}" : "{}";
            return Task.FromResult(OAuthProviderStub.Json(status, body));
        });

        var connector = new Connector
        {
            Id = Guid.NewGuid(),
            Name = "Callback subject",
            Slug = "ccon" + Guid.NewGuid().ToString("n")[..10],
            BaseUrl = $"{(plainHttp ? "http" : "https")}://{host}",
            Auth = ConnectorAuth.None,
        };
        var request = new RequestDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Start it",
            Slug = "creq" + Guid.NewGuid().ToString("n")[..10],
            ConnectorSlug = connector.Slug,
            Method = "POST",
            PathTemplate = "/start",
            BodyTemplate = "{\"callback\":\"{{callback.url}}\",\"name\":\"{{Name}}\"}",
            Outputs = outputs.ToDictionary(o => o.Name, o => o.Path),
        };

        await using var session = Store.LightweightSession();
        session.Store(connector);
        session.Store(request);
        await session.SaveChangesAsync(Ct);

        return (host, request.Slug);
    }

    /// <summary>Everything a step could leave a copy of the id in, read as text.</summary>
    private async Task AssertNothingHoldsAsync(Guid runId, string id)
    {
        var admin = await _harness.AdminAsync();
        await using var session = Store.QuerySession();

        var held = new Dictionary<string, string>
        {
            ["the run"] = JsonSerializer.Serialize(await session.LoadAsync<WorkflowRun>(runId, Ct)),
            ["the delivery rows"] = JsonSerializer.Serialize(await session.Query<WebhookDelivery>().Where(d => d.RunId == runId).ToListAsync(Ct)),
            ["the execution logs"] = JsonSerializer.Serialize(await session.Query<WorkflowExecutionLog>().ToListAsync(Ct)),
            ["the run view"] = await (await admin.GetAsync($"/api/workflow-runs/{runId}", Ct)).Content.ReadAsStringAsync(Ct),
            ["the delivery list"] = await (await admin.GetAsync($"/api/connector-deliveries?runId={runId}", Ct)).Content.ReadAsStringAsync(Ct),
        };

        foreach (var (where, text) in held)
        {
            text.Contains(id, StringComparison.Ordinal).Should().BeFalse("{0} must not hold the id", where);
        }

        held["the delivery rows"].Should().NotBe("[]", "a row exists, so the check above looked at something");
    }

    /// <summary>A type with an Approve transition, and one entry made through the create path so it has a stream.</summary>
    private async Task<(string Type, Guid Id)> StoreTicketAsync()
    {
        // The host is started before any test stops the runners, so its own runner is one of them.
        _ = Host.Services;

        var type = "ticket-" + Guid.NewGuid().ToString("n")[..10];
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields = [new FieldDefinition { Name = "Name", DisplayName = "Name", Type = "string" }],
            Lifecycle = new LifecycleDefinition
            {
                States = ["Waiting", "Approved"],
                InitialState = "Waiting",
                Transitions = [new StateTransition { Name = "Approve", From = "Waiting", To = "Approved" }],
            },
        });
        await session.SaveChangesAsync(Ct);

        var created = await scope.ServiceProvider.GetRequiredService<IContentCreator>().StageAsync(
            new ContentCreateRequest { ContentType = type, Data = new() { ["Name"] = "A ticket" } },
            Guid.NewGuid(), batch: null, Ct);
        await session.SaveChangesAsync(Ct);
        return (type, created.Id);
    }

    /// <summary>How many statements asking for a run by each key Marten has run so far.</summary>
    private (int Waiting, int Ended) Counts()
    {
        var sql = _sql.Commands.Select(c => c.Sql).ToList();
        return (sql.Count(q => q.Contains("'ParkedKey'")), sql.Count(q => q.Contains("'UsedCallbackKey'")));
    }

    /// <summary>The id in the address the nth call to the provider carried in its body.</summary>
    private static string IdSentTo(string host, int index)
    {
        using var doc = JsonDocument.Parse(OAuthProviderStub.CallsTo(host)[index].Body!);
        return doc.RootElement.GetProperty("callback").GetString()!.Split('/')[^1];
    }

    /// <summary>
    /// Makes the next writes of one run lose: before the session saves it, another session writes the same
    /// run, so the version the first one holds is out of date.
    /// </summary>
    private sealed class ConflictListener : DocumentSessionListenerBase
    {
        private readonly AsyncLocal<bool> _inside = new();
        private Func<IDocumentStore>? _store;
        private Guid _run;
        private int _remaining;
        private int _fired;

        public int Fired => _fired;

        public void Arm(Func<IDocumentStore> store, Guid run, int times)
        {
            _store = store;
            _run = run;
            _fired = 0;
            Volatile.Write(ref _remaining, times);
        }

        public void Disarm() => Volatile.Write(ref _remaining, 0);

        public override async Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
        {
            if (_inside.Value || Volatile.Read(ref _remaining) <= 0 || _store is null) return;
            if (!session.PendingChanges.AllChangedFor<WorkflowRun>().Any(r => r.Id == _run)) return;

            if (Interlocked.Decrement(ref _remaining) < 0) return;
            Interlocked.Increment(ref _fired);

            _inside.Value = true;
            try
            {
                await using var other = _store().LightweightSession(session.TenantId);
                var current = await other.LoadAsync<WorkflowRun>(_run, token);
                other.Store(current!);
                await other.SaveChangesAsync(token);
            }
            finally
            {
                _inside.Value = false;
            }
        }
    }

    /// <summary>Every message and property of every log event the host writes, as text.</summary>
    private sealed class CapturingSink(System.Collections.Concurrent.ConcurrentQueue<string> lines) : ILogEventSink
    {
        // Literal rendering, so a string property is not wrapped in quotes in the message text.
        private static readonly Serilog.Formatting.Display.MessageTemplateTextFormatter Literal = new("{Message:lj}");

        public void Emit(LogEvent logEvent)
        {
            using var message = new StringWriter();
            Literal.Format(logEvent, message);
            var properties = string.Join(' ', logEvent.Properties.Select(p => $"{p.Key}={(p.Value is ScalarValue { Value: { } raw } ? raw : p.Value)}"));
            lines.Enqueue($"{message} {properties} {logEvent.Exception}");
        }
    }

    /// <summary>A body that reports no length, so the size has to be counted as it is read.</summary>
    private sealed class OneWayStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();
    }
}

internal static class DisposableListExtensions
{
    public static ScopeSet AsDisposable(this List<IServiceScope> scopes) => new(scopes);

    internal sealed class ScopeSet(List<IServiceScope> items) : IDisposable
    {
        public List<IServiceScope> Items { get; } = items;

        public void Dispose()
        {
            foreach (var item in Items) item.Dispose();
        }
    }
}
