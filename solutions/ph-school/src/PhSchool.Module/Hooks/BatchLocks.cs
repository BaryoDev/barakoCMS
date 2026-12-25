using System.Text.Json;
using barakoCMS.Infrastructure.Multitenancy;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Hooks;

/// <summary>
/// Takes the locks of all steps of a batch before its first step, in one order. Core runs the steps one by one and each
/// hook takes its own, so two batches over the same sections in another order would wait for each other.
/// </summary>
/// <remarks>
/// The hooks still take their locks and find them held. One this does not foresee is taken by its step, and if two
/// batches then wait for each other, <see cref="SchoolLock"/> refuses one of them. One per batch.
/// </remarks>
internal sealed class BatchLocks(IDocumentSession session, BatchTransaction batch, IHttpContextAccessor http)
{
    private const string Route = "/api/contents/batch";
    private const int KeptInMemory = 1 << 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<Guid, EntryReader> _entries = [];
    private bool _held;

    /// <summary>Lets the body of a batch be read a second time.</summary>
    public static void Use(IApplicationBuilder app) => app.Use((context, next) =>
    {
        if (IsBatch(context.Request))
        {
            context.Request.EnableBuffering(KeptInMemory);
        }

        return next(context);
    });

    public async Task HoldAsync(CancellationToken ct)
    {
        if (_held || batch.Transaction is null || http.HttpContext?.Request is not { } request || !IsBatch(request) || !request.Body.CanSeek)
        {
            return;
        }

        _held = true;
        var steps = await StepsAsync(request, ct);
        foreach (var step in steps.Where(s => s.Transition is null))
        {
            _entries.TryAdd(step.Id, new EntryReader(step.Id, step.ContentType ?? string.Empty, Read(step.Data)));
        }

        await LoadAsync(steps.Where(s => s.Transition is not null).Select(s => s.Id), ct);
        await LoadAsync(Named("Enrolment", "Class", "Policy"), ct);
        await LoadAsync(Named("Section"), ct);
        await SchoolLock.HoldAsync(session, SchoolLock.InOrder(steps.SelectMany(KeysOf)), ct);
    }

    private static bool IsBatch(HttpRequest request) => HttpMethods.IsPost(request.Method) && request.Path.StartsWithSegments(Route);

    private static async Task<IReadOnlyList<Step>> StepsAsync(HttpRequest request, CancellationToken ct)
    {
        var at = request.Body.Position;
        request.Body.Position = 0;
        try
        {
            return (await JsonSerializer.DeserializeAsync<Body>(request.Body, Json, ct))?.Steps ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
        finally
        {
            request.Body.Position = at;
        }
    }

    private async Task LoadAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        Guid[] missing = [.. ids.Where(id => !_entries.ContainsKey(id)).Distinct()];
        foreach (var (id, entry) in missing.Length == 0 ? new Dictionary<Guid, barakoCMS.Models.Content>() : await StoredNow.LoadAsync(session, missing, ct))
        {
            _entries[id] = new EntryReader(id, entry.ContentType, entry.Data);
        }
    }

    private Guid[] Named(params string[] fields) => [.. _entries.Values.SelectMany(e => fields.Select(f => IdOf(e, f))).OfType<Guid>()];

    /// <summary>The locks the hook of a step takes. A step that names nothing right is refused by its hook, so it needs none here.</summary>
    private IEnumerable<string> KeysOf(Step step)
    {
        if (!_entries.TryGetValue(step.Id, out var entry))
        {
            return [];
        }

        var sent = step.Transition is null ? entry : new EntryReader(step.Id, entry.ContentType, Read(step.Data));
        IEnumerable<string?> keys = SchoolTypeDefinitions.CanonicalName(entry.ContentType) switch
        {
            SchoolTypes.Enrolment => [Seats(step, entry, sent), Key(entry, "Learner", SchoolLock.LearnerKey)],
            SchoolTypes.LedgerEntry => [Key(Follow(entry, "Enrolment"), "Learner", SchoolLock.LearnerKey), Receipt(entry)],
            SchoolTypes.AttendanceDay or SchoolTypes.Class => [Key(entry, "Section", SchoolLock.AttendanceKey)],
            SchoolTypes.HealthRecord => [Key(entry, "Enrolment", SchoolLock.HealthKey)],
            SchoolTypes.Learner => [TextOf(entry, "Lrn") is { } lrn ? SchoolLock.LearnerNumberKey(lrn) : null],
            SchoolTypes.BillingLine => [Key(entry, "Statement", SchoolLock.BillKey)],
            SchoolTypes.TermLock or SchoolTypes.TermReopening => OfTerm(Follow(entry, "Class")).Append(Key(entry, "Class", SchoolLock.ClassKey)),
            SchoolTypes.ReportCardIssue => OfTerm(Follow(entry, "Enrolment")),
            SchoolTypes.GradingPolicy => [Key(entry, "SchoolYear", SchoolLock.YearKey)],
            SchoolTypes.ApprovedWeights => [Key(Follow(entry, "Policy"), "SchoolYear", SchoolLock.YearKey)],
            SchoolTypes.Score or SchoolTypes.ScoreExcuse or SchoolTypes.LearningRating or SchoolTypes.YearEndRating => [YearOfOneAway(entry), Key(entry, "Class", SchoolLock.ClassKey)],
            SchoolTypes.ClassRecordItem or SchoolTypes.OutsideGrade or SchoolTypes.MovedTermDecision => [Key(entry, "Class", SchoolLock.ClassKey)],
            _ => [],
        };
        return keys.OfType<string>();
    }

    /// <summary>The section a new application names, or the one a learner is about to be seated in.</summary>
    private static string? Seats(Step step, EntryReader entry, EntryReader sent) =>
        step.Transition is null || EnrolmentMoves.All.Any(m => m.To == EnrolmentStatus.Enrolled && string.Equals(m.Name, step.Transition, StringComparison.OrdinalIgnoreCase))
            ? Key(sent, "Section", SchoolLock.SeatsKey) ?? Key(entry, "Section", SchoolLock.SeatsKey)
            : null;

    private static string? Receipt(EntryReader entry) =>
        TextOf(entry, "Kind") == "payment" && TextOf(entry, "ReferenceNumber") is { } typed ? SchoolLock.ReceiptKey(ReceiptNumbers.Plain(typed)) : null;

    /// <summary>The year and the section of a class or of an enrolment.</summary>
    private IEnumerable<string?> OfTerm(EntryReader? inSection) =>
        [Key(Follow(inSection, "Section"), "SchoolYear", SchoolLock.YearKey), Key(inSection, "Section", SchoolLock.AttendanceKey)];

    private string? YearOfOneAway(EntryReader entry) =>
        Follow(entry, "Class") is { } taught && Follow(entry, "Enrolment") is { } enrolment && MovedLearners.IsAway(taught, enrolment)
            ? Key(enrolment, "SchoolYear", SchoolLock.YearKey)
            : null;

    private EntryReader? Follow(EntryReader? from, string field) => IdOf(from, field) is { } id ? _entries.GetValueOrDefault(id) : null;

    private static string? Key(EntryReader? entry, string field, Func<Guid, string> key) => IdOf(entry, field) is { } id ? key(id) : null;

    private static Guid? IdOf(EntryReader? entry, string field) => Guid.TryParse(TextOf(entry, field), out var id) ? id : null;

    private static string? TextOf(EntryReader? entry, string field)
    {
        try
        {
            return entry?.Text(field);
        }
        catch (EntryValueException)
        {
            return null;
        }
    }

    private static Dictionary<string, object> Read(Dictionary<string, JsonElement>? data)
    {
        var read = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var (field, value) in data ?? [])
        {
            read[field] = value.ValueKind == JsonValueKind.String ? value.GetString()! : value;
        }

        return read;
    }

    private sealed record Body(IReadOnlyList<Step>? Steps);

    private sealed record Step(Guid Id, string? ContentType, string? Transition, Dictionary<string, JsonElement>? Data);
}
