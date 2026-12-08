using MyBarakoService;
using Xunit;

namespace MyBarakoService.Tests;

public class SeenMessagesTests
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    [Fact]
    public void A_finished_id_is_seen_and_one_being_handled_is_in_flight()
    {
        var seen = new SeenMessages(new FixedClock(Rig.Now), Retention);
        var id = Guid.NewGuid();

        Assert.Equal(BeginResult.Started, seen.TryBegin(id));
        Assert.Equal(BeginResult.InFlight, seen.TryBegin(id));

        seen.Complete(id);

        Assert.Equal(BeginResult.Seen, seen.TryBegin(id));
    }

    [Fact]
    public void An_abandoned_id_starts_again()
    {
        var seen = new SeenMessages(new FixedClock(Rig.Now), Retention);
        var id = Guid.NewGuid();
        seen.TryBegin(id);

        seen.Abandon(id);

        Assert.Equal(BeginResult.Started, seen.TryBegin(id));
    }

    [Fact]
    public void A_finished_id_is_forgotten_after_the_retention()
    {
        var clock = new FixedClock(Rig.Now);
        var seen = new SeenMessages(clock, Retention);
        var id = Guid.NewGuid();
        seen.TryBegin(id);
        seen.Complete(id);

        clock.Now += Retention - TimeSpan.FromSeconds(1);
        Assert.Equal(BeginResult.Seen, seen.TryBegin(id));

        clock.Now += TimeSpan.FromSeconds(1);
        Assert.Equal(BeginResult.Started, seen.TryBegin(id));
    }

    [Fact]
    public void Expiry_frees_memory_without_a_call_for_each_id()
    {
        var clock = new FixedClock(Rig.Now);
        var seen = new SeenMessages(clock, Retention);
        for (var i = 0; i < 50; i++)
        {
            var id = Guid.NewGuid();
            seen.TryBegin(id);
            seen.Complete(id);
        }

        clock.Now += Retention;
        seen.TryBegin(Guid.NewGuid());

        // The 50 expired ids went when the next call arrived; only the new one is held.
        Assert.Equal(1, seen.Count);
    }

    [Fact]
    public void The_count_never_passes_the_cap_and_the_oldest_finished_id_goes_first()
    {
        var seen = new SeenMessages(new FixedClock(Rig.Now), Retention, maxEntries: 3);
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            seen.TryBegin(id);
            seen.Complete(id);
        }

        var fourth = Guid.NewGuid();
        Assert.Equal(BeginResult.Started, seen.TryBegin(fourth));

        Assert.Equal(3, seen.Count);
        Assert.Equal(BeginResult.Seen, seen.TryBegin(ids[2]));
        Assert.Equal(BeginResult.Started, seen.TryBegin(ids[0]));
    }

    [Fact]
    public void When_every_id_is_in_flight_a_new_one_is_refused_not_stored()
    {
        var seen = new SeenMessages(new FixedClock(Rig.Now), Retention, maxEntries: 2);
        seen.TryBegin(Guid.NewGuid());
        seen.TryBegin(Guid.NewGuid());

        Assert.Equal(BeginResult.Full, seen.TryBegin(Guid.NewGuid()));
        Assert.Equal(2, seen.Count);
    }
}
