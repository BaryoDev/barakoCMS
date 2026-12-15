using System.Text.Json;
using barakoCMS.Features.Config.Test;
using barakoCMS.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>What the kinds of <see cref="ConfigKindsModule"/> did, so a test can say what a kind was and was not able to do.</summary>
internal sealed class KindProbe
{
    private int _raised;
    private int _judged;

    /// <summary>Times an event of the module was raised.</summary>
    public int Raised => Volatile.Read(ref _raised);

    /// <summary>Times an expectation of the module judged a case.</summary>
    public int Judged => Volatile.Read(ref _judged);

    /// <summary>What the context answered when the event asked to record an item of a kind core owns, and one of its own.</summary>
    public (bool Core, bool Own)? Recorded { get; set; }

    /// <summary>What the greedy event saw when it pushed on each bound the context holds.</summary>
    public GreedyResult? Greedy { get; set; }

    /// <summary>The note of the ping item as the judgement handed it to an expectation.</summary>
    public string? SeenNote { get; set; }

    /// <summary>What the late event met when it saved and recorded after core had stopped waiting for it.</summary>
    public Exception? LateError { get; set; }

    /// <summary>Whether <c>Record</c> answered true to the late event, after core had stopped waiting for it.</summary>
    public bool? LateRecorded { get; set; }

    /// <summary>Ends when the late event has made its calls.</summary>
    public TaskCompletionSource LateDone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Lets the event that blocks its thread go, so a test does not leave the thread behind.</summary>
    public ManualResetEventSlim Release { get; } = new(false);

    /// <summary>The answers to a record with a kind too long, too many fields, a field name too long, and a good one.</summary>
    public (bool LongKind, bool ManyFields, bool LongName, bool Good)? Limits { get; set; }

    /// <summary>How many of five saves made at once came to an entry, or the type of the exception that stopped them.</summary>
    public string? Parallel { get; set; }

    /// <summary>What the context of a module whose name has a dot in it answered to a record under the shorter module's prefix, and its own.</summary>
    public (bool Shorter, bool Own)? SubRecorded { get; set; }

    public void WasRaised() => Interlocked.Increment(ref _raised);

    public void WasJudged() => Interlocked.Increment(ref _judged);
}

/// <summary>What <c>Kinds.greedy</c> found: how each limit of the context answered.</summary>
/// <param name="Saved">Entries saved before the case's limit refused one.</param>
/// <param name="SecondSave">The refusal for a name the case already uses.</param>
/// <param name="BadName">The refusal for a name that is not a ref.</param>
/// <param name="Big">The refusal for values of more than 64 KiB.</param>
/// <param name="Lookup">Whether <c>EntryId</c> found the entry just saved.</param>
/// <param name="BlankTrigger">Whether queueing with a blank trigger threw.</param>
/// <param name="Queued">Queueings that went through before the limit threw.</param>
internal sealed record GreedyResult(int Saved, string? SecondSave, string? BadName, string? Big, bool Lookup, bool BlankTrigger, int Queued);

/// <summary>
/// A module that adds one of each kind a test case can use. <c>Kinds.ping</c> records an item and, when it is told to,
/// saves an entry and queues its workflows. <c>Kinds.pinged</c> counts the items it recorded. Two more of each throw or
/// stall, so what core does with a kind that fails is seen.
/// </summary>
internal sealed class ConfigKindsModule(KindProbe probe) : IBarakoModule
{
    public const string Ping = "Kinds.ping";
    public const string Boom = "Kinds.boom";
    public const string Stall = "Kinds.stall";
    public const string Pinged = "Kinds.pinged";
    public const string Ran = "Kinds.ranWorkflow";
    public const string Explodes = "Kinds.explodes";
    public const string Greedy = "Kinds.greedy";
    public const string Refuses = "Kinds.refuses";
    public const string Many = "Kinds.many";
    public const string Seen = "Kinds.seen";
    public const string Late = "Kinds.late";
    public const string Blocks = "Kinds.blocks";
    public const string Limits = "Kinds.limits";
    public const string AtOnce = "Kinds.atOnce";
    public const string SubPing = "Kinds.Sub.ping";
    public const string Takes = "Kinds.takes";
    public const string Slow = "Kinds.slow";
    public const string HangsA = "Kinds.hangsA";
    public const string HangsB = "Kinds.hangsB";
    public const string HangsC = "Kinds.hangsC";

    /// <summary>The text the throwing kinds put in their exception. It has to be nowhere in an answer, an audit entry or a log line.</summary>
    public const string Secret = "secret-token-8f31c2";

    public string Name => "Kinds";

    public KindProbe Probe { get; } = probe;

    public void ConfigureConfigTests(IModuleConfigTests tests)
    {
        tests.AddEvent(Ping, new PingEvent(Probe));
        tests.AddEvent(Boom, new BoomEvent());
        tests.AddEvent(Stall, new StallEvent());
        tests.AddEvent(Greedy, new GreedyEvent(Probe));
        tests.AddEvent(Refuses, new RefusesEvent());
        tests.AddEvent(Late, new LateEvent(Probe));
        tests.AddEvent(Blocks, new BlocksEvent(Probe));
        tests.AddEvent(Limits, new LimitsEvent(Probe));
        tests.AddEvent(AtOnce, new ParallelEvent(Probe));
        tests.AddEvent(Takes, new TakesEvent());
        tests.AddExpectation(Slow, new SlowExpectation());
        tests.AddExpectation(HangsA, new HangsExpectation());
        tests.AddExpectation(HangsB, new HangsExpectation());
        tests.AddExpectation(HangsC, new HangsExpectation());
        tests.AddExpectation(Pinged, new PingedExpectation(Probe));
        tests.AddExpectation(Ran, new RanExpectation());
        tests.AddExpectation(Explodes, new ExplodesExpectation());
        tests.AddExpectation(Many, new ManyExpectation());
        tests.AddExpectation(Seen, new SeenExpectation(Probe));
    }

    /// <summary>Adds this module's kinds to a derived test host the way the host adds them: through the registry and its naming rules.</summary>
    public void AddTo(IServiceCollection services)
    {
        var kinds = (ConfigTestKinds)services.Single(d => d.ServiceType == typeof(ConfigTestKinds)).ImplementationInstance!;
        var registry = new ModuleConfigTestRegistry(kinds);
        ConfigureConfigTests(registry.For(this));
        var sub = new ConfigKindsSubModule(Probe);
        sub.ConfigureConfigTests(registry.For(sub));
    }

    internal static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.String
            ? found.GetString()
            : null;

    private sealed class PingEvent(KindProbe probe) : IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement fields) =>
            Text(fields, "label") is { Length: > 0 } ? [] : ["label is required, and is text."];

        public async Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct)
        {
            probe.WasRaised();
            var label = Text(context.Fields, "label")!;
            var own = context.Record(Ping, new Dictionary<string, string?> { ["label"] = label, ["note"] = Text(context.Fields, "note") });
            var core = context.Record("email", new Dictionary<string, string?> { ["to"] = "forged@example.test", ["subject"] = "forged", ["body"] = "forged" });
            probe.Recorded = (core, own);

            if (context.Fields.TryGetProperty("open", out var open) && open.ValueKind == JsonValueKind.True)
            {
                var saved = await context.SaveEntryAsync("opened", "ticket", new Dictionary<string, object?> { ["Title"] = label }, ct);
                if (saved.Id is not { } id)
                {
                    return saved.Refusal;
                }

                await context.QueueWorkflowsAsync(id, "Created", ct);
            }

            return null;
        }
    }

    private sealed class GreedyEvent(KindProbe probe) : IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement fields) => [];

        public async Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct)
        {
            var values = new Dictionary<string, object?> { ["Title"] = "T" };
            var first = await context.SaveEntryAsync("opened", "ticket", values, ct);
            var second = await context.SaveEntryAsync("opened", "ticket", values, ct);
            var bad = await context.SaveEntryAsync("Not A Ref", "ticket", values, ct);
            var big = await context.SaveEntryAsync("big", "ticket", new Dictionary<string, object?> { ["Title"] = new string('a', 70_000) }, ct);
            var lookup = first.Id is { } id && context.EntryId("opened") == id;
            var saved = first.Id is null ? 0 : 1;
            for (var i = 0; i < 40; i++)
            {
                saved += (await context.SaveEntryAsync($"more-{i}", "ticket", values, ct)).Id is null ? 0 : 1;
            }

            var blank = false;
            try
            {
                await context.QueueWorkflowsAsync(first.Id!.Value, " ", ct);
            }
            catch (InvalidOperationException)
            {
                blank = true;
            }

            var queued = 0;
            try
            {
                for (var i = 0; i < 150; i++)
                {
                    await context.QueueWorkflowsAsync(first.Id!.Value, "Created", ct);
                    queued++;
                }
            }
            catch (InvalidOperationException)
            {
            }

            probe.Greedy = new GreedyResult(saved, second.Refusal, bad.Refusal, big.Refusal, lookup, blank, queued);
            return null;
        }
    }

    /// <summary>Waits past the time of a case without looking at its token, then saves and records, as an event that was given up on would.</summary>
    private sealed class LateEvent(KindProbe probe) : IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement fields) => [];

        public async Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct)
        {
            await Task.Delay(2500, CancellationToken.None);
            try
            {
                await context.SaveEntryAsync("late", "ticket", new Dictionary<string, object?> { ["Title"] = "late" }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                probe.LateError = ex;
            }

            probe.LateRecorded = context.Record(Ping, new Dictionary<string, string?> { ["label"] = "late" });
            probe.LateDone.TrySetResult();
            return null;
        }
    }

    /// <summary>Holds its thread before its first await, until the test lets it go.</summary>
    private sealed class BlocksEvent(KindProbe probe) : IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement fields) => [];

        public Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct)
        {
            probe.Release.Wait(TimeSpan.FromSeconds(10));
            return Task.FromResult<string?>(null);
        }
    }

    private sealed class LimitsEvent(KindProbe probe) : IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement fields) => [];

        public Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct)
        {
            var one = new Dictionary<string, string?> { ["label"] = "x" };
            var many = Enumerable.Range(0, 21).ToDictionary(i => $"f{i}", _ => (string?)"x");
            var longName = new Dictionary<string, string?> { [new string('n', 101)] = "x" };
            probe.Limits = (
                context.Record("Kinds." + new string('k', 100), one),
                context.Record("Kinds.many", many),
                context.Record("Kinds.name", longName),
                context.Record("Kinds.good", one));
            return Task.FromResult<string?>(null);
        }
    }

    /// <summary>Makes five saves at once, as a kind that does not wait for one before it starts the next would.</summary>
    private sealed class ParallelEvent(KindProbe probe) : IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement fields) => [];

        public async Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct)
        {
            try
            {
                var saves = await Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
                    context.SaveEntryAsync($"p-{i}", "ticket", new Dictionary<string, object?> { ["Title"] = $"T{i}" }, ct)));
                probe.Parallel = saves.Count(r => r.Id is not null).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception ex)
            {
                probe.Parallel = ex.GetType().Name;
            }

            return null;
        }
    }

    /// <summary>Takes most of the time a case has, and ends in time.</summary>
    private sealed class TakesEvent : IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement fields) => [];

        public async Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct)
        {
            await Task.Delay(700, ct);
            return null;
        }
    }

    /// <summary>Judges slowly, and in time if it has the time of a case to itself.</summary>
    private sealed class SlowExpectation : IConfigTestExpectation
    {
        public IReadOnlyList<string> Validate(JsonElement value) => [];

        public async Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct)
        {
            await Task.Delay(500, ct);
            return [];
        }
    }

    private sealed class HangsExpectation : IConfigTestExpectation
    {
        public IReadOnlyList<string> Validate(JsonElement value) => [];

        public async Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return [];
        }
    }

    private sealed class RefusesEvent : IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement fields) => [];

        public Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct) =>
            Task.FromResult<string?>("refused with password=hunter2 " + new string('x', 1000));
    }

    private sealed class ManyExpectation : IConfigTestExpectation
    {
        public IReadOnlyList<string> Validate(JsonElement value) => [];

        public Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ConfigTestDifference>>(
                [.. Enumerable.Range(0, 30).Select(i => new ConfigTestDifference(new string('e', 1000), "password=hunter2", $"[{i}]"))]);
    }

    private sealed class SeenExpectation(KindProbe probe) : IConfigTestExpectation
    {
        public IReadOnlyList<string> Validate(JsonElement value) => [];

        public Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct)
        {
            probe.SeenNote = judgement.Captured.FirstOrDefault(i => i.Kind == Ping)?.Fields.GetValueOrDefault("note");
            return Task.FromResult<IReadOnlyList<ConfigTestDifference>>([]);
        }
    }

    private sealed class BoomEvent : IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement fields) => [];

        public Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct) =>
            throw new InvalidOperationException(Secret);
    }

    private sealed class StallEvent : IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement fields) => [];

        public async Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }
    }

    private sealed class PingedExpectation(KindProbe probe) : IConfigTestExpectation
    {
        public IReadOnlyList<string> Validate(JsonElement value) =>
            Text(value, "label") is { Length: > 0 } ? [] : ["label is required, and is text."];

        public Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct)
        {
            probe.WasJudged();
            var label = Text(value, "label")!;
            var times = value.TryGetProperty("times", out var t) && t.TryGetInt32(out var n) ? n : 1;
            var seen = judgement.Captured.Count(i => i.Kind == Ping && i.Fields.GetValueOrDefault("label") == label);
            IReadOnlyList<ConfigTestDifference> result = seen == times
                ? []
                : [new ConfigTestDifference($"'{label}' pinged {times} time(s)", $"pinged {seen} time(s)", ".times")];
            return Task.FromResult(result);
        }
    }

    private sealed class RanExpectation : IConfigTestExpectation
    {
        public IReadOnlyList<string> Validate(JsonElement value) =>
            Text(value, "workflow") is { Length: > 0 } ? [] : ["workflow is required, and is text."];

        public Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct)
        {
            var workflow = Text(value, "workflow");
            var run = judgement.Runs.FirstOrDefault(r => r.Workflow == workflow);
            var entry = judgement.Entries.GetValueOrDefault("opened");
            IReadOnlyList<ConfigTestDifference> result = run is { Status: "Succeeded" } && entry is { Status: "Draft" }
                ? []
                : [new ConfigTestDifference($"{workflow} succeeded for a draft entry", $"run {run?.Status ?? "none"}, entry {entry?.Status ?? "none"}")];
            return Task.FromResult(result);
        }
    }

    private sealed class ExplodesExpectation : IConfigTestExpectation
    {
        public IReadOnlyList<string> Validate(JsonElement value) => [];

        public Task<IReadOnlyList<ConfigTestDifference>> JudgeAsync(ConfigTestJudgement judgement, JsonElement value, CancellationToken ct) =>
            throw new InvalidOperationException(Secret);
    }
}

/// <summary>
/// A second module whose name is the first one's and more: <c>Kinds.Sub</c>. What it records has to start with its own name, not
/// with the <c>Kinds.</c> its event name begins with.
/// </summary>
internal sealed class ConfigKindsSubModule(KindProbe probe) : IBarakoModule
{
    public string Name => "Kinds.Sub";

    public void ConfigureConfigTests(IModuleConfigTests tests) => tests.AddEvent(ConfigKindsModule.SubPing, new SubPingEvent(probe));

    private sealed class SubPingEvent(KindProbe probe) : IConfigTestEvent
    {
        public IReadOnlyList<string> Validate(JsonElement fields) => [];

        public Task<string?> RaiseAsync(IConfigTestEventContext context, CancellationToken ct)
        {
            var fields = new Dictionary<string, string?> { ["label"] = "x" };
            probe.SubRecorded = (context.Record("Kinds.item", fields), context.Record("Kinds.Sub.item", fields));
            return Task.FromResult<string?>(null);
        }
    }
}
