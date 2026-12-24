using System.Text.RegularExpressions;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Module.Forms;

internal sealed record FilledForm(OfficialForm Form, FilledBlank Filled, IReadOnlyList<string> Notes);

/// <summary>Either a filled form, or a status and what to tell the person.</summary>
internal sealed record FormOutcome(int Status, string? Refusal, FilledForm? Filled)
{
    public static FormOutcome Refuse(int status, string? why = null) => new(status, why, null);
}

/// <summary>
/// Fills the blank a school sends with what the school has stored. The blank lives in memory for the length
/// of the request and is written nowhere. It was made by somebody else, so nothing it holds is ever repeated.
/// </summary>
internal sealed class FormFilling(SchoolCaller caller, SchoolEntries entries, ISensitivityService sensitivity, ILogger<FormFilling> logger)
{
    /// <summary>Many times the size of any official blank, and small enough to unpack for every caller at once.</summary>
    public const int MostBytes = 2 * 1024 * 1024;

    private const string NotReadable = "The file is not a workbook this can read. Send the official blank as an .xlsx file.";

    private static readonly string[] HiddenFromSome = ["Lrn", "BirthDate"];

    public async Task<FormOutcome> FillAsync(string id, Guid? section, Guid? learner, HttpContext http, CancellationToken ct)
    {
        if (OfficialForms.Find(id) is not { } form)
        {
            return FormOutcome.Refuse(StatusCodes.Status404NotFound);
        }

        if (form.FilledFrom is not { } subject)
        {
            return FormOutcome.Refuse(StatusCodes.Status422UnprocessableEntity, "This version does not keep everything this form asks for, so it cannot fill it.");
        }

        var (type, wanted) = subject == FormSubject.Section ? (SchoolTypes.Section, section) : (SchoolTypes.Learner, learner);
        if (wanted is not { } entryId)
        {
            return FormOutcome.Refuse(StatusCodes.Status400BadRequest, $"This form is filled from one {type}. Send its id as '{type}Id'.");
        }

        if (await caller.FindReadableAsync(http.User, type, entryId, ct) is not { } entry)
        {
            return FormOutcome.Refuse(StatusCodes.Status404NotFound);
        }

        if (await ReadBlankAsync(http.Request, ct) is not { } blank)
        {
            return FormOutcome.Refuse(StatusCodes.Status413PayloadTooLarge, $"The file is larger than {MostBytes / (1024 * 1024)} MB.");
        }

        var content = subject == FormSubject.Section ? await OfSectionAsync(entry, http, ct) : await OfLearnerAsync(form, entry, http, ct);
        return content is null ? FormOutcome.Refuse(StatusCodes.Status403Forbidden) : Fill(form, blank, content);
    }

    private FormOutcome Fill(OfficialForm form, byte[] blank, FormContent content)
    {
        try
        {
            var filled = BlankFiller.Fill(form.Map, blank, content.Values);
            var leftover = filled.IsTheMappedBlank ? [] : WrittenCells.In(form.Map, WorkbookContents.Read(blank));
            if (leftover.Count > 0)
            {
                return FormOutcome.Refuse(
                    StatusCodes.Status422UnprocessableEntity, $"The blank is not blank. It already has something at {string.Join(", ", leftover.Take(10))}.");
            }

            var roots = OfficialForm.RootsOf(form.Map);
            return new FormOutcome(
                StatusCodes.Status200OK, null, new FilledForm(form, filled, [.. content.Notes.Where(n => roots.Contains(n.Root)).Select(n => n.Message)]));
        }
        catch (WorkbookException e)
        {
            return FormOutcome.Refuse(StatusCodes.Status422UnprocessableEntity, WhyNot(e.Message, form.Map));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A damaged file can trip anything. The message may quote the file, so only the type and place are logged.
            logger.LogWarning("A blank for {Form} could not be read: {Kind} {Where}", form.Id, e.GetType().Name, e.StackTrace);
            return FormOutcome.Refuse(StatusCodes.Status422UnprocessableEntity, NotReadable);
        }
    }

    /// <summary>
    /// The filler's own words where they are made from the map alone. Its other messages can hold the name of a
    /// sheet or part of the file, which may be a child's, so of those only places on the map's sheets are told.
    /// </summary>
    private static string WhyNot(string message, BlankMap map)
    {
        if (message.StartsWith($"This is not the {map.Form} blank", StringComparison.Ordinal) || message.StartsWith("The blank is not blank.", StringComparison.Ordinal))
        {
            return message;
        }

        if (map.Clear.Any(c => message == $"The workbook has no sheet '{c.Sheet}'."))
        {
            return $"The file is another version of the {map.Form} blank. A hidden sheet of the official file is missing. Download the blank again.";
        }

        if (!message.StartsWith($"This version of the {map.Form} blank holds things", StringComparison.Ordinal))
        {
            return NotReadable;
        }

        var places = map.Sheets
            .SelectMany(s => Regex.Matches(message, $" {Regex.Escape(s.Name)}!([A-Z]{{1,3}}[0-9]{{1,7}}(:[A-Z]{{1,3}}[0-9]{{1,7}})?)(?=[,.])").Select(m => $"{s.Name}!{m.Groups[1].Value}"))
            .Distinct()
            .ToList();
        return $"The file is another version of the {map.Form} blank and holds things nobody has looked at, such as numbers, notes, links or hidden sheets."
            + (places.Count > 0 ? $" Look at {string.Join(", ", places)}." : " None of them is in a cell of the form itself.");
    }

    /// <summary>Null when the body is larger than <see cref="MostBytes"/>, whatever length it claims.</summary>
    private static async Task<byte[]?> ReadBlankAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MostBytes)
        {
            return null;
        }

        using var held = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (held.Length + read > MostBytes)
            {
                return null;
            }

            held.Write(buffer, 0, read);
        }

        return held.ToArray();
    }

    private async Task<FormContent?> OfSectionAsync(Content entry, HttpContext http, CancellationToken ct)
    {
        var years = await entries.TargetsAsync([entry], "SchoolYear", ct);
        var enrolments = await entries.PointingAtAsync(SchoolTypes.Enrolment, "Section", entry.Id, SchoolEntries.MostInASection, ct);
        var learners = await entries.TargetsAsync(enrolments, "Learner", ct);
        if (!await SeesAllAsync(learners.Values, http, ct))
        {
            return null;
        }

        return SectionForm.Of(
            await entries.ProfileAsync(ct),
            SchoolMapper.ToSection(entry, years.Values.Single()),
            [.. (await entries.EnrolmentsAsync(enrolments, ct)).Select(e => (e, SchoolMapper.ToLearner(learners[Guid.Parse(e.LearnerId)])))]);
    }

    private async Task<FormContent?> OfLearnerAsync(OfficialForm form, Content entry, HttpContext http, CancellationToken ct)
    {
        if (!await SeesAllAsync([entry], http, ct))
        {
            return null;
        }

        var enrolments = await entries.PointingAtAsync(SchoolTypes.Enrolment, "Learner", entry.Id, SchoolEntries.MostPerLearner, ct);
        return LearnerForm.Of(
            form.Map.Form, await entries.ProfileAsync(ct), SchoolMapper.ToLearner(entry), await entries.EnrolmentsAsync(enrolments, ct),
            await entries.SectionsAsync(enrolments, ct));
    }

    /// <summary>A form shows the LRN and birth date, so a role that may not see them may not have the form.</summary>
    private async Task<bool> SeesAllAsync(IEnumerable<Content> learners, HttpContext http, CancellationToken ct)
    {
        foreach (var learner in learners)
        {
            var shown = new Dictionary<string, object>(learner.Data);
            await sensitivity.ApplyAsync(learner, shown, http, ct);
            if (!await caller.MayAsync(http.User, "read", learner, ct) || HiddenFromSome.Any(f => learner.Data.ContainsKey(f) && !shown.ContainsKey(f)))
            {
                return false;
            }
        }

        return true;
    }
}
