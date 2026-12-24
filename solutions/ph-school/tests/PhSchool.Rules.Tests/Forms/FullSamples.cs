using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Rules.Tests.Forms;

/// <summary>
/// Every real blank read and filled once with its full sample, for the tests that only look at the result.
/// The blank is asked for in each test, so a test without it is skipped and not passed.
/// </summary>
public sealed class FullSamples
{
    private readonly Dictionary<string, FullSample> _samples = [];

    public FullSample Of(string name)
    {
        BlankMap map = BlankMapFiles.Map(name);
        byte[] blank = BlankMapFiles.Blank(map);
        if (!_samples.TryGetValue(name, out FullSample? sample))
        {
            _samples[name] = sample = new FullSample(map, blank, BlankFiller.Fill(map, blank, OfficialBlankTests.Samples[name]));
        }

        return sample;
    }
}

public sealed class FullSample(BlankMap map, byte[] blank, FilledBlank filled)
{
    private readonly Lazy<WorkbookContents> _before = new(() => WorkbookContents.Read(blank));
    private readonly Lazy<WorkbookContents> _after = new(() => WorkbookContents.Read(filled.Copies[0]));
    private readonly Lazy<IReadOnlyList<WorkbookDifference>> _differences = new(() => WorkbookComparer.Compare(blank, filled.Copies[0]));

    public BlankMap Map => map;

    public byte[] Blank => blank;

    public FilledBlank Filled => filled;

    public byte[] Copy => filled.Copies[0];

    public WorkbookContents Before => _before.Value;

    public WorkbookContents After => _after.Value;

    public IReadOnlyList<WorkbookDifference> Differences => _differences.Value;
}
