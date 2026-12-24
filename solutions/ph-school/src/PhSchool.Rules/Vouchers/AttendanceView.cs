using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>
/// Reads the monthly summaries. A month with no row for a learner means something only when the rest of the
/// section has one. Otherwise the adviser has simply not filed it.
/// </summary>
internal sealed class AttendanceView
{
    private readonly VoucherIndex _index;
    private readonly Dictionary<string, SortedDictionary<DateOnly, (int SchoolDays, int Present)>> _own;
    private readonly Dictionary<string, Dictionary<DateOnly, int>> _sectionMonths;

    public AttendanceView(VoucherIndex index)
    {
        _index = index;
        _own = (index.Records.Attendance ?? [])
            .Where(a => a.SchoolYear == index.Year && a.SchoolDays > 0)
            .GroupBy(a => a.LearnerId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, ByMonth, StringComparer.Ordinal);
        _sectionMonths = _own.Keys
            .SelectMany(id => SectionsOf(id).Select(section => (Section: section, Learner: id)))
            .GroupBy(x => x.Section, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => MonthsFiled([.. g.Select(x => x.Learner)]), StringComparer.Ordinal);
    }

    public bool HasAnyRow => _own.Count > 0;

    public bool HasRows(string learnerId) => _own.ContainsKey(learnerId);

    public bool SectionHasRows(string learnerId) => SectionsOf(learnerId).Any(_sectionMonths.ContainsKey);

    public string SectionOf(string learnerId) => SectionsOf(learnerId).FirstOrDefault() ?? string.Empty;

    public DateOnly? LastMonthPresent(string learnerId) =>
        _own.TryGetValue(learnerId, out SortedDictionary<DateOnly, (int SchoolDays, int Present)>? months)
            ? months.Where(m => m.Value.Present > 0).Select(m => (DateOnly?)m.Key).LastOrDefault()
            : null;

    /// <summary>Recorded school days while enrolled, when the learner's own rows show no day present at all.</summary>
    public int DaysWithoutEverAttending(string learnerId) =>
        !HasRows(learnerId) || LastMonthPresent(learnerId) is not null
            ? 0
            : _own[learnerId].Where(m => WhileEnrolled(learnerId, m.Key)).Sum(m => m.Value.SchoolDays);

    /// <summary>School days recorded after the last month with a day present, up to the month of <paramref name="until"/>.</summary>
    public int DaysSinceLastPresent(string learnerId, DateOnly until)
    {
        if (LastMonthPresent(learnerId) is not { } last)
        {
            return 0;
        }

        SortedDictionary<DateOnly, (int SchoolDays, int Present)> own = _own[learnerId];
        Dictionary<DateOnly, int> days = own.ToDictionary(m => m.Key, m => m.Value.SchoolDays);
        foreach ((DateOnly month, int schoolDays) in SectionsOf(learnerId).SelectMany(s => _sectionMonths.GetValueOrDefault(s, new())))
        {
            days.TryAdd(month, schoolDays);
        }

        return days.Where(m => m.Key > last && m.Key <= until && WhileEnrolled(learnerId, m.Key)).Sum(m => m.Value);
    }

    // The month of joining or leaving is part of a month, and the summary does not say which days it covers.
    private bool WhileEnrolled(string learnerId, DateOnly month) =>
        _index.EnrolmentsOf(learnerId).Any(e =>
            (e.EnrolledOn is null || month >= e.EnrolledOn) && (e.LeftOn is null || month.AddMonths(1).AddDays(-1) <= e.LeftOn));

    private IEnumerable<string> SectionsOf(string learnerId) =>
        _index.EnrolmentsOf(learnerId).Select(e => e.SectionId ?? e.GradeLevel.ToString()).Distinct(StringComparer.Ordinal);

    private Dictionary<DateOnly, int> MonthsFiled(IReadOnlyList<string> learners) =>
        learners
            .SelectMany(id => _own[id])
            .GroupBy(m => m.Key)
            .Where(g => g.Count() * 2 >= learners.Count)
            .ToDictionary(g => g.Key, g => g.Max(m => m.Value.SchoolDays));

    private static SortedDictionary<DateOnly, (int SchoolDays, int Present)> ByMonth(IEnumerable<MonthlyAttendance> rows) =>
        new(rows
            .GroupBy(r => new DateOnly(r.Month.Year, r.Month.Month, 1))
            .ToDictionary(g => g.Key, g => (g.Max(r => r.SchoolDays), g.Max(r => r.DaysPresent))));
}
