using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Marten.Services;
using Microsoft.AspNetCore.Http;
using NSubstitute;
using Weasel.Storage;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The job check, on its own: no host, no container. A class outside the serial list that queues a
/// job fails with its name and the fix, and a class inside the list never does.
/// </summary>
public class JobRunGuardTests
{
    private const string Command = "Tests.QueuedCommand";
    private const string Outside = "Tests.OutsideTests";
    private const string Inside = "Tests.InsideTests";

    private static JobRunLedger Ledger() => new(
        new Dictionary<string, string> { [Outside] = "Features/OutsideTests.cs", [Inside] = "InsideTests.cs" },
        new HashSet<string> { Inside });

    [Fact]
    public void A_job_queued_by_a_class_outside_the_serial_list_fails_naming_the_class_the_command_and_the_fix()
    {
        var ledger = Ledger();
        ledger.Begin(Outside);

        ledger.Queued(Command, Outside, inRequest: false);
        var failure = ledger.End(Outside);

        failure.Should().NotBeNull();
        failure.Should().Contain(Outside).And.Contain(Command);
        failure.Should().Contain("tried to queue", "the job may be one the class never meant to queue");
        failure.Should().Contain("\"Features/OutsideTests.cs\"", "the file to add is named, not only the class");
        failure.Should().Contain("scripts/test-collections.json");
        failure.Should().Contain("python3 scripts/assign-test-collections.py");
    }

    [Fact]
    public void A_job_queued_by_a_class_in_the_serial_list_passes()
    {
        var ledger = Ledger();
        ledger.Begin(Inside);

        ledger.Queued(Command, Inside, inRequest: false);
        ledger.Queued(Command, null, inRequest: true);

        ledger.End(Inside).Should().BeNull();
    }

    [Fact]
    public void A_job_saved_inside_a_request_is_blamed_on_the_running_class_outside_the_list()
    {
        var ledger = Ledger();
        ledger.Begin(Outside);

        ledger.Queued(Command, testThreadClass: null, inRequest: true);

        ledger.End(Outside).Should().Contain(Outside).And.Contain(Command);
    }

    [Fact]
    public void A_job_saved_inside_a_request_while_a_serial_class_runs_passes()
    {
        var ledger = Ledger();
        ledger.Begin(Inside);

        ledger.Queued(Command, testThreadClass: Outside, inRequest: true);

        ledger.End(Inside).Should().BeNull("the request belongs to the class running on this fixture, not to a class named by a stale context");
    }

    [Fact]
    public void A_job_with_no_test_thread_and_no_request_is_not_blamed_on_the_class_running_now()
    {
        var ledger = Ledger();
        ledger.Begin(Outside);

        ledger.Queued(Command, testThreadClass: null, inRequest: false);

        ledger.End(Outside).Should().BeNull("a worker's follow-up belongs to the job that came before it");
    }

    [Fact]
    public void A_context_left_over_from_another_class_is_not_blamed_on_the_class_running_now()
    {
        var ledger = Ledger();
        ledger.Begin(Outside);

        ledger.Queued(Command, Inside, inRequest: false);

        ledger.End(Outside).Should().BeNull();
    }

    [Fact]
    public void A_job_saved_while_no_test_runs_is_not_blamed()
    {
        var ledger = Ledger();

        ledger.Queued(Command, Outside, inRequest: true);

        ledger.Begin(Outside);
        ledger.End(Outside).Should().BeNull();
    }

    [Fact]
    public void A_class_the_lists_do_not_know_is_not_blamed()
    {
        var ledger = Ledger();
        ledger.Begin("Tests.UnitTests");

        ledger.Queued(Command, "Tests.UnitTests", inRequest: true);

        ledger.End("Tests.UnitTests").Should().BeNull();
    }

    [Fact]
    public void The_failure_is_reported_once_and_the_next_test_starts_clean()
    {
        var ledger = Ledger();
        ledger.Begin(Outside);
        ledger.Queued(Command, Outside, inRequest: false);
        ledger.End(Outside).Should().NotBeNull();

        ledger.Begin(Outside);

        ledger.End(Outside).Should().BeNull();
    }

    [Fact]
    public void Two_fixtures_blame_only_the_class_running_on_their_own_host()
    {
        var first = Ledger();
        var second = Ledger();
        first.Begin(Outside);
        second.Begin(Inside);

        // A request on the second fixture's host, while the first fixture runs a class that needs the list.
        second.Queued(Command, testThreadClass: null, inRequest: true);
        first.Queued(Command, testThreadClass: null, inRequest: false);

        first.End(Outside).Should().BeNull("the first fixture's class saved nothing");
        second.End(Inside).Should().BeNull("the second fixture's class is serial");

        first.Begin(Outside);
        first.Queued(Command, testThreadClass: null, inRequest: true);
        second.Begin(Inside);

        first.End(Outside).Should().Contain(Outside);
        second.End(Inside).Should().BeNull("a job saved on the first fixture's host is not the second fixture's");
    }

    [Fact]
    public void Every_integration_class_but_the_serial_ones_fails_on_the_generated_lists()
    {
        var serial = IntegrationClassLists.Serial;
        var outside = IntegrationClassLists.Files.Keys.Where(c => !serial.Contains(c)).ToList();
        serial.Should().NotBeEmpty();
        outside.Should().NotBeEmpty();
        serial.Should().BeSubsetOf(IntegrationClassLists.Files.Keys, "the serial list can only name integration classes");

        foreach (var testClass in IntegrationClassLists.Files.Keys)
        {
            var ledger = new JobRunLedger(IntegrationClassLists.Files, serial);
            ledger.Begin(testClass);
            ledger.Queued(Command, testClass, inRequest: false);

            var failure = ledger.End(testClass);

            if (serial.Contains(testClass))
            {
                failure.Should().BeNull(testClass);
            }
            else
            {
                failure.Should().Contain(testClass).And.Contain(IntegrationClassLists.Files[testClass]);
            }
        }
    }

    [Fact]
    public void The_generated_lists_name_exactly_the_classes_that_carry_an_integration_collection()
    {
        var carried = typeof(JobRunGuardTests).Assembly.GetTypes()
            .Where(t => t.GetCustomAttributes(typeof(CollectionAttribute), inherit: false)
                .Cast<CollectionAttribute>()
                .Any(a => a.Name is { } name && (name == "IntegrationSerial" || System.Text.RegularExpressions.Regex.IsMatch(name, @"^Integration\d+$"))))
            .Select(t => t.FullName!)
            .ToList();

        IntegrationClassLists.Files.Keys.Should().BeEquivalentTo(
            carried, "run: python3 scripts/assign-test-collections.py, then commit what it writes");
    }

    [Fact]
    public async Task The_listener_hands_a_new_job_of_a_queue_command_to_the_ledger()
    {
        var ledger = Ledger();
        ledger.Begin(Outside);

        await Listener(ledger).BeforeSaveChangesAsync(Session(Job()), TestContext.Current.CancellationToken);

        ledger.End(Outside).Should().Contain(Outside).And.Contain(Command);
    }

    [Theory]
    [InlineData(JobState.Running, 0, false, false)]
    [InlineData(JobState.Pending, 1, false, false)]
    [InlineData(JobState.Completed, 0, true, false)]
    [InlineData(JobState.DeadLettered, 0, false, false)]
    [InlineData(JobState.Pending, 0, true, false)]
    [InlineData(JobState.Pending, 0, false, true)]
    public async Task The_listener_counts_only_a_job_no_worker_has_touched(JobState state, int attempts, bool complete, bool counted)
    {
        var ledger = Ledger();
        ledger.Begin(Outside);
        var job = Job();
        job.State = state;
        job.AttemptCount = attempts;
        job.IsComplete = complete;

        await Listener(ledger).BeforeSaveChangesAsync(Session(job), TestContext.Current.CancellationToken);

        (ledger.End(Outside) is not null).Should().Be(counted);
    }

    [Fact]
    public async Task The_listener_ignores_a_row_under_a_command_no_queue_handles()
    {
        var ledger = Ledger();
        ledger.Begin(Outside);
        var job = Job();
        job.CommandType = "made-up-queue";

        await Listener(ledger).BeforeSaveChangesAsync(Session(job), TestContext.Current.CancellationToken);

        ledger.End(Outside).Should().BeNull("a seeded row no worker will claim is not a job queued from a test");
    }

    [Fact]
    public async Task The_listener_ignores_a_document_that_is_not_a_job()
    {
        var ledger = Ledger();
        ledger.Begin(Outside);
        var other = Substitute.For<IDocumentStorageOperation>();
        other.Document.Returns("not a job");
        var changes = Substitute.For<IUnitOfWork>();
        changes.OperationsFor<JobRecord>().Returns([other]);
        var session = Substitute.For<IDocumentSession>();
        session.PendingChanges.Returns(changes);

        await Listener(ledger).BeforeSaveChangesAsync(session, TestContext.Current.CancellationToken);

        ledger.End(Outside).Should().BeNull();
    }

    [Fact]
    public async Task The_default_request_check_sees_a_request_on_the_current_flow_and_none_without_one()
    {
        var ledger = Ledger();
        var accessor = new HttpContextAccessor();
        var listener = new JobRunGuardListener(ledger, isJobCommand: _ => true, testThreadClass: () => null);

        try
        {
            ledger.Begin(Outside);
            await listener.BeforeSaveChangesAsync(Session(Job()), TestContext.Current.CancellationToken);
            ledger.End(Outside).Should().BeNull("no request and no test thread names no class");

            accessor.HttpContext = new DefaultHttpContext();
            ledger.Begin(Outside);
            await listener.BeforeSaveChangesAsync(Session(Job()), TestContext.Current.CancellationToken);
            ledger.End(Outside).Should().Contain(Outside, "the accessor holds the request for the whole async flow");
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    [Fact]
    public void A_command_type_no_host_has_registered_is_not_a_queue_command()
    {
        FastEndpointsResolver.IsJobCommand("made-up-queue").Should().BeFalse();
    }

    private static JobRunGuardListener Listener(JobRunLedger ledger) => new(
        ledger,
        isJobCommand: command => command == Command,
        testThreadClass: () => Outside,
        inRequest: () => false);

    private static JobRecord Job() => new()
    {
        TrackingID = Guid.NewGuid(),
        CommandType = Command,
        QueueID = "queue",
        State = JobState.Pending,
    };

    private static IDocumentSession Session(params JobRecord[] pending)
    {
        var operations = pending.Select(job =>
        {
            var operation = Substitute.For<IDocumentStorageOperation>();
            operation.Document.Returns(job);
            return (IStorageOperation)operation;
        }).ToArray();
        var changes = Substitute.For<IUnitOfWork>();
        changes.OperationsFor<JobRecord>().Returns(operations);
        var session = Substitute.For<IDocumentSession>();
        session.PendingChanges.Returns(changes);
        return session;
    }
}
