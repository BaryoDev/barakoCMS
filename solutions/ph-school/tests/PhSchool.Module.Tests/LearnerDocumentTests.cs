using System.Net;
using FluentAssertions;
using PhSchool.Module.ContentTypes;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class LearnerDocumentTests(SchoolHost host)
{
    [Fact]
    public async Task The_first_day_a_paper_came_in_is_still_known_after_it_was_marked_missing_and_received_again()
    {
        var school = await OpenAsync(host);
        var paper = await school.AddAsync(school.Registrar, SchoolTypes.LearnerDocument, new
        {
            Learner = await school.AddLearnerAsync(), Kind = "sample-form", Status = "received", ReceivedOn = "2027-06-01", Earlier = "made up",
        });
        (await school.StoredAsync(paper))!.Data.Should().NotContainKey("Earlier");

        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, paper, ("Status", "pending"), ("ReceivedOn", null!)), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, paper, ("Status", "received")), HttpStatusCode.OK);
        (await school.StoredAsync(paper))!.Data.GetValueOrDefault("ReceivedOn").Should().BeNull("nobody said a day, and today would be a guess");
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, paper, ("ReceivedOn", "2027-06-20"), ("Earlier", "made up")), HttpStatusCode.OK);
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, paper, ("Remarks", "Sample remark")), HttpStatusCode.OK);

        var data = (await school.StoredAsync(paper))!.Data;
        data["ReceivedOn"].Should().Be("2027-06-20");
        data["Earlier"].ToString()!.Split("; ").Select(p => p[..^"2027-01-01".Length]).Should().Equal("received on 2027-06-01 until ", "pending until ", "received until ");
    }

    [Fact]
    public async Task A_paper_changed_very_often_still_says_when_it_first_came_in()
    {
        var school = await OpenAsync(host);
        var paper = await school.AddAsync(school.Registrar, SchoolTypes.LearnerDocument, new
        {
            Learner = await school.AddLearnerAsync(), Kind = "sample-form", Status = "received", ReceivedOn = "2027-06-01",
        });

        foreach (var day in Enumerable.Range(1, 60))
        {
            await ShouldBeAsync(await school.UpdateAsync(school.Registrar, paper, ("ReceivedOn", new DateOnly(2027, 7, 1).AddDays(day).ToString("yyyy-MM-dd"))), HttpStatusCode.OK);
        }

        var earlier = (await school.StoredAsync(paper))!.Data["Earlier"].ToString()!;
        earlier.Length.Should().BeInRange(1500, 2000);
        earlier.Should().StartWith("received on 2027-06-01").And.Contain("received on 2027-08-29");
    }
}
