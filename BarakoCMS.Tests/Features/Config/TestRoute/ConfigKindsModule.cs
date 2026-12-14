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
        ConfigureConfigTests(new ModuleConfigTestRegistry(kinds).For(this));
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
