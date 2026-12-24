using System.Net;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class StaffListTests(SchoolHost host)
{
    private const string Path = "/api/schools/staff?pageSize=100";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_staff_of_this_school_are_told_by_name_and_role_and_never_by_address()
    {
        var (school, other) = (await OpenAsync(host), await OpenAsync(host));
        await NameAsync(school.Teacher, "Kathang Guro", null);
        await NameAsync(school.Cashier, "kahera@sample.invalid", null);
        await NameAsync(school.Principal, null, "punongguro@sample.invalid");
        await NameAsync(school.Auditor, "@sample.invalid", " ");

        var body = await ShouldBeAsync(await school.Registrar.GetAsync(Path, Ct), HttpStatusCode.OK);

        body.Should().NotContain("@").And.NotContain("sample.invalid").And.NotContain("example.com");
        var staff = JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray()
            .ToDictionary(s => s.GetProperty("userId").GetGuid(), s => (Name: s.GetProperty("displayName").GetString(), Roles: s.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ToList()));
        staff[UserIdOf(school.Teacher)].Name.Should().Be("Kathang Guro");
        staff[UserIdOf(school.Teacher)].Roles.Should().Equal(SchoolRoles.Teacher.Name);
        staff[UserIdOf(school.Cashier)].Name.Should().Be("kahera");
        staff[UserIdOf(school.Principal)].Name.Should().Be("punongguro");
        staff[UserIdOf(school.Auditor)].Name.Should().Be("No name set");
        staff.Keys.Should().HaveCount(7).And.NotContain(UserIdOf(other.Teacher));
        await ShouldBeAsync(await school.Principal.GetAsync(Path, Ct), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Somebody_who_left_the_school_is_not_on_its_staff()
    {
        var school = await OpenAsync(host);
        var gone = await school.SignInAsync(SchoolRoles.Teacher);
        await using (var session = host.OpenSession())
        {
            var id = UserIdOf(gone);
            var membership = await session.Query<Membership>().SingleAsync(m => m.UserId == id, Ct);
            membership.Status = MembershipStatus.Removed;
            session.Store(membership);
            await session.SaveChangesAsync(Ct);
        }

        (await ReadAsync(school.Registrar, Path)).GetProperty("items").EnumerateArray().Select(s => s.GetProperty("userId").GetGuid())
            .Should().Contain(UserIdOf(school.Teacher)).And.NotContain(UserIdOf(gone));
    }

    [Fact]
    public async Task People_are_named_by_their_ids_also_who_has_left_and_nobody_of_another_school()
    {
        var (school, other) = (await OpenAsync(host), await OpenAsync(host));
        var gone = await school.SignInAsync(SchoolRoles.Teacher);
        await NameAsync(gone, "Dating Tagapayo", null);
        await using (var session = host.OpenSession())
        {
            var id = UserIdOf(gone);
            var membership = await session.Query<Membership>().SingleAsync(m => m.UserId == id, Ct);
            membership.Status = MembershipStatus.Removed;
            session.Store(membership);
            await session.SaveChangesAsync(Ct);
        }

        var asked = $"/api/schools/staff?ids={UserIdOf(gone)}&ids={UserIdOf(school.Teacher)}&ids={UserIdOf(other.Teacher)}&ids={Guid.NewGuid()}";
        var page = await ReadAsync(school.Registrar, asked);

        page.GetProperty("totalItems").GetInt32().Should().Be(2);
        var people = page.GetProperty("items").EnumerateArray().ToDictionary(s => s.GetProperty("userId").GetGuid(), s => (s.GetProperty("displayName").GetString(), s.GetProperty("worksHere").GetBoolean()));
        people.Should().HaveCount(2);
        people[UserIdOf(gone)].Should().Be(("Dating Tagapayo", false));
        people[UserIdOf(school.Teacher)].Item2.Should().BeTrue();
        var many = string.Join("&ids=", Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()));
        await ShouldBeAsync(await school.Registrar.GetAsync($"/api/schools/staff?ids={many}", Ct), HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Only_the_registrar_and_the_principal_read_the_staff_and_a_page_is_bounded()
    {
        var school = await OpenAsync(host);
        foreach (var by in new[] { school.Teacher, school.Cashier, school.Auditor, school.HealthOfficer })
        {
            await ShouldBeAsync(await by.GetAsync(Path, Ct), HttpStatusCode.Forbidden);
        }

        var page = await ReadAsync(school.Registrar, "/api/schools/staff?pageSize=2");
        page.GetProperty("items").GetArrayLength().Should().Be(2);
        page.GetProperty("totalItems").GetInt32().Should().Be(7);
    }

    [Fact]
    public async Task No_answer_of_a_school_route_may_be_stored_and_not_found_neither()
    {
        var school = await OpenAsync(host);
        var learner = await school.AddLearnerAsync();
        foreach (var (by, path, status) in new[]
        {
            (school.Registrar, Path, HttpStatusCode.OK), (school.Principal, $"/api/schools/learners/{learner}/record", HttpStatusCode.OK),
            (school.Registrar, $"/api/schools/learners/{Guid.NewGuid()}/record", HttpStatusCode.NotFound),
        })
        {
            var response = await by.GetAsync(path, Ct);
            response.StatusCode.Should().Be(status, path);
            (response.Headers.CacheControl?.NoStore ?? false).Should().BeTrue(path);
        }
    }

    private async Task NameAsync(HttpClient caller, string? display, string? username)
    {
        await using var session = host.OpenSession();
        var user = (await session.LoadAsync<User>(UserIdOf(caller), Ct))!;
        user.DisplayName = display;
        user.Username = username is null ? user.Username : username == " " ? $"@{user.Id:N}" : username.Replace("@", $"@{user.Id:N}.", StringComparison.Ordinal);
        session.Store(user);
        await session.SaveChangesAsync(Ct);
    }
}
