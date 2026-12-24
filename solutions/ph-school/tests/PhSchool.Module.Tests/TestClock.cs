using System.Globalization;

namespace PhSchool.Module.Tests;

/// <summary>The clock of the host. It says the real time, but for as long as a test needs another day.</summary>
public sealed class TestClock : TimeProvider
{
    private TimeSpan _ahead;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _ahead;

    /// <summary>Morning of a day where the school is, until this is disposed.</summary>
    public IDisposable On(string day)
    {
        _ahead = new DateTimeOffset(DateTime.Parse(day, CultureInfo.InvariantCulture).AddHours(8), TimeSpan.FromHours(8)) - base.GetUtcNow();
        return new Back(this);
    }

    private sealed class Back(TestClock clock) : IDisposable
    {
        public void Dispose() => clock._ahead = TimeSpan.Zero;
    }
}
