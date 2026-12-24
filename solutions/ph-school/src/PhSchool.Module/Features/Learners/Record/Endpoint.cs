using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Learners.Record;

/// <summary>GET /api/schools/learners/{id}/record. One learner with every enrolment, oldest year first.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries reads, ISensitivityService sensitivity) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/learners/{id}/record");
        Definition.RequireCapability(SchoolCapabilities.ReadLearnerRecord);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Learner, req.Id, ct) is not { } entry)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            await Send.OkAsync(await ReadAsync(entry, ct), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private async Task<Response> ReadAsync(Content entry, CancellationToken ct)
    {
        var shown = new Dictionary<string, object>(entry.Data);
        await sensitivity.ApplyAsync(entry, shown, HttpContext, ct);
        var left = new List<NotReadable>();
        // A field the caller may not see is not read, so it is not told as broken either.
        T? Seen<T>(string field, Func<EntryReader, T?> read) => shown.ContainsKey(field) ? ReadableEntries.Field(entry, read, left) : default;
        string Name(string field) => ReadableEntries.Field(entry, r => SchoolMapper.ToName(r.RequiredText(field)), left) ?? string.Empty;
        var (last, first) = (Name("LastName"), Name("FirstName"));
        var middle = Seen("MiddleName", r => SchoolMapper.ToName(r.Text("MiddleName")));
        var extension = Seen("NameExtension", r => SchoolMapper.ToName(r.Text("NameExtension")));

        return new Response(
            entry.Id,
            Seen("Lrn", r => r.Text("Lrn")),
            last,
            first,
            middle,
            extension,
            Seen("Sex", r => r.RequiredChoice("Sex", Choices.Sexes).ToString()) ?? string.Empty,
            Seen("BirthDate", r => r.Date("BirthDate")),
            [
                .. (await reads.ReadableEnrolmentsOfAsync(entry.Id, left, ct)).OrderBy(e => e.Enrolment.SchoolYear.StartYear).Select(e => EnrolmentRow.From(e.Enrolment, e.Section)),
            ],
            // Only the names are read.
            PersonNames.Display(new Learner(string.Empty, null, last, first, middle, extension, Sex.Female, default)),
            left.Exists(l => l.Id == entry.Id) ? [] : Flag.OfNames(new EntryReader(entry, SchoolTypes.Learner)),
            left);
    }
}
