using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Guards;
using Xunit;
using static PhSchool.Module.Tests.TestSchool;

namespace PhSchool.Module.Tests;

[Collection(nameof(SchoolCollection))]
public class LedgerTests(SchoolHost host)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task No_route_changes_or_removes_a_posted_entry_even_for_the_platform_admin()
    {
        var school = await OpenAsync(host);
        var entry = await PostedChargeAsync(school);
        var super = await SuperAdminAsync(school);
        var before = Snapshot(await school.StoredAsync(entry));

        foreach (var caller in new[] { school.Cashier, school.Admin, super })
        {
            var attempts = new Dictionary<string, HttpResponseMessage>
            {
                ["update"] = await school.UpdateAsync(caller, entry, ("Amount", 1)),
                ["update to the same"] = await school.UpdateAsync(caller, entry),
                ["status"] = await caller.PutAsJsonAsync($"/api/contents/{entry}/status", new { newStatus = 2 }, Ct),
                ["transition"] = await MoveAsync(caller, entry, "Post"),
                ["rollback"] = await caller.PostAsync($"/api/contents/{entry}/rollback/{Guid.NewGuid()}", null, Ct),
                ["schedule"] = await caller.PutAsJsonAsync($"/api/contents/{entry}/schedule",
                    new { scheduledPublishAt = DateTime.UtcNow.AddDays(1) }, Ct),
                ["hide"] = await caller.PutAsJsonAsync($"/api/contents/{entry}/schedule",
                    new { scheduledSensitivity = 2, scheduledSensitivityAt = DateTime.UtcNow.AddDays(1) }, Ct),
                ["erase"] = await caller.DeleteAsync($"/api/contents/{entry}/erase", Ct),
                ["delete"] = await caller.DeleteAsync($"/api/contents/{entry}", Ct),
                ["batch"] = await caller.PostAsJsonAsync("/api/contents/batch",
                    new { steps = new[] { new { op = "transition", contentType = "ledger-entry", id = entry, transition = "Post" } } }, Ct),
            };

            foreach (var (name, response) in attempts)
            {
                response.IsSuccessStatusCode.Should().BeFalse($"{name} was sent");
                ((int)response.StatusCode).Should().BeLessThan(500, $"{name} answered {await response.Content.ReadAsStringAsync(Ct)}");
            }

            Snapshot(await school.StoredAsync(entry)).Should().Be(before);
        }
    }

    [Fact]
    public async Task A_workflow_cannot_change_a_posted_entry_or_post_one_around_the_rules()
    {
        var school = await OpenAsync(host);
        var entry = await PostedChargeAsync(school);
        var before = Snapshot(await school.StoredAsync(entry));

        foreach (var (field, value) in new[] { ("data.Amount", "1"), ("data.Description", "changed"), ("Status", "Archived") })
        {
            await RunAsync(school, "UpdateField", entry, new() { ["Field"] = field, ["Value"] = value });
            Snapshot(await school.StoredAsync(entry)).Should().Be(before, $"a workflow set {field}");
        }

        var enrolment = (await school.StoredAsync(entry))!.Data["Enrolment"].ToString()!;
        await RunAsync(school, "CreateTask", entry, new()
        {
            ["ContentType"] = "ledger-entry", ["Data.Enrolment"] = enrolment, ["Data.Kind"] = "payment",
            ["Data.Amount"] = "500", ["Data.EntryDate"] = "2027-06-15",
        });
        (await ListIdsAsync(school.Cashier, SchoolTypes.LedgerEntry)).Should().Equal(entry);
    }

    [Fact]
    public async Task A_write_straight_to_the_store_cannot_change_remove_or_misspell_a_posted_entry()
    {
        var school = await OpenAsync(host);
        var id = await PostedChargeAsync(school);
        var writes = new Dictionary<string, Action<IDocumentSession, Content>>
        {
            ["amount"] = (s, c) => { c.Data["Amount"] = 1m; s.Store(c); },
            ["status"] = (s, c) => { c.Status = ContentStatus.Archived; s.Store(c); },
            ["level"] = (s, c) => { c.Sensitivity = SensitivityLevel.Hidden; s.Store(c); },
            ["delete"] = (s, c) => s.Delete(c),
            ["delete by id"] = (s, c) => s.Delete<Content>(c.Id),
            ["unnumbered payment"] = (s, c) => s.Store(Copy(c, "payment", null)),
            ["unplaced charge"] = (s, c) => { var copy = Copy(c, "charge", null); copy.Data.Remove("Sequence"); s.Store(copy); },
            ["numbered charge"] = (s, c) => s.Store(Copy(c, "charge", "PAY-000900")),
            ["misspelled type"] = (s, c) => s.Store(Copy(c, "charge", null, "Ledger-Entry")),
        };

        foreach (var (name, write) in writes)
        {
            await using var session = host.OpenSession(school.Slug);
            write(session, (await session.LoadAsync<Content>(id, Ct))!);
            var save = () => session.SaveChangesAsync(Ct);
            await save.Should().ThrowAsync<SchoolRecordRefusedException>(name);
        }

        (await ListIdsAsync(school.Cashier, SchoolTypes.LedgerEntry)).Should().Equal(id);
    }

    [Fact]
    public async Task An_enrolment_with_ledger_entries_cannot_be_erased_from_under_them()
    {
        var school = await OpenAsync(host);
        var super = await SuperAdminAsync(school);
        var enrolment = (await school.StoredAsync(await PostedChargeAsync(school)))!.Data["Enrolment"];
        var unused = await school.ApplyAsync(await school.AddLearnerAsync("Walang singil"));

        await ShouldBeAsync(await super.DeleteAsync($"/api/contents/{enrolment}/erase", Ct), HttpStatusCode.BadRequest);

        (await super.DeleteAsync($"/api/contents/{unused}/erase", Ct)).IsSuccessStatusCode.Should().BeTrue();
        (await school.StoredAsync(unused)).Should().BeNull();
    }

    [Fact]
    public async Task A_workflow_cannot_make_a_score_around_the_class_record_rules()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.EnrolAsync(await school.AddLearnerAsync());
        var item = await school.AddItemAsync(highest: 20);

        await RunAsync(school, "CreateTask", enrolment, new()
        {
            ["ContentType"] = "score", ["Data.Item"] = item.ToString(), ["Data.Class"] = school.Class.ToString(),
            ["Data.Enrolment"] = enrolment.ToString(), ["Data.Points"] = "999",
        });

        (await ListIdsAsync(school.Teacher, SchoolTypes.Score)).Should().BeEmpty();
    }

    [Fact]
    public async Task Payment_numbers_have_no_gap_after_refused_and_dry_run_payments()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.ApplyAsync(await school.AddLearnerAsync());
        var good = Entry(enrolment, "payment", 100.25m);

        var first = await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, good);
        await ShouldBeAsync(await CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "payment", 0m)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "payment", 10.005m)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(Guid.NewGuid(), "payment", 10m)), HttpStatusCode.BadRequest);
        await ShouldBeAsync(await school.Cashier.PostAsJsonAsync("/api/contents",
            new { contentType = "ledger-entry", data = Named(good), dryRun = true }, Ct), HttpStatusCode.OK);
        // The first step takes a number, the second is refused, and both go.
        var batch = await ShouldBeAsync(await school.Cashier.PostAsJsonAsync("/api/contents/batch", new
        {
            steps = new[]
            {
                new { op = "create", id = Guid.NewGuid(), contentType = "ledger-entry", data = Named(good) },
                new { op = "create", id = Guid.NewGuid(), contentType = "ledger-entry", data = Named(Entry(enrolment, "refund", 5000m)) },
            },
        }, Ct), HttpStatusCode.BadRequest);
        batch.Should().Contain("refund", "the first step was taken and the second is why it was refused");
        await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", 900m));
        var sent = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, good)));

        var numbers = new List<string>();
        foreach (var id in sent.Prepend(first))
        {
            numbers.Add((string)(await school.StoredAsync(id))!.Data["Number"]);
        }

        numbers.Order().Should().Equal(Enumerable.Range(1, 7).Select(n => $"PAY-{n:D6}"));
    }

    [Fact]
    public async Task A_cashier_cannot_choose_a_payment_number()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.ApplyAsync(await school.AddLearnerAsync());
        var data = (Dictionary<string, object>)Entry(enrolment, "payment", 100m);
        data["Number"] = "PAY-999999";

        var id = await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, data);

        (await school.StoredAsync(id))!.Data["Number"].Should().Be("PAY-000001");
    }

    [Fact]
    public async Task A_void_matches_the_entry_it_voids_and_happens_once()
    {
        var school = await OpenAsync(host);
        var enrolment = await school.ApplyAsync(await school.AddLearnerAsync("Una"));
        var other = await school.ApplyAsync(await school.AddLearnerAsync("Pangalawa"));
        var charge = await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "charge", 250.75m));

        foreach (var wrong in new[]
        {
            Entry(enrolment, "void", 250.75m, charge),
            Entry(enrolment, "void", 250.74m, charge, "Sample reason"),
            Entry(other, "void", 250.75m, charge, "Sample reason"),
            Entry(enrolment, "void", 250.75m, null, "Sample reason"),
            Entry(enrolment, "charge", 250.75m, charge),
        })
        {
            await ShouldBeAsync(await CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, wrong), HttpStatusCode.BadRequest);
        }

        var right = Entry(enrolment, "void", 250.75m, charge, "Sample reason");
        var voided = await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, right);

        (await CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, right)).IsSuccessStatusCode.Should().BeFalse();
        await ShouldBeAsync(await CreateAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(enrolment, "void", 250.75m, voided, "Sample reason")), HttpStatusCode.BadRequest);
        (await ListIdsAsync(school.Cashier, SchoolTypes.LedgerEntry)).Should().BeEquivalentTo([charge, voided]);
    }

    private static async Task<Guid> PostedChargeAsync(TestSchool school) =>
        await school.AddAsync(school.Cashier, SchoolTypes.LedgerEntry, Entry(await school.ApplyAsync(await school.AddLearnerAsync()), "charge", 1000.50m));

    private async Task<HttpClient> SuperAdminAsync(TestSchool school)
    {
        var client = await host.CreateClientAsync(["SuperAdmin"], school.Slug, Ct);
        await ShouldBeAsync(await client.GetAsync("/api/contents?contentType=ledger-entry", Ct), HttpStatusCode.OK);
        return client;
    }

    private async Task RunAsync(TestSchool school, string action, Guid entry, Dictionary<string, string> parameters)
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<barakoCMS.Infrastructure.Multitenancy.TenantContext>().Slug = school.Slug;
        var run = scope.ServiceProvider.GetServices<IWorkflowAction>().Single(a => a.Type == action);
        var result = await Record.ExceptionAsync(async () =>
        {
            var outcome = await run.RunAsync(parameters, (await school.StoredAsync(entry))!, Ct);
            outcome.Succeeded.Should().BeFalse(action);
        });
        result.Should().Match<Exception?>(e => e == null || e is SchoolRecordRefusedException);
    }

    private static Content Copy(Content entry, string kind, string? number, string type = "ledger-entry")
    {
        var data = new Dictionary<string, object>(entry.Data) { ["Kind"] = kind };
        if (number is not null)
        {
            data["Number"] = number;
        }

        return new Content { Id = Guid.NewGuid(), ContentType = type, Data = data, LifecycleState = entry.LifecycleState };
    }

    private static string Snapshot(Content? entry) => JsonSerializer.Serialize(entry);
}
