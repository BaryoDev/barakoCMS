using System.Globalization;
using System.IO.Compression;
using PhSchool.Module.Forms;

namespace PhSchool.Module.Features.Forms.Fill;

/// <summary>
/// POST /api/schools/forms/{form}/fill?sectionId=, ?learnerId= or ?schoolYear=. Returns the school's blank with its records
/// in it. A section with more learners than the blank has rows gets a zip file with one copy after another.
/// </summary>
/// <remarks>
/// <c>X-Form-Problems</c> is how many values are missing or do not fit, and <c>X-Form-Blank</c> is "another-version"
/// when the file is not the very blank the map was made from. <c>X-Form-Left-Blank</c>
/// is how many parts came out blank. The check endpoint says what the problems and the blank parts are.
/// </remarks>
internal sealed class Endpoint(FormFilling filling) : FormEndpoint<object>(filling)
{
    public override void Configure() => Take("/api/schools/forms/{form}/fill");

    public override async Task HandleAsync(FormRequest req, CancellationToken ct)
    {
        if (await FillAsync(req, ct) is not { } done)
        {
            return;
        }

        HttpContext.Response.Headers["X-Form-Problems"] = done.Filled.Problems.Count.ToString(CultureInfo.InvariantCulture);
        HttpContext.Response.Headers["X-Form-Left-Blank"] = done.LeftBlank.Count.ToString(CultureInfo.InvariantCulture);
        HttpContext.Response.Headers["X-Form-Blank"] = done.Filled.IsTheMappedBlank ? "mapped" : "another-version";
        if (done.Filled.Copies is [var only])
        {
            await Send.BytesAsync(only, $"{done.Form.Id}.xlsx", Workbook, cancellation: ct);
        }
        else
        {
            await Send.BytesAsync(Zip(done), $"{done.Form.Id}.zip", "application/zip", cancellation: ct);
        }
    }

    private static byte[] Zip(FilledForm done)
    {
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (copy, i) in done.Filled.Copies.Select((c, i) => (c, i)))
            {
                using var entry = zip.CreateEntry($"{done.Form.Id}-{i + 1}.xlsx").Open();
                entry.Write(copy);
            }
        }

        return file.ToArray();
    }
}
