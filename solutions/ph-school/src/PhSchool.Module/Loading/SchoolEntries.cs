using System.Globalization;
using System.Text.Json.Serialization;
using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Hooks;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Loading;

/// <summary>One posted entry with its place in the learner's ledger.</summary>
internal sealed record PostedEntry(int Sequence, Guid Enrolment, LedgerEntry Entry, Guid? Fee, Guid? Grant, bool AcceptedUsedReceipt);

/// <summary>Every posted entry of a learner in the order they were posted, and the due dates of one year.</summary>
internal sealed record LearnerBook(IReadOnlyList<PostedEntry> Posted, InstalmentPlan? Plan)
{
    public IReadOnlyList<LedgerEntry> Entries { get; } = [.. Posted.Select(p => p.Entry)];
}

/// <summary>One weighing and measuring of a learner.</summary>
internal sealed record HealthRecord(Guid Id, Guid Enrolment, DateOnly MeasuredOn, decimal WeightKg, decimal HeightCm, string? Remarks);

/// <summary>
/// Loads the entries of one school. A load that finds more than its bound is an error, never a
/// shorter answer.
/// </summary>
/// <remarks>A hook passes the session of its write, so it sees what the same transaction wrote before.</remarks>
internal sealed class SchoolEntries(IQuerySession session)
{
    // Far above anything real. They keep one request from loading without end.
    public const int MostInASection = 500;
    public const int MostPerLearner = 50;
    public const int MostInASchool = 20000;
    public const int MostInALedgerYear = 200000;
    private const int MostLedgerEntries = 2000;
    private const int MostRequirements = 200;

    private const string NotCleared = "coalesce(d.data -> 'Data' ->> 'Cleared', 'false') <> 'true'";

    /// <summary>The entries of a type whose reference field holds an id.</summary>
    public async Task<IReadOnlyList<Content>> PointingAtAsync(string type, string field, Guid id, int atMost, CancellationToken ct) =>
        await PointingAtAnyAsync(type, field, [id], atMost, ct);

    /// <summary>The entries a field of each entry points at. One that is gone is an error naming the entry that points at it.</summary>
    public async Task<IReadOnlyDictionary<Guid, Content>> TargetsAsync(IEnumerable<Content> entries, string field, CancellationToken ct)
    {
        var wanted = entries
            .Select(e => new EntryReader(e, e.ContentType))
            .Select(e => (From: e, Id: e.Reference(field)))
            .Where(w => w.Id is not null)
            .ToList();
        var found = (await session.LoadManyAsync<Content>(ct, wanted.Select(w => w.Id!.Value).Distinct().ToArray())).ToDictionary(c => c.Id);
        return wanted.FirstOrDefault(w => !found.ContainsKey(w.Id!.Value)) is { From: { } from }
            ? throw from.Unreadable(field, "points at no entry of this school")
            : found;
    }

    public async Task<IReadOnlyList<Enrolment>> EnrolmentsAsync(IReadOnlyList<Content> entries, CancellationToken ct)
    {
        var years = await TargetsAsync(entries, "SchoolYear", ct);
        return [.. entries.Select(e => SchoolMapper.ToEnrolment(e, years[new EntryReader(e, SchoolTypes.Enrolment).RequiredReference("SchoolYear")]))];
    }

    public async Task<IReadOnlyList<Enrolment>> EnrolmentsOfAsync(Guid learner, CancellationToken ct) =>
        await EnrolmentsAsync(await PointingAtAsync(SchoolTypes.Enrolment, "Learner", learner, MostPerLearner, ct), ct);

    /// <summary>A learner's enrolments with their sections, with what cannot be read told in <paramref name="left"/>.</summary>
    public async Task<IReadOnlyList<(Enrolment Enrolment, Section? Section)>> ReadableEnrolmentsOfAsync(Guid learner, ICollection<NotReadable> left, CancellationToken ct)
    {
        var read = new List<(Enrolment, Section?)>();
        foreach (var entry in await PointingAtAsync(SchoolTypes.Enrolment, "Learner", learner, MostPerLearner, ct))
        {
            try
            {
                var enrolment = (await EnrolmentsAsync([entry], ct))[0];
                read.Add((enrolment, enrolment.SectionId is { } id ? (await SectionsAsync([entry], ct))[Guid.Parse(id)] : null));
            }
            catch (UnreadableRecordException e)
            {
                left.Add(new NotReadable(entry.Id, entry.ContentType, e.Message));
            }
        }

        return read;
    }

    public async Task<IReadOnlyDictionary<Guid, Section>> SectionsAsync(IEnumerable<Content> enrolments, CancellationToken ct)
    {
        var sections = await TargetsAsync(enrolments, "Section", ct);
        var years = await TargetsAsync(sections.Values, "SchoolYear", ct);
        return sections.ToDictionary(
            s => s.Key,
            s => SchoolMapper.ToSection(s.Value, years[new EntryReader(s.Value, SchoolTypes.Section).RequiredReference("SchoolYear")]));
    }

    public Task<IReadOnlyList<Content>> RequirementsAsync(Guid schoolYear, CancellationToken ct) =>
        PointingAtAsync(SchoolTypes.DocumentRequirement, "SchoolYear", schoolYear, MostRequirements, ct);

    /// <summary>Every entry of a learner's ledger, all years, in the order they were posted.</summary>
    public async Task<IReadOnlyList<PostedEntry>> LedgerOfAsync(Guid learner, CancellationToken ct) =>
        await LedgerAsync(await EnrolmentsOfAsync(learner, ct), MostLedgerEntries, ct);

    /// <summary>The ledger entries of some enrolments. Those of one learner come in the order they were posted.</summary>
    public async Task<IReadOnlyList<PostedEntry>> LedgerAsync(IReadOnlyList<Enrolment> enrolments, int atMost, CancellationToken ct)
    {
        var byId = enrolments.ToDictionary(e => Guid.Parse(e.Id));
        var entries = await PointingAtAnyAsync(SchoolTypes.LedgerEntry, "Enrolment", [.. byId.Keys], atMost, ct);
        return
        [
            .. entries
                .Select(e => ToPosted(e, byId[new EntryReader(e, SchoolTypes.LedgerEntry).RequiredReference("Enrolment")]))
                .OrderBy(e => e.Sequence),
        ];
    }

    public static PostedEntry ToPosted(Content entry, Enrolment enrolment)
    {
        var read = new EntryReader(entry, SchoolTypes.LedgerEntry);
        return new PostedEntry(
            read.RequiredInt("Sequence"), read.RequiredReference("Enrolment"), SchoolMapper.ToLedgerEntry(entry, enrolment), read.Reference("Fee"), read.Reference("Grant"),
            read.YesNo(ReceiptNumbers.Accept) ?? false);
    }

    /// <summary>
    /// The instalments of a learner's enrolments in one year as one plan, or null when none was made. A
    /// learner who came back has two enrolments and still one account.
    /// </summary>
    public async Task<InstalmentPlan?> InstalmentPlanAsync(IReadOnlyList<Enrolment> enrolments, CancellationToken ct)
    {
        var found = await PointingAtAnyAsync(SchoolTypes.Instalment, "Enrolment", [.. enrolments.Select(e => Guid.Parse(e.Id))], MostPerLearner * 2, ct);
        return ToPlan(found.Select(e => new EntryReader(e, SchoolTypes.Instalment)));
    }

    /// <summary>What the statements of many learners are built from, by learner.</summary>
    public async Task<IReadOnlyDictionary<string, LearnerBook>> BooksAsync(Guid[] learners, SchoolYear year, CancellationToken ct)
    {
        var enrolments = await EnrolmentsAsync(await PointingAtAnyAsync(SchoolTypes.Enrolment, "Learner", learners, MostInALedgerYear, ct), ct);
        var ledger = (await LedgerAsync(enrolments, MostInALedgerYear, ct)).ToLookup(p => p.Entry.LearnerId);
        var learnerOf = enrolments.Where(e => e.SchoolYear == year).ToDictionary(e => Guid.Parse(e.Id), e => e.LearnerId);
        var instalments = (await PointingAtAnyAsync(SchoolTypes.Instalment, "Enrolment", [.. learnerOf.Keys], MostInALedgerYear, ct))
            .Select(e => new EntryReader(e, SchoolTypes.Instalment))
            .ToLookup(e => learnerOf[e.RequiredReference("Enrolment")]);
        return learners.Select(l => l.ToString()).ToDictionary(l => l, l => new LearnerBook([.. ledger[l]], ToPlan(instalments[l])));
    }

    private static InstalmentPlan? ToPlan(IEnumerable<EntryReader> instalments)
    {
        var ordered = instalments
            .Select(e => new Instalment(e.RequiredInt("Number"), e.RequiredDate("DueOn"), e.RequiredPesos("Amount")))
            .OrderBy(i => i.DueDate)
            .ThenBy(i => i.Number)
            .ToList();
        var first = ordered is [{ Number: 0 }, ..] ? 0 : 1;
        return ordered.Count == 0 ? null : new InstalmentPlan([.. ordered.Select((instalment, i) => instalment with { Number = first + i })]);
    }

    /// <summary>The grade levels other than its own that an enrolment's learner has a standing charge for in the same school year, by enrolment.</summary>
    public async Task<ILookup<string, GradeLevel>> OtherGradesChargedAsync(IReadOnlyList<(Enrolment Enrolment, IReadOnlyList<PostedEntry> Ledger)> accounts, CancellationToken ct)
    {
        var charges = accounts.SelectMany(a =>
        {
            var standing = Statements.LiveEntries(a.Ledger.Select(p => p.Entry)).Where(e => e.Kind == LedgerEntryKind.Charge && e.SchoolYear == a.Enrolment.SchoolYear).Select(e => e.Id).ToHashSet();
            return a.Ledger.Where(p => p.Fee is not null && standing.Contains(p.Entry.Id)).Select(p => (a.Enrolment, Posted: p));
        }).ToList();
        var fees = await FeesAsync(charges.Select(c => c.Posted), ct);
        return charges
            .Where(c => fees.ContainsKey(c.Posted.Fee!.Value))
            .Select(c => (c.Enrolment, Grade: new EntryReader(fees[c.Posted.Fee!.Value], SchoolTypes.FeeScheduleLine).RequiredGradeLevel("GradeLevel")))
            .Where(c => c.Grade != c.Enrolment.GradeLevel)
            .Distinct()
            .OrderBy(c => c.Grade.Value)
            .ToLookup(c => c.Enrolment.Id, c => c.Grade);
    }

    /// <summary>The fee schedule lines the entries were charged from.</summary>
    public async Task<IReadOnlyDictionary<Guid, Content>> FeesAsync(IEnumerable<PostedEntry> ledger, CancellationToken ct) =>
        (await session.LoadManyAsync<Content>(ct, ledger.Select(p => p.Fee).OfType<Guid>().Distinct().ToArray())).ToDictionary(f => f.Id);

    /// <summary>The entries of a type whose text field holds a value, in the order they were made.</summary>
    public async Task<IReadOnlyList<Content>> HoldingAsync(string type, string field, string value, int atMost, CancellationToken ct)
    {
        var found = await session.Query<Content>()
            .Where(c => c.ContentType == type && c.MatchesSql($"{EntrySql.Text(field)} = ?", value))
            .OrderBy(c => c.CreatedAt)
            .Take(atMost + 1)
            .ToListAsync(ct);
        return found.Count <= atMost
            ? found
            : throw new UnreadableRecordException($"More than {atMost} {type} entries were found, so the answer would be incomplete.");
    }

    /// <summary>The school year that starts in a calendar year, or null.</summary>
    public async Task<Content?> YearAsync(int startYear, CancellationToken ct) =>
        await session.Query<Content>()
            .Where(c => c.ContentType == SchoolTypes.SchoolYear && c.MatchesSql("d.data -> 'Data' ->> 'StartYear' = ?", startYear.ToString(CultureInfo.InvariantCulture)))
            .SingleOrDefaultAsync(ct);

    /// <summary>What the school says about itself, or null when nobody has entered it.</summary>
    public async Task<Content?> ProfileAsync(CancellationToken ct) =>
        await session.Query<Content>().Where(c => c.ContentType == SchoolTypes.Profile).SingleOrDefaultAsync(ct);

    public async Task<IReadOnlyList<Enrolment>> EnrolmentsOfYearAsync(Guid year, CancellationToken ct) =>
        await EnrolmentsAsync(await PointingAtAsync(SchoolTypes.Enrolment, "SchoolYear", year, MostInASchool, ct), ct);

    /// <summary>The measurings of some enrolments, oldest first. The caller has to be one who may read them.</summary>
    public async Task<IReadOnlyList<HealthRecord>> HealthRecordsAsync(IEnumerable<Guid> enrolments, CancellationToken ct) =>
        InOrder((await HealthEntriesAsync(enrolments, ct)).Select(SchoolMapper.ToHealthRecord));

    /// <summary>The same for one learner's page, with what cannot be read told in <paramref name="left"/>.</summary>
    public async Task<IReadOnlyList<HealthRecord>> ReadableHealthRecordsAsync(IEnumerable<Guid> enrolments, ICollection<NotReadable> left, CancellationToken ct) =>
        InOrder(ReadableEntries.Read(await HealthEntriesAsync(enrolments, ct), SchoolMapper.ToHealthRecord, left));

    private Task<IReadOnlyList<Content>> HealthEntriesAsync(IEnumerable<Guid> enrolments, CancellationToken ct) =>
        PointingAtAnyAsync(SchoolTypes.HealthRecord, "Enrolment", [.. enrolments], MostInASchool, ct);

    private static IReadOnlyList<HealthRecord> InOrder(IEnumerable<HealthRecord> records) => [.. records.OrderBy(r => r.MeasuredOn).ThenBy(r => r.Id)];

    /// <summary>The attendance entries of a section in one month, without the cleared ones.</summary>
    public Task<IReadOnlyList<Content>> AttendanceOfMonthAsync(Guid section, DateOnly month, CancellationToken ct)
    {
        var first = new DateOnly(month.Year, month.Month, 1);
        return AttendanceAsync(section, first, first.AddMonths(1).AddDays(-1), withCleared: false, ct);
    }

    /// <summary>The attendance entries of a section from one day to another.</summary>
    public async Task<IReadOnlyList<Content>> AttendanceAsync(Guid section, DateOnly from, DateOnly to, bool withCleared, CancellationToken ct)
    {
        var atMost = MostInASection * (to.DayNumber - from.DayNumber + 1);
        var found = await session.Query<Content>()
            .Where(c => c.ContentType == SchoolTypes.AttendanceDay && c.MatchesSql(
                "d.data -> 'Data' ->> 'Section' = ? and d.data -> 'Data' ->> 'Day' >= ? and d.data -> 'Data' ->> 'Day' <= ?" + (withCleared ? string.Empty : " and " + NotCleared),
                section.ToString(), Day(from), Day(to)))
            .Take(atMost + 1)
            .ToListAsync(ct);
        return found.Count <= atMost ? found : throw new UnreadableRecordException($"More than {atMost} attendance entries were found for these days.");
    }

    /// <summary>
    /// Days marked and days present for each month. It is counted in the database, because a school year
    /// is one entry for each learner and day. A late learner was present.
    /// </summary>
    public async Task<IReadOnlyList<MonthlyAttendance>> MonthlyAttendanceAsync(IReadOnlyList<Enrolment> enrolments, CancellationToken ct)
    {
        var byId = enrolments.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
        // Written out, so nothing adds the tenant for us.
        var sql = $"""
            select jsonb_build_object('Enrolment', m.enrolment, 'Month', m.month, 'Days', count(*), 'Present', count(*) filter (where m.mark <> 'absent'))
            from (select d.data -> 'Data' ->> 'Enrolment' as enrolment, left(d.data -> 'Data' ->> 'Day', 7) as month, d.data -> 'Data' ->> 'Mark' as mark
                  from {session.DocumentStore.Options.DatabaseSchemaName}.mt_doc_contents d
                  where d.tenant_id = ? and d.data ->> 'ContentType' = ? and d.data -> 'Data' ->> 'Enrolment' = ANY(?) and {NotCleared}) m
            group by m.enrolment, m.month
            """;
        var rows = await session.QueryAsync<MonthRow>(sql, ct, session.TenantId, SchoolTypes.AttendanceDay, byId.Keys.ToArray());
        return
        [
            .. rows.Select(r => new MonthlyAttendance(
                byId[r.Enrolment].LearnerId, byId[r.Enrolment].SchoolYear, DateOnly.ParseExact($"{r.Month}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture), r.Days, r.Present)),
        ];
    }

    /// <summary>The days marked for some enrolments from one day to another, whatever section marked them. An enrolment without any is left out.</summary>
    public async Task<IReadOnlyDictionary<Guid, MarkedDays>> MarkedDaysAsync(Guid[] enrolments, DateOnly from, DateOnly to, CancellationToken ct)
    {
        // Written out, so nothing adds the tenant for us.
        var sql = $"""
            select jsonb_build_object('Enrolment', m.enrolment, 'Days', count(*), 'Absent', count(*) filter (where m.mark = 'absent'), 'Late', count(*) filter (where m.mark = 'late'))
            from (select d.data -> 'Data' ->> 'Enrolment' as enrolment, d.data -> 'Data' ->> 'Mark' as mark
                  from {session.DocumentStore.Options.DatabaseSchemaName}.mt_doc_contents d
                  where d.tenant_id = ? and d.data ->> 'ContentType' = ? and d.data -> 'Data' ->> 'Enrolment' = ANY(?)
                    and d.data -> 'Data' ->> 'Day' >= ? and d.data -> 'Data' ->> 'Day' <= ? and {NotCleared}) m
            group by m.enrolment
            """;
        var rows = await session.QueryAsync<DaysRow>(
            sql, ct, session.TenantId, SchoolTypes.AttendanceDay, enrolments.Select(e => e.ToString()).ToArray(),
            Day(from), Day(to));
        return rows.ToDictionary(r => Guid.Parse(r.Enrolment), r => new MarkedDays(r.Days, r.Absent, r.Late));
    }

    /// <summary>Entries by their id. One that is gone is left out.</summary>
    public async Task<IReadOnlyDictionary<Guid, Content>> LoadAsync(IEnumerable<Guid> ids, CancellationToken ct) =>
        (await session.LoadManyAsync<Content>(ct, ids.Distinct().ToArray())).ToDictionary(c => c.Id);

    /// <summary>The enrolments that were in a section and are in another one now, as far as the move was recorded.</summary>
    public async Task<IReadOnlyList<Content>> MovedFromAsync(Guid section, CancellationToken ct)
    {
        var found = await session.Query<Content>()
            .Where(c => c.ContentType == SchoolTypes.Enrolment && c.MatchesSql(
                "d.data -> 'Data' ->> 'SectionsBefore' LIKE ? AND coalesce(d.data -> 'Data' ->> 'Section', '') <> ?", SectionMoves.Mention(section), section.ToString()))
            .OrderBy(c => c.Id)
            .Take(MostInASection + 1)
            .ToListAsync(ct);
        return found.Count <= MostInASection ? found : throw new UnreadableRecordException($"More than {MostInASection} learners left one section.");
    }

    /// <summary>Which class has records behind a grade about which enrolment, without what was cancelled or cleared.</summary>
    /// <param name="field">Class or Enrolment, whichever the ids are.</param>
    /// <param name="ids">The classes or enrolments asked about.</param>
    /// <param name="ct">Stops the read.</param>
    public async Task<IReadOnlyList<(Guid Class, Guid Enrolment)>> RecordsOfClassesAsync(string field, Guid[] ids, CancellationToken ct)
    {
        // Written out, so nothing adds the tenant for us.
        var sql = $"""
            select distinct jsonb_build_object('Class', d.data -> 'Data' ->> 'Class', 'Enrolment', d.data -> 'Data' ->> 'Enrolment')
            from {session.DocumentStore.Options.DatabaseSchemaName}.mt_doc_contents d
            where d.tenant_id = ? and d.data ->> 'ContentType' = ANY(?) and {EntrySql.Text(field)} = ANY(?)
              and {NotCleared} and coalesce(d.data -> 'Data' ->> 'Cancelled', 'false') <> 'true'
            """;
        var rows = await session.QueryAsync<RecordRow>(sql, ct, session.TenantId, SchoolTypes.RecordsOfLearners, ids.Select(i => i.ToString()).ToArray());
        return [.. rows.Select(r => (Guid.Parse(r.Class), Guid.Parse(r.Enrolment))).Order()];
    }

    /// <summary>What a class has of a type about one learner.</summary>
    public async Task<IReadOnlyList<Content>> OfClassAndLearnerAsync(string type, Guid taught, Guid enrolment, CancellationToken ct)
    {
        const int atMost = 2000;
        var found = await session.Query<Content>()
            .Where(c => c.ContentType == type && c.MatchesSql(
                "d.data -> 'Data' ->> 'Class' = ? AND d.data -> 'Data' ->> 'Enrolment' = ?", taught.ToString(), enrolment.ToString()))
            .Take(atMost + 1)
            .ToListAsync(ct);
        return found.Count <= atMost ? found : throw new UnreadableRecordException($"More than {atMost} {type} entries were found for one learner in one class.");
    }

    public Task<bool> AnyPointsAtAsync(string type, string field, Guid id, CancellationToken ct)
    {
        var value = id.ToString();
        return session.Query<Content>().Where(c => c.ContentType == type && c.MatchesSql($"{EntrySql.Text(field)} = ?", value)).AnyAsync(ct);
    }

    /// <summary>The entries of a type whose reference field holds any of some ids.</summary>
    public async Task<IReadOnlyList<Content>> PointingAtAnyAsync(string type, string field, Guid[] ids, int atMost, CancellationToken ct)
    {
        var values = ids.Select(i => i.ToString()).ToArray();
        // Said as the index on the field says it, or a plan made without the ids cannot use it.
        var there = EntryIndexes.Has(field, out var has) ? $"{has} and " : string.Empty;
        var found = await session.Query<Content>()
            .Where(c => c.ContentType == type && c.MatchesSql($"{there}{EntrySql.Text(field)} = ANY(?)", (object)values))
            .OrderBy(c => c.Id)
            .Take(atMost + 1)
            .ToListAsync(ct);
        return found.Count <= atMost
            ? found
            : throw new UnreadableRecordException($"More than {atMost} {type} entries were found, so the answer would be incomplete.");
    }

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private sealed class RecordRow
    {
        [JsonPropertyName("Class")]
        public string Class { get; set; } = string.Empty;

        [JsonPropertyName("Enrolment")]
        public string Enrolment { get; set; } = string.Empty;
    }

    private sealed class DaysRow
    {
        [JsonPropertyName("Enrolment")]
        public string Enrolment { get; set; } = string.Empty;

        [JsonPropertyName("Days")]
        public int Days { get; set; }

        [JsonPropertyName("Absent")]
        public int Absent { get; set; }

        [JsonPropertyName("Late")]
        public int Late { get; set; }
    }

    private sealed class MonthRow
    {
        [JsonPropertyName("Enrolment")]
        public string Enrolment { get; set; } = string.Empty;

        [JsonPropertyName("Month")]
        public string Month { get; set; } = string.Empty;

        [JsonPropertyName("Days")]
        public int Days { get; set; }

        [JsonPropertyName("Present")]
        public int Present { get; set; }
    }
}
