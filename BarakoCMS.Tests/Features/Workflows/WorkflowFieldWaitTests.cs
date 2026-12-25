using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Erasure;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using BarakoCMS.Tests.Features.Connectors;
using FluentAssertions;
using JasperFx.Events;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Probe = BarakoCMS.Tests.TokenFieldProbe;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// Issue #1203, slice 3: a Wait step with <c>Until</c> set to <c>EntryField</c> parks its run until a
/// field of an entry changes or equals a value, and the run resumes once.
/// </summary>
/// <remarks>
/// <para>
/// Every run is seeded and driven by a runner of the test's own with the fixture's hosted runner
/// stopped. A write is made through the route under test, and the events it raised are handed to
/// <c>WorkflowProjection</c> by the test, so what a signal did is read from the stored run and not
/// waited for. The hosted daemon may project the same events too: every answer is read from the
/// stored entry, so a second signal changes nothing.
/// </para>
/// <para>
/// A write made straight to the document raises no event, which is how a signal that never arrives
/// is made, and how two parked runs come to hold different baselines.
/// </para>
/// </remarks>
[Collection("Integration2")]
public class WorkflowFieldWaitTests(IntegrationTestFixture fixture) : IAsyncDisposable
{
    private const string Stage = "Stage";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly WorkflowStopHarness _harness = new(fixture);

    // A run left Pending or Running is claimed by whichever runner looks next, so each test takes its runs away.
    public async ValueTask DisposeAsync() => await _harness.RemoveSeededAsync();

    // ---- the wait resumes on a change, and only on one --------------------------------------------

    [Fact]
    public async Task A_run_waiting_for_a_field_to_change_resumes_when_an_update_changes_it()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, FieldWait(Stage));

            var parked = await _harness.LoadRunAsync(run.Id);
            parked.ParkedKey.Should().Be(EntryFieldWaitTrigger.KeyOf(entry));
            parked.NextDueAt.Should().Be(parked.Actions[0].Wait!.Deadline);
            var wait = parked.Actions[0].Wait!;
            wait.Kind.Should().Be("EntryField");
            wait.Expect.Should().Be(Stage);
            wait.Description.Should().Be($"a field '{Stage}' of an entry of type '{type}' to change");
            wait.Baseline.Should().StartWith(EntryFieldValues.FingerprintPrefix);

            var before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d[Stage] = "Paid");
            (await ProjectSinceAsync(entry, before)).Should().BePositive("the update raised an event");

            (await ResumedByAsync(run.Id)).Should().Be(WorkflowResume.ConditionMet);
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    /// <summary>
    /// The first update changes the entry and not the field, so it signals and the wait has to read the
    /// entry to know. The second changes the field, so the wait is alive and was not resumed by the first.
    /// </summary>
    [Fact]
    public async Task An_update_that_leaves_the_field_alone_does_not_resume_the_run()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, FieldWait(Stage));

            var before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d["Note"] = "something else");
            (await ProjectSinceAsync(entry, before)).Should().BePositive();
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);

            before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d[Stage] = "Paid");
            await ProjectSinceAsync(entry, before);
            (await ResumedByAsync(run.Id)).Should().Be(WorkflowResume.ConditionMet);
        });
    }

    [Fact]
    public async Task A_wait_for_a_value_resumes_only_when_the_field_equals_it()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, FieldWait(Stage, equals: "Paid"));
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.Expect.Should().Be("Stage=Paid");
            EntryFieldWaitTrigger.SplitBaseline((await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.Baseline)
                .Fingerprint.Should().BeNull("a wait for a value compares with the value");

            var before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d[Stage] = "Pending");
            await ProjectSinceAsync(entry, before);
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "the field changed, to something else");

            before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d[Stage] = "Paid");
            await ProjectSinceAsync(entry, before);
            (await ResumedByAsync(run.Id)).Should().Be(WorkflowResume.ConditionMet);
        });
    }

    [Fact]
    public async Task A_wait_for_a_number_resumes_when_the_stored_number_equals_it_written_another_way()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, FieldWait("Qty", equals: "02"));

            var before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d["Qty"] = 3);
            await ProjectSinceAsync(entry, before);
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);

            before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d["Qty"] = 2);
            await ProjectSinceAsync(entry, before);
            (await ResumedByAsync(run.Id)).Should().Be(WorkflowResume.ConditionMet);
        });
    }

    [Fact]
    public async Task A_field_that_already_holds_the_value_succeeds_without_parking()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type, stage: "Paid");
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, type, FieldWait(Stage, equals: "Paid"));
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Wait.Should().BeNull();
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet");
        WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
    }

    [Fact]
    public async Task A_change_wait_on_a_field_that_has_not_changed_parks_even_when_the_field_holds_a_value()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type, stage: "Paid");
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () => run = await ParkAsync(entry, type, FieldWait(Stage)));

        (await _harness.LoadRunAsync(run.Id)).Status.Should().Be(RunStatus.Parked);
    }

    // ---- every write path -------------------------------------------------------------------------

    [Theory]
    [InlineData("update")]
    [InlineData("restore")]
    [InlineData("transition")]
    [InlineData("batch")]
    [InlineData("push")]
    [InlineData("updatefield")]
    public async Task Every_write_path_that_changes_a_field_resumes_the_wait(string path)
    {
        var type = await StoreTypeAsync(lifecycle: path is "transition" or "batch");
        var entry = await CreateAsync(type);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            if (path == "restore")
            {
                await UpdateAsync(entry, d => d[Stage] = "Paid");
            }

            run = await ParkAsync(entry, type, FieldWait(Stage));
            var before = await VersionAsync(entry);

            await WriteAsync(path, type, entry);

            (await ProjectSinceAsync(entry, before)).Should().BePositive($"the {path} write raised an event for the projection to read");
            (await ResumedByAsync(run.Id)).Should().Be(WorkflowResume.ConditionMet, path);
        });
    }

    /// <summary>
    /// The wait began with the value the entry holds again at the end, so nothing changed from where it
    /// stands, whatever the field held in between. A comparison with the value before the last write
    /// would call this a change.
    /// </summary>
    [Fact]
    public async Task A_restore_to_the_value_the_wait_began_with_is_not_a_change()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type, stage: "New");
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, FieldWait(Stage));

            await SetByHandAsync(entry, Stage, "Paid");
            var before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d[Stage] = "New");
            (await ProjectSinceAsync(entry, before)).Should().BePositive();

            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);

            before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d[Stage] = "Shipped");
            await ProjectSinceAsync(entry, before);
            (await ResumedByAsync(run.Id)).Should().Be(WorkflowResume.ConditionMet, "the wait was alive all along");
        });
    }

    /// <summary>
    /// Two runs parked on one entry and field at different times hold different baselines. The entry now
    /// differs from the first one's and equals the second's, so the signal resumes the first only,
    /// whichever the signal reads first.
    /// </summary>
    [Fact]
    public async Task Two_runs_parked_at_different_times_on_one_field_are_judged_each()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type, stage: "A");
        WorkflowRun first = null!, second = null!;
        int woken = -1, wokenAgain = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            first = await ParkAsync(entry, type, FieldWait(Stage));
            await SetByHandAsync(entry, Stage, "B");
            second = await ParkAsync(entry, type, FieldWait(Stage));
            (await _harness.LoadRunAsync(second.Id)).Actions[0].Wait!.Baseline.Should()
                .NotBe((await _harness.LoadRunAsync(first.Id)).Actions[0].Wait!.Baseline);

            woken = await SignalAsync(entry);

            await SetByHandAsync(entry, Stage, "C");
            wokenAgain = await SignalAsync(entry);
        });

        woken.Should().Be(1, "only the run that began at A sees a change at B");
        wokenAgain.Should().Be(1, "the run that began at B sees one at C, and the first is not resumed twice");
        (await ResumedByAsync(first.Id)).Should().Be(WorkflowResume.ConditionMet);
        (await ResumedByAsync(second.Id)).Should().Be(WorkflowResume.ConditionMet);
    }

    [Fact]
    public async Task A_field_wait_leaves_an_entry_state_wait_on_the_same_entry_alone_and_the_reverse()
    {
        var type = await StoreTypeAsync(lifecycle: true);
        var entry = await CreateAsync(type);
        WorkflowRun field = null!, state = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            field = await ParkAsync(entry, type, FieldWait(Stage));
            state = await ParkAsync(entry, type, new() { ["Until"] = "EntryState", ["State"] = "Shipped", ["Timeout"] = "2h" });
            (await _harness.LoadRunAsync(field.Id)).ParkedKey.Should().NotBe((await _harness.LoadRunAsync(state.Id)).ParkedKey);

            var before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d[Stage] = "Paid");
            await ProjectSinceAsync(entry, before);
            (await ResumedByAsync(field.Id)).Should().Be(WorkflowResume.ConditionMet);
            (await _harness.LoadRunAsync(state.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);

            var other = await ParkAsync(entry, type, FieldWait("Note"));
            before = await VersionAsync(entry);
            await TransitionAsync(entry, "Ship", data: null);
            await ProjectSinceAsync(entry, before);
            (await ResumedByAsync(state.Id)).Should().Be(WorkflowResume.ConditionMet);
            (await _harness.LoadRunAsync(other.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "a move with no data changes no field");
        });
    }

    // ---- what the author and the run may read -----------------------------------------------------

    [Fact]
    public async Task A_field_the_run_actor_cannot_read_gets_the_one_answer()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        var narrow = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage]));
        var everything = await StoreUserAsync(SystemRoles.SuperAdminRoleId);
        var subject = new Content { Id = Guid.NewGuid(), ContentType = type };
        using var scope = fixture.Services.CreateScope();
        var trigger = ActivatorUtilities.CreateInstance<EntryFieldWaitTrigger>(scope.ServiceProvider);

        Task<WorkflowWaitTarget> Open(string field, Guid? runAs) => trigger.OpenAsync(Context(field, subject, type, entry, runAs), Ct);

        var refused = new[]
        {
            await Open("NotDeclared", null),
            await Open("Salary", null),
            await Open("Note", narrow),
            await Open("Salary", narrow),
        };
        foreach (var target in refused)
        {
            target.Problem.Should().Be(EntryFieldWaitTrigger.NotAField, "not declared and not readable are one answer");
        }

        (await Open(Stage, null)).Problem.Should().BeNull("nobody reads a Public field");
        (await Open("Note", null)).Problem.Should().BeNull();
        (await Open(Stage, narrow)).Problem.Should().BeNull();
        (await Open("Salary", everything)).Problem.Should().BeNull("a person who may read it can wait on it");
    }

    /// <summary>
    /// Before the step answers, it loads both users and asks the read rule of each, the actor and then the saver,
    /// for a name the type does not declare as for a field it hides, so neither branch skips a step the other
    /// makes. The actor is the entry's last writer and the saver is another user, so the order is told apart.
    /// </summary>
    [Fact]
    public async Task The_step_asks_the_read_rule_of_the_actor_and_the_saver_for_an_undeclared_name_as_for_a_hidden_field()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        var actor = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage]));
        var saver = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage]));
        actor.Should().NotBe(saver);
        var workflow = await StoredAsync(saver, type, FieldWait("Salary"));
        var subject = new Content { Id = Guid.NewGuid(), ContentType = type, LastModifiedBy = actor };
        using var scope = fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;

        async Task<List<string>> AskedAsync(string field)
        {
            var sensitivity = ActivatorUtilities.CreateInstance<RecordingSensitivity>(sp);
            var trigger = new EntryFieldWaitTrigger(
                sp.GetRequiredService<IQuerySession>(), sp.GetRequiredService<IPermissionResolver>(), new SwappedSensitivity(sp, sensitivity));
            var context = Context(field, subject, type, entry, null);
            context.Parameters["WorkflowId"] = workflow.ToString();
            (await trigger.OpenAsync(context, Ct)).Problem.Should().Be(EntryFieldWaitTrigger.NotAField, field);
            return sensitivity.Asked;
        }

        var hidden = await AskedAsync("Salary");
        var undeclared = await AskedAsync("NotDeclared");

        hidden.Should().Equal([actor.ToString(), saver.ToString()], "the actor is asked, and then the saver");
        undeclared.Should().Equal(hidden, "a name the type does not declare is asked about as a hidden field is");
    }

    [Fact]
    public async Task A_saver_who_cannot_read_the_field_cannot_save_the_wait()
    {
        var type = await StoreTypeAsync();
        var narrow = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage]));
        var everything = await StoreUserAsync(SystemRoles.SuperAdminRoleId);

        (await MissingAsync(narrow, type, "Note")).Should().Equal(EntryFieldWaitTrigger.NotAField);
        (await MissingAsync(narrow, type, "Salary")).Should().Equal(EntryFieldWaitTrigger.NotAField);
        (await MissingAsync(narrow, type, Stage)).Should().BeEmpty("they may read it");
        (await MissingAsync(everything, type, "Salary")).Should().BeEmpty();
    }

    /// <summary>
    /// A field the saver may not read and a name the type does not declare get one response, status and
    /// sentence, or the save would say which hidden field names exist. A field the saver may read saves.
    /// </summary>
    [Fact]
    public async Task A_hidden_field_and_an_undeclared_one_get_the_same_answer_at_save()
    {
        var type = await StoreTypeAsync();
        var narrow = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage]));

        var readable = await SaveAsync(narrow, type, Stage);
        var hidden = await SaveAsync(narrow, type, "Salary");
        var undeclared = await SaveAsync(narrow, type, "Salry");

        readable.Status.Should().Be(200);
        readable.Errors.Should().BeNull();
        hidden.Status.Should().Be(403);
        hidden.Errors.Should().Equal(EntryFieldWaitTrigger.NotAField);
        undeclared.Should().BeEquivalentTo(hidden, "the response does not tell which of the two it was");
    }

    /// <summary>
    /// A workflow on two types, and a field the saver may read on the second: whether the first hides it or
    /// does not declare it, the save gets one status and sentence. A field they may read on both saves.
    /// </summary>
    [Fact]
    public async Task On_two_types_a_field_hidden_on_one_and_one_undeclared_on_one_get_the_same_answer_at_save()
    {
        var first = await StoreTypeAsync();
        var second = await StoreTypeAsync();
        await AddFieldAsync(second, Text("Extra"));
        var narrow = await QueryKit.ActorAsync(_harness.Store, Ct, (first, [Stage]), (second, [Stage, "Note", "Extra"]));

        var readable = await SaveAsync(narrow, [first, second], Stage);
        var hidden = await SaveAsync(narrow, [first, second], "Note");
        var undeclared = await SaveAsync(narrow, [first, second], "Extra");

        readable.Status.Should().Be(200);
        readable.Errors.Should().BeNull();
        hidden.Status.Should().Be(403);
        hidden.Errors.Should().Equal(EntryFieldWaitTrigger.NotAField);
        undeclared.Should().BeEquivalentTo(hidden, "the response does not tell a field the first type hides from one it does not have");
        (await SaveAsync(narrow, [second], "Extra")).Status.Should().Be(200, "the control: the saver may read it on the type that declares it");
    }

    /// <summary>
    /// An Equals is held at save to the forms the field accepts on a write: a datetime the field reads with
    /// nine fraction digits or a short offset saves, and text it refuses is refused with the field's own
    /// sentence, as a 400.
    /// </summary>
    [Fact]
    public async Task An_Equals_the_field_refuses_is_refused_at_save_in_the_fields_words()
    {
        var type = await StoreTypeAsync();
        var everything = await StoreUserAsync(SystemRoles.SuperAdminRoleId);

        (await SaveAsync(everything, [type], "When", "2026-12-11T10:00:00.123456789Z")).Status.Should().Be(200);
        (await SaveAsync(everything, [type], "When", "2026-12-11T12:00:00+02")).Status.Should().Be(200);

        var refused = await SaveAsync(everything, [type], "When", "not a date");
        refused.Status.Should().Be(400);
        refused.Errors.Should().Equal("Field 'When' expects type 'datetime' but received 'string'");
    }

    /// <summary>
    /// A configuration apply holds a wait's Equals to the field as a save does, with the same sentence, and
    /// stores nothing for the workflow it refuses. The same step with a value the field takes is stored.
    /// </summary>
    [Fact]
    public async Task A_config_apply_refuses_an_Equals_the_field_refuses_and_stores_one_it_takes()
    {
        var callers = new BarakoCMS.Tests.Features.Config.ConfigCallers(fixture);
        var tenant = await callers.TenantAsync();
        var type = "order" + Guid.NewGuid().ToString("n")[..10];
        await callers.StoreInTenantAsync(tenant, BarakoCMS.Tests.Features.Config.ConfigCallers.Type(type, ("When", "datetime")));
        var client = await callers.SuperAdminAsync(tenant);
        var refusedName = "wait-no-" + Guid.NewGuid().ToString("n")[..8];
        var takenName = "wait-ok-" + Guid.NewGuid().ToString("n")[..8];

        object Workflow(string equals) => new
        {
            triggerContentTypes = new[] { type },
            triggerEvents = new[] { "Created" },
            actions = new[] { new { type = "Wait", parameters = FieldWait("When", equals) } },
        };

        var (refused, refusedBody) = await BarakoCMS.Tests.Features.Config.ConfigCallers.ApplyAsync(client, new
        {
            version = 1,
            workflows = new Dictionary<string, object> { [refusedName] = Workflow("not a date") },
        });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, refusedBody.ToString());
        refusedBody.ToString().Should().Contain(refusedName).And.Contain("Field 'When' expects type 'datetime' but received 'string'");
        (await callers.InTenantAsync(tenant, q => q.Query<WorkflowDefinition>().AnyAsync(w => w.Name == refusedName, Ct))).Should().BeFalse();

        var (taken, takenBody) = await BarakoCMS.Tests.Features.Config.ConfigCallers.ApplyAsync(client, new
        {
            version = 1,
            workflows = new Dictionary<string, object> { [takenName] = Workflow("2026-12-11T10:00:00Z") },
        });
        taken.StatusCode.Should().Be(HttpStatusCode.OK, takenBody.ToString());
        (await callers.InTenantAsync(tenant, q => q.Query<WorkflowDefinition>().AnyAsync(w => w.Name == takenName, Ct))).Should().BeTrue();
    }

    /// <summary>
    /// A wait on a type that does not resolve has nothing to judge here, so the save is not refused for it, as a
    /// Request's granted fields are not. The run judges the field as the saver, below.
    /// </summary>
    [Fact]
    public async Task A_wait_on_a_type_that_does_not_resolve_is_not_refused_for_its_field()
    {
        var type = await StoreTypeAsync();
        var narrow = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage]));

        (await MissingAsync(narrow, "nosuchtype" + Guid.NewGuid().ToString("n")[..8], "NotDeclared")).Should().BeEmpty();
    }

    /// <summary>
    /// A workflow that fires on no named type, with a step that names no entry's type, watches a type the save
    /// cannot know, so every name, hidden, undeclared or readable, gets one refusal, as an UpdateField with no
    /// type does. The same step naming its Target and ContentType is judged on that type.
    /// </summary>
    [Fact]
    public async Task A_wait_whose_watched_types_are_not_known_at_save_is_refused_for_every_name_with_one_sentence()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        var narrow = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage]));

        foreach (var name in new[] { Stage, "Salary", "NotDeclared" })
        {
            (await MissingAsync(narrow, "", name)).Should().Equal([EntryFieldWaitTrigger.NeedsAType], $"'{name}': no type is watched that the save can read");
        }

        WorkflowDefinition OnTheTarget(string field)
        {
            var wait = OnAnother(entry, type);
            wait["Field"] = field;
            return new WorkflowDefinition
            {
                Name = $"pay-{Guid.NewGuid():N}"[..16],
                TriggerEvent = WorkflowEvents.Created,
                Actions = [new WorkflowAction { Type = "Wait", Parameters = wait }],
            };
        }

        (await MissingAsync(narrow, OnTheTarget(Stage))).Should().BeEmpty("the step names the type it watches, and the saver may read the field there");
        (await MissingAsync(narrow, OnTheTarget("Salary"))).Should().Equal(EntryFieldWaitTrigger.NotAField);
    }

    /// <summary>
    /// A placeholder in ContentType is a type the save cannot name, so it is refused as any Wait on another entry
    /// is, and as an UpdateField with a placeholder type is: status 403 and one sentence, whatever the field.
    /// </summary>
    [Fact]
    public async Task A_placeholder_ContentType_is_refused_at_save_with_one_answer_for_every_field()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        var narrow = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage]));

        foreach (var name in new[] { Stage, "Salary", "NotDeclared" })
        {
            var wait = OnAnother(entry, "{{data.kind}}");
            wait["Field"] = name;
            var (status, errors) = await CheckAsync(narrow, new WorkflowDefinition
            {
                Name = $"pay-{Guid.NewGuid():N}"[..16],
                TriggerContentType = type,
                TriggerEvent = WorkflowEvents.Created,
                Actions = [new WorkflowAction { Type = "Wait", Parameters = wait }],
            });

            status.Should().Be(403, name);
            errors.Should().Equal(["You cannot read '{{data.kind}}' entries, so you cannot save a workflow that waits on one."], name);
        }
    }

    /// <summary>
    /// The probe the save check closes, made through saves the route accepts. Two people save a wait for Note to
    /// equal what the entry holds, and the type then hides Note. A run started by a write of a user who may read
    /// it is met at once for the saver who may read it too, and for the saver who may not the step ends when it
    /// begins, as it does for a field the type does not declare.
    /// </summary>
    [Fact]
    public async Task A_saver_who_may_not_read_the_field_when_the_step_opens_gets_the_answer_for_an_undeclared_one()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        var narrow = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage, "Note"]));
        var everything = await StoreUserAsync(SystemRoles.SuperAdminRoleId);
        var wait = FieldWait("Note", equals: "n");

        var probe = await SavedAsync(narrow, type, wait);
        var control = await SavedAsync(everything, type, wait);
        await HideFieldAsync(type, "Note");
        await WrittenByAsync(entry, everything);
        WorkflowRun probed = null!, controlled = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            probed = await SeedAsync(entry, type, wait, ByTheWriter, probe);
            controlled = await SeedAsync(entry, type, wait, ByTheWriter, control);
            await _harness.DrainAsync(probed.Id, controlled.Id);
        });

        var refused = await _harness.LoadRunAsync(probed.Id);
        refused.Actions[0].Error.Should().Be(EntryFieldWaitTrigger.NotAField, "the saver may not read the field, so it is not one the step can wait on");
        refused.Actions[0].Wait.Should().BeNull();

        var met = await _harness.LoadRunAsync(controlled.Id);
        met.Actions[0].Outputs.Should().Contain("result", "ConditionMet", "the writer and the saver may read the field, and it holds the value: " + met.Actions[0].Error);
    }

    /// <summary>
    /// Two waits opened the same way, one on a field that is hidden from one of the two users it is read as and
    /// one on a name the type never declared, leave the same run behind: every stored and returned field of the
    /// run and of its attempt is equal, bar the ids, the instants and the field's own name. The saver is
    /// the user who may not read it in one case and the user who started the run in the other, so neither is a
    /// signal about a field that exists.
    /// </summary>
    [Theory]
    [InlineData("saver", false)]
    [InlineData("saver", true)]
    [InlineData("actor", false)]
    [InlineData("actor", true)]
    public async Task A_field_hidden_from_a_user_it_is_read_as_leaves_the_run_an_undeclared_name_would(string hiddenFrom, bool equals)
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        var reads = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage, "Note"]));
        var stageOnly = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage]));
        var everything = await StoreUserAsync(SystemRoles.SuperAdminRoleId);
        var saver = hiddenFrom == "saver" ? reads : everything;
        var actor = hiddenFrom == "saver" ? everything : stageOnly;
        var admin = await _harness.AdminAsync();

        // The saver may read the field when the workflow is saved, and the type hides it afterwards. Or the
        // actor is a user the type never let read it.
        var hiddenWait = FieldWait("Note", equals ? "n" : null);
        var hidden = await SavedAsync(saver, type, hiddenWait);
        var undeclaredWait = FieldWait("Ghost", equals ? "n" : null);
        var undeclared = await StoredAsync(saver, type, undeclaredWait);
        if (hiddenFrom == "saver")
        {
            await HideFieldAsync(type, "Note");
        }

        await WrittenByAsync(entry, actor);
        WorkflowRun hiddenRun = null!, undeclaredRun = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            hiddenRun = await SeedAsync(entry, type, hiddenWait, ByTheWriter, hidden);
            undeclaredRun = await SeedAsync(entry, type, undeclaredWait, ByTheWriter, undeclared);
            await _harness.DrainAsync(hiddenRun.Id, undeclaredRun.Id);
        });

        var storedHidden = await _harness.LoadRunAsync(hiddenRun.Id);
        var storedUndeclared = await _harness.LoadRunAsync(undeclaredRun.Id);
        storedUndeclared.Actions[0].Error.Should().Be(EntryFieldWaitTrigger.NotAField);
        storedUndeclared.Actions[0].Wait.Should().BeNull();

        Shape(JsonSerializer.SerializeToElement(storedHidden)).Should().Equal(Shape(JsonSerializer.SerializeToElement(storedUndeclared)));

        var returnedHidden = await ReturnedAsync(admin, hiddenRun.Id);
        var returnedUndeclared = await ReturnedAsync(admin, undeclaredRun.Id);
        returnedHidden.Should().NotBeEmpty();
        returnedHidden.Should().Equal(returnedUndeclared);
    }

    private static readonly Regex Ids = new("[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}|[0-9a-fA-F]{32}", RegexOptions.None, TimeSpan.FromSeconds(1));

    private static async Task<SortedDictionary<string, string>> ReturnedAsync(HttpClient client, Guid run)
    {
        var response = await client.GetAsync($"/api/workflow-runs/{run}", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return Shape(doc.RootElement);
    }

    /// <summary>
    /// A document as one line per value, by its path. An id and an instant read as their kind, and the two field
    /// names the test uses read as one, since those are what is allowed to differ.
    /// </summary>
    private static SortedDictionary<string, string> Shape(JsonElement element)
    {
        var lines = new SortedDictionary<string, string>(StringComparer.Ordinal);

        void Walk(string path, JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in e.EnumerateObject())
                    {
                        Walk(path + "/" + property.Name, property.Value);
                    }

                    break;
                case JsonValueKind.Array:
                    var at = 0;
                    foreach (var item in e.EnumerateArray())
                    {
                        Walk($"{path}[{at++}]", item);
                    }

                    break;
                case JsonValueKind.String:
                    var text = Ids.Replace(e.GetString()!, "<id>");
                    lines[path] = DateTimeOffset.TryParse(text, out _) ? "<instant>"
                        : text is "Note" or "Ghost" ? "<field>"
                        : text;
                    break;
                default:
                    lines[path] = path.EndsWith("/durationms", StringComparison.OrdinalIgnoreCase) ? "<ms>" : e.ToString();
                    break;
            }
        }

        Walk("", element);
        return lines;
    }

    [Fact]
    public async Task An_Equals_the_field_cannot_hold_is_refused_when_the_step_opens()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        var subject = new Content { Id = Guid.NewGuid(), ContentType = type };
        using var scope = fixture.Services.CreateScope();
        var trigger = ActivatorUtilities.CreateInstance<EntryFieldWaitTrigger>(scope.ServiceProvider);

        var time = await trigger.OpenAsync(Context("At", subject, type, entry, null, equals: "10:00"), Ct);
        var notANumber = await trigger.OpenAsync(Context("Qty", subject, type, entry, null, equals: "many"), Ct);
        var number = await trigger.OpenAsync(Context("Qty", subject, type, entry, null, equals: "2"), Ct);
        var change = await trigger.OpenAsync(Context("At", subject, type, entry, null), Ct);

        time.Problem.Should().Contain("cannot compare a field of type 'time'");
        notANumber.Problem.Should().Be("Field 'Qty' expects type 'int' but received 'string'", "the field's own words for a value it refuses");
        number.Problem.Should().BeNull();
        change.Problem.Should().BeNull("a field with no written form can be waited on for a change");
    }

    // ---- the deadline, a removed field, and the tenant --------------------------------------------

    [Fact]
    public async Task A_field_removed_from_the_type_while_a_run_waits_ends_at_the_deadline()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        WorkflowRun run = null!;
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, FieldWait(Stage));
            await SetByHandAsync(entry, Stage, "Paid");
            await RemoveFieldAsync(type, Stage);

            woken = await SignalAsync(entry);

            await ExpireAsync(run.Id);
            await _harness.DrainAsync(run.Id);
        });

        woken.Should().Be(0, "a field that is no longer declared is not a change");
        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut);
        done.Actions[0].Error.Should().Contain("timed out");
        done.Actions[0].Wait!.Baseline.Should().BeNull("the step is over, and so is what it compared against");
    }

    /// <summary>
    /// A run that acts as a user is judged before every attempt, but not on the field of its wait, which the
    /// wait judges itself: a field removed from the type, or hidden from the user, while the run waits is a
    /// wait that is not met, and the deadline takes the OnTimeout branch.
    /// </summary>
    [Theory]
    [InlineData("removed")]
    [InlineData("hidden")]
    public async Task A_run_as_a_user_whose_field_goes_while_it_waits_takes_the_timeout_branch(string how)
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        var narrow = await QueryKit.ActorAsync(_harness.Store, Ct, (type, [Stage]));
        var address = $"field-{Guid.NewGuid():N}@example.com";
        var wait = FieldWait(Stage);
        wait["OnTimeout"] = JsonSerializer.Serialize(new[]
        {
            new { Type = "Email", Parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" } },
        });
        WorkflowRun run = null!;
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, wait, r => r.RunAsUserId = narrow);
            await SetByHandAsync(entry, Stage, "Paid");
            if (how == "removed")
            {
                await RemoveFieldAsync(type, Stage);
            }
            else
            {
                await HideFieldAsync(type, Stage);
            }

            woken = await SignalAsync(entry);

            await ExpireAsync(run.Id);
            await _harness.DrainAsync(run.Id);
        });

        woken.Should().Be(0, "a field the run can no longer read is not a change");
        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "TimedOut");
        fixture.Email.Messages.Should().Contain(m => m.To == address, "the OnTimeout branch ran");
    }

    /// <summary>
    /// The user kept in the baseline no longer exists, so the wait reads nothing: a change is not met, the
    /// signal wakes no one, and the deadline takes the OnTimeout branch.
    /// </summary>
    [Fact]
    public async Task A_wait_whose_baseline_user_no_longer_exists_is_not_met_until_the_deadline_and_then_takes_the_timeout_branch()
    {
        var type = "order-" + Guid.NewGuid().ToString("n")[..10];
        var entry = Guid.NewGuid();
        var address = $"gone-{Guid.NewGuid():N}@example.com";
        var began = EntryFieldValues.Fingerprint(Text(Stage), "A") + "|" + Guid.NewGuid().ToString("N");
        WorkflowRun run = null!;
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await SeedTenantEntryAsync(null, type, entry, "B");
            run = await SeedFieldWaitAsync(null, entry, type, began);

            await using (var session = _harness.Store.LightweightSession())
            {
                var stored = (await session.LoadAsync<WorkflowRun>(run.Id, Ct))!;
                stored.Actions[0].Parameters["OnTimeout"] = JsonSerializer.Serialize(new[]
                {
                    new { Type = "Email", Parameters = new Dictionary<string, string> { ["To"] = address, ["Subject"] = "s", ["Body"] = "b" } },
                });
                session.Update(stored);
                await session.SaveChangesAsync(Ct);
            }

            woken = await SignalAsync(entry);
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "the field changed, but nobody that exists reads it");

            await ExpireAsync(run.Id);
            await _harness.DrainAsync(run.Id);
        });

        woken.Should().Be(0);
        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "TimedOut");
        fixture.Email.Messages.Should().Contain(m => m.To == address, "the OnTimeout branch ran");
    }

    /// <summary>
    /// The wait reads the field as the user it opened as and as the saver, both kept in the baseline: a hidden
    /// field both may read is met when it changes, and the same wait is not when either one is nobody. A run on
    /// a clock is judged as the saver it was queued under.
    /// </summary>
    [Fact]
    public async Task A_wait_reads_the_field_as_the_user_it_opened_as_and_as_the_saver()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        var everything = await StoreUserAsync(SystemRoles.SuperAdminRoleId);
        using var scope = fixture.Services.CreateScope();
        var trigger = ActivatorUtilities.CreateInstance<EntryFieldWaitTrigger>(scope.ServiceProvider);

        var target = await trigger.OpenAsync(Context("Salary", new Content { Id = Guid.NewGuid(), ContentType = type }, type, entry, everything), Ct);
        target.Problem.Should().BeNull();
        await SetByHandAsync(entry, "Salary", "200");

        var wait = new WorkflowWait { Kind = EntryFieldWaitTrigger.KindName, Key = target.Key, Expect = target.Expect, Baseline = target.Baseline };
        (await trigger.IsMetAsync(wait, Ct)).Should().BeTrue("the user the wait opened as may read the field, and it changed");

        EntryFieldWaitTrigger.SplitBaseline(target.Baseline).Saver.Should().Be(everything, "the run acts as the saver it was queued under");

        var fingerprint = EntryFieldWaitTrigger.SplitBaseline(target.Baseline).Fingerprint;
        wait.Baseline = fingerprint;
        (await trigger.IsMetAsync(wait, Ct)).Should().BeFalse("with no user in the baseline the wait reads as nobody, who may not read it");
        wait.Baseline = $"{fingerprint}||{everything:N}";
        (await trigger.IsMetAsync(wait, Ct)).Should().BeFalse("a saver who may read it does not stand in for an actor who may not");
        wait.Baseline = $"{fingerprint}|{everything:N}|";
        (await trigger.IsMetAsync(wait, Ct)).Should().BeFalse("nor an actor who may read it for a saver who may not");
    }

    [Fact]
    public async Task A_signal_in_one_tenant_does_not_wake_the_wait_in_another()
    {
        var type = "order-" + Guid.NewGuid().ToString("n")[..10];
        var entry = Guid.NewGuid();
        var other = $"fld-{Guid.NewGuid():N}"[..20];
        var field = new FieldDefinition { Name = Stage, DisplayName = Stage, Type = "string" };
        WorkflowRun here = null!, there = null!;
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            // The same entry id and the same type in both tenants, each holding B, and each run began at A.
            await SeedTenantEntryAsync(null, type, entry, "B");
            await SeedTenantEntryAsync(other, type, entry, "B");
            var began = EntryFieldValues.Fingerprint(field, "A");
            here = await SeedFieldWaitAsync(null, entry, type, began);
            there = await SeedFieldWaitAsync(other, entry, type, began);

            using var scope = fixture.Services.CreateScopeForTenant(other);
            woken = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>()
                .SignalAsync(EntryFieldWaitTrigger.KindName, EntryFieldWaitTrigger.KeyOf(entry), null, null, Ct);
        });

        woken.Should().Be(1);
        (await _harness.LoadRunAsync(here.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "the same key in another tenant is another wait");
        await using var session = _harness.Store.QuerySession(other);
        (await session.LoadAsync<WorkflowRun>(there.Id, Ct))!.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
    }

    /// <summary>
    /// More waits on one entry than a signal resumes itself (50): the first page is resumed by the signal,
    /// the rest are marked due for the runner, which asks the entry for each, so every one of them resumes.
    /// </summary>
    [Fact]
    public async Task Waits_past_the_signals_page_on_one_entry_resume_through_the_runner()
    {
        const int extra = 7;
        var type = "order-" + Guid.NewGuid().ToString("n")[..10];
        var entry = Guid.NewGuid();
        var field = new FieldDefinition { Name = Stage, DisplayName = Stage, Type = "string" };
        var runs = new List<WorkflowRun>();
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await SeedTenantEntryAsync(null, type, entry, "B");
            for (var i = 0; i < WorkflowWaitLimits.MaxSignalFanOut + extra; i++)
            {
                runs.Add(await SeedFieldWaitAsync(null, entry, type, EntryFieldValues.Fingerprint(field, "A")));
            }

            woken = await SignalAsync(entry);

            var after = new List<WorkflowRun>();
            foreach (var run in runs)
            {
                after.Add(await _harness.LoadRunAsync(run.Id));
            }

            after.Count(r => r.Actions[0].Wait!.ResumedBy == WorkflowResume.ConditionMet).Should().Be(WorkflowWaitLimits.MaxSignalFanOut);
            after.Count(r => r.Actions[0].Status == AttemptStatus.Parked).Should().Be(extra, "the rest wait for the runner");

            await _harness.DrainAsync([.. runs.Select(r => r.Id)]);
        });

        woken.Should().Be(WorkflowWaitLimits.MaxSignalFanOut);
        foreach (var run in runs)
        {
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
        }
    }

    /// <summary>
    /// A signal reads the parked wait, asks the trigger, and then resumes the run it loads again. If the
    /// step ended meanwhile and the next one parked on the same key against another baseline, the
    /// answer given for the first is not the answer for the second, and that run is not resumed.
    /// </summary>
    [Fact]
    public async Task A_wait_parked_again_between_the_read_and_the_resume_is_not_resumed_by_the_stale_answer()
    {
        var host = fixture.WithWebHostBuilder(b => b.ConfigureServices(services =>
            new ModuleWorkflowWaitRegistry().For(services, new ProbeModule("Probe")).Add<ParkAgainTrigger>("Probe.Again")));
        var key = $"again-{Guid.NewGuid():N}";
        WorkflowRun run = null!;
        int woken = -1;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var first = WorkflowStopHarness.Waiting("Wait");
            first.Status = AttemptStatus.Parked;
            first.Attempts = 1;
            first.Wait = AgainWait(key, "first");
            run = await _harness.SeedRunAsync(
                Guid.NewGuid(), Guid.NewGuid(), [first, WorkflowStopHarness.Waiting("Wait")], shape: r => r.ContentType = "article");
            ParkAgainTrigger.Arm(run.Id, host.Services.GetRequiredService<IDocumentStore>(), AgainWait(key, "second"));

            using var scope = host.Services.CreateScope();
            woken = await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>().SignalAsync("Probe.Again", key, null, null, Ct);
        });

        woken.Should().Be(0, "the answer was for the first wait");
        var stored = await _harness.LoadRunAsync(run.Id);
        stored.Actions[0].Status.Should().Be(AttemptStatus.Succeeded, "the trigger ended the first step");
        stored.Actions[1].Status.Should().Be(AttemptStatus.Parked, "the second wait holds another baseline, so the answer does not apply to it");
        stored.Actions[1].Wait!.ResumedBy.Should().BeNull();
    }

    private static WorkflowWait AgainWait(string key, string baseline) => new()
    {
        Kind = "Probe.Again",
        Key = key,
        Expect = "x",
        Baseline = baseline,
        Description = "a probe",
        Deadline = DateTimeOffset.UtcNow.AddHours(2),
        ParkedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>
    /// A trigger that reads the truth and, the first time it is asked, does what another node does
    /// meanwhile: it ends the first step of the run and parks the second against another baseline.
    /// </summary>
    private sealed class ParkAgainTrigger : IWorkflowWaitTrigger
    {
        private static Guid _run;
        private static IDocumentStore? _store;
        private static WorkflowWait? _next;

        public static void Arm(Guid run, IDocumentStore store, WorkflowWait next)
        {
            _run = run;
            _store = store;
            _next = next;
        }

        public string Kind => "ignored, the registry names it";

        public bool ChecksCurrentState => true;

        public Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct) =>
            Task.FromResult(WorkflowWaitTarget.Refused("Not opened by this probe."));

        public async Task<bool> IsMetAsync(WorkflowWait wait, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _next, null) is not { } next)
            {
                return true;
            }

            await using var session = _store!.LightweightSession();
            var run = (await session.LoadAsync<WorkflowRun>(_run, ct))!;
            run.Actions[0].Status = AttemptStatus.Succeeded;
            run.Actions[0].CompletedAt = DateTimeOffset.UtcNow;
            run.Actions[1].Status = AttemptStatus.Parked;
            run.Actions[1].Attempts = 1;
            run.Actions[1].Wait = next;
            run.Recompute();
            session.Update(run);
            await session.SaveChangesAsync(ct);
            return true;
        }
    }

    /// <summary>
    /// Every content update and field job event of every tenant reaches the projection, so a tenant with
    /// no parked wait costs one indexed read and builds no trigger. The double records the tenant of each
    /// scope that builds the triggers a signal could ask.
    /// </summary>
    [Fact]
    public async Task A_tenant_with_no_parked_wait_resolves_no_trigger_for_an_edit()
    {
        var host = fixture.WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.AddScoped<IWorkflowWaitTrigger, CountingTrigger>()));
        var type = "order-" + Guid.NewGuid().ToString("n")[..10];
        var quiet = $"qui-{Guid.NewGuid():N}"[..20];
        var busy = $"bus-{Guid.NewGuid():N}"[..20];
        var entry = Guid.NewGuid();

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await SeedTenantEntryAsync(busy, type, entry, "B");
            await SeedFieldWaitAsync(busy, entry, type, EntryFieldValues.Fingerprint(Text(Stage), "A"));

            var projection = new WorkflowProjection(host.Services);
            await using (var session = _harness.Store.LightweightSession(quiet))
            {
                await projection.Project(Changed(entry, quiet), session, Ct);
            }

            CountingTrigger.Built.Should().NotContain(quiet, "nothing is parked for the entry in that tenant");

            await using (var session = _harness.Store.LightweightSession(busy))
            {
                await projection.Project(Changed(entry, busy), session, Ct);
            }

            CountingTrigger.Built.Should().Contain(busy, "a wait is parked there, so the signal is made");
        });
    }

    private static IEvent<barakoCMS.Events.ContentFieldChanged> Changed(Guid entry, string tenant)
    {
        var e = NSubstitute.Substitute.For<IEvent<barakoCMS.Events.ContentFieldChanged>>();
        e.Data.Returns(new barakoCMS.Events.ContentFieldChanged(entry, Stage, new Dictionary<string, object>(), null, Guid.NewGuid(), DateTime.UtcNow));
        e.TenantId.Returns(tenant);
        e.Timestamp.Returns(DateTimeOffset.UtcNow);
        return e;
    }

    /// <summary>A trigger that records the tenant of every scope that builds it.</summary>
    private sealed class CountingTrigger : IWorkflowWaitTrigger
    {
        public static readonly System.Collections.Concurrent.ConcurrentBag<string> BuiltBag = [];

        public static IEnumerable<string> Built => BuiltBag;

        public CountingTrigger(IDocumentSession session) => BuiltBag.Add(session.TenantId);

        public string Kind => "Counting.Probe";

        public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> parameters) => [];

        public Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct) =>
            Task.FromResult(WorkflowWaitTarget.Refused("Not a trigger to open."));

        public Task<bool> IsMetAsync(WorkflowWait wait, CancellationToken ct) => Task.FromResult(false);
    }

    [Fact]
    public async Task The_condition_and_the_deadline_and_a_second_signal_resume_the_run_once()
    {
        var runs = new List<WorkflowRun>();

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            for (var i = 0; i < 4; i++)
            {
                var type = await StoreTypeAsync();
                var entry = await CreateAsync(type);
                var run = await ParkAsync(entry, type, FieldWait(Stage));
                await SetByHandAsync(entry, Stage, "Paid");
                await ExpireAsync(run.Id);
                runs.Add(run);

                using var one = fixture.Services.CreateScope();
                using var two = fixture.Services.CreateScope();
                var runner = _harness.NewRunner();
                var start = new TaskCompletionSource();

                Task<int> Signal(IServiceScope scope) => Task.Run(async () =>
                {
                    await start.Task;
                    return await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>()
                        .SignalAsync(EntryFieldWaitTrigger.KindName, EntryFieldWaitTrigger.KeyOf(entry), null, DateTimeOffset.UtcNow, Ct);
                }, Ct);

                var signals = new[] { Signal(one), Signal(two) };
                var deadline = Task.Run(async () =>
                {
                    await start.Task;
                    return await runner.RunOnceAsync(Ct);
                }, Ct);

                start.SetResult();
                var woken = await Task.WhenAll(signals);
                await deadline;
                woken.Sum().Should().BeLessThanOrEqualTo(1, "one write of the run lands");

                await _harness.DrainAsync(run.Id);
            }
        });

        foreach (var seeded in runs)
        {
            var done = await _harness.LoadRunAsync(seeded.Id);
            done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
            done.Actions[0].Wait!.ResumedBy.Should().NotBeNull();
            done.Actions[0].Attempts.Should().Be(2, "one try to park and one after the resume, whichever won");
            WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1, "the step after the wait ran once");
        }
    }

    [Fact]
    public async Task A_parked_field_wait_survives_a_host_restart_and_a_second_node_resumes_it_once()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () => run = await ParkAsync(entry, type, FieldWait(Stage)));

        var restarted = fixture.WithWebHostBuilder(_ => { });
        var services = restarted.Services;
        var runner = new WorkflowRunner(
            services,
            services.GetRequiredService<ILogger<WorkflowRunner>>(),
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<barakoCMS.Features.Workflows.WorkflowMetrics>());

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            await runner.RunOnceAsync(Ct);
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked, "not due, so a restart leaves it alone");

            await SetByHandAsync(entry, Stage, "Paid");

            var first = await SignalAsync(entry, services);
            var second = await SignalAsync(entry);

            first.Should().Be(1, "the restarted host reads the baseline from the database");
            second.Should().Be(0, "the other node finds the run already resumed");

            while (await runner.RunOnceAsync(Ct))
            {
            }

            var done = await _harness.LoadRunAsync(run.Id);
            done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
            WorkflowStopHarness.TimesRun(done.Actions[1]).Should().Be(1);
        });
    }

    /// <summary>
    /// <c>UpdateField</c> on an entry with no stream writes the document and raises no event, so nothing
    /// signals. The deadline reads the entry before it takes the timeout.
    /// </summary>
    [Fact]
    public async Task A_deadline_finds_the_field_changed_when_no_signal_arrived()
    {
        var type = await StoreTypeAsync();
        var entry = await StoreByHandAsync(type, "New");
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, FieldWait(Stage));

            await RunUpdateFieldAsync(type, entry, "Paid");

            (await VersionAsync(entry)).Should().Be(0, "the entry has no stream, so the write raised no event");
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Status.Should().Be(AttemptStatus.Parked);

            await ExpireAsync(run.Id);
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
        done.Actions[0].Outputs.Should().Contain("result", "ConditionMet");
        done.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.TimedOut, "the deadline woke it, and the step still found what it waited for");
    }

    [Fact]
    public async Task A_field_wait_counts_in_the_tenants_waiting_bound()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        var already = await ParkedCountAsync();
        var runner = _harness.NewRunnerWith(new() { [WorkflowWaitLimits.MaxWaitingRunsKey] = (already + 1).ToString() });
        WorkflowRun first = null!, second = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            first = await SeedAsync(entry, type, FieldWait(Stage));
            second = await SeedAsync(entry, type, FieldWait(Stage));

            // The runner claims due work in every tenant, so it runs until the two runs of this test have left
            // Pending and Running, and not a fixed number of times.
            for (var polls = 0; polls < 200 && await OpenAsync(first.Id, second.Id) && await runner.RunOnceAsync(Ct); polls++)
            {
            }
        });

        var all = new[] { await _harness.LoadRunAsync(first.Id), await _harness.LoadRunAsync(second.Id) };
        all.Count(r => r.Status == RunStatus.Parked).Should().Be(1, "one of the two fits under the bound");
        var refused = all.Single(r => r.Status != RunStatus.Parked).Actions[0];
        refused.Error.Should().Contain("runs waiting");
        refused.Wait.Should().BeNull("a refused park stores no wait");
    }

    // ---- what is served, kept and erased ----------------------------------------------------------

    [Fact]
    public async Task The_run_view_serves_the_wait_and_never_the_baseline_or_the_key_or_a_value()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type, stage: "needle-stage-value");
        var admin = await _harness.AdminAsync();
        WorkflowRun change = null!, equal = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            change = await ParkAsync(entry, type, FieldWait(Stage));
            equal = await ParkAsync(entry, type, FieldWait(Stage, equals: "Paid-by-the-author"));
        });

        var baseline = (await _harness.LoadRunAsync(change.Id)).Actions[0].Wait!.Baseline!;
        var body = await (await admin.GetAsync($"/api/workflow-runs/{change.Id}", Ct)).Content.ReadAsStringAsync(Ct);

        body.Should().NotContain(baseline).And.NotContain(entry.ToString("N")).And.NotContain("needle-stage-value");
        body.ToLowerInvariant().Should().NotContain("baseline");
        using (var doc = JsonDocument.Parse(body))
        {
            var wait = doc.RootElement.GetProperty("actions")[0].GetProperty("wait");
            wait.GetProperty("kind").GetString().Should().Be("EntryField");
            wait.GetProperty("expect").GetString().Should().Be(Stage);
        }

        var equalBody = await (await admin.GetAsync($"/api/workflow-runs/{equal.Id}", Ct)).Content.ReadAsStringAsync(Ct);
        using var equalDoc = JsonDocument.Parse(equalBody);
        equalDoc.RootElement.GetProperty("actions")[0].GetProperty("wait").GetProperty("expect").GetString()
            .Should().Be("Stage=Paid-by-the-author", "the author wrote the value, so it is theirs to see");
    }

    [Fact]
    public async Task The_baseline_is_gone_when_the_step_ends()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, FieldWait(Stage));
            (await _harness.LoadRunAsync(run.Id)).Actions[0].Wait!.Baseline.Should().NotBeNullOrEmpty();

            var before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d[Stage] = "Paid");
            await ProjectSinceAsync(entry, before);
            await _harness.DrainAsync(run.Id);
        });

        var done = await _harness.LoadRunAsync(run.Id);
        done.Actions[0].Status.Should().Be(AttemptStatus.Succeeded);
        done.Actions[0].Wait!.Baseline.Should().BeNull();
    }

    /// <summary>
    /// A run resumed as met has no parked key until the runner ends the step, so the erasure cascade
    /// could not find it by key. The baseline goes at the resume instead.
    /// </summary>
    [Fact]
    public async Task A_resume_as_met_clears_the_baseline_before_the_step_is_called_again()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await ParkAsync(entry, type, FieldWait(Stage));
            var before = await VersionAsync(entry);
            await UpdateAsync(entry, d => d[Stage] = "Paid");
            await ProjectSinceAsync(entry, before);

            var resumed = await _harness.LoadRunAsync(run.Id);
            resumed.Actions[0].Status.Should().Be(AttemptStatus.Pending, "the runner has not called the step again");
            resumed.Actions[0].Wait!.ResumedBy.Should().Be(WorkflowResume.ConditionMet);
            resumed.Actions[0].Wait!.Baseline.Should().BeNull();
        });
    }

    /// <summary>
    /// A run resumed by its deadline keeps the baseline while a timeout branch fails and is retried,
    /// and has no parked key meanwhile. The cascade finds it by the key of its wait.
    /// </summary>
    [Fact]
    public async Task The_erasure_of_an_entry_clears_the_baseline_of_a_resumed_run_that_waits_to_be_called_again()
    {
        var type = await StoreTypeAsync();
        var erased = await CreateAsync(type);
        var bystander = await CreateAsync(type);
        // The counting step behind the wait is due from the start, so the hosted runner claims this run as soon as
        // it is back and saves it. The erase and every read happen before that.
        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var watching = await ParkAsync(bystander, type, OnAnother(erased, type));

            await using (var session = _harness.Store.LightweightSession())
            {
                var run = await session.LoadAsync<WorkflowRun>(watching.Id, Ct);
                var attempt = run!.Actions[0];
                attempt.Wait!.ResumedBy = WorkflowResume.TimedOut;
                attempt.Wait.ResumedAt = DateTimeOffset.UtcNow;
                attempt.Status = AttemptStatus.Pending;
                attempt.NextAttemptAt = WorkflowStopHarness.ParkedUntil;
                run.Recompute();
                session.Update(run);
                await session.SaveChangesAsync(Ct);
            }

            var waiting = await _harness.LoadRunAsync(watching.Id);
            waiting.ParkedKey.Should().BeNull("the run is resumed and not parked");
            waiting.Actions[0].Wait!.Baseline.Should().NotBeNullOrEmpty("the timeout branch may still ask the trigger again");

            await using (var session = _harness.Store.LightweightSession())
            {
                await new WorkflowErasureCascade().QueueAsync(session, erased, type, Ct);
                await session.SaveChangesAsync(Ct);
            }

            (await _harness.LoadRunAsync(watching.Id)).Actions[0].Wait!.Baseline.Should().BeNull();
        });
    }

    [Fact]
    public async Task The_baseline_is_blanked_in_the_tenant_export()
    {
        var type = await StoreTypeAsync();
        var entry = await CreateAsync(type);
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () => run = await ParkAsync(entry, type, FieldWait(Stage)));

        var stored = await _harness.LoadRunAsync(run.Id);
        stored.Actions[0].Wait!.Baseline.Should().NotBeNullOrEmpty();
        var node = JsonSerializer.SerializeToNode(stored)!.AsObject();

        var changed = TenantExportRedactors.WorkflowRun(node);

        changed.Should().Contain("Actions.Wait.Baseline");
        node["Actions"]![0]!["Wait"]!["Baseline"].Should().BeNull();
        node["Actions"]![0]!["Wait"]!["Kind"]!.GetValue<string>().Should().Be("EntryField", "only what is a secret is blanked");
    }

    /// <summary>
    /// The erased entry's own run, and a run of another entry waiting on one of its fields, lose the
    /// baseline. A run waiting on a different entry keeps it.
    /// </summary>
    [Fact]
    public async Task The_baseline_is_cleared_by_the_erasure_of_the_entry_it_was_taken_from()
    {
        var type = await StoreTypeAsync();
        var erased = await CreateAsync(type);
        var bystander = await CreateAsync(type);
        var elsewhere = await CreateAsync(type);
        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var own = await ParkAsync(erased, type, FieldWait(Stage));
            var watching = await ParkAsync(bystander, type, OnAnother(erased, type));
            var unrelated = await ParkAsync(elsewhere, type, FieldWait(Stage));

            await using (var session = _harness.Store.LightweightSession())
            {
                await new WorkflowErasureCascade().QueueAsync(session, erased, type, Ct);
                await session.SaveChangesAsync(Ct);
            }

            (await _harness.LoadRunAsync(own.Id)).Actions[0].Wait!.Baseline.Should().BeNull("the erased entry's own run");
            (await _harness.LoadRunAsync(watching.Id)).Actions[0].Wait!.Baseline.Should().BeNull("a run on another entry waiting on a field of the erased one");
            (await _harness.LoadRunAsync(unrelated.Id)).Actions[0].Wait!.Baseline.Should().NotBeNullOrEmpty("it waits on an entry that was not erased");
        });
    }

    /// <summary>
    /// A tenant with other open runs, resumed or running, some on another entry's field: the erasure reads
    /// and changes only the run that waits on the erased entry.
    /// </summary>
    [Fact]
    public async Task The_erasure_changes_only_the_open_run_that_waits_on_the_erased_entry()
    {
        var tenant = $"era-{Guid.NewGuid():N}"[..20];
        var type = "order-" + Guid.NewGuid().ToString("n")[..10];
        var erased = Guid.NewGuid();
        var other = Guid.NewGuid();
        var began = EntryFieldValues.Fingerprint(Text(Stage), "A");

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var matching = await SeedOpenFieldWaitAsync(tenant, erased, type, began, AttemptStatus.Pending);
            var others = new[]
            {
                await SeedOpenFieldWaitAsync(tenant, other, type, began, AttemptStatus.Pending),
                await SeedOpenFieldWaitAsync(tenant, other, type, began, AttemptStatus.Running),
                await SeedOpenFieldWaitAsync(tenant, Guid.NewGuid(), type, began, AttemptStatus.Running),
            };

            await using (var session = _harness.Store.LightweightSession(tenant))
            {
                await new WorkflowErasureCascade().QueueAsync(session, erased, type, Ct);
                session.PendingChanges.AllChangedFor<WorkflowRun>().Select(r => r.Id).Should().Equal(matching.Id);
                await session.SaveChangesAsync(Ct);
            }

            await using var read = _harness.Store.QuerySession(tenant);
            (await read.LoadAsync<WorkflowRun>(matching.Id, Ct))!.Actions[0].Wait!.Baseline.Should().BeNull();
            others.Should().HaveCount(3);
            foreach (var run in others)
            {
                (await read.LoadAsync<WorkflowRun>(run.Id, Ct))!.Actions[0].Wait!.Baseline.Should().Be(began, "it waits on another entry");
            }
        });
    }

    /// <summary>
    /// More runs wait on the erased entry's field than one page of the cascade holds (50): every one is read,
    /// each is changed once, and a run on another entry is left alone.
    /// </summary>
    [Fact]
    public async Task The_erasure_reads_every_page_of_the_runs_that_wait_on_the_erased_entry()
    {
        const int count = WorkflowWaitLimits.MaxSignalFanOut + 3;
        var tenant = $"era-{Guid.NewGuid():N}"[..20];
        var type = "order-" + Guid.NewGuid().ToString("n")[..10];
        var erased = Guid.NewGuid();
        var began = EntryFieldValues.Fingerprint(Text(Stage), "A");

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var matching = new List<WorkflowRun>();
            for (var i = 0; i < count; i++)
            {
                matching.Add(await SeedOpenFieldWaitAsync(tenant, erased, type, began, i % 2 == 0 ? AttemptStatus.Pending : AttemptStatus.Running));
            }

            var bystander = await SeedOpenFieldWaitAsync(tenant, Guid.NewGuid(), type, began, AttemptStatus.Pending);

            await using (var session = _harness.Store.LightweightSession(tenant))
            {
                await new WorkflowErasureCascade().QueueAsync(session, erased, type, Ct);
                session.PendingChanges.AllChangedFor<WorkflowRun>().Select(r => r.Id).Should()
                    .BeEquivalentTo(matching.Select(r => r.Id), "every run once, none twice, over two pages")
                    .And.OnlyHaveUniqueItems();
                await session.SaveChangesAsync(Ct);
            }

            await using var read = _harness.Store.QuerySession(tenant);
            foreach (var run in matching)
            {
                (await read.LoadAsync<WorkflowRun>(run.Id, Ct))!.Actions[0].Wait!.Baseline.Should().BeNull();
            }

            (await read.LoadAsync<WorkflowRun>(bystander.Id, Ct))!.Actions[0].Wait!.Baseline.Should().Be(began);
        });
    }

    /// <summary>
    /// The cascade is safe to run again: a runner saves one of the runs between its load and the commit, the
    /// commit throws, and the erasure retry drops the pending work and runs it from a fresh load. The result is
    /// the one a first attempt would have left.
    /// </summary>
    [Fact]
    public async Task The_erasure_cascade_run_again_after_a_runner_saved_a_run_leaves_the_same_state()
    {
        var tenant = $"era-{Guid.NewGuid():N}"[..20];
        var type = "order-" + Guid.NewGuid().ToString("n")[..10];
        var erased = Guid.NewGuid();
        var began = EntryFieldValues.Fingerprint(Text(Stage), "A");

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var waiting = await SeedOpenFieldWaitAsync(tenant, Guid.NewGuid(), type, began, AttemptStatus.Pending, waitsOn: erased);
            var bystander = await SeedOpenFieldWaitAsync(tenant, Guid.NewGuid(), type, began, AttemptStatus.Pending, waitsOn: Guid.NewGuid());
            var attempts = 0;

            await using (var session = _harness.Store.LightweightSession(tenant))
            {
                await ErasureRetry.RunAsync(session, async () =>
                {
                    attempts++;
                    await new WorkflowErasureCascade().QueueAsync(session, erased, type, Ct);
                    if (attempts == 1)
                    {
                        await using var runner = _harness.Store.LightweightSession(tenant);
                        var saved = (await runner.LoadAsync<WorkflowRun>(waiting.Id, Ct))!;
                        saved.UpdatedAt = DateTimeOffset.UtcNow;
                        runner.Update(saved);
                        await runner.SaveChangesAsync(Ct);
                    }

                    await session.SaveChangesAsync(Ct);
                });
            }

            attempts.Should().Be(2, "the first commit lost to the runner's save, and the second was from a fresh load");
            await using var read = _harness.Store.QuerySession(tenant);
            (await read.LoadAsync<WorkflowRun>(waiting.Id, Ct))!.Actions[0].Wait!.Baseline.Should().BeNull();
            (await read.LoadAsync<WorkflowRun>(bystander.Id, Ct))!.Actions[0].Wait!.Baseline.Should().Be(began);
        });
    }

    /// <summary>
    /// A run of another entry that waits on a field of the erased one is found by the status of the run, and
    /// not by its entry: one parked on the key, one not started and one running, each with the key in its steps,
    /// lose the baseline, and a running run that waits on a third entry keeps it.
    /// </summary>
    [Fact]
    public async Task The_erasure_reaches_each_open_run_of_another_entry_that_waits_on_the_erased_one()
    {
        var tenant = $"era-{Guid.NewGuid():N}"[..20];
        var type = "order-" + Guid.NewGuid().ToString("n")[..10];
        var erased = Guid.NewGuid();
        var began = EntryFieldValues.Fingerprint(Text(Stage), "A");

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var parked = await SeedFieldWaitAsync(tenant, Guid.NewGuid(), type, began, waitsOn: erased);
            var pending = await SeedOpenFieldWaitAsync(tenant, Guid.NewGuid(), type, began, AttemptStatus.Pending, waitsOn: erased);
            var running = await SeedOpenFieldWaitAsync(tenant, Guid.NewGuid(), type, began, AttemptStatus.Running, waitsOn: erased);
            var elsewhere = Guid.NewGuid();
            var bystander = await SeedOpenFieldWaitAsync(tenant, Guid.NewGuid(), type, began, AttemptStatus.Running, waitsOn: elsewhere);

            parked.Status.Should().Be(RunStatus.Parked);
            pending.Status.Should().Be(RunStatus.Pending);
            running.Status.Should().Be(RunStatus.Running);
            bystander.Status.Should().Be(RunStatus.Running);

            await using (var session = _harness.Store.LightweightSession(tenant))
            {
                await new WorkflowErasureCascade().QueueAsync(session, erased, type, Ct);
                session.PendingChanges.AllChangedFor<WorkflowRun>().Select(r => r.Id).Should()
                    .BeEquivalentTo([parked.Id, pending.Id, running.Id]);
                await session.SaveChangesAsync(Ct);
            }

            await using var read = _harness.Store.QuerySession(tenant);
            foreach (var run in new[] { parked, pending, running })
            {
                (await read.LoadAsync<WorkflowRun>(run.Id, Ct))!.Actions[0].Wait!.Baseline.Should().BeNull($"a run that is {run.Status} waits on the erased entry");
            }

            (await read.LoadAsync<WorkflowRun>(bystander.Id, Ct))!.Actions[0].Wait!.Baseline.Should().Be(began, "it waits on another entry");
        });
    }

    // ---- save, and the other kinds ----------------------------------------------------------------

    [Fact]
    public async Task Save_refuses_a_missing_Field_a_placeholder_Equals_and_a_scheduled_workflow_with_no_Target()
    {
        (await ErrorsAsync(WaitWorkflow(new() { ["Until"] = "EntryField", ["Timeout"] = "1h" })))
            .Should().Contain(e => e.Contains("Field is required"));
        (await ErrorsAsync(WaitWorkflow(FieldWait(Stage, equals: "{{data.Stage}}"))))
            .Should().Contain(e => e.Contains("not a placeholder"));
        (await ErrorsAsync(WaitWorkflow(FieldWait(Stage, equals: "Paid")))).Should().BeEmpty();

        var clock = WaitWorkflow(FieldWait(Stage));
        clock.TriggerEvent = WorkflowEvents.Schedule;
        clock.Schedule = "0 9 * * *";
        (await ErrorsAsync(clock)).Should().Contain(e => e.Contains("EntryField") && e.Contains("has to name one in Target"));

        clock.Actions[0].Parameters["Target"] = Guid.NewGuid().ToString();
        clock.Actions[0].Parameters["ContentType"] = "ticket";
        (await ErrorsAsync(clock)).Should().NotContain(e => e.Contains("has to name one in Target"));
    }

    [Fact]
    public async Task An_unknown_kind_is_still_refused_and_the_message_lists_the_new_kinds()
    {
        (await ErrorsAsync(WaitWorkflow(new() { ["Until"] = "Nope", ["Timeout"] = "1h" })))
            .Should().Contain(e => e.Contains("Until must be one of") && e.Contains("EntryState") && e.Contains("EntryField") && e.Contains("ActionLink"));
    }

    [Fact]
    public async Task The_actions_list_names_the_new_wait_parameters()
    {
        var admin = await _harness.AdminAsync();

        var body = await (await admin.GetAsync("/api/workflows/actions", Ct)).Content.ReadAsStringAsync(Ct);

        using var doc = JsonDocument.Parse(body);
        var wait = doc.RootElement.EnumerateArray().Single(a => a.GetProperty("type").GetString() == "Wait");
        wait.GetProperty("optionalParameters").EnumerateArray().Select(p => p.GetString())
            .Should().Contain(["State", "Field", "Equals", "Target", "ContentType", "OnTimeout"]);
    }

    /// <summary>
    /// A module trigger can keep a baseline of its own, up to the length a wait's text may be, and a
    /// longer one is refused as the step's failure.
    /// </summary>
    [Theory]
    [InlineData(WorkflowWait.MaxTextLength, true)]
    [InlineData(WorkflowWait.MaxTextLength + 1, false)]
    public async Task A_baseline_a_trigger_asks_to_keep_is_refused_past_the_length_of_a_waits_text(int length, bool parks)
    {
        var host = fixture.WithWebHostBuilder(b => b.ConfigureServices(services =>
            new ModuleWorkflowWaitRegistry().For(services, new ProbeModule("Probe")).Add<BaselineTrigger>("Probe.Baseline")));
        var services = host.Services;
        var runner = new WorkflowRunner(
            services,
            services.GetRequiredService<ILogger<WorkflowRunner>>(),
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<barakoCMS.Features.Workflows.WorkflowMetrics>());
        var entry = await _harness.StoreContentAsync();
        WorkflowRun run = null!;

        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            run = await SeedAsync(entry, "article", new()
            {
                ["Until"] = "Probe.Baseline", ["Length"] = length.ToString(), ["Timeout"] = "2h",
            });

            while (await runner.RunOnceAsync(Ct))
            {
                if (!await AnyDueAsync(run.Id))
                {
                    break;
                }
            }
        });

        var stored = await _harness.LoadRunAsync(run.Id);
        if (parks)
        {
            stored.Status.Should().Be(RunStatus.Parked, stored.Actions[0].Error);
            stored.Actions[0].Wait!.Baseline.Should().HaveLength(length);
        }
        else
        {
            stored.Actions[0].Status.Should().Be(AttemptStatus.Failed);
            stored.Actions[0].Error.Should().Contain("baseline is at most");
            stored.Actions[0].Wait.Should().BeNull();
        }
    }

    // ---- the write paths --------------------------------------------------------------------------

    private async Task WriteAsync(string path, string type, Guid entry)
    {
        switch (path)
        {
            case "update":
                await UpdateAsync(entry, d => d[Stage] = "Paid");
                break;

            case "restore":
                var client = Probe.ClientFor(fixture, await Probe.AdminAsync(fixture));
                var history = JsonDocument.Parse(await (await client.GetAsync($"/api/contents/{entry}/history", Ct)).Content.ReadAsStringAsync(Ct));
                var first = history.RootElement.GetProperty("items")[0].GetProperty("versionId").GetGuid();
                var restored = await client.PostAsync($"/api/contents/{entry}/rollback/{first}", null, Ct);
                restored.StatusCode.Should().Be(HttpStatusCode.OK, await restored.Content.ReadAsStringAsync(Ct));
                (await Probe.StoredAsync(fixture, entry)).Data[Stage].ToString().Should().Be("New", "the restore put the first version back");
                break;

            case "transition":
                await TransitionAsync(entry, "Ship", new Dictionary<string, object> { [Stage] = "Shipped" });
                break;

            case "batch":
                // The entry was created by the admin of Probe.AdminAsync, and the default policy refuses
                // a creator moving their own entry on. A stored user with the same roles in the other
                // order is another user, so the batch move is not a self transition.
                var mover = Probe.ClientFor(fixture, await fixture.StoredUserTokenAsync("Admin", "SuperAdmin"));
                var batch = await mover.PostAsJsonAsync("/api/contents/batch", new
                {
                    steps = new[] { new { op = "transition", id = entry, transition = "Ship", data = new Dictionary<string, object> { [Stage] = "Shipped" } } },
                }, Ct);
                batch.StatusCode.Should().Be(HttpStatusCode.OK, await batch.Content.ReadAsStringAsync(Ct));
                break;

            case "push":
                var slug = (await Probe.StoredAsync(fixture, entry)).Data["slug"];
                var pushed = await Probe.ClientFor(fixture, await Probe.AdminAsync(fixture)).PostAsJsonAsync($"/api/collections/{type}/push", new
                {
                    entries = new[] { new Dictionary<string, object> { ["slug"] = slug, [Stage] = "Paid", ["Qty"] = 1, ["Note"] = "n" } },
                }, Ct);
                pushed.StatusCode.Should().Be(HttpStatusCode.OK, await pushed.Content.ReadAsStringAsync(Ct));
                break;

            case "updatefield":
                await RunUpdateFieldAsync(type, entry, "Paid");
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(path), path, "A write path the test does not know.");
        }
    }

    /// <summary>Runs a workflow of one <c>UpdateField</c> step on the entry, as an event queues it.</summary>
    private async Task RunUpdateFieldAsync(string type, Guid entry, string value)
    {
        var workflowId = await _harness.StoreWorkflowAsync(w =>
        {
            w.TriggerContentType = type;
            w.Actions = [new WorkflowAction { Type = "UpdateField", Parameters = new() { ["Field"] = "data." + Stage, ["Value"] = value } }];
        });

        using (var scope = fixture.Services.CreateScope())
        {
            var content = (await scope.ServiceProvider.GetRequiredService<IDocumentSession>().LoadAsync<Content>(entry, Ct))!;
            await scope.ServiceProvider.GetRequiredService<IWorkflowRunQueue>()
                .EnqueueAsync(content, WorkflowEvents.Published, Random.Shared.NextInt64(1, long.MaxValue), Ct);
        }

        var run = (await _harness.RunsOfAsync(workflowId)).Single();
        await _harness.DrainAsync(run.Id);
        var done = await _harness.LoadRunAsync(run.Id);
        done.Status.Should().Be(RunStatus.Succeeded, done.Actions[0].Error);
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private static FieldDefinition Text(string name, SensitivityLevel level = SensitivityLevel.Public, string type = "string") =>
        new() { Name = name, DisplayName = name, Type = type, Sensitivity = level };

    /// <summary>
    /// A type with a required slug, a text and a number to wait on, a hidden salary and a time, and
    /// optionally a move that takes the stage with it.
    /// </summary>
    private async Task<string> StoreTypeAsync(bool lifecycle = false)
    {
        var type = "order-" + Guid.NewGuid().ToString("n")[..10];
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var slug = Text("slug", type: "slug");
        slug.IsRequired = true;

        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields =
            [
                slug, Text(Stage), Text("Note"), Text("Qty", type: "int"), Text("Salary", SensitivityLevel.Hidden), Text("At", type: "time"),
                Text("When", type: "datetime"),
            ],
            Lifecycle = lifecycle
                ? new LifecycleDefinition
                {
                    States = ["Waiting", "Shipped"],
                    InitialState = "Waiting",
                    Transitions = [new StateTransition { Name = "Ship", From = "Waiting", To = "Shipped", OptionalFields = [Stage] }],
                }
                : null,
        });
        await session.SaveChangesAsync(Ct);
        return type;
    }

    private async Task<Guid> CreateAsync(string type, string stage = "New") =>
        await Probe.CreateAsync(
            fixture, await Probe.AdminAsync(fixture), type,
            new() { ["slug"] = "s-" + Guid.NewGuid().ToString("n")[..8], [Stage] = stage, ["Qty"] = 1, ["Note"] = "n", ["Salary"] = "100" },
            ContentStatus.Published);

    /// <summary>An entry no stream backs, as one from before event sourcing is, so a write to it raises no event.</summary>
    private async Task<Guid> StoreByHandAsync(string type, string stage)
    {
        var id = Guid.NewGuid();
        await using var session = _harness.Store.LightweightSession();
        session.Store(new Content
        {
            Id = id,
            ContentType = type,
            Status = ContentStatus.Published,
            Data = new() { ["slug"] = "s-" + id.ToString("n")[..8], [Stage] = stage, ["Qty"] = 1 },
        });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    /// <summary>Makes the user the entry's author and last writer, by hand, so a run with no event sequence reads as them.</summary>
    private async Task WrittenByAsync(Guid entry, Guid user)
    {
        await using var session = _harness.Store.LightweightSession();
        var content = (await session.LoadAsync<Content>(entry, Ct))!;
        content.CreatedBy = user;
        content.LastModifiedBy = user;
        session.Store(content);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>A run with no event sequence, so the user behind it is the entry's last writer.</summary>
    private static void ByTheWriter(WorkflowRun run) => run.TriggeringEventSequence = 0;

    /// <summary>Changes the entry through the update route, from what it holds now.</summary>
    private async Task UpdateAsync(Guid entry, Action<Dictionary<string, object>> change)
    {
        var data = new Dictionary<string, object>((await Probe.StoredAsync(fixture, entry)).Data);
        change(data);

        var response = await Probe.UpdateAsync(fixture, await Probe.AdminAsync(fixture), entry, data);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>Writes the document with no event, so nothing signals.</summary>
    private async Task SetByHandAsync(Guid entry, string field, object value)
    {
        await using var session = _harness.Store.LightweightSession();
        var content = (await session.LoadAsync<Content>(entry, Ct))!;
        content.Data[field] = value;
        session.Store(content);
        await session.SaveChangesAsync(Ct);
    }

    private async Task RemoveFieldAsync(string type, string field)
    {
        await using var session = _harness.Store.LightweightSession();
        var definition = await session.Query<ContentTypeDefinition>().FirstAsync(d => d.Name == type, Ct);
        definition.Fields.RemoveAll(f => f.Name == field);
        session.Store(definition);
        await session.SaveChangesAsync(Ct);
    }

    private async Task AddFieldAsync(string type, FieldDefinition field) =>
        await ChangeTypeAsync(type, d => d.Fields.Add(field));

    private async Task HideFieldAsync(string type, string field) =>
        await ChangeTypeAsync(type, d => d.Fields.First(f => f.Name == field).Sensitivity = SensitivityLevel.Hidden);

    private async Task ChangeTypeAsync(string type, Action<ContentTypeDefinition> change)
    {
        await using var session = _harness.Store.LightweightSession();
        var definition = await session.Query<ContentTypeDefinition>().FirstAsync(d => d.Name == type, Ct);
        change(definition);
        session.Store(definition);
        await session.SaveChangesAsync(Ct);
    }

    private async Task TransitionAsync(Guid entry, string transition, Dictionary<string, object>? data)
    {
        using var scope = fixture.Services.CreateScope();
        var content = (await scope.ServiceProvider.GetRequiredService<IDocumentSession>().LoadAsync<Content>(entry, Ct))!;

        var result = await scope.ServiceProvider.GetRequiredService<IContentTransitioner>().TransitionAsync(
            content, transition, ContentTransitionActor.ForSystem("test"),
            new ContentTransitionOptions { SkipPermissionChecks = true, Data = data }, Ct);

        result.Outcome.Should().Be(ContentTransitionOutcome.Transitioned, result.Errors.FirstOrDefault());
    }

    private async Task<long> VersionAsync(Guid entry)
    {
        using var scope = fixture.Services.CreateScope();
        var state = await scope.ServiceProvider.GetRequiredService<IQuerySession>().Events.FetchStreamStateAsync(entry, Ct);
        return state?.Version ?? 0;
    }

    /// <summary>
    /// Hands the events the entry's stream gained since <paramref name="version"/> to the projection, as
    /// the daemon does. Returns how many of them change entry data.
    /// </summary>
    private async Task<int> ProjectSinceAsync(Guid entry, long version)
    {
        IReadOnlyList<IEvent> events;
        using (var scope = fixture.Services.CreateScope())
        {
            events = await scope.ServiceProvider.GetRequiredService<IQuerySession>().Events.FetchStreamAsync(entry, token: Ct);
        }

        var projection = new WorkflowProjection(fixture.Services);
        await using var ops = _harness.Store.LightweightSession();
        var counted = 0;

        foreach (var e in events.Where(e => e.Version > version))
        {
            switch (e)
            {
                case IEvent<barakoCMS.Events.ContentUpdated> updated:
                    await projection.Project(updated, ops, Ct);
                    counted++;
                    break;
                case IEvent<barakoCMS.Events.ContentFieldChanged> changed:
                    await projection.Project(changed, ops, Ct);
                    counted++;
                    break;
                case IEvent<barakoCMS.Events.ContentTransitioned> moved:
                    await projection.Project(moved, ops, Ct);
                    break;
            }
        }

        return counted;
    }

    private async Task<int> SignalAsync(Guid entry, IServiceProvider? services = null)
    {
        using var scope = (services ?? fixture.Services).CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkflowWaits>()
            .SignalAsync(EntryFieldWaitTrigger.KindName, EntryFieldWaitTrigger.KeyOf(entry), null, DateTimeOffset.UtcNow, Ct);
    }

    /// <summary>Whether any of the runs is still to be claimed, Pending or Running.</summary>
    private async Task<bool> OpenAsync(params Guid[] runs)
    {
        foreach (var id in runs)
        {
            if ((await _harness.LoadRunAsync(id)).Status is RunStatus.Pending or RunStatus.Running)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<WorkflowResume?> ResumedByAsync(Guid runId) => (await _harness.LoadRunAsync(runId)).Actions[0].Wait?.ResumedBy;

    private static Dictionary<string, string> FieldWait(string field, string? equals = null)
    {
        var wait = new Dictionary<string, string> { ["Until"] = "EntryField", ["Field"] = field, ["Timeout"] = "2h" };
        if (equals is not null)
        {
            wait["Equals"] = equals;
        }

        return wait;
    }

    /// <summary>A wait on a field of another entry, named as <c>Target</c>.</summary>
    private static Dictionary<string, string> OnAnother(Guid target, string type)
    {
        var wait = FieldWait(Stage);
        wait["Target"] = target.ToString();
        wait["ContentType"] = type;
        return wait;
    }

    /// <summary>Seeds a run of the wait and then the counting step on the entry, and drains it until it parks.</summary>
    private async Task<WorkflowRun> ParkAsync(Guid entry, string type, Dictionary<string, string> wait, Action<WorkflowRun>? shape = null)
    {
        var run = await SeedAsync(entry, type, wait, shape);
        await _harness.DrainAsync(run.Id);

        var parked = await _harness.LoadRunAsync(run.Id);
        parked.Status.Should().Be(RunStatus.Parked, parked.Actions[0].Error);
        return parked;
    }

    private async Task<WorkflowRun> SeedAsync(
        Guid entry, string type, Dictionary<string, string> wait, Action<WorkflowRun>? shape = null, Guid? workflow = null)
    {
        var step = WorkflowStopHarness.Waiting("Wait", due: true);
        step.Parameters = new(wait);
        step.Capture = ["result"];

        return await _harness.SeedRunAsync(
            workflow ?? Guid.NewGuid(), entry, [step, WorkflowStopHarness.Waiting(due: true)], shape: r =>
            {
                r.ContentType = type;
                shape?.Invoke(r);
            });
    }

    /// <summary>A parked run of the field wait, as the runner leaves one, in a tenant of the test's choosing.</summary>
    private async Task<WorkflowRun> SeedFieldWaitAsync(string? tenant, Guid entry, string type, string baseline, Guid? waitsOn = null)
    {
        var step = WorkflowStopHarness.Waiting("Wait");
        step.Parameters = FieldWait(Stage);
        step.Capture = ["result"];
        step.Status = AttemptStatus.Parked;
        step.Attempts = 1;
        step.Wait = new WorkflowWait
        {
            Kind = EntryFieldWaitTrigger.KindName,
            Key = EntryFieldWaitTrigger.KeyOf(waitsOn ?? entry),
            Expect = Stage,
            Baseline = baseline,
            Description = "a field to change",
            Deadline = DateTimeOffset.UtcNow.AddHours(2),
            ParkedAt = DateTimeOffset.UtcNow,
        };

        return await _harness.SeedRunAsync(
            Guid.NewGuid(), entry, [step], shape: r => r.ContentType = type, tenant: tenant);
    }

    /// <summary>A run whose field wait was resumed at its deadline and is not over, in the attempt status given.</summary>
    private async Task<WorkflowRun> SeedOpenFieldWaitAsync(
        string tenant, Guid entry, string type, string baseline, AttemptStatus status, Guid? waitsOn = null)
    {
        var run = await SeedFieldWaitAsync(tenant, entry, type, baseline, waitsOn);
        await using var session = _harness.Store.LightweightSession(tenant);
        var stored = (await session.LoadAsync<WorkflowRun>(run.Id, Ct))!;
        stored.Actions[0].Wait!.ResumedBy = WorkflowResume.TimedOut;
        stored.Actions[0].Wait!.ResumedAt = DateTimeOffset.UtcNow;
        stored.Actions[0].Status = status;

        // Open but not due: the runner claims a run by its next due time, so a Pending step waits an hour and a
        // Running one holds a lease for an hour. No runner of another test takes the run while this one reads and
        // rewrites it.
        stored.Actions[0].NextAttemptAt = WorkflowStopHarness.ParkedUntil;
        if (status == AttemptStatus.Running)
        {
            stored.Actions[0].LeasedBy = WorkflowStopHarness.OtherNode;
            stored.Actions[0].LeaseExpiresAt = WorkflowStopHarness.ParkedUntil;
        }

        stored.Recompute();
        session.Update(stored);
        await session.SaveChangesAsync(Ct);

        stored.ParkedKey.Should().BeNull("the run is resumed and not parked");
        return stored;
    }

    private async Task SeedTenantEntryAsync(string? tenant, string type, Guid entry, string stage)
    {
        await using var session = tenant is null ? _harness.Store.LightweightSession() : _harness.Store.LightweightSession(tenant);
        session.Store(new ContentTypeDefinition { Id = Guid.NewGuid(), Name = type, DisplayName = type, Fields = [Text(Stage)] });
        session.Store(new Content { Id = entry, ContentType = type, Status = ContentStatus.Published, Data = new() { [Stage] = stage } });
        await session.SaveChangesAsync(Ct);
    }

    private static WorkflowContext Context(string field, Content subject, string type, Guid entry, Guid? runAs, string? equals = null)
    {
        var parameters = new Dictionary<string, string>
        {
            ["Until"] = "EntryField", ["Field"] = field, ["Target"] = entry.ToString(), ["ContentType"] = type,
        };
        if (equals is not null)
        {
            parameters["Equals"] = equals;
        }

        return new WorkflowContext { Parameters = parameters, Content = subject, TriggerEvent = WorkflowEvents.Published, RunAs = runAs };
    }

    private async Task<Guid> StoreUserAsync(params Guid[] roleIds)
    {
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var id = Guid.NewGuid();
        session.Store(new User { Id = id, Username = $"field-{id:n}", Email = $"field-{id:n}@example.com", RoleIds = [.. roleIds] });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    /// <summary>What saving a wait on this field of the type needs that the user does not hold.</summary>
    private Task<List<string>> MissingAsync(Guid author, string type, string field) => MissingAsync(author, new WorkflowDefinition
    {
        Name = $"pay-{Guid.NewGuid():N}"[..16],
        TriggerContentType = type,
        TriggerEvent = WorkflowEvents.Created,
        Actions = [new WorkflowAction { Type = "Wait", Parameters = FieldWait(field) }],
    });

    private async Task<List<string>> MissingAsync(Guid author, WorkflowDefinition workflow)
    {
        using var scope = fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", author.ToString())], "test"));
        return await WorkflowSaveRights.MissingAsync(
            sp.GetRequiredService<IDocumentSession>(), sp.GetRequiredService<IPermissionResolver>(),
            sp.GetRequiredService<IWorkflowPluginRegistry>(), principal, workflow, Ct,
            sp.GetRequiredService<ISensitivityService>());
    }

    /// <summary>The status and lines a save of a wait on this field answers a saver with, as the route sends them.</summary>
    private Task<(int Status, List<string>? Errors)> SaveAsync(Guid author, string type, string field) => SaveAsync(author, [type], field);

    /// <summary>The same, for a workflow that triggers on each of the types, and a wait for a value when one is given.</summary>
    private Task<(int Status, List<string>? Errors)> SaveAsync(Guid author, string[] types, string field, string? equals = null) =>
        CheckAsync(author, new WorkflowDefinition
        {
            Name = $"pay-{Guid.NewGuid():N}"[..16],
            TriggerContentType = types[0],
            TriggerContentTypes = [.. types],
            TriggerEvent = WorkflowEvents.Created,
            Actions = [new WorkflowAction { Type = "Wait", Parameters = FieldWait(field, equals) }],
        });

    /// <summary>The status and lines the save route answers this workflow with.</summary>
    private async Task<(int Status, List<string>? Errors)> CheckAsync(Guid author, WorkflowDefinition workflow)
    {
        using var scope = fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", author.ToString())], "test"));
        var (_, errors, status) = await WorkflowSave.CheckAsync(
            sp.GetRequiredService<IDocumentSession>(), sp.GetRequiredService<IWorkflowSchemaValidator>(),
            sp.GetRequiredService<IPermissionResolver>(), sp.GetRequiredService<IWorkflowPluginRegistry>(),
            principal, workflow, Ct, sp.GetRequiredService<ISensitivityService>());
        return (status, errors);
    }

    /// <summary>
    /// Saves a workflow with this wait as the route does: checked as the saver, then stored with them recorded as
    /// its saver. It fires on updates, which this class makes by hand, so the daemon starts no run of it.
    /// </summary>
    private async Task<Guid> SavedAsync(Guid author, string type, Dictionary<string, string> wait)
    {
        var workflow = UpdatedWorkflow(type, wait);
        var (status, errors) = await CheckAsync(author, workflow);
        status.Should().Be(200, string.Join(" ", errors ?? []));
        return await StoreAsync(author, workflow);
    }

    /// <summary>
    /// Stores a workflow with this wait and the author recorded as its saver, with no save check, as one saved
    /// before its type was changed would be.
    /// </summary>
    private async Task<Guid> StoredAsync(Guid author, string type, Dictionary<string, string> wait) =>
        await StoreAsync(author, UpdatedWorkflow(type, wait));

    private static WorkflowDefinition UpdatedWorkflow(string type, Dictionary<string, string> wait) => new()
    {
        Id = Guid.NewGuid(),
        Name = $"pay-{Guid.NewGuid():N}"[..16],
        TriggerContentType = type,
        TriggerEvent = WorkflowEvents.Updated,
        Actions = [new WorkflowAction { Type = "Wait", Parameters = new(wait) }],
    };

    private async Task<Guid> StoreAsync(Guid author, WorkflowDefinition workflow)
    {
        await using var session = _harness.Store.LightweightSession();
        ScheduledRunIdentity.Stamp(workflow, new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", author.ToString())], "test")), session);
        workflow.LastSavedBy.Should().Be(author);
        session.Store(workflow);
        await session.SaveChangesAsync(Ct);
        return workflow.Id;
    }

    private static WorkflowDefinition WaitWorkflow(Dictionary<string, string> parameters) => new()
    {
        Name = $"wait-{Guid.NewGuid():N}"[..20],
        TriggerContentType = "ticket",
        TriggerEvent = WorkflowEvents.Created,
        Actions = [new WorkflowAction { Type = "Wait", Parameters = parameters }],
    };

    private async Task<List<string>> ErrorsAsync(WorkflowDefinition workflow)
    {
        using var scope = fixture.Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowSchemaValidator>().ValidateAsync(workflow, Ct);
        return [.. result.Errors.Select(e => $"{e.Field}: {e.Message}")];
    }

    /// <summary>Moves the stored deadline of the run's parked step into the past.</summary>
    private async Task ExpireAsync(Guid runId)
    {
        await using var session = _harness.Store.LightweightSession();
        var run = await session.LoadAsync<WorkflowRun>(runId, Ct);
        var wait = run!.Actions.Single(a => a.Status == AttemptStatus.Parked).Wait!;

        wait.Deadline = DateTimeOffset.UtcNow.AddMinutes(-1);
        run.Recompute();
        session.Update(run);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<bool> AnyDueAsync(Guid runId)
    {
        await using var session = _harness.Store.QuerySession();
        return await session.Query<WorkflowRun>()
            .Where(WorkflowExecutors.DueFor(WorkflowExecutors.BuiltIn, DateTimeOffset.UtcNow))
            .Where(r => r.Id == runId)
            .AnyAsync(Ct);
    }

    private async Task<int> ParkedCountAsync()
    {
        await using var session = _harness.Store.QuerySession();
        return await session.Query<WorkflowRun>().CountAsync(r => r.Status == RunStatus.Parked, Ct);
    }

    private sealed class ProbeModule(string name) : IBarakoModule
    {
        public string Name { get; } = name;
        public string Version => "1.0.0";
        public void ConfigureServices(IServiceCollection services, IConfiguration configuration) { }
    }

    /// <summary>The sensitivity service, recording whom the read rule of a field is asked for.</summary>
    private sealed class RecordingSensitivity(
        IQuerySession session, IConfiguration configuration, TenantContext tenant, IPermissionResolver? permissions = null)
        : SensitivityService(session, configuration, tenant, permissions), ISensitivityService
    {
        public List<string> Asked { get; } = [];

        ValueTask<bool> ISensitivityService.MayReadFieldAsync(
            string contentType, FieldDefinition field, Content? entry, ClaimsPrincipal user, CancellationToken ct)
        {
            Asked.Add(user.FindFirst("UserId")?.Value ?? "");
            return MayReadFieldAsync(contentType, field, entry, user, ct);
        }
    }

    /// <summary>The scope's services, with the sensitivity service given in place of its own.</summary>
    private sealed class SwappedSensitivity(IServiceProvider inner, ISensitivityService sensitivity) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(ISensitivityService) ? sensitivity : inner.GetService(serviceType);
    }

    /// <summary>A wait trigger written the way a module would, that asks to keep a baseline of the length a parameter names.</summary>
    private sealed class BaselineTrigger : IWorkflowWaitTrigger
    {
        public string Kind => "ignored, the registry names it";

        public Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct) =>
            Task.FromResult(WorkflowWaitTarget.Of($"probe-{Guid.NewGuid():N}", "a probe to finish") with
            {
                Baseline = new string('b', int.Parse(context.Parameters["Length"], System.Globalization.CultureInfo.InvariantCulture)),
            });

        public Task<bool> IsMetAsync(WorkflowWait wait, CancellationToken ct) => Task.FromResult(false);
    }
}
