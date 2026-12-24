using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading.ReportCard;

namespace PhSchool.Module.Grading;

/// <summary>What a card needs about one learner besides grades.</summary>
/// <param name="Decisions">What the school head decided.</param>
/// <param name="Remedials">Marks of the Summer Remedial Class by the name of the learning area.</param>
/// <param name="Attendance">One line for each term, blank until every class day is marked.</param>
/// <param name="AttendanceNotes">Why a line is blank.</param>
/// <param name="Absent">Every day marked absent, also of a term whose line is blank.</param>
/// <param name="ClassDays">The class days of the whole year, or null while one term has none entered.</param>
internal sealed record CardRecord(
    Decisions Decisions, IReadOnlyDictionary<string, RemedialEntry> Remedials, IReadOnlyList<TermAttendance> Attendance, IReadOnlyList<AttendanceNote> AttendanceNotes,
    int Absent, int? ClassDays)
{
    public static readonly CardRecord Nothing = new(Decisions.None, new Dictionary<string, RemedialEntry>(), [], [], 0, null);
}

/// <summary>Why the attendance of one term is blank.</summary>
internal sealed record AttendanceNote(int Term, string Message);

/// <summary>A mark of the Summer Remedial Class.</summary>
internal sealed record RemedialEntry(string Area, int Mark, DateOnly CompletedOn);

/// <summary>Days marked for one enrolment in one term.</summary>
internal sealed record MarkedDays(int Days, int Absent, int Late);

internal sealed class CardRecords(SchoolEntries entries)
{
    public async Task<IReadOnlyDictionary<Guid, CardRecord>> OfAsync(GradeSheet sheet, Guid[] enrolments, CancellationToken ct)
    {
        var decisions = (await ReadAsync(SchoolTypes.HeadDecision, enrolments, ct)).ToLookup(d => d.RequiredReference("Enrolment"));
        var marks = (await ReadAsync(SchoolTypes.RemedialMark, enrolments, ct)).Where(m => m.YesNo("Cancelled") != true).ToList();
        var subjects = await entries.LoadAsync(marks.Select(m => m.RequiredReference("Subject")), ct);
        var remedials = marks.ToLookup(
            m => m.RequiredReference("Enrolment"),
            m => new RemedialEntry(new EntryReader(subjects[m.RequiredReference("Subject")], SchoolTypes.Subject).RequiredText("Name"), m.RequiredInt("Mark"), m.RequiredDate("CompletedOn")));
        var terms = sheet.Terms.Where(t => t.Number <= sheet.Policy.Value.Terms.Value).ToList();
        var days = new Dictionary<int, IReadOnlyDictionary<Guid, MarkedDays>>();
        foreach (var term in terms)
        {
            days[term.Number] = await entries.MarkedDaysAsync(enrolments, term.StartsOn, term.EndsOn, ct);
        }

        int? wholeYear = terms.Count == sheet.Policy.Value.Terms.Value && terms.TrueForAll(t => t.ClassDays is not null) ? terms.Sum(t => t.ClassDays!.Value) : null;
        return enrolments.ToDictionary(e => e, e =>
        {
            var marked = terms.Select(t => (Term: t, Days: days[t.Number].GetValueOrDefault(e, new MarkedDays(0, 0, 0)))).ToList();
            var lines = marked.Select(m => Line(m.Term, m.Days)).ToList();
            return new CardRecord(
                new Decisions([.. decisions[e]]), remedials[e].GroupBy(r => r.Area, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase),
                [.. lines.Select(l => l.Line)], [.. lines.Where(l => l.Note is not null).Select(l => new AttendanceNote(l.Line.Term, l.Note!))],
                marked.Sum(m => m.Days.Absent), wholeYear);
        });
    }

    /// <summary>The days of a term stay blank until every class day has a mark. A day nobody marked would otherwise count as a day present.</summary>
    private static (TermAttendance Line, string? Note) Line(SheetTerm term, MarkedDays marked) =>
        term.ClassDays == marked.Days
            ? (new TermAttendance(term.Number, term.ClassDays, marked.Days - marked.Absent, marked.Absent, marked.Late), null)
            : (new TermAttendance(term.Number, term.ClassDays, null, null, null), term.ClassDays is { } days
                ? $"Term {term.Number}: {Marked(marked.Days)} and it has {days.Counted("class day")}, so the attendance is blank."
                : $"Term {term.Number}: its number of class days is not entered, so the attendance is blank.");

    private static string Marked(int days) => days switch { 0 => "no day is marked", 1 => "1 day is marked", _ => $"{days} days are marked" };

    private async Task<IReadOnlyList<EntryReader>> ReadAsync(string type, Guid[] enrolments, CancellationToken ct) =>
        [.. (await entries.PointingAtAnyAsync(type, "Enrolment", enrolments, SchoolEntries.MostInASchool, ct)).Select(e => new EntryReader(e, type))];
}
