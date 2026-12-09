using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Site.ShareLinks;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Links;
using barakoCMS.Infrastructure.Preview;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Site;

/// <summary>
/// Share links issued and checked by the signed link service under their own purpose (#925), with
/// links made before still opening until they expire.
/// </summary>
[Collection("Integration2")]
public class SignedShareLinkTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly ShareLinkTestHost _host;

    public SignedShareLinkTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _host = new ShareLinkTestHost(fixture);
    }

    private static CancellationToken Ct => ShareLinkTestHost.Ct;

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static string KeyOf(JsonElement created) => created.GetProperty("key").GetString()!;

    private static async Task<JsonElement> JsonOfAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    /// <summary>The signed link service on a session for <paramref name="tenant"/>, as a request to it would have.</summary>
    private (SignedLinkService Service, IDocumentSession Session) LinksFor(string tenant, TimeProvider? clock = null)
    {
        var session = _fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession(tenant);
        return (new SignedLinkService(session, _fixture.Services.GetRequiredService<IConfiguration>(), clock ?? TimeProvider.System), session);
    }

    private async Task StoreRowAsync(string tenant, SiteShareLink link)
    {
        await using var session = _fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession(tenant);
        session.Store(link);
        await session.SaveChangesAsync(Ct);
    }

    private static SiteShareLink Row() => new()
    {
        Id = Guid.NewGuid(),
        Label = "Stored",
        KeyHash = Guid.NewGuid().ToString("N"),
        CreatedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
    };

    /// <summary>
    /// A signed link for a stored row, with the row filed under the hash of that very token. A lookup
    /// by hash would find it, so a refusal of the token is the signature check's and not a missed row.
    /// </summary>
    private async Task<string> TokenOnHashedRowAsync(string tenant, ISignedLinkService links, string purpose)
    {
        var row = Row();
        var token = links.Issue(purpose, row.Id.ToString(), TimeSpan.FromMinutes(5)).Token;
        row.KeyHash = ShareLinkTestHost.Sha256Hex(token);
        await StoreRowAsync(tenant, row);
        return token;
    }

    private static string Tampered(string key) => key[..^2] + (key[^2] == 'A' ? "B" : "A") + key[^1];

    [Fact]
    public async Task A_new_site_link_is_a_signed_link_under_the_site_share_purpose_and_redeems()
    {
        var tenant = await _host.TenantAsync();
        var admin = await _host.SuperAdminInAsync(tenant);

        var created = await ShareLinkTestHost.CreateSiteLinkAsync(admin, "Board preview");

        var key = KeyOf(created);
        key.Should().Contain("~", "a signed link is payload~signature");
        var stored = (await _host.StoredLinksAsync(tenant)).Single();
        stored.SignedLinkId.Should().NotBeNullOrEmpty();
        stored.KeyHash.Should().Be(ShareLinkTestHost.Sha256Hex(key), "a build from before signed keys finds the row as it finds any other");

        var (links, session) = LinksFor(tenant);
        await using var _ = session;
        var valid = await links.ValidateAsync(ShareLinkKeys.Purpose, key, Ct);
        valid.Succeeded.Should().BeTrue();
        valid.Subject.Should().Be(stored.Id.ToString(), "the subject is the row id");
        (await links.ValidateAsync(PreviewToken.Purpose, key, Ct)).Failure.Should().Be(SignedLinkFailure.Invalid);

        var redeemed = await JsonOfAsync(await _host.RedeemAsync(tenant, key));
        redeemed.GetProperty("expiresAt").GetDateTimeOffset().Should().Be(created.GetProperty("expiresAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task A_key_made_before_signed_keys_still_redeems_and_opens()
    {
        var tenant = await _host.TenantAsync();
        var type = await _host.TypeAsync(tenant);
        var wip = await _host.EntryAsync(tenant, type, "wip");
        var siteKey = await _host.StoreLinkAsync(tenant, _ => { });
        var entryKey = await _host.StoreLinkAsync(tenant, l => l.EntryId = wip);

        siteKey.Should().NotContain("~");
        entryKey.Should().NotContain("~");
        (await _host.RedeemAsync(tenant, siteKey)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOfAsync(await _host.OpenAsync(tenant, siteKey))).GetProperty("scope").GetString().Should().Be("site");
        (await JsonOfAsync(await _host.OpenAsync(tenant, entryKey))).GetProperty("scope").GetString().Should().Be("entry");
        (await _host.RedeemAsync(tenant, entryKey)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_revoked_new_link_is_refused_and_its_signed_link_is_revoked_with_it()
    {
        var tenant = await _host.TenantAsync();
        var type = await _host.TypeAsync(tenant);
        var wip = await _host.EntryAsync(tenant, type, "wip");
        var admin = await _host.SuperAdminInAsync(tenant);
        var site = await ShareLinkTestHost.CreateSiteLinkAsync(admin, "Whole site");
        var entry = await ShareLinkTestHost.CreateEntryLinkAsync(admin, wip, new { label = "One entry" });
        (await _host.RedeemAsync(tenant, KeyOf(site))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _host.OpenAsync(tenant, KeyOf(entry))).StatusCode.Should().Be(HttpStatusCode.OK);

        (await admin.DeleteAsync($"/api/site/share-links/{site.GetProperty("id").GetGuid()}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.DeleteAsync($"{ShareLinkTestHost.EntryLinks(wip)}/{entry.GetProperty("id").GetGuid()}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await _host.RedeemAsync(tenant, KeyOf(site))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _host.OpenAsync(tenant, KeyOf(entry))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var (links, session) = LinksFor(tenant);
        await using var _ = session;
        (await links.ValidateAsync(ShareLinkKeys.Purpose, KeyOf(site), Ct)).Failure.Should().Be(SignedLinkFailure.Revoked);
        (await links.ValidateAsync(ShareLinkKeys.Purpose, KeyOf(entry), Ct)).Failure.Should().Be(SignedLinkFailure.Revoked);
    }

    [Fact]
    public async Task A_link_revoked_in_the_signed_link_service_alone_is_refused()
    {
        var tenant = await _host.TenantAsync();
        var admin = await _host.SuperAdminInAsync(tenant);
        var key = KeyOf(await ShareLinkTestHost.CreateSiteLinkAsync(admin, "Whole site"));
        var row = (await _host.StoredLinksAsync(tenant)).Single();
        var (links, session) = LinksFor(tenant);
        await using var _ = session;

        row.KeyHash.Should().Be(ShareLinkTestHost.Sha256Hex(key), "the row is findable by hash, so only the signed check can refuse it");
        await links.RevokeAsync(row.SignedLinkId!, Ct);

        (await _host.StoredLinksAsync(tenant)).Single().RevokedAt.Should().BeNull("only the service was told");
        (await _host.RedeemAsync(tenant, key)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_expired_new_link_is_refused_by_its_row_and_by_its_signature()
    {
        var tenant = await _host.TenantAsync();
        var admin = await _host.SuperAdminInAsync(tenant);
        var key = KeyOf(await ShareLinkTestHost.CreateSiteLinkAsync(admin, "Whole site"));
        (await _host.RedeemAsync(tenant, key)).StatusCode.Should().Be(HttpStatusCode.OK);
        var row = (await _host.StoredLinksAsync(tenant)).Single();
        row.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await StoreRowAsync(tenant, row);

        (await _host.RedeemAsync(tenant, key)).StatusCode.Should().Be(HttpStatusCode.NotFound, "the row has run out");

        // A signature that has run out on a row that has not: issued two hours ago for five minutes.
        var (past, pastSession) = LinksFor(tenant, new FixedClock(DateTimeOffset.UtcNow.AddHours(-2)));
        await using var _ = pastSession;
        var stale = await TokenOnHashedRowAsync(tenant, past, ShareLinkKeys.Purpose);

        (await _host.RedeemAsync(tenant, stale)).StatusCode.Should().Be(HttpStatusCode.NotFound, "the signature has run out");
        (await _host.OpenAsync(tenant, stale)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var (live, liveSession) = LinksFor(tenant);
        await using var __ = liveSession;
        (await live.ValidateAsync(ShareLinkKeys.Purpose, stale, Ct)).Failure.Should().Be(SignedLinkFailure.Expired);
    }

    [Fact]
    public async Task A_key_for_another_purpose_is_refused_as_a_share_link()
    {
        var tenant = await _host.TenantAsync();
        var type = await _host.TypeAsync(tenant);
        var wip = await _host.EntryAsync(tenant, type, "wip");
        var row = Row();
        await StoreRowAsync(tenant, row);
        var (links, session) = LinksFor(tenant);
        await using var _ = session;

        var preview = PreviewToken.Issue(links, tenant, type, "wip", wip).Token;
        var forgedPreview = await TokenOnHashedRowAsync(tenant, links, PreviewToken.Purpose);
        var otherPurpose = await TokenOnHashedRowAsync(tenant, links, "confirm");
        var asShare = links.Issue(ShareLinkKeys.Purpose, row.Id.ToString(), TimeSpan.FromMinutes(5)).Token;

        (await _host.RedeemAsync(tenant, asShare)).StatusCode.Should().Be(HttpStatusCode.OK, "the same row opens under its own purpose");
        foreach (var token in new[] { preview, forgedPreview, otherPurpose })
        {
            (await _host.RedeemAsync(tenant, token)).StatusCode.Should().Be(HttpStatusCode.NotFound, token);
            (await _host.OpenAsync(tenant, token)).StatusCode.Should().Be(HttpStatusCode.NotFound, token);
        }
    }

    [Fact]
    public async Task A_share_key_is_refused_as_a_preview_token()
    {
        var tenant = await _host.TenantAsync();
        var type = await _host.TypeAsync(tenant);
        var wip = await _host.EntryAsync(tenant, type, "wip");
        var admin = await _host.SuperAdminInAsync(tenant);
        var entryKey = KeyOf(await ShareLinkTestHost.CreateEntryLinkAsync(admin, wip, new { label = "One entry" }));
        var siteKey = KeyOf(await ShareLinkTestHost.CreateSiteLinkAsync(admin, "Whole site"));
        var (links, session) = LinksFor(tenant);
        await using var _ = session;
        var preview = PreviewToken.Issue(links, tenant, type, "wip", wip).Token;

        (await _host.SlugReadAsync(tenant, type, "wip", preview)).StatusCode.Should().Be(HttpStatusCode.OK, "a preview signed link still opens its draft");
        (await _host.SlugReadAsync(tenant, type, "wip", entryKey)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _host.SlugReadAsync(tenant, type, "wip", siteKey)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await PreviewToken.ValidatedEntryIdAsync(links, _fixture.Services.GetRequiredService<IConfiguration>(), entryKey, tenant, type, "wip", Ct))
            .Should().BeNull();
        (await links.ValidateAsync(PreviewToken.Purpose, entryKey, Ct)).Failure.Should().Be(SignedLinkFailure.Invalid);
    }

    [Fact]
    public async Task A_new_entry_link_opens_its_entry_and_does_not_redeem_as_a_link_to_the_whole_site()
    {
        var tenant = await _host.TenantAsync();
        var type = await _host.TypeAsync(tenant);
        var wip = await _host.EntryAsync(tenant, type, "wip");
        var admin = await _host.SuperAdminInAsync(tenant);
        var key = KeyOf(await ShareLinkTestHost.CreateEntryLinkAsync(admin, wip, new { label = "One page", path = "/wip" }));

        key.Should().Contain("~");
        (await _host.RedeemAsync(tenant, key)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var opened = await JsonOfAsync(await _host.OpenAsync(tenant, key));
        opened.GetProperty("scope").GetString().Should().Be("page");
        opened.GetProperty("path").GetString().Should().Be("/wip");
        opened.GetProperty("entry").GetProperty("slug").GetString().Should().Be("wip");
        (await _host.StoredLinksAsync(tenant)).Single().KeyHash.Should().Be(ShareLinkTestHost.EntryHashHex(key));
    }

    [Fact]
    public async Task A_new_link_records_its_use_on_a_200_and_a_refused_key_records_none()
    {
        var tenant = await _host.TenantAsync();
        var type = await _host.TypeAsync(tenant);
        var wip = await _host.EntryAsync(tenant, type, "wip");
        var admin = await _host.SuperAdminInAsync(tenant);
        var siteKey = KeyOf(await ShareLinkTestHost.CreateSiteLinkAsync(admin, "Whole site"));
        var entryKey = KeyOf(await ShareLinkTestHost.CreateEntryLinkAsync(admin, wip, new { label = "One entry" }));
        (await _host.StoredLinksAsync(tenant)).Should().HaveCount(2).And.OnlyContain(l => l.LastUsedAt == null);

        (await _host.RedeemAsync(tenant, Tampered(siteKey))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _host.StoredLinksAsync(tenant)).Should().HaveCount(2)
            .And.OnlyContain(l => l.LastUsedAt == null, "a refused key records no use");

        (await _host.RedeemAsync(tenant, siteKey)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _host.OpenAsync(tenant, entryKey)).StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = await _host.StoredLinksAsync(tenant);
        stored.Should().HaveCount(2).And.OnlyContain(l => l.LastUsedAt != null);
    }

    [Fact]
    public async Task A_new_link_opens_nothing_in_another_tenant()
    {
        var tenant = await _host.TenantAsync();
        var other = await _host.TenantAsync();
        var admin = await _host.SuperAdminInAsync(tenant);
        var key = KeyOf(await ShareLinkTestHost.CreateSiteLinkAsync(admin, "Whole site"));

        (await _host.RedeemAsync(tenant, key)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _host.RedeemAsync(other, key)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _host.OpenAsync(other, key)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_new_key_works_until_JWT_Key_changes_and_is_refused_after_it_rotates()
    {
        var tenant = await _host.TenantAsync();
        var type = await _host.TypeAsync(tenant);
        var wip = await _host.EntryAsync(tenant, type, "wip");
        var admin = await _host.SuperAdminInAsync(tenant);
        var siteKey = KeyOf(await ShareLinkTestHost.CreateSiteLinkAsync(admin, "Whole site"));
        var entryKey = KeyOf(await ShareLinkTestHost.CreateEntryLinkAsync(admin, wip, new { label = "One entry" }));
        var olderKey = await _host.StoreLinkAsync(tenant, _ => { });
        (await _host.StoredLinksAsync(tenant)).Should().Contain(l => l.KeyHash == ShareLinkTestHost.Sha256Hex(siteKey), "a hash lookup would find the row");
        (await _host.RedeemAsync(tenant, siteKey)).StatusCode.Should().Be(HttpStatusCode.OK, "before the key changes");
        (await _host.OpenAsync(tenant, entryKey)).StatusCode.Should().Be(HttpStatusCode.OK);

        // The same database and tenant, a host signing with another JWT:Key.
        var rotated = _fixture.WithSetting("JWT:Key", "rotated-jwt-key-for-the-share-link-test");
        async Task<HttpStatusCode> PostAsync(string path, string key)
        {
            var client = rotated.CreateClient();
            client.DefaultRequestHeaders.Add("X-Tenant", tenant);
            client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, ShareLinkTestHost.NextIp());
            return (await client.PostAsJsonAsync(path, new { key }, Ct)).StatusCode;
        }

        (await PostAsync("/api/public/site/share-links/redeem", siteKey)).Should().Be(HttpStatusCode.NotFound);
        (await PostAsync("/api/public/site/share-links/open", entryKey)).Should().Be(HttpStatusCode.NotFound);
        (await PostAsync("/api/public/site/share-links/redeem", olderKey)).Should().Be(HttpStatusCode.OK, "a key made before signed keys does not depend on JWT:Key");
        (await _host.RedeemAsync(tenant, siteKey)).StatusCode.Should().Be(HttpStatusCode.OK, "the original host still signs with its own key");
    }

    [Fact]
    public async Task A_link_revoked_on_its_row_alone_is_refused_though_its_signature_holds()
    {
        var tenant = await _host.TenantAsync();
        var admin = await _host.SuperAdminInAsync(tenant);
        var key = KeyOf(await ShareLinkTestHost.CreateSiteLinkAsync(admin, "Whole site"));
        var row = (await _host.StoredLinksAsync(tenant)).Single();
        row.RevokedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await StoreRowAsync(tenant, row);
        var (links, session) = LinksFor(tenant);
        await using var _ = session;

        (await links.ValidateAsync(ShareLinkKeys.Purpose, key, Ct)).Succeeded.Should().BeTrue("the service was not told");
        (await _host.RedeemAsync(tenant, key)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_new_entry_link_stops_opening_once_its_entry_is_erased()
    {
        var tenant = await _host.TenantAsync();
        var type = await _host.TypeAsync(tenant);
        var wip = await _host.EntryAsync(tenant, type, "wip");
        var admin = await _host.SuperAdminInAsync(tenant);
        var key = KeyOf(await ShareLinkTestHost.CreateEntryLinkAsync(admin, wip, new { label = "One entry" }));
        (await _host.OpenAsync(tenant, key)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await admin.DeleteAsync($"/api/contents/{wip}/erase", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await _host.StoredLinksAsync(tenant)).Should().BeEmpty("the link goes with its entry");
        var (links, session) = LinksFor(tenant);
        await using var _ = session;
        (await links.ValidateAsync(ShareLinkKeys.Purpose, key, Ct)).Succeeded.Should().BeTrue("the signature still holds");
        (await _host.OpenAsync(tenant, key)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static readonly JwtKeyFallback FromEnvironment = new("environment-held-signing-key-at-least-32-chars"); // allow-secret

    [Fact]
    public async Task A_host_signing_with_the_JWT__Key_fallback_issues_and_validates_links()
    {
        var blank = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["JWT:Key"] = "" }).Build();
        var session = _fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        await using var _ = session;
        var withFallback = new SignedLinkService(session, blank, TimeProvider.System, FromEnvironment);
        var without = new SignedLinkService(session, blank, TimeProvider.System, JwtKeyFallback.None);

        var link = withFallback.Issue(ShareLinkKeys.Purpose, "subject", TimeSpan.FromMinutes(5));

        (await withFallback.ValidateAsync(ShareLinkKeys.Purpose, link.Token, Ct)).Subject.Should().Be("subject");
        (await without.ValidateAsync(ShareLinkKeys.Purpose, link.Token, Ct)).Failure.Should().Be(SignedLinkFailure.Invalid);
        var issue = () => without.Issue(ShareLinkKeys.Purpose, "subject", TimeSpan.FromMinutes(5));
        issue.Should().Throw<InvalidOperationException>("no key is set and no fallback was registered");
    }

    [Fact]
    public async Task A_tampered_or_oversized_signed_key_is_refused()
    {
        var tenant = await _host.TenantAsync();
        var admin = await _host.SuperAdminInAsync(tenant);
        var key = KeyOf(await ShareLinkTestHost.CreateSiteLinkAsync(admin, "Whole site"));
        var signature = key.Split('~')[1];
        var forged = new[]
        {
            Tampered(key),
            key.Split('~')[0] + "~" + new string('A', signature.Length),
            "a~b",
            "~",
            new string('a', 300) + "~" + signature,
        };

        foreach (var token in forged)
        {
            (await _host.RedeemAsync(tenant, token)).StatusCode.Should().Be(HttpStatusCode.NotFound, token);
        }

        (await _host.RedeemAsync(tenant, key)).StatusCode.Should().Be(HttpStatusCode.OK, "the untouched key still opens");
    }
}
