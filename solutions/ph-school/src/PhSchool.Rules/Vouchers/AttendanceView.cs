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
    private readonly ILookup<string, MonthlyAttendance> _raw;

    public AttendanceView(VoucherIndex index)
    {
        _index = index;
        _raw = (index.Records.Attendance ?? []).Where(a => a.SchoolYear == index.Year).ToLookup(a => a.LearnerId, StringComparer.Ordinal);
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

    /// <summary>True when the section has filed a month in which this learner was enrolled from the first day to the last.</summary>
    public bool SectionHasRowsWhileHere(string learnerId) =>
        SectionsOf(learnerId).Any(s => _sectionMonths.TryGetValue(s, out Dictionary<DateOnly, int>? months) && months.Keys.Any(m => WhileEnrolled(learnerId, m)));

    public string SectionOf(string learnerId) => SectionsOf(learnerId).FirstOrDefault() ?? string.Empty;

    /// <summary>The group of <see cref="SectionOf"/> in words. A learner without a section goes by the grade.</summary>
    public string SectionInWords(string learnerId) => _index.EnrolmentsOf(learnerId) switch
    {
        [] => "learners without an enrolment",
        [{ SectionId: null } first, ..] => $"{first.GradeLevel} learners without a section",
        [var first, ..] => $"section {first.SectionId}",
    };

    public DateOnly? LastMonthPresent(string learnerId) =>
        _own.TryGetValue(learnerId, out SortedDictionary<DateOnly, (int SchoolDays, int Present)>? months)
            ? months.Where(m => m.Value.Present > 0).Select(m => (DateOnly?)m.Key).LastOrDefault()
            : null;

    public DateOnly? FirstMonthPresent(string learnerId) =>
        _own.TryGetValue(learnerId, out SortedDictionary<DateOnly, (int SchoolDays, int Present)>? months)
            ? months.Where(m => m.Value.Present > 0).Select(m => (DateOnly?)m.Key).FirstOrDefault()
            : null;

    /// <summary>Months with a day present that lie wholly after the learner left.</summary>
    public IReadOnlyList<DateOnly> MonthsPresentAfter(string learnerId, DateOnly left) =>
        _own.TryGetValue(learnerId, out SortedDictionary<DateOnly, (int SchoolDays, int Present)>? months)
            ? [.. months.Where(m => m.Value.Present > 0 && m.Key > left).Select(m => m.Key)]
            : [];

    /// <summary>School days recorded while enrolled before the first month with a day present, up to <paramref name="until"/>.</summary>
    public int DaysBeforeFirstPresent(string learnerId, DateOnly until) =>
        FirstMonthPresent(learnerId) is { } first
            ? DaysFiled(learnerId).Where(m => m.Key < first && m.Key <= until).Sum(m => m.Value)
            : 0;

    /// <summary>School days the section or the learner's own rows record while enrolled, when no day present is recorded.</summary>
    public int DaysWithoutEverAttending(string learnerId) =>
        !HasRows(learnerId) || LastMonthPresent(learnerId) is not null
            ? 0
            : DaysFiled(learnerId).Sum(m => m.Value);

    /// <summary>School days recorded after the last month with a day present, up to the month of <paramref name="until"/>.</summary>
    public int DaysSinceLastPresent(string learnerId, DateOnly until) =>
        LastMonthPresent(learnerId) is { } last
            ? DaysFiled(learnerId).Where(m => m.Key > last && m.Key <= until).Sum(m => m.Value)
            : 0;

    /// <summary>Months whose rows cannot be true, such as more days present than school days.</summary>
    public IReadOnlyList<DateOnly> ImpossibleMonths(string learnerId) =>
    [
        .. _raw[learnerId]
            .GroupBy(r => FirstOf(r.Month))
            .Where(g => g.Any(CannotBe) || g.Select(r => (r.SchoolDays, r.DaysPresent)).Distinct().Skip(1).Any())
            .Select(g => g.Key)
            .Order(),
    ];

    private bool CannotBe(MonthlyAttendance row) =>
        row.SchoolDays < 0
        || row.SchoolDays > DateTime.DaysInMonth(row.Month.Year, row.Month.Month)
        || row.DaysPresent < 0
        || row.DaysPresent > row.SchoolDays
        || (row.Month.Year != _index.Year.StartYear && row.Month.Year != _index.Year.StartYear + 1);

    private IEnumerable<KeyValuePair<DateOnly, int>> DaysFiled(string learnerId)
    {
        Dictionary<DateOnly, int> days = _own[learnerId].ToDictionary(m => m.Key, m => m.Value.SchoolDays);
        foreach ((DateOnly month, int schoolDays) in SectionsOf(learnerId).SelectMany(s => _sectionMonths.GetValueOrDefault(s, new())))
        {
            days.TryAdd(month, schoolDays);
        }

        return days.Where(m => WhileEnrolled(learnerId, m.Key));
    }

    private static DateOnly FirstOf(DateOnly date) => new(date.Year, date.Month, 1);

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
            .GroupBy(r => FirstOf(r.Month))
            .ToDictionary(g => g.Key, g => (g.Max(r => r.SchoolDays), g.Max(r => r.DaysPresent))));
}
