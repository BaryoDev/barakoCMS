namespace BarakoCMS.Service.Conformance;

internal sealed class StaleTimestampRefused : Check
{
    public override string Id => "stale-timestamp-refused";

    public override async Task<string?> RunAsync(Run run)
    {
        var old = run.NowSeconds - 2 * (long)run.Options.Tolerance.TotalSeconds;
        var stale = await run.SendAsync(run.Valid(Guid.NewGuid(), $"a correctly signed delivery stamped {old} (two tolerances in the past)", at: old));
        var failure = run.Refused(stale, "A signed message is replayable until its timestamp is too old, so the window is what limits a replay.");
        if (failure is not null)
        {
            return failure;
        }

        var text = run.Valid(Guid.NewGuid(), "a delivery whose X-Barako-Timestamp is the text abc, signed over it") with { Timestamp = "abc" };
        var garbled = await run.SendAsync(text.SignedWith(run.Options.Secret));
        return run.Refused(garbled, "A timestamp that is not a number cannot be placed in the window.");
    }
}

internal sealed class FutureTimestampRefused : Check
{
    public override string Id => "future-timestamp-refused";

    public override async Task<string?> RunAsync(Run run)
    {
        var ahead = run.NowSeconds + 2 * (long)run.Options.Tolerance.TotalSeconds;
        var reply = await run.SendAsync(run.Valid(Guid.NewGuid(), $"a correctly signed delivery stamped {ahead} (two tolerances in the future)", at: ahead));
        return run.Refused(reply, "The window runs both ways. A timestamp ahead of the clock by more than the tolerance is outside it.");
    }
}

internal sealed class InsideWindowAccepted : Check
{
    public override string Id => "inside-window-accepted";

    public override async Task<string?> RunAsync(Run run)
    {
        var tolerance = run.Options.Tolerance.TotalSeconds;
        var at = run.NowSeconds - (long)(tolerance / 2);
        var reply = await run.SendAsync(run.Valid(Guid.NewGuid(), $"a correctly signed delivery stamped {at} (half a tolerance in the past)", at: at));
        return Run.Accepted(reply, $"A clock a little out of step with barakoCMS is normal, and the service takes anything inside {tolerance:0.##} seconds. A window that is too narrow refuses real messages as permanent failures.");
    }
}
