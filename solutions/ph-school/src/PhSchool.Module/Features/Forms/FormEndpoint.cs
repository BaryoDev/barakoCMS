using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.Forms;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Forms;

internal sealed class FormRequest
{
    /// <summary>The id of the form, such as sf5.</summary>
    public string Form { get; set; } = string.Empty;

    [QueryParam]
    public Guid? SectionId { get; set; }

    [QueryParam]
    public Guid? LearnerId { get; set; }

    /// <summary>The calendar year the school year starts in, for a form about the whole school.</summary>
    [QueryParam]
    public int? SchoolYear { get; set; }

    /// <summary>The month of a report on attendance or movement, written yyyy-MM.</summary>
    [QueryParam]
    public string? Month { get; set; }

    /// <summary>For the summary of a whole school: any grade level of the copy wanted, 1 to 6 or 7 to 12. Left out, it is the copy of the school's lowest grade.</summary>
    [QueryParam]
    public int? GradeLevel { get; set; }

    /// <summary>For the health report: the last day whose measurings count. Left out, the latest of each learner do.</summary>
    [QueryParam]
    public DateOnly? AsOf { get; set; }
}

/// <summary>An endpoint whose request body is the blank itself, as an .xlsx or .docx file, and is empty for a layout of our own.</summary>
internal abstract class FormEndpoint<TResponse>(FormFilling filling) : Endpoint<FormRequest, TResponse>
    where TResponse : notnull
{
    public const string Workbook = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public const string Document = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    protected void Take(string route)
    {
        Post(route);
        Definition.RequireCapability(SchoolCapabilities.FillOfficialForms);
        Description(b => b.Accepts<FormRequest>(Workbook, Document, "application/octet-stream"));
    }

    /// <summary>The filled form, or null when the refusal has been sent.</summary>
    protected async Task<FilledForm?> FillAsync(FormRequest req, CancellationToken ct)
    {
        FormOutcome outcome;
        try
        {
            outcome = await filling.FillAsync(req.Form, new FormAsk(req.SectionId, req.LearnerId, req.SchoolYear, req.Month, req.AsOf, req.GradeLevel), HttpContext, ct);
        }
        catch (UnreadableRecordException e)
        {
            outcome = FormOutcome.Refuse(StatusCodes.Status409Conflict, e.Message);
        }

        // It holds children's records, so no proxy or browser keeps a copy.
        if (outcome.Filled is not null)
        {
            return outcome.Filled;
        }

        if (outcome.Refusal is { } why)
        {
            AddError(why);
            await Send.ErrorsAsync(outcome.Status, ct);
        }
        else
        {
            await Send.StatusCodeAsync(outcome.Status, ct);
        }

        return null;
    }
}
