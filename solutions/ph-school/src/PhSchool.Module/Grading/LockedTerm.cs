using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PhSchool.Module.Forms;

namespace PhSchool.Module.Grading;

/// <summary>
/// The grades of one class in one term as they were when it was locked. It is written with the lock and never
/// changed. A reopening leaves it where it is, and the next lock writes another one.
/// </summary>
public sealed class LockedTerm
{
    /// <summary>Made of the class, the term and the step, so one lock has one record.</summary>
    public Guid Id { get; set; }

    public Guid Class { get; set; }

    public Guid Term { get; set; }

    public int Step { get; set; }

    /// <summary>What was locked, as <see cref="KeptGrades"/> writes it.</summary>
    public string Grades { get; set; } = string.Empty;

    /// <summary>
    /// When the grades were kept, for a lock from before this version kept any. They are what the records gave on that
    /// day, which may not be what they gave on the day of the lock. Null for every other lock.
    /// </summary>
    public string? KeptAtUpdate { get; set; }

    internal static Guid IdOf(Guid taught, Guid term, int step) => new(SHA256.HashData(Encoding.UTF8.GetBytes($"{taught:N}|{term:N}|{step}"))[..16]);

    internal static LockedTerm Of(GradeSheet sheet, Guid taught, SheetTerm term, int step, string at) => new()
    {
        Id = IdOf(taught, term.Id, step), Class = taught, Term = term.Id, Step = step, Grades = KeptGrades.Take(sheet, taught, term, at).Write(),
    };
}

/// <param name="Class">The class the grade is of.</param>
/// <param name="Enrolment">Whose it is.</param>
/// <param name="Outcome">The grade with its steps, or why there was none.</param>
/// <param name="YearEndRating">The rating for the whole year, which goes with the last term.</param>
/// <param name="WasAway">True for a learner who had gone to another section. Then it is what this class alone has.</param>
internal sealed record KeptGrade(Guid Class, Guid Enrolment, TermOutcome Outcome, string? YearEndRating, bool WasAway);

/// <param name="At">When it was locked.</param>
/// <param name="Rules">What the school had adopted then, as it was entered.</param>
/// <param name="Learners">Everybody the class listed.</param>
/// <param name="Elsewhere">
/// Set by the lock after which the whole section was locked: what its learners have in learning areas that only an
/// earlier section taught. No class here would keep those.
/// </param>
internal sealed record KeptGrades(string At, string Rules, IReadOnlyList<KeptGrade> Learners, IReadOnlyList<KeptGrade>? Elsewhere)
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() }, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static KeptGrades Take(GradeSheet sheet, Guid taught, SheetTerm term, string at)
    {
        var own = sheet.Classes.Single(c => c.Id == taught);
        var isLast = term.Id == sheet.Terms[^1].Id;
        KeptGrade Of(SheetClass c, SectionMember m)
        {
            var enrolment = Guid.Parse(m.Enrolment.Id);
            return new KeptGrade(
                c.Id, enrolment, m.Moved ? sheet.OfClass(c, enrolment, term) : sheet.TermOf(c, enrolment, term),
                !isLast ? null : m.Moved ? sheet.YearEndRatings.GetValueOrDefault((c.Id, enrolment)) : sheet.YearEndRatingOf(c, enrolment),
                m.Moved);
        }

        return new KeptGrades(
            at, sheet.Rules, [.. sheet.Members.Concat(sheet.Moved).Select(m => Of(own, m))],
            sheet.IsClosed(term, besides: taught) ? [.. sheet.Members.SelectMany(m => sheet.NotTaughtHere(Guid.Parse(m.Enrolment.Id)).Select(c => Of(c, m)))] : null);
    }

    public static KeptGrades Parse(string stored) => JsonSerializer.Deserialize<KeptGrades>(stored, Json)!;

    public string Write() => JsonSerializer.Serialize(this, Json);

    public KeptGrade? Of(Guid enrolment) => Learners.FirstOrDefault(l => l.Enrolment == enrolment);
}
