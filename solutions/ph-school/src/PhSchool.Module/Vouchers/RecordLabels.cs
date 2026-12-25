using System.Globalization;
using System.Text.RegularExpressions;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Forms;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Vouchers;

/// <summary>
/// Names for the records a check found. The rules write ids and never a name, so that nothing about a child
/// is in their text. A person needs the name, and gets it only for a learner they may read.
/// </summary>
internal sealed partial class RecordLabels(IQuerySession session, SchoolEntries entries, SchoolCaller caller, LearnerSight sight)
{
    private const string Unseen = "a learner";
    private const string Unknown = "a record that is not here";

    private readonly Dictionary<Guid, string?> _names = [];
    private readonly Dictionary<Guid, (string? Label, string InText)> _labels = [];

    /// <summary>Loads what the findings point at. A record of another school is not found, as if it never was.</summary>
    public async Task ReadAsync(HttpContext http, IReadOnlyList<VoucherFinding> findings, CancellationToken ct)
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
        await NameAsync(http, [.. enrolments.Values, .. byType[SchoolTypes.BillingLine], .. byType[SchoolTypes.TransferRecord]], byType[SchoolTypes.Learner], ct);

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

    private async Task NameAsync(HttpContext http, IReadOnlyList<Content> owned, IEnumerable<Content> learners, CancellationToken ct)
    {
        Guid[] ids = [.. owned.Select(o => new EntryReader(o, o.ContentType).Reference("Learner")).OfType<Guid>().Distinct()];
        foreach (var learner in (await session.LoadManyAsync<Content>(ct, ids)).Concat(learners).DistinctBy(l => l.Id))
        {
            _names[learner.Id] = await caller.MayAsync(http.User, "read", learner, ct) ? PersonNames.Display(SchoolMapper.ToLearner(learner)) : null;
        }

        await TellApartAsync(http, ct);
    }

    /// <summary>Two learners may go by one name. The other one need not be in any finding, so the whole school is looked at.</summary>
    private async Task TellApartAsync(HttpContext http, CancellationToken ct)
    {
        var named = _names.Values.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (named.Count == 0)
        {
            return;
        }

        var school = await session.Query<Content>().Where(c => c.ContentType == SchoolTypes.Learner).OrderBy(c => c.Id).Take(SchoolEntries.MostInASchool).ToListAsync(ct);
        List<Namesakes.Shown> shown = [];
        foreach (var same in school.Select(l => (Entry: l, Name: NameOf(l))).Where(l => l.Name is not null && named.Contains(l.Name)).GroupBy(l => l.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            foreach (var (entry, name) in same)
            {
                var seen = await sight.AsShownAsync(entry, http, ct);
                shown.Add(new Namesakes.Shown(entry.Id.ToString(), name!, seen.Date("BirthDate"), seen.Text("Lrn")));
            }
        }

        foreach (var (id, label) in Namesakes.TellApart(shown, id => $"record {id[^4..]}"))
        {
            var learner = Guid.Parse(id);
            if (_names.GetValueOrDefault(learner) is not null)
            {
                _names[learner] = label;
            }
        }
    }

    private static string? NameOf(Content learner)
    {
        try
        {
            return PersonNames.Display(SchoolMapper.ToLearner(learner));
        }
        catch (UnreadableRecordException)
        {
            // A learner who is in no finding does not stop the check.
            return null;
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
