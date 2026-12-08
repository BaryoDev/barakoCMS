using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Marten.Services;
using NSubstitute;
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
        ledger.Enter(Outside);

        ledger.Queued(Command, Outside, inRequest: false);
        var failure = ledger.Leave(Outside);

        failure.Should().NotBeNull();
        failure.Should().Contain(Outside).And.Contain(Command);
        failure.Should().Contain("\"Features/OutsideTests.cs\"", "the file to add is named, not only the class");
        failure.Should().Contain("scripts/test-collections.json");
        failure.Should().Contain("python3 scripts/assign-test-collections.py");
    }

    [Fact]
    public void A_job_queued_by_a_class_in_the_serial_list_passes()
    {
        var ledger = Ledger();
        ledger.Enter(Inside);

        ledger.Queued(Command, Inside, inRequest: false);
        ledger.Queued(Command, null, inRequest: true);

        ledger.Leave(Inside).Should().BeNull();
    }

    [Fact]
    public void A_job_stored_inside_a_request_is_blamed_on_the_running_class_outside_the_list()
    {
        var ledger = Ledger();
        ledger.Enter(Outside);

        ledger.Queued(Command, testClass: null, inRequest: true);

        ledger.Leave(Outside).Should().Contain(Outside).And.Contain(Command);
    }

    [Fact]
    public void A_job_stored_inside_a_request_while_only_a_serial_class_runs_passes()
    {
        var ledger = Ledger();
        ledger.Enter(Inside);

        ledger.Queued(Command, testClass: null, inRequest: true);

        ledger.Leave(Inside).Should().BeNull();
    }

    [Fact]
    public void A_job_with_no_running_class_and_no_request_is_not_blamed_on_the_class_running_now()
    {
        var ledger = Ledger();
        ledger.Enter(Outside);

        ledger.Queued(Command, testClass: null, inRequest: false);

        ledger.Leave(Outside).Should().BeNull("a worker's follow-up belongs to the job that came before it");
    }

    [Fact]
    public void A_context_left_over_from_a_class_that_has_finished_is_not_blamed()
    {
        var ledger = Ledger();

        ledger.Queued(Command, Outside, inRequest: false);

        ledger.Enter(Outside);
        ledger.Leave(Outside).Should().BeNull();
    }

    [Fact]
    public void A_class_the_lists_do_not_know_is_not_blamed()
    {
        var ledger = Ledger();
        ledger.Enter("Tests.UnitTests");

        ledger.Queued(Command, "Tests.UnitTests", inRequest: true);

        ledger.Leave("Tests.UnitTests").Should().BeNull();
    }

    [Fact]
    public void The_failure_is_reported_once_and_the_next_test_starts_clean()
    {
        var ledger = Ledger();
        ledger.Enter(Outside);
        ledger.Queued(Command, Outside, inRequest: false);
        ledger.Leave(Outside).Should().NotBeNull();

        ledger.Enter(Outside);

        ledger.Leave(Outside).Should().BeNull();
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
            ledger.Enter(testClass);
            ledger.Queued(Command, testClass, inRequest: false);

            var failure = ledger.Leave(testClass);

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
    public async Task The_listener_hands_a_new_job_of_a_queue_command_to_the_ledger()
    {
        var ledger = Ledger();
        ledger.Enter(Outside);

        await Listener(ledger).BeforeSaveChangesAsync(Session(Job()), TestContext.Current.CancellationToken);

        ledger.Leave(Outside).Should().Contain(Outside).And.Contain(Command);
    }

    [Theory]
    [InlineData(JobState.Running, 0, false)]
    [InlineData(JobState.Pending, 1, false)]
    [InlineData(JobState.Completed, 0, false)]
    [InlineData(JobState.DeadLettered, 0, false)]
    [InlineData(JobState.Pending, 0, true)]
    public async Task The_listener_counts_only_a_job_no_worker_has_touched(JobState state, int attempts, bool counted)
    {
        var ledger = Ledger();
        ledger.Enter(Outside);
        var job = Job();
        job.State = state;
        job.AttemptCount = attempts;
        job.IsComplete = state is JobState.Completed;

        await Listener(ledger).BeforeSaveChangesAsync(Session(job), TestContext.Current.CancellationToken);

        (ledger.Leave(Outside) is not null).Should().Be(counted);
    }

    [Fact]
    public async Task The_listener_ignores_a_row_under_a_command_no_queue_handles()
    {
        var ledger = Ledger();
        ledger.Enter(Outside);
        var job = Job();
        job.CommandType = "made-up-queue";

        await Listener(ledger).BeforeSaveChangesAsync(Session(job), TestContext.Current.CancellationToken);

        ledger.Leave(Outside).Should().BeNull("a seeded row no worker will claim is not a job queued from a test");
    }

    [Fact]
    public void A_command_type_no_host_has_registered_is_not_a_queue_command()
    {
        FastEndpointsResolver.IsJobCommand("made-up-queue").Should().BeFalse();
    }

    private static JobRunGuardListener Listener(JobRunLedger ledger) => new(
        ledger,
        isJobCommand: command => command == Command,
        runningClass: () => Outside,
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
        var changes = Substitute.For<IUnitOfWork>();
        changes.AllChangedFor<JobRecord>().Returns(pending);
        var session = Substitute.For<IDocumentSession>();
        session.PendingChanges.Returns(changes);
        return session;
    }
}
