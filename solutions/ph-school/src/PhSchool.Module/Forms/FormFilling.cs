using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Module.Forms;

internal sealed record FilledForm(OfficialForm Form, FilledBlank Filled, IReadOnlyList<string> Notes, IReadOnlyList<BlankPart> LeftBlank);

/// <summary>Either a filled form, or a status and what to tell the person.</summary>
internal sealed record FormOutcome(int Status, string? Refusal, FilledForm? Filled)
{
    public static FormOutcome Refuse(int status, string? why = null) => new(status, why, null);
}

/// <summary>
/// Fills the blank a school sends with what the school has stored. The blank lives in memory for the length
/// of the request and is written nowhere. It was made by somebody else, so nothing it holds is ever repeated.
/// </summary>
internal sealed class FormFilling(FormLoader loader, ILogger<FormFilling> logger)
{
    /// <summary>Many times the size of any official blank, and small enough to unpack for every caller at once.</summary>
    public const int MostBytes = 2 * 1024 * 1024;

    private const string NotReadable = "The file is not a workbook this can read. Send the official blank as an .xlsx file.";

    public async Task<FormOutcome> FillAsync(string id, FormAsk ask, HttpContext http, CancellationToken ct)
    {
        if (OfficialForms.Find(id) is not { } form)
        {
            return FormOutcome.Refuse(StatusCodes.Status404NotFound);
        }

        if (form.Source is not { } source)
        {
            return FormOutcome.Refuse(StatusCodes.Status422UnprocessableEntity, "This version does not keep everything this form asks for, so it cannot fill it.");
        }

        var loaded = await loader.LoadAsync(form, source, ask, http, ct);
        if (loaded.Content is not { } content)
        {
            return FormOutcome.Refuse(loaded.Status, loaded.Refusal);
        }

        return await ReadBlankAsync(http.Request, ct) is { } blank
            ? Fill(form, blank, content)
            : FormOutcome.Refuse(StatusCodes.Status413PayloadTooLarge, $"The file is larger than {MostBytes / (1024 * 1024)} MB.");
    }

    private FormOutcome Fill(OfficialForm form, byte[] blank, FormContent content)
    {
        try
        {
            var filled = BlankFiller.Fill(form.Map, blank, content.Values);
            var leftover = filled.IsTheMappedBlank ? [] : WrittenCells.In(form.Map, WorkbookContents.Read(blank));
            if (leftover.Count > 0)
            {
                return FormOutcome.Refuse(StatusCodes.Status422UnprocessableEntity, NotBlank(leftover));
            }

            var roots = OfficialForm.RootsOf(form.Map);
            var leftBlank = BlankParts.Of(form.Map, content);
            var notes = content.Notes.Where(n => roots.Contains(n.Part.Split('.')[0])).Select(n => n.Message).Concat(leftBlank.Select(b => b.Why)).Distinct();
            return new FormOutcome(StatusCodes.Status200OK, null, new FilledForm(form, filled, [.. notes], leftBlank));
        }
        catch (WorkbookException e)
        {
            return FormOutcome.Refuse(StatusCodes.Status422UnprocessableEntity, WhyNot(e.Message, form.Map, blank));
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
    private static string WhyNot(string message, BlankMap map, byte[] blank)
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

        // A place in the form says more than that some hidden sheet differs.
        if (WrittenCells.In(map, WorkbookContents.Read(blank)) is { Count: > 0 } leftover)
        {
            return NotBlank(leftover);
        }

        var places = map.Sheets
            .SelectMany(s => Regex.Matches(message, $" {Regex.Escape(s.Name)}!([A-Z]{{1,3}}[0-9]{{1,7}}(:[A-Z]{{1,3}}[0-9]{{1,7}})?)(?=[,.])").Select(m => $"{s.Name}!{m.Groups[1].Value}"))
            .Distinct()
            .ToList();
        return $"The file is another version of the {map.Form} blank and holds things nobody has looked at, such as numbers, notes, links or hidden sheets."
            + (places.Count > 0 ? $" Look at {string.Join(", ", places)}." : " None of them is in a cell of the form itself.");
    }

    private static string NotBlank(IReadOnlyList<string> leftover) => $"The blank is not blank. It already has something at {string.Join(", ", leftover.Take(10))}.";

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
}
