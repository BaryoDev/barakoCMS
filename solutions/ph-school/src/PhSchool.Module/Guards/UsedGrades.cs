using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Guards;

/// <summary>Finds the locked grades of another section that a record of an earlier class went into. The class of the record can be open by then.</summary>
/// <param name="committed">A session that reads what is stored now.</param>
internal sealed class UsedGrades(IQuerySession committed)
{
    private readonly SchoolEntries _entries = new(committed);

    /// <summary>Why a record behind a grade cannot be erased, with the class whose lock keeps the grade, or null.</summary>
    public async Task<string?> ProblemAsync(EntryReader record, CancellationToken ct)
    {
        var (taught, term) = (record.RequiredReference("Class"), record.Reference("Term"));
        var others = committed.Query<LockedTerm>().Where(l => l.Class != taught && l.MatchesSql(
            "(strpos(d.data ->> 'Grades', ?) > 0 or strpos(d.data ->> 'Grades', ?) > 0)", taught.ToString(), $"\"{nameof(MovedTermChoice.BothSections)}\""));
        // A year-end rating says no term, so any lock that has its class counts.
        var found = await (term is { } one ? others.Where(l => l.Term == one) : others).ToListAsync(ct);
        if (found.Count == 0)
        {
            return null;
        }

        var states = await TermStates.OfAsync(_entries, [.. found.Select(l => l.Class).Distinct()], ct);
        var theirs = record.Reference("Enrolment") is { } enrolment ? await SameLearnerAsync(enrolment, ct) : null;
        foreach (var kept in found.Where(l => states.TryGetValue((l.Class, l.Term), out var state) && state.Locked && state.Steps == l.Step))
        {
            var grades = KeptGrades.Parse(kept.Grades);
            foreach (var grade in grades.Learners.Concat(grades.Elsewhere ?? []).Where(g => theirs?.Contains(g.Enrolment) != false))
            {
                if (await UsesAsync(grade, taught, ct) || (record.ContentType == SchoolTypes.MovedTermDecision && grade.Class == taught && grade.Outcome.Decision is not null))
                {
                    return $"A locked grade of {await NameAsync(kept.Class, ct)} was made with it. Reopen the term for that class first.";
                }
            }
        }

        return null;
    }

    private async Task<bool> UsesAsync(KeptGrade grade, Guid taught, CancellationToken ct) =>
        grade.Outcome.From?.ClassId == taught
        || (grade.Outcome.Decision is { Choice: MovedTermChoice.BothSections } && (grade.Class == taught || await TeachTheSameAsync(grade.Class, taught, ct)));

    /// <summary>A learner who left the school and came back has more than one enrolment.</summary>
    private async Task<HashSet<Guid>> SameLearnerAsync(Guid enrolment, CancellationToken ct)
    {
        if (await committed.LoadAsync<Content>(enrolment, ct) is not { } entry || new EntryReader(entry, SchoolTypes.Enrolment).Reference("Learner") is not { } learner)
        {
            return [enrolment];
        }

        return [enrolment, .. (await _entries.PointingAtAsync(SchoolTypes.Enrolment, "Learner", learner, SchoolEntries.MostPerLearner, ct)).Select(e => e.Id)];
    }

    private async Task<bool> TeachTheSameAsync(Guid one, Guid other, CancellationToken ct) =>
        await SubjectAsync(one, ct) is { } a && await SubjectAsync(other, ct) is { } b && (a.Id == b.Id || string.Equals(Name(a), Name(b), StringComparison.OrdinalIgnoreCase));

    private async Task<Content?> SubjectAsync(Guid taught, CancellationToken ct) =>
        await committed.LoadAsync<Content>(taught, ct) is { } entry && new EntryReader(entry, SchoolTypes.Class).Reference("Subject") is { } subject
            ? await committed.LoadAsync<Content>(subject, ct)
            : null;

    private async Task<string> NameAsync(Guid taught, CancellationToken ct)
    {
        var section = await committed.LoadAsync<Content>(taught, ct) is { } entry && new EntryReader(entry, SchoolTypes.Class).Reference("Section") is { } id
            ? await committed.LoadAsync<Content>(id, ct)
            : null;
        return $"{(await SubjectAsync(taught, ct) is { } subject ? Name(subject) : "a class")} in {(section is null ? "another section" : new EntryReader(section, SchoolTypes.Section).Text("Name"))}";
    }

    private static string? Name(Content subject) => new EntryReader(subject, SchoolTypes.Subject).Text("Name");
}
