using System.Net;
using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>
/// An install keeps the file it installed, per tenant, next to the record (#1204): the exact text the
/// recorded hash was taken over, written in the install's transaction and removed with the record.
/// </summary>
[Collection("Integration1")]
public class PackageBaselineTests
{
    private const string Marker = "baseline-marker-5521";

    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;

    public PackageBaselineTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _callers = new ConfigCallers(fixture);
    }

    private async Task<(string Tenant, HttpClient Client)> NewTenantAsync()
    {
        var tenant = await _callers.TenantAsync();
        return (tenant, await _callers.SuperAdminAsync(tenant));
    }

    private Task<TenantPackageFile?> FileAsync(string tenant) =>
        _callers.InTenantAsync(tenant, s => s.LoadAsync<TenantPackageFile>(TenantPackageFile.SingletonId, Ct));

    private Task<TenantPackage?> RecordAsync(string tenant) =>
        _callers.InTenantAsync(tenant, s => s.LoadAsync<TenantPackage>(TenantPackage.SingletonId, Ct));

    /// <summary>A record with no stored file.</summary>
    private Task RecordWithoutFileAsync(string tenant, Dictionary<string, object> document) =>
        _callers.StoreInTenantAsync(tenant, new TenantPackage
        {
            Name = "blog-starter", Version = "1.0.0", Title = "Blog starter", Hash = HashOf(document),
            CoreVersionAtInstall = "6.0.0", Sections = ["contentTypes", "roles"], InstalledAt = DateTime.UtcNow, InstalledBy = "no-file",
        });

    private static async Task<bool> HasBaselineAsync(HttpClient client) =>
        (await InstalledAsync(client))!.Value.GetProperty("hasBaseline").GetBoolean();

    [Fact]
    public async Task An_install_keeps_the_exact_file_its_hash_was_taken_over()
    {
        var (tenant, client) = await NewTenantAsync();
        var (document, _, _) = Sample();
        ((Dictionary<string, object>)document["package"])["description"] = Marker;

        var (response, body) = await PlanThenInstallAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var file = await FileAsync(tenant);
        file.Should().NotBeNull("the install stored the file");
        file!.Json.Should().Be(CanonicalOf(document), "the stored text is the canonical file, header and all, and not the body the engine read");
        file.Json.Should().Contain(Marker).And.Contain("\"package\"");
        file.Sha256.Should().Be(HashOf(document));
        PackageHash.Of(file.Json).Should().Be((await RecordAsync(tenant))!.Hash, "the text and the recorded hash agree, which is what a later check relies on");
        (await HasBaselineAsync(client)).Should().BeTrue();
    }

    [Fact]
    public async Task A_record_with_no_stored_file_reads_hasBaseline_false_and_is_answered_as_it_was()
    {
        var (tenant, client) = await NewTenantAsync();
        var (document, _, _) = Sample();
        await RecordWithoutFileAsync(tenant, document);

        (await HasBaselineAsync(client)).Should().BeFalse("no file is stored for the record");
        var (planned, plan) = await PackagePlanAsync(client, document);
        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        plan.GetProperty("package").GetProperty("state").GetString().Should().Be("same");

        var (same, sameBody) = await PackageInstallAsync(client, document, HashOf(document));
        same.StatusCode.Should().Be(HttpStatusCode.OK, sameBody.ToString());
        sameBody.GetProperty("package").GetProperty("state").GetString().Should().Be("same");
        (await FileAsync(tenant)).Should().BeNull("the same file again writes nothing, so the record stays without a baseline");
        (await HasBaselineAsync(client)).Should().BeFalse();

        var (newer, _, _) = Sample(version: "1.1.0");
        var (other, otherBody) = await PackageInstallAsync(client, newer, HashOf(newer));
        other.StatusCode.Should().Be(HttpStatusCode.Conflict, otherBody.ToString());
        otherBody.GetProperty("plan").GetProperty("errors").EnumerateArray().Single().GetString().Should().Contain("the plan says whether it can be installed as an upgrade");
        (await FileAsync(tenant)).Should().BeNull("a refused install stores nothing");
        (await RecordAsync(tenant))!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_file_with_text_beyond_ascii_is_stored_and_hashed_as_the_same_text()
    {
        var (tenant, client) = await NewTenantAsync();
        var (document, _, _) = Sample();
        ((Dictionary<string, object>)document["package"])["description"] = "caf\u00e9 \u65e5\u672c\u8a9e \ud83d\ude00";

        var (response, body) = await PlanThenInstallAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var file = (await FileAsync(tenant))!;
        file.Json.Should().Be(CanonicalOf(document)).And.Contain("caf\u00e9").And.Contain("\u65e5\u672c\u8a9e").And.Contain("\ud83d\ude00");
        PackageHash.Of(file.Json).Should().Be((await RecordAsync(tenant))!.Hash, "the stored text hashes to the recorded hash");
    }

    [Fact]
    public async Task A_stored_file_is_a_baseline_only_when_its_hash_is_the_records_hash()
    {
        var (matching, matchingClient) = await NewTenantAsync();
        var (mismatched, mismatchedClient) = await NewTenantAsync();
        var (first, _, _) = Sample(name: "blog-starter");
        var (second, _, _) = Sample(name: "blog-starter");
        await RecordWithoutFileAsync(matching, first);
        await _callers.StoreInTenantAsync(matching, new TenantPackageFile { Json = CanonicalOf(first), Sha256 = HashOf(first) });
        await RecordWithoutFileAsync(mismatched, second);
        // The file of another install of the same package, left beside a record it does not belong to.
        await _callers.StoreInTenantAsync(mismatched, new TenantPackageFile { Json = CanonicalOf(first), Sha256 = HashOf(first) });

        HashOf(first).Should().NotBe(HashOf(second), "the control: the two files differ, so the pair below is a real mismatch");
        (await FileAsync(mismatched)).Should().NotBeNull("the control: a file is stored");
        (await HasBaselineAsync(matchingClient)).Should().BeTrue();
        (await HasBaselineAsync(mismatchedClient)).Should().BeFalse("the stored file is not the file this record hashed");
    }

    [Fact]
    public async Task An_install_that_is_refused_stores_no_file()
    {
        var (wrongHash, wrongHashClient) = await NewTenantAsync();
        var (document, _, _) = Sample();
        var (mismatch, _) = await PackageInstallAsync(wrongHashClient, document, new string('0', 64));
        mismatch.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await FileAsync(wrongHash)).Should().BeNull("the hash did not match");

        var (unmet, unmetClient) = await NewTenantAsync();
        var (needy, _, _) = Sample();
        ((Dictionary<string, object>)needy["package"])["requires"] = new { core = ">=999.0.0" };
        var (needsNewer, _) = await PackageInstallAsync(unmetClient, needy, HashOf(needy));
        needsNewer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await FileAsync(unmet)).Should().BeNull("a requirement is not met");

        var (failing, failingClient) = await NewTenantAsync();
        var (broken, _, _) = Sample();
        broken["siteSettings"] = new Dictionary<string, object> { ["other"] = new { status = "Published" } };
        var (invalid, _) = await PackageInstallAsync(failingClient, broken, HashOf(broken));
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await FileAsync(failing)).Should().BeNull("a section failed, so nothing was kept");
        (await InstalledAsync(failingClient)).Should().BeNull();
    }

    [Fact]
    public async Task A_refused_second_install_leaves_the_first_file_as_it_was()
    {
        var (tenant, client) = await NewTenantAsync();
        var (first, _, _) = Sample();
        (await PlanThenInstallAsync(client, first)).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var (newer, _, _) = Sample(version: "1.1.0");
        var (otherVersion, _) = await PackageInstallAsync(client, newer, HashOf(newer));
        var (shop, _, _) = Sample(name: "shop-starter");
        var (otherPackage, _) = await PackageInstallAsync(client, shop, HashOf(shop));

        otherVersion.StatusCode.Should().Be(HttpStatusCode.Conflict);
        otherPackage.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await FileAsync(tenant))!.Json.Should().Be(CanonicalOf(first), "a refused install does not touch what is stored");
        (await RecordAsync(tenant))!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task Installing_the_same_file_again_changes_nothing()
    {
        var (tenant, client) = await NewTenantAsync();
        var (document, _, _) = Sample();
        (await PlanThenInstallAsync(client, document)).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        // What is stored is replaced, so a write by the second install is visible and not the same text over itself.
        await _callers.StoreInTenantAsync(tenant, new TenantPackageFile { Json = "untouched", Sha256 = "untouched" });
        var (again, body) = await PlanThenInstallAsync(client, document);

        again.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("package").GetProperty("state").GetString().Should().Be("same");
        (await FileAsync(tenant))!.Json.Should().Be("untouched");
    }

    [Fact]
    public async Task Removing_the_record_removes_the_file_and_the_same_file_can_be_kept_again()
    {
        var (tenant, client) = await NewTenantAsync();
        var (document, _, _) = Sample();
        (await PlanThenInstallAsync(client, document)).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await FileAsync(tenant)).Should().NotBeNull("the control: the install kept it");

        (await client.DeleteAsync("/api/config/packages", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await FileAsync(tenant)).Should().BeNull("the file goes with the record");
        (await RecordAsync(tenant)).Should().BeNull();
        (await InstalledAsync(client)).Should().BeNull();

        (await PlanThenInstallAsync(client, document)).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await FileAsync(tenant))!.Json.Should().Be(CanonicalOf(document));
        (await HasBaselineAsync(client)).Should().BeTrue();
    }

    [Fact]
    public async Task Removing_with_no_record_answers_204_and_clears_a_file_left_without_one()
    {
        var (tenant, client) = await NewTenantAsync();
        (await client.DeleteAsync("/api/config/packages", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent, "nothing recorded, nothing stored");

        await _callers.StoreInTenantAsync(tenant, new TenantPackageFile { Json = "stray", Sha256 = "stray" });
        (await RecordAsync(tenant)).Should().BeNull("the control: there is a file and no record");

        (await client.DeleteAsync("/api/config/packages", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await FileAsync(tenant)).Should().BeNull();
        var audit = (await _callers.InTenantAsync(null, s => s.Query<AuditEvent>().Where(e => e.TenantSlug == tenant && e.Action == "package.removed").ToListAsync(Ct)))!;
        audit.Should().BeEmpty("a delete with no record writes no entry, with or without a file");
    }

    [Fact]
    public async Task Each_tenant_keeps_its_own_file_and_one_tenant_cannot_overwrite_read_or_delete_another()
    {
        var (alpha, alphaClient) = await NewTenantAsync();
        var (beta, betaClient) = await NewTenantAsync();
        var (legacy, legacyClient) = await NewTenantAsync();
        var (first, _, _) = Sample(name: "alpha-starter");
        var (second, _, _) = Sample(name: "beta-starter");
        var (third, _, _) = Sample(name: "blog-starter");
        (await PlanThenInstallAsync(alphaClient, first)).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await PlanThenInstallAsync(betaClient, second)).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        await RecordWithoutFileAsync(legacy, third);

        (await FileAsync(alpha))!.Json.Should().Be(CanonicalOf(first), "a later install in another tenant did not overwrite it");
        (await FileAsync(beta))!.Json.Should().Be(CanonicalOf(second));
        (await FileAsync(legacy)).Should().BeNull("a tenant with a record and no file does not see another tenant's file");
        (await HasBaselineAsync(legacyClient)).Should().BeFalse("hasBaseline reads this tenant's file only");
        (await HasBaselineAsync(alphaClient)).Should().BeTrue();
        var all = (await _callers.InTenantAsync(alpha, s => s.Query<TenantPackageFile>().ToListAsync(Ct)))!;
        all.Should().ContainSingle("a query in a tenant lists that tenant's file only").Which.Json.Should().Be(CanonicalOf(first));

        (await betaClient.DeleteAsync("/api/config/packages", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await legacyClient.DeleteAsync("/api/config/packages", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await FileAsync(beta)).Should().BeNull("its own delete took its own file");
        (await FileAsync(alpha))!.Json.Should().Be(CanonicalOf(first), "another tenant's delete did not reach it");
        (await HasBaselineAsync(alphaClient)).Should().BeTrue();
    }

    [Fact]
    public async Task The_file_table_holds_one_row_per_tenant_and_each_row_names_the_tenant_that_stored_it()
    {
        var (alpha, alphaClient) = await NewTenantAsync();
        var (beta, betaClient) = await NewTenantAsync();
        var (first, _, _) = Sample(name: "alpha-starter");
        var (second, _, _) = Sample(name: "beta-starter");
        (await PlanThenInstallAsync(alphaClient, first)).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await PlanThenInstallAsync(betaClient, second)).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = new Dictionary<string, string>();
        await using (var connection = new Npgsql.NpgsqlConnection(_fixture.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var command = new Npgsql.NpgsqlCommand(
                "select tenant_id, data ->> 'Sha256' from public.mt_doc_tenant_package_files where tenant_id = any(@slugs)", connection);
            command.Parameters.AddWithValue("slugs", new[] { alpha, beta });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                rows[reader.GetString(0)] = reader.GetString(1);
            }
        }

        rows.Should().HaveCount(2, "each tenant stored one row, in its own partition");
        rows[alpha].Should().Be(HashOf(first));
        rows[beta].Should().Be(HashOf(second));
        (await FileAsync(alpha))!.Sha256.Should().Be(HashOf(first));
        (await FileAsync(beta))!.Sha256.Should().Be(HashOf(second));
    }

    [Fact]
    public async Task The_file_is_not_served_by_any_read_of_the_package_and_is_in_no_audit_entry()
    {
        var (tenant, client) = await NewTenantAsync();
        var (document, _, _) = Sample();
        ((Dictionary<string, object>)document["package"])["description"] = Marker;

        var (planned, plan) = await PackagePlanAsync(client, document);
        var (installed, install) = await PlanThenInstallAsync(client, document);
        var read = await client.GetStringAsync("/api/config/packages", Ct);

        planned.StatusCode.Should().Be(HttpStatusCode.OK);
        installed.StatusCode.Should().Be(HttpStatusCode.OK, install.ToString());
        (await FileAsync(tenant))!.Json.Should().Contain(Marker, "the control: the marker is in what is stored");
        plan.ToString().Should().NotContain(Marker);
        install.ToString().Should().NotContain(Marker);
        read.Should().NotContain(Marker);
        using var parsed = JsonDocument.Parse(read);
        parsed.RootElement.GetProperty("installed").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            ["name", "version", "title", "hash", "installedAt", "installedBy", "sections", "hasBaseline", "previousVersion", "upgradedAt", "upgradedBy"]);

        var entries = (await _callers.InTenantAsync(null, s => s.Query<AuditEvent>().Where(e => e.TenantSlug == tenant).ToListAsync(Ct)))!;
        entries.Should().NotBeEmpty();
        entries.Should().Contain(e => e.Action == "package.installed");
        entries.Select(e => JsonSerializer.Serialize(e.Metadata)).Should().NotContain(m => m.Contains(Marker), "no audit entry carries the file");
    }
}
