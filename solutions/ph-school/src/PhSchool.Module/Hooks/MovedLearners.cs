using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>What a class may still write about a learner who came from another section or went to one.</summary>
internal sealed class MovedLearners(IDocumentSession session)
{
    private readonly SchoolEntries _entries = new(session);

    // Many scores of one class are saved in one request.
    private readonly Dictionary<Guid, bool> _hasEarlier = [];
    private readonly Dictionary<Guid, GradeSheet> _sheets = [];

    /// <summary>True for a learner who is not in the section of the class, or who left the school.</summary>
    public static bool IsAway(EntryReader taught, EntryReader enrolment) =>
        enrolment.Reference("Section") != taught.RequiredReference("Section") || enrolment.Date("LeftOn") is not null;

    /// <summary>
    /// What a class writes about somebody who is away can change a grade in another class. Holding the year keeps every
    /// term as locked or open as it is, and it has to be held before a class is.
    /// </summary>
    public async Task HoldForAsync(EntryReader taught, IEnumerable<EntryReader> enrolments, CancellationToken ct)
    {
        if (enrolments.FirstOrDefault(e => IsAway(taught, e)) is { } away)
        {
            await TermStates.HoldYearAsync(session, away.RequiredReference("SchoolYear"), ct);
        }
    }

    /// <summary>Why nothing is recorded about an assessment for this learner, or null.</summary>
    public async Task<string?> SeatProblemAsync(EntryReader taught, EntryReader enrolment, EntryReader item, CancellationToken ct)
    {
        var section = taught.RequiredReference("Section");
        if (enrolment.Reference("Section") != section)
        {
            if (SectionMoves.LeftOn(enrolment, section) is not { } on)
            {
                return "The learner is not in the section of this class.";
            }

            if (item.RequiredDate("GivenOn") >= on)
            {
                return $"The learner left this section on {on.InWords()}, before this was given.";
            }
        }

        return await LockedProblemAsync(taught, enrolment, item.RequiredReference("Term"), ct);
    }

    /// <summary>Why no rating is recorded for this learner in a term, or null. The section they left can still correct one of a term they were there in.</summary>
    public async Task<string?> RatingProblemAsync(EntryReader taught, EntryReader enrolment, SheetTerm term, CancellationToken ct)
    {
        var section = taught.RequiredReference("Section");
        if (enrolment.Reference("Section") != section)
        {
            if (SectionMoves.LeftOn(enrolment, section) is not { } on)
            {
                return "The learner is not in the section of this class.";
            }

            if (term.StartsOn >= on)
            {
                return $"The learner left this section on {on.InWords()}, before this term began.";
            }
        }

        return await LockedProblemAsync(taught, enrolment, term.Id, ct);
    }

    /// <summary>Why a class changes nothing in this term about a learner who is in another section now, or null.</summary>
    public async Task<string?> LockedProblemAsync(EntryReader taught, EntryReader enrolment, Guid term, CancellationToken ct) =>
        IsAway(taught, enrolment) && await IsLockedWhereTheyAreAsync(taught, enrolment, term, ct)
            ? "This term is locked in the section the learner is in now. It has to be reopened there first, with a reason."
            : null;

    /// <summary>Why a class records nothing for a term whose grade came with the learner, or null.</summary>
    public async Task<string?> BroughtProblemAsync(EntryReader taught, EntryReader enrolment, Guid term, CancellationToken ct)
    {
        if (!_hasEarlier.TryGetValue(enrolment.EntryId, out var hasEarlier))
        {
            var entry = await _entries.LoadAsync([enrolment.EntryId], ct);
            _hasEarlier[enrolment.EntryId] = hasEarlier = (await new EarlierRecords(_entries).OfAsync([.. entry.Values], ct)).Count > 0;
        }

        if (!hasEarlier)
        {
            return null;
        }

        if (!_sheets.TryGetValue(taught.EntryId, out var sheet))
        {
            var section = await session.LoadAsync<Content>(taught.RequiredReference("Section"), ct);
            _sheets[taught.EntryId] = sheet = await new GradeSheets(session).OfSectionAsync(section!, taught.EntryId, ct);
        }

        return sheet.Terms.FirstOrDefault(t => t.Id == term) is { } asked
            && sheet.TermOf(sheet.Classes.Single(), enrolment.EntryId, asked) is { Decision: null, From: { } from }
                ? $"The grade for this term was locked in {from.Section} and came with the learner, so nothing is recorded for it here."
                : null;
    }

    private async Task<bool> IsLockedWhereTheyAreAsync(EntryReader taught, EntryReader enrolment, Guid term, CancellationToken ct)
    {
        var stays = (await _entries.PointingAtAsync(SchoolTypes.Enrolment, "Learner", enrolment.RequiredReference("Learner"), SchoolEntries.MostPerLearner, ct))
            .Select(e => new EntryReader(e, SchoolTypes.Enrolment))
            .Where(e => e.SameAs(enrolment, "SchoolYear") && (e.EntryId == enrolment.EntryId || e.Date("LeftOn") is null));
        Guid[] sections = [.. stays.Select(e => e.Reference("Section")).OfType<Guid>().Where(s => s != taught.RequiredReference("Section")).Distinct()];
        var classes = await _entries.PointingAtAnyAsync(SchoolTypes.Class, "Section", sections, SchoolEntries.MostInASection, ct);
        var own = await _entries.LoadAsync([taught.EntryId], ct);
        var read = await SheetClasses.ReadAsync(_entries, [.. classes, .. own.Values], new(0), ct);
        var same = read.Single(c => c.Id == taught.EntryId);
        Guid[] others = [.. read.Where(c => c.Id != same.Id && c.TeachesSameAs(same)).Select(c => c.Id)];
        return (await TermStates.OfAsync(_entries, others, ct)).Any(s => s.Key.Term == term && s.Value.Locked);
    }
}

/// <summary>Recorded for the class the learner is in now, or for the last class of a learning area their section does not teach.</summary>
internal sealed class MovedTermDecisionHook(IDocumentSession session, TimeProvider clock) : GradeHook(session)
{
    public const string NothingToDecide = "No other class has records of this learner for this term, so there is nothing to decide.";

    private readonly IDocumentSession _session = session;

    public override string ContentType => SchoolTypes.MovedTermDecision;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var taught = await HoldClassAsync(context, entry, ct);
        List<string> errors = [.. await SavedMeanwhileAsync(context, ct), .. Moved(context, entry, "Class", "Term", "Enrolment")];
        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        if (enrolment.Reference("Section") is not { } sectionId || await _session.LoadAsync<Content>(sectionId, ct) is not { } section)
        {
            return [.. errors, "The learner is in no section."];
        }

        var sheet = await new GradeSheets(_session).OfSectionAsync(section, null, ct);
        var isHere = taught.RequiredReference("Section") == sectionId;
        errors.AddRange(isHere ? await TermProblemsAsync(context, taught, entry, ct) : []);
        if (sheet.Terms.FirstOrDefault(t => t.Id == entry.RequiredReference("Term")) is not { } term)
        {
            return [.. errors, "The term belongs to another school year than the class."];
        }

        var asked = isHere ? sheet.Classes.Single(c => c.Id == taught.EntryId) : sheet.NotTaughtHere(enrolment.EntryId).Find(c => c.Id == taught.EntryId);
        errors.AddRange(asked is null
            ? ["The learner is not in the section of this class, and their section teaches the same learning area. Record it for that class."]
            : Problems(context, entry, sheet, asked, enrolment.EntryId, term, isHere));
        context.Data["By"] = context.UserId.ToString();
        context.Data["At"] = clock.Now();
        return errors;
    }

    private static IEnumerable<string> Problems(
        IContentHookContext context, EntryReader entry, GradeSheet sheet, SheetClass taught, Guid enrolment, SheetTerm term, bool isHere)
    {
        var before = sheet.EarlierIn(taught, enrolment, term);
        if (before.Count == 0)
        {
            return [NothingToDecide];
        }

        if (isHere && sheet.WithoutDecision(taught, enrolment, term).From is { } from)
        {
            return [$"The grade for this term was locked in {from.Section} and came with the learner. It counts here as it is."];
        }

        var choice = entry.RequiredChoice("Choice", Choices.MovedTermChoices);
        if ((choice == MovedTermChoice.NotCounted) == isHere && choice != MovedTermChoice.EarlierSection)
        {
            return [isHere ? $"The section teaches this learning area, so some of the {sheet.Records} have to count." : "The section the learner is in now does not teach this learning area."];
        }

        if (choice == MovedTermChoice.BothSections && sheet.IsDescriptive)
        {
            return ["Descriptive ratings are not put together. Decide which of them counts."];
        }

        if (choice != MovedTermChoice.EarlierSection)
        {
            context.Data.Remove("FromClass");
            return [];
        }

        if (entry.Reference("FromClass") is null && before is [var only])
        {
            context.Data["FromClass"] = only.Class.Id.ToString();
            return [];
        }

        return before.Any(e => e.Class.Id == entry.Reference("FromClass"))
            ? []
            : [$"Field 'FromClass' names the class that counts: {string.Join(" or ", before.Select(e => $"{e.Class.Id} of {e.Section}"))}."];
    }
}
