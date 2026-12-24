using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Forms.Blanks;
using PhSchool.Rules.Forms.Documents;
using PhSchool.Rules.Forms.Workbooks;

namespace PhSchool.Module.Forms;

/// <summary>The files of a form with its values, and what putting them there did.</summary>
/// <param name="Changed">Where a copy is not as the official form has it.</param>
/// <param name="PrintNote">What the person who prints it has to know, or null.</param>
internal sealed record DrawnFiles(
    IReadOnlyList<byte[]> Copies, IReadOnlyList<DrawProblem> Problems, IReadOnlyList<ChangedCells> Changed, string? PrintNote = null);

internal sealed record FilledForm(OfficialForm Form, DrawnFiles Filled, IReadOnlyList<string> Notes, IReadOnlyList<BlankPart> LeftBlank);

/// <summary>Either a filled form, or a status and what to tell the person.</summary>
internal sealed record FormOutcome(int Status, string? Refusal, FilledForm? Filled)
{
    public static FormOutcome Refuse(int status, string? why = null) => new(status, why, null);
}

/// <summary>
/// Fills the blank a school sends, or a layout of our own, with what the school has stored. The blank lives in memory for the length
/// of the request and is written nowhere. It was made by somebody else, so nothing it holds is ever repeated.
/// </summary>
internal sealed class FormFilling(FormCatalog forms, FormLoader loader, ILogger<FormFilling> logger)
{
    /// <summary>Many times the size of any official blank, and small enough to unpack for every caller at once.</summary>
    public const int MostBytes = 2 * 1024 * 1024;

    private const string NotReadable = "The file is not one this can read. Send the official blank as it is, an .xlsx file or for a Word form a .docx file.";

    public async Task<FormOutcome> FillAsync(string id, FormAsk ask, HttpContext http, CancellationToken ct)
    {
        if (forms.Find(id) is not { } form)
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

        // A layout of our own is drawn, so there is nothing to send, and what somebody sends all the same is not read.
        if (form.Medium == FormMedium.SchoolLayout)
        {
            return Fill(form, [], content);
        }

        return await ReadBlankAsync(http.Request, ct) is { } blank
            ? Fill(form, blank, content)
            : FormOutcome.Refuse(StatusCodes.Status413PayloadTooLarge, $"The file is larger than {MostBytes / (1024 * 1024)} MB.");
    }

    private FormOutcome Fill(OfficialForm form, byte[] blank, FormContent content)
    {
        try
        {
            var shape = form.Shape;
            var filled = Draw(form, blank, FormHeading.AskedBy(shape, content.Values));
            var roots = shape.Roots();
            var leftBlank = BlankParts.Of(shape, content);
            var notes = content.Notes.Where(n => roots.Contains(n.Part.Split('.')[0])).Select(n => n.Message).Concat(leftBlank.Select(b => b.Why)).Distinct();
            return new FormOutcome(StatusCodes.Status200OK, null, new FilledForm(form, filled, [.. notes], leftBlank));
        }
        catch (WorkbookException e)
        {
            return FormOutcome.Refuse(StatusCodes.Status422UnprocessableEntity, WhyNot(e.Message));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A damaged file can trip anything. The message may quote the file, so only the type and place are logged.
            logger.LogWarning("A blank for {Form} could not be read: {Kind} {Where}", form.Id, e.GetType().Name, e.StackTrace);
            return FormOutcome.Refuse(StatusCodes.Status422UnprocessableEntity, NotReadable);
        }
    }

    private static DrawnFiles Draw(OfficialForm form, byte[] blank, FormData values)
    {
        if (form.Layout is { } layout)
        {
            var drawn = FormDrawer.DrawAndReportTheRest(layout, values);
            return new DrawnFiles([XlsxWriter.Write(drawn.Workbook)], drawn.Problems, []);
        }

        if (form.Document is { } document)
        {
            var written = DocumentFiller.Fill(document, blank, values);
            return new DrawnFiles([written.File], written.Problems, [], written.PrintNote);
        }

        var filled = BlankFiller.Fill(form.Map!, blank, values);
        return new DrawnFiles(filled.Copies, filled.Problems, filled.Changed);
    }

    /// <summary>Only the filler's own words about another file. Its other messages can hold the name of a sheet or part of the file.</summary>
    private static string WhyNot(string message) => message.StartsWith(BlankFile.NotTheOriginal, StringComparison.Ordinal) ? message : NotReadable;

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
