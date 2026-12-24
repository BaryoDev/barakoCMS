using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Grading.ReportCard;

namespace PhSchool.Module.Grading;

/// <summary>A report card as the records stand now, or why there is none.</summary>
/// <param name="Card">What it prints, with the results behind it.</param>
/// <param name="ForStaff">What somebody should look at before the card goes out. It is not printed and stops nothing.</param>
internal sealed record MadeCard(Answer<ReportCard> Card, IReadOnlyList<string> ForStaff);

/// <summary>Makes report cards from the records. It never looks at an account.</summary>
internal sealed class CardMaker(IQuerySession session)
{
    private readonly SchoolEntries _entries = new(session);
    private readonly GradeSheets _sheets = new(session);

    /// <param name="enrolment">The learner in one school year.</param>
    /// <param name="throughTerm">The last term on the card.</param>
    /// <param name="comment">Printed on the card.</param>
    /// <param name="ct">Stops the reads.</param>
    public async Task<MadeCard> MakeAsync(Content enrolment, int throughTerm, string? comment, CancellationToken ct)
    {
        var read = new EntryReader(enrolment, SchoolTypes.Enrolment);
        if (read.Reference("Section") is not { } sectionId || await session.LoadAsync<Content>(sectionId, ct) is not { } section)
        {
            return Refused("This learner is not in a section yet.");
        }

        var sheet = await _sheets.OfSectionAsync(section, null, ct);
        return sheet.Members.FirstOrDefault(m => m.Enrolment.Id == enrolment.Id.ToString()) is { } member
            ? (await OfAsync(sheet, [member], throughTerm, comment, ct))[enrolment.Id]
            : Refused("This learner has not been enrolled.");
    }

    /// <summary>The cards of some members of a section, by enrolment.</summary>
    public async Task<IReadOnlyDictionary<Guid, MadeCard>> OfAsync(
        GradeSheet sheet, IReadOnlyList<SectionMember> members, int throughTerm, string? comment, CancellationToken ct)
    {
        Guid[] enrolments = [.. members.Select(m => Guid.Parse(m.Enrolment.Id))];
        if (await _entries.ProfileAsync(ct) is not { } profile)
        {
            return enrolments.ToDictionary(e => e, _ => Refused("The school profile is not entered yet, and the card prints the name of the school."));
        }

        if (!sheet.Policy.IsGiven)
        {
            return enrolments.ToDictionary(e => e, _ => new MadeCard(sheet.Policy.NoAnswer<ReportCard>(), []));
        }

        var heading = new CardHeading(SchoolMapper.ToSchool(profile), new EntryReader(profile, SchoolTypes.Profile).Text("SchoolHead"), throughTerm, comment);
        var recorded = await new CardRecords(_entries).OfAsync(sheet, enrolments, ct);
        return members.Zip(enrolments).ToDictionary(m => m.Second, m => new CardDraft(sheet, heading, m.First.Learner, m.Second, recorded[m.Second]).Make());
    }

    private static MadeCard Refused(string why) => new(Answer<ReportCard>.Refused(why), []);
}
