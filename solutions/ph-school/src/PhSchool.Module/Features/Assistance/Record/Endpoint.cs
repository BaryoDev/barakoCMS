using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features.Learners;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Module.Vouchers;
using PhSchool.Rules;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Features.Assistance.Record;

/// <summary>
/// GET /api/schools/assistance?schoolYear=2027. The separate record of government assistance that RA 12327
/// Sec. 4 asks for. It is read from the learners' ledgers, so it cannot disagree with their statements.
/// </summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries, LearnerNames learnerNames, TimeProvider clock) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/assistance");
        Definition.RequireCapability(SchoolCapabilities.ReadAssistance);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (!await caller.MayAsync(User, "read", new Content { ContentType = SchoolTypes.LedgerEntry }, ct)
            || await entries.YearAsync(req.SchoolYear, ct) is not { } year)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var asOf = req.AsOf ?? clock.Today();
            var ledger = await entries.LedgerAsync(await entries.EnrolmentsOfYearAsync(year.Id, ct), SchoolEntries.MostInALedgerYear, ct);
            var statements = ledger.GroupBy(p => p.Entry.LearnerId).Select(own => Build(own, asOf)).OfType<StatementOfAccount>().ToList();
            ThrowIfAnyErrors(409);
            await Send.OkAsync(await AnswerAsync(year, asOf, statements, ct), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private StatementOfAccount? Build(IGrouping<string, PostedEntry> own, DateOnly asOf)
    {
        var built = Statements.Build(own.Select(p => p.Entry), own.Key, own.First().Entry.SchoolYear, asOf);
        foreach (var problem in built.Problems.Where(p => p.Blocks))
        {
            AddError($"Ledger entry {problem.EntryId}: {problem.Message}");
        }

        return built.Value;
    }

    private async Task<Response> AnswerAsync(Content year, DateOnly asOf, List<StatementOfAccount> statements, CancellationToken ct)
    {
        var names = (await entries.PointingAtAsync(SchoolTypes.VoucherProgramme, "SchoolYear", year.Id, SchoolEntries.MostPerLearner, ct))
            .Select(p => new EntryReader(p, SchoolTypes.VoucherProgramme))
            .ToDictionary(p => VoucherMapper.ProgrammeId(p.RequiredText("Code")), p => p.RequiredText("Name"));
        var called = await learnerNames.OfAsync(User, statements.Where(s => s.Lines.Any(l => l.Entry.SubsidyCode is not null)).Select(s => Guid.Parse(s.LearnerId)), ct);
        var programs = statements
            .SelectMany(s => s.Lines.Where(l => l.Entry.SubsidyCode is not null).Select(l => (Statement: s, Line: l)))
            .GroupBy(x => VoucherMapper.ProgrammeId(x.Line.Entry.SubsidyCode!))
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(program => ToProgram(program.Key, names.GetValueOrDefault(program.Key), called, program))
            .ToList();
        return new Response(
            SchoolMapper.ToSchoolYear(year).ToString(), asOf, programs, Sum(statements.SelectMany(s => s.Subsidies)), RuleReference.From(Ra12327.PaymentPeriod)!);
    }

    private static Program ToProgram(
        string code, string? name, IReadOnlyDictionary<Guid, string> called, IEnumerable<(StatementOfAccount Statement, StatementLine Line)> lines)
    {
        var learners = lines.GroupBy(l => l.Statement)
            .OrderBy(g => NameOf(g.Key), FilipinoNameOrder.Instance).ThenBy(g => g.Key.LearnerId, StringComparer.Ordinal)
            .ToList();
        return new Program(
            code,
            name,
            Sum(learners.SelectMany(l => Accounts(l.Key, code))),
            [.. learners.Select(l => new LearnerAssistance(Guid.Parse(l.Key.LearnerId), NameOf(l.Key), Sum(Accounts(l.Key, code)), [.. l.Select(x => Line.From(x.Line))]))]);

        string? NameOf(StatementOfAccount statement) => called.GetValueOrDefault(Guid.Parse(statement.LearnerId));
    }

    private static IEnumerable<SubsidyAccount> Accounts(StatementOfAccount statement, string code) =>
        statement.Subsidies.Where(s => VoucherMapper.ProgrammeId(s.Code) == code);

    private static Amounts Sum(IEnumerable<SubsidyAccount> accounts)
    {
        var all = accounts.ToList();
        return new Amounts(Of(a => a.Credited), Of(a => a.Received), Of(a => a.Returned), Of(a => a.Owes));

        decimal Of(Func<SubsidyAccount, Centavos> amount) => all.Aggregate(Centavos.Zero, (sum, a) => sum + amount(a)).Pesos;
    }
}
