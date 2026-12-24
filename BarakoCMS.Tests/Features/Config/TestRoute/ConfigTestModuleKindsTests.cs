using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.Test;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Models;
using barakoCMS.Modules;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// What core does with the answer of a kind a module added, and with one that fails: a fixed sentence for an exception, a
/// kind that does not end or answer, a bound on what it returns, and every text cleaned. No host: the kinds are judged
/// directly, the way the runner calls them.
/// </summary>
public class ConfigTestModuleKindsTests
{
    private static readonly TimeSpan Time = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ConfigTestJudgement Nothing() => new([], [], new Dictionary<string, ConfigTestEntryState>());

    private static TestCaseExpect Expect(string key) => new() { Extra = new() { [key] = JsonSerializer.SerializeToElement(new { }) } };

    private sealed class Adds(string name, Action<IModuleConfigTests> add) : IBarakoModule
    {
        public string Name { get; } = name;

        public void ConfigureConfigTests(IModuleConfigTests tests) => add(tests);
    }

    private static ConfigTestKinds With(string key, IConfigTestExpectation kind)
    {
        var module = new Adds(key[..key.IndexOf('.')], t => t.AddExpectation(key, kind));
        var registry = new ModuleConfigTestRegistry();
        module.ConfigureConfigTests(registry.For(module));
        return registry.Kinds;
    }

    private sealed class Answers(Func<CancellationToken, Task<IReadOnlyList<ConfigTestDifference>>> judge) : IConfigTestExpectation
    {
        public IReadOnlyList<string> Validate(JsonElement value) => [];

        public Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct) => judge(ct);
    }

    private static Task<List<CaseFailure>> Judge(IConfigTestExpectation kind, TimeSpan? timeout = null, CancellationToken? ct = null) =>
        ConfigTestModuleKinds.JudgeAsync(With("Kit.kind", kind), Expect("Kit.kind"), Nothing(), new CaseBudget(timeout ?? Time), NullLogger.Instance, ct ?? Ct);

    [Fact]
    public async Task A_key_no_module_provides_fails_the_case_with_a_sentence_that_says_so()
    {
        var failures = await ConfigTestModuleKinds.JudgeAsync(new ConfigTestKinds(), Expect("Kit.kind"), Nothing(), new CaseBudget(Time), NullLogger.Instance, Ct);

        var failure = failures.Should().ContainSingle().Subject;
        (failure.Expect, failure.Actual).Should().Be(("Kit.kind", ConfigTestModuleKinds.NoModule));
    }

    [Fact]
    public async Task A_kind_that_throws_fails_the_case_with_a_fixed_sentence_and_none_of_its_text()
    {
        var failures = await Judge(new Answers(_ => throw new InvalidOperationException(ConfigKindsModule.Secret)));

        var failure = failures.Should().ContainSingle().Subject;
        failure.Actual.Should().Be(ConfigTestModuleKinds.Threw);
        $"{failure.Expect} {failure.Expected} {failure.Actual}".Should().NotContain(ConfigKindsModule.Secret);
    }

    [Fact]
    public async Task A_kind_that_answers_nothing_fails_the_case_and_one_that_answers_no_difference_passes()
    {
        var nothing = await Judge(new Answers(_ => Task.FromResult<IReadOnlyList<ConfigTestDifference>>(null!)));
        var none = await Judge(new Answers(_ => Task.FromResult<IReadOnlyList<ConfigTestDifference>>([])));

        nothing.Should().ContainSingle().Which.Actual.Should().Be(ConfigTestModuleKinds.NoAnswer);
        none.Should().BeEmpty();
    }

    [Fact]
    public async Task A_kind_that_does_not_end_in_time_fails_the_case_even_when_it_ignores_its_token()
    {
        var stuck = new TaskCompletionSource<IReadOnlyList<ConfigTestDifference>>();

        var failures = await Judge(new Answers(_ => stuck.Task), TimeSpan.FromMilliseconds(100)).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        failures.Should().ContainSingle().Which.Actual.Should().Be(ConfigTestModuleKinds.TimedOut);
    }

    [Fact]
    public async Task A_kind_that_blocks_its_thread_before_its_first_await_is_cut_at_the_time_it_has()
    {
        using var release = new ManualResetEventSlim(false);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var failures = await Judge(new Answers(_ =>
            {
                release.Wait(TimeSpan.FromSeconds(10));
                return Task.FromResult<IReadOnlyList<ConfigTestDifference>>([]);
            }), TimeSpan.FromMilliseconds(200)).WaitAsync(TimeSpan.FromSeconds(20), Ct);

            failures.Should().ContainSingle().Which.Actual.Should().Be(ConfigTestModuleKinds.TimedOut);
            System.Diagnostics.Stopwatch.GetElapsedTime(started).Should().BeLessThan(TimeSpan.FromSeconds(15), "core did not wait for the thread");
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task A_run_that_is_stopped_while_a_kind_blocks_its_thread_ends_the_wait_at_once()
    {
        using var release = new ManualResetEventSlim(false);
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        try
        {
            var waiting = Judge(new Answers(_ =>
            {
                release.Wait(TimeSpan.FromSeconds(10));
                return Task.FromResult<IReadOnlyList<ConfigTestDifference>>([]);
            }), ct: stopped.Token);
            await stopped.CancelAsync();

            Func<Task> wait = () => waiting.WaitAsync(TimeSpan.FromSeconds(20), Ct);
            await wait.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task A_timeout_the_kind_raises_itself_is_an_error_of_the_kind_and_not_the_time_of_the_case()
    {
        var failures = await Judge(new Answers(_ => throw new TimeoutException(ConfigKindsModule.Secret)));

        var failure = failures.Should().ContainSingle().Subject;
        failure.Actual.Should().Be(ConfigTestModuleKinds.Threw);
        failure.Actual.Should().NotBe(ConfigTestModuleKinds.TimedOut);
    }

    private const int Three = 3;

    /// <summary>Three kinds that each wait until they are cut off, and a case that names all of them.</summary>
    private static (ConfigTestKinds Kinds, TestCaseExpect Expect) ThreeThatWait(Action onCall)
    {
        var registry = new ModuleConfigTestRegistry();
        var module = new Adds("Kit", t =>
        {
            for (var i = 0; i < Three; i++)
            {
                t.AddExpectation($"Kit.k{i}", new Answers(async token =>
                {
                    onCall();
                    await Task.Delay(Timeout.Infinite, token);
                    return [];
                }));
            }
        });
        module.ConfigureConfigTests(registry.For(module));
        var expect = new TestCaseExpect { Extra = Enumerable.Range(0, Three).ToDictionary(i => $"Kit.k{i}", _ => JsonSerializer.SerializeToElement(new { })) };
        return (registry.Kinds, expect);
    }

    /// <summary>A clock that does not move, so a budget on it is used up only by a call that was cut off.</summary>
    private sealed class StoppedClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    [Fact]
    public async Task The_calls_of_one_case_share_the_one_time_a_case_has()
    {
        var judged = 0;
        var (kinds, expect) = ThreeThatWait(() => Interlocked.Increment(ref judged));

        var failures = await ConfigTestModuleKinds.JudgeAsync(kinds, expect, Nothing(), new CaseBudget(TimeSpan.FromMilliseconds(600)), NullLogger.Instance, Ct);

        // The first kind waits until it is cut off, which uses the time up, so the other two are not started. Each with its
        // own 600 ms would start all three and time all three out. A busy thread pool can start the first after its cut-off.
        failures.Should().HaveCount(Three);
        failures.Count(f => f.Actual == ConfigTestModuleKinds.TimedOut).Should().Be(1);
        failures.Count(f => f.Actual == ConfigTestModuleKinds.NotStarted).Should().Be(2);
        SpinWait.SpinUntil(() => Volatile.Read(ref judged) > 0, TimeSpan.FromSeconds(10)).Should().BeTrue();
        judged.Should().Be(1);
    }

    [Fact]
    public async Task A_call_cut_off_at_the_limit_uses_the_time_up_though_the_clock_has_not_reached_it()
    {
        var total = TimeSpan.FromMilliseconds(100);
        var budget = new CaseBudget(total, clock: new StoppedClock());
        var (kinds, expect) = ThreeThatWait(() => { });

        var failures = await ConfigTestModuleKinds.JudgeAsync(kinds, expect, Nothing(), budget, NullLogger.Instance, Ct);

        failures.Select(f => f.Actual).Should().Equal(ConfigTestModuleKinds.TimedOut, ConfigTestModuleKinds.NotStarted, ConfigTestModuleKinds.NotStarted);
        budget.Remaining.Should().Be(TimeSpan.Zero);

        budget.Restart();

        budget.Remaining.Should().Be(total);
    }

    [Fact]
    public async Task A_kind_that_ends_its_own_wait_leaves_the_time_of_the_case()
    {
        var budget = new CaseBudget(Time, clock: new StoppedClock());

        var failures = await JudgeWith(new Answers(_ => throw new OperationCanceledException()), budget);

        failures.Should().ContainSingle().Which.Actual.Should().Be(ConfigTestModuleKinds.Threw);
        budget.Remaining.Should().Be(Time);
    }

    [Fact]
    public async Task A_run_that_is_stopped_during_a_call_leaves_the_time_of_the_case()
    {
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var budget = new CaseBudget(Time, clock: new StoppedClock());
        var (kinds, expect) = ThreeThatWait(stopped.Cancel);

        var judge = () => ConfigTestModuleKinds.JudgeAsync(kinds, expect, Nothing(), budget, NullLogger.Instance, stopped.Token);

        await judge.Should().ThrowAsync<OperationCanceledException>();
        budget.Remaining.Should().Be(Time);
    }

    [Fact]
    public void A_credential_that_holds_a_semicolon_in_quotes_is_masked_to_the_end_when_the_text_was_cut_inside_the_quotes()
    {
        // The quote is closed only past what is read, so read as far as it goes it is open, and what follows the first ';' is part of it.
        var text = "session=\"a;hunter2;" + string.Concat(Enumerable.Repeat("b ", ConfigTestText.HeadLimit(300))) + "\"";

        var cleaned = ConfigTestText.Clean(text, 300)!;

        cleaned.Should().NotContain("hunter2");
        cleaned.Should().EndWith("...");
    }

    [Fact]
    public void A_credential_in_quotes_is_masked_when_the_text_was_cut_directly_after_a_backslash()
    {
        const string start = "session=\"a;hunter2;";
        var limit = ConfigTestText.HeadLimit(300);
        var text = start + string.Concat(Enumerable.Repeat("b ", limit))[..(limit - start.Length - 1)] + "\\ " + new string('c', 3000) + "\"";

        var cleaned = ConfigTestText.Clean(text, 300)!;

        text[limit - 1].Should().Be('\\', "the cut is directly after the backslash");
        cleaned.Should().NotContain("hunter2");
        cleaned.Should().EndWith("...");
    }

    [Fact]
    public void A_url_with_a_password_that_is_cut_in_half_where_the_text_was_cut_is_not_shown_after_a_long_token_shrank_the_text()
    {
        // Twelve tokens of 640 characters are masked to ten each, so the text left is short and the cut is inside what is returned.
        const string partial = "https://alice:hu";
        var limit = ConfigTestText.HeadLimit(300);
        var lead = string.Join(' ', Enumerable.Range(0, 11).Select(_ => Token(640)));
        var last = Token(limit - partial.Length - 1 - lead.Length - 1);
        var text = lead + " " + last + " https://alice:hunter2pass@host/x" + new string('z', 4000);

        var cleaned = ConfigTestText.Clean(text, 300)!;

        text.IndexOf("https://alice", StringComparison.Ordinal).Should().Be(limit - partial.Length, "the cut is inside the password");
        cleaned.Should().NotContain("alice").And.NotContain("hunter2").And.NotContain("https");
        cleaned.Should().EndWith("...");
    }

    [Fact]
    public void A_token_longer_than_what_is_read_is_left_out_whole_and_not_shown_in_part()
    {
        var jwt = "eyJhbGciOiJIUzI1NiJ9." + new string('p', 9000) + ".sig123456";
        var text = jwt + " " + new string('x', 40000);

        var cleaned = ConfigTestText.Clean(text, 300)!;

        cleaned.Should().NotContain("eyJ").And.NotContain("ppp");
        cleaned.Should().EndWith("...");
    }

    [Fact]
    public void A_url_with_a_password_longer_than_what_is_read_is_left_out_whole_and_not_shown_in_part()
    {
        var text = "http://ana:" + new string('q', 9000) + "@host/path " + new string('x', 40000);

        var cleaned = ConfigTestText.Clean(text, 300)!;

        cleaned.Should().NotContain("ana").And.NotContain("qqq");
        cleaned.Should().EndWith("...");
    }

    private static Task<List<CaseFailure>> JudgeWith(IConfigTestExpectation kind, CaseBudget budget) =>
        ConfigTestModuleKinds.JudgeAsync(With("Kit.kind", kind), Expect("Kit.kind"), Nothing(), budget, NullLogger.Instance, Ct);

    [Fact]
    public async Task A_kind_is_not_started_when_none_of_the_time_of_the_case_is_left()
    {
        var started = 0;
        var kind = new Answers(_ =>
        {
            Interlocked.Increment(ref started);
            return Task.FromResult<IReadOnlyList<ConfigTestDifference>>([]);
        });

        var failures = await JudgeWith(kind, new CaseBudget(TimeSpan.Zero));

        started.Should().Be(0);
        failures.Should().ContainSingle().Which.Actual.Should().Be(ConfigTestModuleKinds.NotStarted);
    }

    [Fact]
    public async Task The_time_of_a_case_starts_again_when_it_is_told_to()
    {
        var budget = new CaseBudget(TimeSpan.FromMilliseconds(50));
        await Task.Delay(120, Ct);
        budget.Remaining.Should().Be(TimeSpan.Zero);

        budget.Restart();

        budget.Remaining.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_tenant_with_four_calls_still_going_that_core_stopped_waiting_for_gets_no_fifth_and_another_tenant_does()
    {
        var strays = new ConfigTestStrays();
        var started = 0;
        var gate = new TaskCompletionSource<IReadOnlyList<ConfigTestDifference>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var kind = new Answers(_ =>
        {
            Interlocked.Increment(ref started);
            return gate.Task;
        });
        try
        {
            for (var i = 0; i < ConfigTestStrays.PerTenant; i++)
            {
                (await JudgeWith(kind, new CaseBudget(TimeSpan.FromMilliseconds(100), strays, "t"))).Should().ContainSingle()
                    .Which.Actual.Should().Be(ConfigTestModuleKinds.TimedOut);
            }

            var fifth = await JudgeWith(kind, new CaseBudget(TimeSpan.FromMilliseconds(100), strays, "t"));
            var other = await JudgeWith(kind, new CaseBudget(TimeSpan.FromMilliseconds(100), strays, "u"));

            strays.Count("t").Should().Be(ConfigTestStrays.PerTenant);
            fifth.Should().ContainSingle().Which.Actual.Should().Be(ConfigTestModuleKinds.Busy);
            started.Should().Be(ConfigTestStrays.PerTenant + 1, "four for the tenant, none for its fifth, and one for the other tenant");
            other.Should().ContainSingle().Which.Actual.Should().Be(ConfigTestModuleKinds.TimedOut);
        }
        finally
        {
            gate.TrySetResult([]);
        }

        SpinWait.SpinUntil(() => strays.Count() == 0, TimeSpan.FromSeconds(10)).Should().BeTrue("a call that ended is counted off");
        (await JudgeWith(kind, new CaseBudget(TimeSpan.FromSeconds(5), strays, "t"))).Should().BeEmpty("the tenant may start calls again");
    }

    [Fact]
    public async Task A_host_with_sixteen_calls_still_going_starts_no_more_whatever_the_tenant()
    {
        var strays = new ConfigTestStrays();
        var gate = new TaskCompletionSource<IReadOnlyList<ConfigTestDifference>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var kind = new Answers(_ =>
        {
            Interlocked.Increment(ref started);
            return gate.Task;
        });
        try
        {
            for (var tenant = 0; tenant < ConfigTestStrays.PerHost / ConfigTestStrays.PerTenant; tenant++)
            {
                for (var i = 0; i < ConfigTestStrays.PerTenant; i++)
                {
                    await JudgeWith(kind, new CaseBudget(TimeSpan.FromMilliseconds(50), strays, $"t{tenant}"));
                }
            }

            var more = await JudgeWith(kind, new CaseBudget(TimeSpan.FromMilliseconds(50), strays, "another"));

            strays.Count().Should().Be(ConfigTestStrays.PerHost);
            more.Should().ContainSingle().Which.Actual.Should().Be(ConfigTestModuleKinds.Busy);
            started.Should().Be(ConfigTestStrays.PerHost);
        }
        finally
        {
            gate.TrySetResult([]);
        }
    }

    [Fact]
    public void Text_that_is_cut_is_masked_where_it_is_cut_too()
    {
        var text = new string('a', 1990) + "password=hunter2supersecret" + new string('b', 5_000_000);

        var cleaned = ConfigTestText.Clean(text, 2000)!;

        cleaned.Should().NotContain("hunter2").And.NotContain("supersecret");
        cleaned.Length.Should().BeLessThan(2100);
    }

    [Fact]
    public void Text_that_is_not_cut_is_masked_and_kept_whole_up_to_what_is_returned()
    {
        var cleaned = ConfigTestText.Clean("failed: password=hunter2 and then more", 300)!;

        cleaned.Should().Be("failed: password=[redacted]");
    }

    private static string Token(int length) =>
        "eyJhbGciOiJIUzI1NiJ9." + new string('p', length - "eyJhbGciOiJIUzI1NiJ9.".Length - 11) + "." + new string('s', 10);

    [Fact]
    public async Task A_difference_that_is_null_is_left_out_and_the_others_are_kept()
    {
        var failures = await Judge(new Answers(_ => Task.FromResult<IReadOnlyList<ConfigTestDifference>>([null!, new ConfigTestDifference("a", "b")])));

        failures.Should().ContainSingle().Which.Should().Be(new CaseFailure("Kit.kind", "a", "b"));
    }

    [Fact]
    public async Task Only_the_first_ten_keys_of_a_case_are_judged_in_the_order_of_their_names()
    {
        var judged = new List<string>();
        var registry = new ModuleConfigTestRegistry();
        var module = new Adds("Kit", t =>
        {
            for (var i = 0; i < 12; i++)
            {
                var key = $"Kit.k{i:00}";
                t.AddExpectation(key, new Answers(_ =>
                {
                    lock (judged)
                    {
                        judged.Add(key);
                    }

                    return Task.FromResult<IReadOnlyList<ConfigTestDifference>>([]);
                }));
            }
        });
        module.ConfigureConfigTests(registry.For(module));
        var expect = new TestCaseExpect { Extra = Enumerable.Range(0, 12).ToDictionary(i => $"Kit.k{i:00}", _ => JsonSerializer.SerializeToElement(new { })) };

        await ConfigTestModuleKinds.JudgeAsync(registry.Kinds, expect, Nothing(), new CaseBudget(Time), NullLogger.Instance, Ct);

        judged.Should().Equal(Enumerable.Range(0, ConfigTestModuleKinds.MaxKeysPerCase).Select(i => $"Kit.k{i:00}"));
    }

    [Fact]
    public async Task A_run_that_was_stopped_is_not_reported_as_a_fault_of_the_kind()
    {
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = Judge(new Answers(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return [];
        }), ct: stopped.Token);

        await stopped.CancelAsync();

        Func<Task> wait = () => waiting;
        await wait.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task The_differences_of_a_kind_are_cut_to_ten_and_each_text_is_cut_and_masked_and_named_by_its_path()
    {
        var kind = new Answers(_ => Task.FromResult<IReadOnlyList<ConfigTestDifference>>(
            [.. Enumerable.Range(0, 30).Select(i => new ConfigTestDifference(new string('e', 1000), "password=hunter2 " + new string('a', 1000), $"[{i}]"))]));

        var failures = await Judge(kind);

        failures.Should().HaveCount(ConfigTestModuleKinds.MaxDifferences);
        failures.Select(f => f.Expect).Should().Equal(Enumerable.Range(0, ConfigTestModuleKinds.MaxDifferences).Select(i => $"Kit.kind[{i}]"));
        failures.Should().OnlyContain(f => f.Expected!.Length < 400 && f.Actual!.Length < 400);
        failures.Should().NotContain(f => f.Actual!.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    public void What_a_kind_is_handed_is_cleaned_of_credentials_and_keeps_the_runs_and_entries()
    {
        var item = new CapturedOutbound("Kit.item", "cfgtest_x", new Dictionary<string, string?> { ["note"] = "password=hunter2", ["plain"] = "fine" });
        var run = new WorkflowRun
        {
            WorkflowName = "w",
            Status = RunStatus.Failed,
            Actions =
            [
                new WorkflowActionAttempt { Ordinal = 1, ActionType = "Email", Status = AttemptStatus.Failed, Error = "token=abc123 refused" },
                new WorkflowActionAttempt { Ordinal = 0, ActionType = "SMS", Status = AttemptStatus.Succeeded },
            ],
        };

        var judgement = ConfigTestModuleKinds.Judgement(
            [item], [], [run], new Dictionary<string, EntryOutcome> { ["a"] = new("Open", "Draft") });

        var seen = judgement.Captured.Should().ContainSingle().Subject;
        seen.Fields["note"].Should().Contain("[redacted]").And.NotContain("hunter2");
        seen.Fields["plain"].Should().Be("fine");
        var summary = judgement.Runs.Should().ContainSingle().Subject;
        (summary.Workflow, summary.Status).Should().Be(("w", "Failed"));
        summary.Steps.Select(s => s.Type).Should().Equal("SMS", "Email");
        summary.Steps[1].Error.Should().NotContain("abc123");
        judgement.Entries["a"].Should().Be(new ConfigTestEntryState("Open", "Draft"));
    }
}
