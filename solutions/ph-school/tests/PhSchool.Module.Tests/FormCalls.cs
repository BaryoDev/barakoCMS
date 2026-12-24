using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using PhSchool.Module.Forms;
using PhSchool.Rules.Forms.Workbooks;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

/// <summary>Asks for a form and reads what is in the file that comes back.</summary>
internal static class FormCalls
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Task<HttpResponseMessage> SendAsync(HttpClient caller, string path, byte[]? file = null)
    {
        var content = new ByteArrayContent(file ?? []);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return caller.PostAsync($"/api/schools/forms/{path}", content, Ct);
    }

    /// <summary>What was written in every cell of every sheet, by address, and what the check of the same form says.</summary>
    public static async Task<(IReadOnlyDictionary<string, Dictionary<string, string>> Sheets, JsonElement Check)> DrawAsync(
        TestSchool school, string form, string query, byte[]? blank = null)
    {
        var response = await SendAsync(school.Registrar, $"{form}/fill?{query}", blank);
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"{form}: {await response.Content.ReadAsStringAsync(Ct)}");
        var before = blank is null ? [] : Cells(blank);
        var sheets = Cells(await response.Content.ReadAsByteArrayAsync(Ct))
            .ToDictionary(s => s.Key, s => s.Value.Where(c => before.GetValueOrDefault(s.Key)?.GetValueOrDefault(c.Key) != c.Value).ToDictionary());
        var check = JsonDocument.Parse(await ShouldBeAsync(await SendAsync(school.Registrar, $"{form}/check?{query}", blank), HttpStatusCode.OK)).RootElement;
        check.GetProperty("problems").EnumerateArray().Where(p => p.GetProperty("kind").GetString() != "DoesNotFit").Select(p => p.GetRawText()).Should().BeEmpty(form);
        Reasons(check).Should().NotBeEmpty().And.NotContain(r => r.EndsWith(BlankParts.NoReason), "every blank part of {0} says why", form);
        response.Headers.GetValues("X-Form-Changed").Should().Equal(check.GetProperty("changed").GetArrayLength().ToString());
        return (sheets, check);
    }

    public static List<string> Reasons(JsonElement check) =>
        [.. check.GetProperty("leftBlank").EnumerateArray().Select(b => $"{b.GetProperty("part").GetString()}: {b.GetProperty("why").GetString()}")];

    private static Dictionary<string, Dictionary<string, string>> Cells(byte[] workbook) => WorkbookContents.Read(workbook).Sheets
        .ToDictionary(s => s.Name, s => s.Cells.Where(c => c.Value.ToString().Length > 0).ToDictionary(c => c.Key.ToString(), c => c.Value.ToString()));
}
