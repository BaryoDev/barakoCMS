using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Extensions;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Roles;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class SchoolSetupTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Core_accepts_every_type_when_an_admin_posts_it_by_hand()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        var admin = await host.CreateAdminClientAsync(tenant, Ct);
        var types = SchoolTypeDefinitions.All();
        types.Should().HaveCount(TypeCount);

        foreach (var type in types)
        {
            var response = await admin.PostAsJsonAsync("/api/content-types", new
            {
                type.Name, type.DisplayName, type.Description, type.Fields, type.Lifecycle, type.Uniqueness, type.IsSingleton,
            }, Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            response.IsSuccessStatusCode.Should().BeTrue($"{type.Name}: {body}");
        }
    }

    [Fact]
    public async Task Setup_creates_every_type_and_a_second_run_creates_none()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        var admin = await host.CreateAdminClientAsync(tenant, Ct);

        var first = JsonDocument.Parse(await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.OK));
        var second = JsonDocument.Parse(await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.OK));

        first.RootElement.GetProperty("created").GetArrayLength().Should().Be(TypeCount);
        second.RootElement.GetProperty("created").GetArrayLength().Should().Be(0);
        second.RootElement.GetProperty("alreadyThere").GetArrayLength().Should().Be(TypeCount);

        await using var session = host.OpenSession(tenant);
        (await session.Query<ContentTypeDefinition>().CountAsync(Ct)).Should().Be(TypeCount);
    }

    [Fact]
    public async Task Setup_refuses_a_tenant_that_already_has_another_type_of_the_same_name()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        var admin = await host.CreateAdminClientAsync(tenant, Ct);
        var made = await admin.PostAsJsonAsync("/api/content-types", new
        {
            name = "class", displayName = "Yoga class", fields = new[] { new { name = "Mat", displayName = "Mat", type = "string" } },
        }, Ct);
        made.IsSuccessStatusCode.Should().BeTrue(await made.Content.ReadAsStringAsync(Ct));

        var body = await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.Conflict);

        body.Should().Contain("'class'");
        await using var session = host.OpenSession(tenant);
        (await session.Query<ContentTypeDefinition>().CountAsync(Ct)).Should().Be(1, "nothing was created");
    }

    [Fact]
    public async Task Setup_adds_what_an_earlier_version_lacks_and_leaves_the_rest_as_it_was()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        var admin = await host.CreateAdminClientAsync(tenant, Ct);
        var before = await StoreEarlierVersionAsync(tenant);
        var year = JsonDocument.Parse(await ShouldBeAsync(
            await CreateAsync(admin, "school-year", new { StartYear = 2027, AgeCutOff = "2027-10-31" }), HttpStatusCode.OK)).RootElement.GetProperty("id").GetGuid();
        var data = new { SchoolYear = year, GradeLevel = 7, Code = "OLD", Name = "Sample old fee", Amount = 100.5m };
        var fee = JsonDocument.Parse(await ShouldBeAsync(await CreateAsync(admin, "fee-schedule-line", data), HttpStatusCode.OK)).RootElement.GetProperty("id").GetGuid();

        var report = JsonDocument.Parse(await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.OK)).RootElement;

        Texts(report, "created").Should().Equal("payment-plan", "programme-term");
        Texts(report, "fieldsAdded").Should().Equal("section.Capacity", "learner.HealthNotes", "fee-schedule-line.Category (optional, because there are entries without it)");
        Texts(report, "alreadyThere").Should().HaveCount(TypeCount - 2);
        Texts(report, "leftAsIs").Should().Equal("learner.FirstName is optional here and required in this version.");

        var after = await DefinitionsAsync(tenant);
        after.Should().HaveCount(TypeCount);
        foreach (var (name, was) in before)
        {
            after[name].DisplayName.Should().Be(was.DisplayName);
            JsonSerializer.Serialize(after[name].Fields.Take(was.Fields.Count)).Should().Be(JsonSerializer.Serialize(was.Fields), name);
            var kept = SchoolTypeDefinitions.CheckedHere.ContainsKey(name) ? null : was.Uniqueness;
            JsonSerializer.Serialize(after[name].Uniqueness).Should().Be(JsonSerializer.Serialize(kept), name);
        }

        var saved = await admin.PutAsJsonAsync($"/api/contents/{fee}", new { data = Named(data) }, Ct);
        await ShouldBeAsync(saved, HttpStatusCode.OK);

        var again = JsonDocument.Parse(await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.OK)).RootElement;
        Texts(again, "created").Should().BeEmpty();
        Texts(again, "fieldsAdded").Should().BeEmpty();
        Texts(again, "leftAsIs").Should().Contain("fee-schedule-line.Category is optional here and required in this version.").And.HaveCount(2);
    }

    [Fact]
    public async Task A_school_with_entries_gets_the_new_types_and_settings_and_its_old_entries_still_work()
    {
        var school = await OpenAsync(host, StoreEarlierTypesAsync);
        var learner = await school.AddLearnerAsync();
        var enrolment = await school.EnrolAsync(learner);
        await school.WithdrawSubsidyAsync(enrolment, 400.25m);
        await using (var session = host.OpenSession(school.Slug))
        {
            var old = (await session.LoadAsync<Content>(learner, Ct))!;
            old.Data["LastName"] = "  Nin\u0303ohan ";
            session.Store(old);
            await session.SaveChangesAsync(Ct);
        }

        var report = JsonDocument.Parse(await ShouldBeAsync(await school.Admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.OK)).RootElement;

        Texts(report, "created").Should().Equal("health-record", "billing-summary-line", "transfer-record", "tuition-increase", "tuition-increase-use",
            "grading-policy", "approved-weights", "score-excuse", "learning-rating", "year-end-rating", "outside-grade", "term-lock", "term-reopening",
            "moved-term-decision", "head-decision", "remedial-mark", "award-clearance", "report-card-issue");
        Texts(report, "fieldsAdded").Should().Equal(
            "school-profile.SchoolHead", "school-year.EnrolmentOpensOn", "school-year.WithdrawnSubsidyDueDays", "school-year.WithdrawnSubsidyDueOn",
            "school-year.PostFrom", "school-year.PostUntil",
            "school-term.ClassDays", "section.TrackStrand", "class.WeightGroup", "class.Units", "class.PartOf", "class.TermsTaught", "class.AcceptOpenAverages",
            "learner.MothersMaidenName", "learner.MotherTongue", "learner.NotTheSameAs", "learner.ComparedBy", "learner.ComparedOn",
            "learner-document.Earlier", "enrolment.MovedOn", "enrolment.SectionsBefore", "enrolment.UndoReason", "enrolment.FirstAttendance", "enrolment step UndoCompletion", "attendance-day.Cleared", "attendance-day.ClearReason", "attendance-day.ClearedBy", "attendance-day.ClearedAt", "billing-line.CorrectionReason", "billing-line.ReceivedBefore",
            "ledger-entry.AcceptUsedReceipt", "ledger-entry.RequestMark",
            "score.Cleared", "score.ClearReason", "score.ClearedBy", "score.ClearedAt");
        Texts(report, "leftAsIs").Should().BeEmpty();
        Texts(report, "alreadyThere").Should().HaveCount(25);

        // Nothing is decided for the school: the amount has no date until somebody sets one.
        var path = $"/api/schools/learners/{learner}/statement?schoolYear=2027&asOf=2027-10-01";
        var before = await ReadAsync(school.Cashier, path);
        before.GetProperty("dueDateNotDecided").GetProperty("remaining").GetDecimal().Should().Be(400.25m);
        await ShouldBeAsync(await school.UpdateAsync(school.Principal, school.Year, ("WithdrawnSubsidyDueDays", 30)), HttpStatusCode.OK);
        (await ReadAsync(school.Cashier, path)).GetProperty("dueDateNotDecided").ValueKind.Should().Be(JsonValueKind.Null);

        (await ReadAsync(school.Registrar, $"/api/schools/learners/{learner}/record")).GetProperty("displayName").GetString().Should().Be("Ni\u00f1ohan, Subok");
        await ShouldBeAsync(await school.UpdateAsync(school.Registrar, learner, ("MiddleName", "Katha")), HttpStatusCode.OK);
        (await school.StoredAsync(learner))!.Data["LastName"].Should().Be("Ni\u00f1ohan", "saving it again cleans it");
        await school.AddAsync(school.Registrar, SchoolTypes.TransferRecord, new { Learner = learner, OtherSchoolId = "SAMPLE-9", LastSchoolYear = 2026, GradeLevel = 6 });
    }

    [Fact]
    public async Task A_school_of_an_earlier_version_is_brought_up_to_date_when_the_program_starts()
    {
        var school = await OpenAsync(host, StoreEarlierTypesAsync);
        await using (var session = host.OpenSession(school.Slug))
        {
            var outside = SchoolTypeDefinitions.All().Single(t => t.Name == SchoolTypes.OutsideGrade);
            outside.Fields.Single(f => f.Name == "Grade").IsRequired = true;
            session.Store(outside);
            await session.SaveChangesAsync(Ct);
        }

        var notASchool = await host.CreateTenantAsync(ct: Ct);

        await host.Services.RunBarakoModuleSeedersAsync(Ct);

        await using var after = host.OpenSession(school.Slug);
        var types = await after.Query<ContentTypeDefinition>().ToListAsync(Ct);
        types.Select(t => t.Name).Should().Contain(SchoolTypeDefinitions.All().Select(t => t.Name));
        types.Single(t => t.Name == SchoolTypes.Enrolment).Fields.Select(f => f.Name).Should().Contain("FirstAttendance");
        types.Single(t => t.Name == SchoolTypes.OutsideGrade).Fields.Single(f => f.Name == "Grade").IsRequired.Should().BeFalse();
        await using var other = host.OpenSession(notASchool);
        (await other.Query<ContentTypeDefinition>().AnyAsync(t => t.Name == SchoolTypes.Enrolment, Ct)).Should().BeFalse("nobody made it a school");
    }

    [Fact]
    public async Task A_role_of_an_earlier_version_reads_the_new_fields_and_still_not_those_the_school_took_away()
    {
        const string bill = SchoolTypes.BillingLine;
        string[] added = ["CorrectionReason", "ReceivedBefore"];
        var earlier = (await EarlierTypesAsync()).ToDictionary(t => t.Name, t => t.Fields.Select(f => f.Name).ToHashSet());
        await using var before = host.OpenSession();
        Guid[] ids = [.. SchoolRoleRules.All.Select(r => r.Role.Id)];
        var kept = await before.LoadManyAsync<Role>(Ct, ids);
        try
        {
            // As the version before left it, when nothing was written down about the lists yet. The cashier was not to see remarks.
            await ChangeRolesAsync(held => held.Read.ReadableFields?.RemoveAll(f => earlier.TryGetValue(held.ContentTypeSlug, out var fields) ? !fields.Contains(f) : f == "CancelReason"), "Remarks");
            var school = await OpenAsync(host, StoreEarlierTypesAsync);
            var statement = await school.AddAsync(school.Registrar, SchoolTypes.BillingStatement, new { SchoolYear = school.Year, Program = "sample-voucher", Number = "SAMPLE-1", BilledOn = "2027-09-30" });
            var line = await school.AddAsync(school.Registrar, bill, new { Statement = statement, Learner = await school.AddLearnerAsync(), GradeLevel = 7, Amount = 9000, Status = "sent" });
            await ShouldBeAsync(await school.UpdateAsync(school.Registrar, line, ("Status", "paid"), ("ReceivedAmount", 9000m), ("ReceivedOn", "2027-10-10")), HttpStatusCode.OK);

            await host.Services.RunBarakoModuleSeedersAsync(Ct);

            (await CashiersFieldsAsync()).Should().Contain(added).And.NotContain("Remarks").And.OnlyHaveUniqueItems();
            await ShouldBeAsync(await school.UpdateAsync(school.Cashier, line, ("ReceivedAmount", 8999.99m), ("CorrectionReason", "Sample typing mistake")), HttpStatusCode.OK);
            (await ReadAsync(school.Cashier, $"/api/contents/{line}")).GetProperty("data").GetProperty("ReceivedBefore").GetString().Should().Contain("9,000.00");

            await using (var now = host.OpenSession())
            {
                var lists = Lists(await now.LoadManyAsync<Role>(Ct, ids));
                lists.Should().HaveCountGreaterThan(10);
                lists.Should().BeEquivalentTo(Lists(kept).Where(f => f != (SchoolRoles.Cashier.Name, bill, "Remarks")), "every other role has its new fields too");
            }

            // Taken away by hand after this version gave it, it stays away.
            await ChangeRolesAsync(_ => { }, "CorrectionReason");
            await host.Services.RunBarakoModuleSeedersAsync(Ct);
            (await CashiersFieldsAsync()).Should().Contain("ReceivedBefore").And.NotContain("CorrectionReason");
        }
        finally
        {
            // The roles are every school's in this host.
            await using var after = host.OpenSession();
            after.Store(kept.ToArray());
            await after.SaveChangesAsync(Ct);
        }

        async Task ChangeRolesAsync(Action<ContentTypePermission> change, string takenFromTheCashier)
        {
            await using var session = host.OpenSession();
            foreach (var role in await session.LoadManyAsync<Role>(Ct, ids))
            {
                role.Permissions.ForEach(change);
                role.Permissions.Find(p => role.Id == SchoolRoles.Cashier.Id && p.ContentTypeSlug == bill)?.Read.ReadableFields!.Remove(takenFromTheCashier);
                session.Store(role);
            }

            if (takenFromTheCashier == "Remarks")
            {
                session.Delete<OfferedFields>(OfferedFields.TheOne);
            }

            await session.SaveChangesAsync(Ct);
        }

        static List<(string Role, string Type, string Field)> Lists(IEnumerable<Role> roles) =>
            [.. roles.SelectMany(r => r.Permissions.SelectMany(p => (p.Read.ReadableFields ?? []).Select(f => (r.Name, p.ContentTypeSlug, f))))];

        async Task<List<string>> CashiersFieldsAsync()
        {
            await using var session = host.OpenSession();
            return (await session.LoadAsync<Role>(SchoolRoles.Cashier.Id, Ct))!.Permissions.Single(p => p.ContentTypeSlug == bill).Read.ReadableFields!;
        }
    }

    [Fact]
    public async Task Setup_stores_nothing_when_a_field_holds_another_kind_of_value()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        var admin = await host.CreateAdminClientAsync(tenant, Ct);
        await using (var session = host.OpenSession(tenant))
        {
            var section = SchoolTypeDefinitions.All().Single(t => t.Name == "section");
            section.Fields.RemoveAll(f => f.Name == "Adviser");
            section.Fields.Single(f => f.Name == "Capacity").Type = "string";
            session.Store(section);
            await session.SaveChangesAsync(Ct);
        }

        var body = await ShouldBeAsync(await admin.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.Conflict);

        body.Should().Contain("'section.Capacity' holds string here");
        (await DefinitionsAsync(tenant)).Should().ContainSingle().Which.Value.Fields.Should().NotContain(f => f.Name == "Adviser");
    }

    [Fact]
    public void The_run_host_lets_one_registrar_take_every_step_of_an_enrolment()
    {
        var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "school.json"))).RootElement;

        var allowed = settings.GetProperty("Lifecycle").GetProperty("AllowSelfTransition").GetProperty(SchoolTypes.Enrolment).EnumerateObject().ToList();

        allowed.Should().OnlyContain(m => m.Value.GetBoolean());
        allowed.Select(m => m.Name).Should().BeEquivalentTo(EnrolmentMoves.All.Select(m => m.Name).Distinct().Append(EnrolmentMoves.UndoCompletion));
    }

    [Fact]
    public async Task Two_admins_setting_up_at_once_make_one_of_each()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        var admin = await host.CreateAdminClientAsync(tenant, Ct);

        var sent = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => admin.PostAsync("/api/schools/setup", null, Ct)));

        sent.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        await using var session = host.OpenSession(tenant);
        (await session.Query<ContentTypeDefinition>().CountAsync(Ct)).Should().Be(TypeCount);
    }

    [Fact]
    public async Task Setup_is_for_an_admin_and_nobody_on_the_school_staff()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        foreach (var role in SchoolRoleRules.All.Select(r => r.Role))
        {
            var caller = await host.CreateClientAsync([role.Name], tenant, Ct);
            await ShouldBeAsync(await caller.PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.Forbidden);
        }

        await ShouldBeAsync(await host.CreateClient().PostAsync("/api/schools/setup", null, Ct), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task No_type_is_public_or_event_sourced_in_the_default_tenant_or_a_new_school()
    {
        var school = await OpenAsync(host);
        foreach (var tenant in new[] { null, school.Slug })
        {
            await using var session = host.OpenSession(tenant);
            var types = await session.Query<ContentTypeDefinition>().ToListAsync(Ct);
            var ours = types.Where(t => SchoolTypeDefinitions.FieldNames(t.Name) is not null).ToList();
            ours.Should().HaveCount(TypeCount);
            ours.Should().OnlyContain(t => !t.IsPubliclyDeliverable && t.Lookup == null);

            var sourced = await session.Query<ContentTypeSourcingPolicy>().Where(p => p.EventSourced).ToListAsync(Ct);
            sourced.Select(p => p.Name).Should().NotIntersectWith(ours.Select(t => t.Name));
        }
    }

    [Fact]
    public async Task An_admin_cannot_make_a_school_type_public()
    {
        var school = await OpenAsync(host);

        var delivery = await school.Admin.PutAsJsonAsync("/api/content-types/learner/public-delivery", new { enabled = true, acknowledgeExposure = true }, Ct);
        (await ShouldBeAsync(delivery, HttpStatusCode.BadRequest)).Should().Contain("anonymous callers");

        var lookup = await school.Admin.PutAsJsonAsync("/api/content-types/learner/lookup",
            new { lookup = new { keyFields = new[] { "LastName", "FirstName" }, returnFields = new[] { "Sex" } } }, Ct);
        await ShouldBeAsync(lookup, HttpStatusCode.BadRequest);

        await using var session = host.OpenSession(school.Slug);
        var learner = await session.Query<ContentTypeDefinition>().SingleAsync(t => t.Name == "learner", Ct);
        learner.IsPubliclyDeliverable.Should().BeFalse();
        learner.Lookup.Should().BeNull();
    }

    [Fact]
    public async Task A_school_type_cannot_be_event_sourced()
    {
        var tenant = await host.CreateTenantAsync(ct: Ct);
        await using (var session = host.OpenSession(tenant))
        {
            session.Store(new ContentTypeSourcingPolicy { Name = "learner", EventSourced = true });
            var save = () => session.SaveChangesAsync(Ct);
            (await save.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("cannot be event sourced");
        }

        var admin = await host.CreateAdminClientAsync(tenant, Ct);
        var response = await admin.PostAsJsonAsync("/api/content-types", new
        {
            name = "learner", displayName = "Learner", eventSourced = true,
            fields = new[] { new { name = "LastName", displayName = "Last name", type = "string" } },
        }, Ct);

        await ShouldBeAsync(response, HttpStatusCode.BadRequest);
        await using var after = host.OpenSession(tenant);
        (await after.Query<ContentTypeDefinition>().CountAsync(Ct)).Should().Be(0);
    }

    /// <summary>
    /// The types as a school set up on 24 December 2026 holds them, before the tuition increase, the billing
    /// summary, the transfer record and the school year settings. Read from a file, so no later change here can alter it.
    /// </summary>
    private async Task StoreEarlierTypesAsync(string tenant)
    {
        var types = await EarlierTypesAsync();
        types.Should().HaveCount(25);
        await using var session = host.OpenSession(tenant);
        foreach (var type in types)
        {
            type.Id = Guid.NewGuid();
            session.Store(type);
            session.Store(new ContentTypeSourcingPolicy { Name = type.Name, EventSourced = false });
        }

        await session.SaveChangesAsync(Ct);
    }

    private static async Task<List<ContentTypeDefinition>> EarlierTypesAsync() => JsonSerializer.Deserialize<List<ContentTypeDefinition>>(
        await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "earlier-school-types.json"), Ct))!;

    /// <summary>What a school set up before some types and fields existed holds, with two changes of its own.</summary>
    private async Task<IReadOnlyDictionary<string, ContentTypeDefinition>> StoreEarlierVersionAsync(string tenant)
    {
        await using var session = host.OpenSession(tenant);
        foreach (var type in SchoolTypeDefinitions.All().Where(t => t.Name is not ("payment-plan" or "programme-term")))
        {
            type.Fields.RemoveAll(f => (type.Name, f.Name) is ("learner", "HealthNotes") or ("section", "Capacity") or ("fee-schedule-line", "Category"));
            if (type.Name == "learner")
            {
                type.DisplayName = "Our pupil";
                type.Fields.Single(f => f.Name == "FirstName").IsRequired = false;
                type.Fields.Add(new FieldDefinition { Name = "House", DisplayName = "House", Type = "string" });
            }

            session.Store(type);
            session.Store(new ContentTypeSourcingPolicy { Name = type.Name, EventSourced = false });
        }

        await session.SaveChangesAsync(Ct);
        return await DefinitionsAsync(tenant);
    }

    private async Task<IReadOnlyDictionary<string, ContentTypeDefinition>> DefinitionsAsync(string tenant)
    {
        await using var session = host.OpenSession(tenant);
        return (await session.Query<ContentTypeDefinition>().ToListAsync(Ct)).ToDictionary(t => t.Name);
    }

    private static IReadOnlyList<string> Texts(JsonElement from, string name) => [.. from.GetProperty(name).EnumerateArray().Select(t => t.GetString()!)];
}
