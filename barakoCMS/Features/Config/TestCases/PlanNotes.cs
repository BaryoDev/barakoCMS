namespace barakoCMS.Features.Config.TestCases;

/// <summary>
/// The notes of a plan, kept up to a cap. A note past the cap is counted and never built, so a large
/// document does no work for lines nobody reads.
/// </summary>
internal sealed class PlanNotes(int max, Func<int, string> more)
{
    private readonly List<string> _shown = [];
    private int _left;

    public void Add(Func<string> note)
    {
        if (_shown.Count < max)
        {
            _shown.Add(note());
        }
        else
        {
            _left++;
        }
    }

    /// <summary>The notes kept, and a last line that counts the rest when there are any.</summary>
    public List<string> Lines() => _left == 0 ? _shown : [.. _shown, more(_left)];
}
