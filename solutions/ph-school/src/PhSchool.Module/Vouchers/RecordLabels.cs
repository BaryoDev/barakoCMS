using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Vouchers;

/// <summary>
/// Names for the records a check found. The rules write ids and never a name, so that nothing about a child
/// is in their text. A person needs the name, and gets it only for a learner they may read.
/// </summary>
internal sealed partial class RecordLabels(IQuerySession session, SchoolEntries entries, SchoolCaller caller)
{
    private const string Unseen = "a learner";
    private const string Unknown = "a record that is not here";

    private readonly Dictionary<Guid, string?> _names = [];
    private readonly Dictionary<Guid, (string? Label, string InText)> _labels = [];

    /// <summary>Loads what the findings point at. A record of another school is not found, as if it never was.</summary>
    public async Task ReadAsync(ClaimsPrincipal user, IReadOnlyList<VoucherFinding> findings, CancellationToken ct)
    {
        Guid[] ids =
        [
            .. findings.SelectMany(f => f.Records.Select(r => r.Id).Concat(Ids().Matches($"{f.Problem} {f.Evidence} {f.Action}").Select(m => m.Value)))
                .Select(id => Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty)
                .Where(id => id != Guid.Empty)
                .Distinct(),
        ];
        var found = await session.LoadManyAsync<Content>(ct, ids);
        var byType = found.ToLookup(c => c.ContentType);
        var owned = byType[SchoolTypes.SubsidyGrant].Concat(byType[SchoolTypes.LedgerEntry]).ToList();
        var enrolments = new Dictionary<Guid, Content>(await entries.TargetsAsync(owned, "Enrolment", ct));
        foreach (var enrolment in byType[SchoolTypes.Enrolment])
        {
            enrolments[enrolment.Id] = enrolment;
        }

        var years = await entries.TargetsAsync(enrolments.Values, "SchoolYear", ct);
        var bills = await entries.TargetsAsync(byType[SchoolTypes.BillingLine], "Statement", ct);
        await NameAsync(user, [.. enrolments.Values, .. byType[SchoolTypes.BillingLine], .. byType[SchoolTypes.TransferRecord]], byType[SchoolTypes.Learner], ct);

        foreach (var entry in found)
        {
            _labels[entry.Id] = Label(new EntryReader(entry, entry.ContentType), enrolments, years, bills);
        }
    }

    /// <summary>What a person calls the record, or null when it is not here or says only whose it is and the caller may not know.</summary>
    public string? Of(RecordRef record) => !Guid.TryParse(record.Id, out var id) ? record.Id : _labels.GetValueOrDefault(id).Label;

    /// <summary>A sentence of the rules with the labels in the place of the ids.</summary>
    public string InWords(string sentence) => Ids().Replace(sentence, m =>
    {
        var words = _labels.TryGetValue(Guid.Parse(m.Value), out var known) ? known.InText : Unknown;
        // A name can end in an initial, whose full stop also ends the sentence.
        return words.EndsWith('.') && sentence.AsSpan(m.Index + m.Length).StartsWith(".") ? words[..^1] : words;
    });

    private async Task NameAsync(ClaimsPrincipal user, IReadOnlyList<Content> owned, IEnumerable<Content> learners, CancellationToken ct)
    {
        Guid[] ids = [.. owned.Select(o => new EntryReader(o, o.ContentType).Reference("Learner")).OfType<Guid>().Distinct()];
        foreach (var learner in (await session.LoadManyAsync<Content>(ct, ids)).Concat(learners).DistinctBy(l => l.Id))
        {
            _names[learner.Id] = await caller.MayAsync(user, "read", learner, ct) ? PersonNames.Display(SchoolMapper.ToLearner(learner)) : null;
        }
    }

    private (string? Label, string InText) Label(
        EntryReader read, Dictionary<Guid, Content> enrolments, IReadOnlyDictionary<Guid, Content> years, IReadOnlyDictionary<Guid, Content> bills)
    {
        EntryReader OfEnrolment() => new(enrolments[read.RequiredReference("Enrolment")], SchoolTypes.Enrolment);
        switch (read.ContentType)
        {
            case SchoolTypes.Learner:
                return Whose(read.EntryId, null);
            case SchoolTypes.Enrolment:
                var year = SchoolMapper.ToSchoolYear(years[read.RequiredReference("SchoolYear")]);
                return Whose(read.RequiredReference("Learner"), $"Grade {read.RequiredInt("GradeLevel")}, {year}");
            case SchoolTypes.SubsidyGrant:
                return Whose(OfEnrolment().RequiredReference("Learner"), read.Text("Program"));
            case SchoolTypes.LedgerEntry:
                return Whose(OfEnrolment().RequiredReference("Learner"), $"reference {read.Text("ReferenceNumber")}, {read.RequiredDate("EntryDate").ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
            case SchoolTypes.BillingLine:
                return Whose(read.RequiredReference("Learner"), $"bill {new EntryReader(bills[read.RequiredReference("Statement")], SchoolTypes.BillingStatement).Text("Number")}");
            case SchoolTypes.TransferRecord:
                return Whose(read.RequiredReference("Learner"), $"Grade {read.RequiredInt("GradeLevel")} at another school");
            case SchoolTypes.BillingStatement:
                // The sentences already say that it is a bill.
                var number = read.RequiredText("Number");
                return ($"bill {number}", number);
            case SchoolTypes.Section:
                return (read.RequiredText("Name"), read.RequiredText("Name"));
            default:
                return (null, Unknown);
        }
    }

    private (string? Label, string InText) Whose(Guid learner, string? more)
    {
        var name = _names.GetValueOrDefault(learner);
        var rest = more is null ? string.Empty : $" ({more})";
        return (name is null ? more : name + rest, (name ?? Unseen) + rest);
    }

    [GeneratedRegex("[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}")]
    private static partial Regex Ids();
}
