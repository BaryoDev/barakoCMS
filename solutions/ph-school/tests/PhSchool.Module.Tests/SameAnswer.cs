using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

internal static partial class SameAnswer
{
    /// <summary>The answer about another school's entry has to be the answer about one that never was, word for word.</summary>
    public static async Task SameAsNothingAsync(TestSchool asker, Func<Guid, Task<HttpResponseMessage>> ask, Guid theirs, HttpStatusCode expected, string[]? mentions = null, string because = "")
    {
        var never = Guid.NewGuid();
        (await asker.StoredAsync(theirs)).Should().BeNull("it belongs to the other school");
        var about = await ShouldBeAsync(await ask(theirs), expected, because);
        var nothing = await ShouldBeAsync(await ask(never), expected, because);
        Plain(about, theirs).Should().Be(Plain(nothing, never), because);
        if (mentions is not null)
        {
            about.Should().ContainAny(mentions, "{0} has to be refused for that field and for nothing else", because);
        }
    }

    public static string Plain(string body, Guid id) => TraceId().Replace(body.Replace(id.ToString(), "ID", StringComparison.OrdinalIgnoreCase), "TRACE");

    [GeneratedRegex("\"traceId\":\"[^\"]*\"")]
    private static partial Regex TraceId();
}
