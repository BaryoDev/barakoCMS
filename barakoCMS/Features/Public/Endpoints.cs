using barakoCMS.Models;
using FastEndpoints;
using Marten;
using Marten.Linq.MatchesSql;
using barakoCMS.Infrastructure.Caching;
using ContentDoc = barakoCMS.Models.Content; /* distinct alias; avoids the Features.Content namespace clash */

namespace barakoCMS.Features.Public;

/*
 * The public delivery surface: anonymous, published-only, slug-addressable, cacheable reads for a
 * website frontend. Distinct from /api/contents (the authenticated authoring API, which returns
 * drafts and permission-filters per user). Here there is no user: the tenant is resolved from the
 * X-Tenant header or host as usual, and delivery is deliberately self-contained about what is public:
 *
 *   - only Status == Published,
 *   - only document Sensitivity == Public (a Sensitive/Hidden document is never delivered), and
 *   - any field the content type marks non-Public is stripped from the payload.
 *
 * It does NOT depend on the ISensitivityService masking mode (which governs the authoring API and can
 * be turned off). A public endpoint must be safe regardless of that setting.
 */

internal sealed record PublicContentResponse(
    Guid Id,
    string ContentType,
    string? Slug,
    Dictionary<string, object> Data,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,

    /// <summary>
    /// The resolved SEO metadata, or null when the content type has not opted in.
    /// </summary>
    /// <remarks>
    /// Resolved here rather than left to the caller, which is the point of it existing: the raw
    /// fields are already in Data, and a frontend reading them itself would have to know the field
    /// names and re-implement the fallback. Two frontends would do it two ways and one of them would
    /// emit an empty title tag.
    ///
    /// Null rather than an empty object for a type that has not opted in, so it is absent from the
    /// JSON entirely and a caller cannot mistake "this type has no SEO fields" for "this entry has
    /// not filled them in".
    /// </remarks>
    barakoCMS.Features.Seo.SeoMetadata? Seo = null,

    /// <summary>
    /// Kilometres from the centre of the request's near filter, two decimals. Absent without one.
    /// </summary>
    /// <remarks>
    /// Great-circle distance, the same number the rows were filtered and ordered by. Left out of
    /// the JSON entirely when there is no near filter, so a frontend can test for the key rather
    /// than for null.
    /// </remarks>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    double? DistanceKm = null,

    /// <summary>
    /// The entry as schema.org JSON-LD, on a single entry read by slug, when its type declares a
    /// structured data type. Absent otherwise.
    /// </summary>
    /// <remarks>
    /// Built by <see cref="PublicStructuredData"/> from the delivered values only. An object, not
    /// text: a renderer serializes it into its own script element and escapes it there.
    /// </remarks>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Dictionary<string, object>? StructuredData = null);

internal static class PublicDelivery
{
    /// <summary>
    /// The field holding an entry's slug for delivery: the field <see cref="SlugFieldForAuthoring"/>
    /// names, when the type marks it Public. Null otherwise, so the type isn't slug-addressable.
    /// </summary>
    /// <remarks>
    /// The slug is served to anonymous callers outside the Public field allowlist, as the top-level
    /// <c>slug</c> and in every URL built from it, and a lookup by it answers whether a value is
    /// stored. So it has to be a field the type already serves, however it was found: a slug field
    /// marked Sensitive, a Hidden field or a token that happens to be called Slug is not a slug here,
    /// and the type then has none, as a type without such a field always had.
    ///
    /// No fallback to another field when the slug field is not Public. Authoring holds the slug field
    /// unique, and delivery addressing entries by a different field would address them by values
    /// nothing keeps unique.
    /// </remarks>
    public static string? SlugField(ContentTypeDefinition def)
    {
        var field = SlugFieldForAuthoring(def);
        return field is not null
               && def.Fields.Any(f => f.Name == field && f.Sensitivity == SensitivityLevel.Public && !barakoCMS.Core.Validation.PublicFields.IsOwnerHidden(f))
            ? field
            : null;
    }

    /// <summary>
    /// The field the signed-in API treats as an entry's slug: a field of type "slug" whatever its
    /// sensitivity, else a Public text field named "slug" (case-insensitive).
    /// </summary>
    /// <remarks>
    /// For authoring only: the uniqueness check on write, the signed-in read by slug and a
    /// collection push. A slug field marked Sensitive is still kept unique and still found there.
    /// Anything anonymous uses <see cref="SlugField"/>.
    /// </remarks>
    public static string? SlugFieldForAuthoring(ContentTypeDefinition def)
    {
        var byType = def.Fields.FirstOrDefault(f => string.Equals(f.Type, "slug", StringComparison.OrdinalIgnoreCase));
        if (byType is not null) return byType.Name;
        return def.Fields.FirstOrDefault(f =>
            string.Equals(f.Name, "slug", StringComparison.OrdinalIgnoreCase)
            && f.Sensitivity == SensitivityLevel.Public
            && (string.Equals(f.Type, "string", StringComparison.OrdinalIgnoreCase)
                || string.Equals(f.Type, "text", StringComparison.OrdinalIgnoreCase)))?.Name;
    }


    /// <summary>
    /// Replaces reference ids with the referenced entries, for the fields a caller named in
    /// <c>?include=</c>.
    /// </summary>
    /// <remarks>
    /// One batched load for all of them, which is the entire point: without this every consumer
    /// fetches each reference separately and a list of twenty entries is twenty-one requests.
    ///
    /// Every resolved entry goes through <see cref="ToPublic"/>, the same projection the list itself
    /// uses. That is deliberate and it is what makes this safe: published state, document
    /// sensitivity, type opt-in and the field allowlist are all enforced by that one function, so
    /// resolving cannot become a second way into a Draft. Reimplementing those four checks here
    /// would be the obvious way to get this wrong.
    ///
    /// A target that does not survive the projection has its field removed rather than left as an
    /// id. Leaving the id would say "there is something here you may not see", and removing it
    /// makes an unreadable target indistinguishable from no reference at all.
    ///
    /// A field holding a list of ids becomes the list of the entries that survive, in stored order,
    /// and an entry that does not survive is left out of it. What a field holds decides, not what
    /// the field declares, so a value stored before a field changed shape still reads.
    /// </remarks>
    public static async Task<List<PublicContentResponse>> ResolveIncludesAsync(
        IReadOnlyList<PublicContentResponse> items,
        IReadOnlyList<string> includeFields,
        ContentTypeDefinition def,
        IQuerySession session,
        CancellationToken ct,
        barakoCMS.Core.Interfaces.IFileStore? files = null)
    {
        if (includeFields.Count == 0 || items.Count == 0)
            return items.ToList();

        var ids = IncludedIds(items, includeFields);

        if (ids.Count == 0)
            return items.ToList();

        var idList = ids.ToArray();
        var targets = await session.Query<ContentDoc>()
            .Where(c => c.Id.In(idList))
            .ToListAsync(ct);

        // Each target's own type decides how it is projected, not the referring type's. A reference
        // field names one target type, so this is usually one lookup, but resolving against the
        // wrong schema would apply the wrong field allowlist and that is a leak rather than a bug.
        var typeNames = targets.Select(t => t.ContentType).Distinct().ToList();
        var defs = (await session.Query<ContentTypeDefinition>()
                .Where(d => d.Name.In(typeNames.ToArray()))
                .ToListAsync(ct))
            .ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);

        var projectedTargets = new List<(PublicContentResponse Item, ContentTypeDefinition Definition)>();
        foreach (var target in targets)
        {
            defs.TryGetValue(target.ContentType, out var targetDef);
            var projected = ToPublic(target, targetDef, targetDef is null ? null : SlugField(targetDef));
            if (projected is not null)
                projectedTargets.Add((projected, targetDef!));
        }

        // A target's file and reference fields read as they do when it is read on its own, each in
        // one more read for all the targets together.
        var withReferences = await PublicReferenceFields.FilterAsync(projectedTargets, session, ct);
        projectedTargets = withReferences
            .Select((item, i) => (Item: item, projectedTargets[i].Definition))
            .ToList();
        var resolved = (await PublicFileFields.ResolveAsync(projectedTargets, files, ct))
            .ToDictionary(r => r.Id);

        return items.Select(item =>
        {
            var data = new Dictionary<string, object>(item.Data);
            foreach (var field in includeFields)
            {
                if (!data.TryGetValue(field, out var raw)) continue;

                if (ReferenceList(raw) is { } list)
                {
                    data[field] = list
                        .Where(resolved.ContainsKey)
                        .Select(listed => resolved[listed])
                        .ToList();
                    continue;
                }

                if (!Guid.TryParse(raw?.ToString(), out var id)) continue;

                if (resolved.TryGetValue(id, out var target))
                    data[field] = target;
                else
                    data.Remove(field);
            }

            return item with { Data = data };
        }).ToList();
    }

    /// <summary>
    /// The distinct ids the named fields of these entries hold, single and listed alike. What an
    /// include resolves, and so what <see cref="MaxIncludedEntries"/> bounds.
    /// </summary>
    public static HashSet<Guid> IncludedIds(IReadOnlyList<PublicContentResponse> items, IReadOnlyList<string> includeFields)
    {
        var ids = new HashSet<Guid>();
        foreach (var item in items)
        foreach (var field in includeFields)
        {
            if (!item.Data.TryGetValue(field, out var raw))
                continue;

            if (ReferenceList(raw) is { } list)
                ids.UnionWith(list);
            else if (Guid.TryParse(raw?.ToString(), out var id))
                ids.Add(id);
        }

        return ids;
    }

    /// <summary>The ids a list value holds, in order, skipping anything that is not one. Null for a value that is not a list.</summary>
    private static List<Guid>? ReferenceList(object? raw) =>
        barakoCMS.Core.Validation.ReferenceFields.TryReadList(raw, out var texts)
            ? texts.Select(t => Guid.TryParse(t, out var id) ? id : (Guid?)null)
                .Where(id => id is not null)
                .Select(id => id!.Value)
                .ToList()
            : null;

    /// <summary>
    /// The most distinct entries one request resolves through <c>include</c>. A page whose named
    /// fields hold more is refused rather than resolved in part.
    /// </summary>
    /// <remarks>
    /// Single references never reach it: a page of 100 entries with five includes holds 500 ids at
    /// most. Lists can, at up to 100 ids each, so the bound is on the total and the caller is told
    /// to ask for a smaller page or fewer fields. All of them are read in one query.
    /// </remarks>
    public const int MaxIncludedEntries = 1000;

    /// <summary>
    /// The reference fields a caller asked to resolve, or the reason the request is refused.
    /// </summary>
    /// <remarks>
    /// Refused rather than ignored, for the same reason an unknown filter is. A silently dropped
    /// include returns ids where the caller expected objects, and nothing in the response says why.
    ///
    /// Naming a field that exists but is not a reference is also refused. It is a mistake either
    /// way, and answering differently for "not a reference" and "does not exist" would say which
    /// non-public fields a type has.
    /// </remarks>
    public static (List<string> Fields, string? Error) ParseIncludes(string? include, ContentTypeDefinition def)
    {
        if (string.IsNullOrWhiteSpace(include))
            return ([], null);

        var referenceFields = def.Fields
            .Where(f => string.Equals(f.Type, "reference", StringComparison.OrdinalIgnoreCase)
                        && f.Sensitivity == SensitivityLevel.Public)
            .ToDictionary(f => f.Name, f => f.Name, StringComparer.OrdinalIgnoreCase);

        var asked = include.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (asked.Length > MaxIncludes)
            return ([], $"Too many includes. At most {MaxIncludes} are allowed per request.");

        var fields = new List<string>();
        foreach (var name in asked)
        {
            if (!referenceFields.TryGetValue(name, out var canonical))
            {
                var names = referenceFields.Count == 0
                    ? "(none)"
                    : string.Join(", ", referenceFields.Values.OrderBy(x => x, StringComparer.Ordinal));
                return ([], $"Field '{name}' is not a resolvable reference. Resolvable fields: {names}.");
            }

            fields.Add(canonical);
        }

        return (fields, null);
    }

    /// <summary>One batched load per request regardless, but a cap keeps the response bounded.</summary>
    public const int MaxIncludes = 5;

    /// <summary>
    /// The frontend path of an entry of this type, holding <c>{slug}</c>: the type's own route
    /// template, else <c>Feeds:Paths:{type}</c>, else <c>/{type}/{slug}</c>.
    /// </summary>
    /// <remarks>
    /// One answer for the feed and the sitemap, which link to the same pages. A stored template
    /// that a save would refuse is passed over, so the link stays a path on the configured host.
    /// </remarks>
    public static string PathTemplate(ContentTypeDefinition def, IConfiguration config) =>
        barakoCMS.Core.Validation.FieldPresentation.IsRouteTemplate(def.RouteTemplate)
            ? def.RouteTemplate!
            : config[$"Feeds:Paths:{def.Name}"] ?? $"/{def.Name}/{{slug}}";

    public static string? SlugValue(ContentDoc c, string? slugField) =>
        slugField is not null && c.Data.TryGetValue(slugField, out var v) ? v?.ToString() : null;

    /// <summary>
    /// Whether anonymous delivery may serve this type at all. An unknown type and a type that has
    /// not opted in are treated identically on purpose: answering differently would confirm which
    /// types exist.
    /// </summary>
    public static bool IsDeliverable(ContentTypeDefinition? def) => def is { IsPubliclyDeliverable: true };

    /// <summary>The type by exact name when it is publicly deliverable, else null (the caller sends the 404).</summary>
    public static async Task<ContentTypeDefinition?> LoadDeliverableAsync(IQuerySession session, string type, CancellationToken ct)
    {
        var def = await session.Query<ContentTypeDefinition>().FirstOrDefaultAsync(d => d.Name == type, ct);
        return IsDeliverable(def) ? def : null;
    }

    /// <summary>The rate limit and cache metadata every anonymous delivery route carries.</summary>
    public static void DeliveryOptions(Microsoft.AspNetCore.Builder.RouteHandlerBuilder x) => x
        .RequireRateLimiting(barakoCMS.Infrastructure.Security.RateLimitSetup.DeliveryPolicy)
        .WithMetadata(barakoCMS.Infrastructure.Caching.DeliveryCache.Validators, barakoCMS.Infrastructure.Caching.DeliveryResponseCachePolicy.Instance);

    public static Dictionary<string, object> PublicData(
        ContentDoc c,
        ContentTypeDefinition? def)
    {
        if (def is null)
            return new();

        var publicNames = def.Fields
            .Where(IsDeliveredField)
            .Select(f => f.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var data = c.Data
            .Where(kv => publicNames.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        barakoCMS.Core.Validation.InlineImageFields.DropUndeliverable(data, def);
        return data;
    }

    /// <summary>
    /// Reads the viewer token the request carries. False when it carries one that does not verify
    /// for this tenant: the caller answers 401, never an anonymous read, so an expired session
    /// shows as one rather than as a missing page. <paramref name="member"/> is true for a verified
    /// viewer and false for no header at all.
    /// </summary>
    public static bool ReadAudience(HttpContext http, IConfiguration config, string tenantSlug, out bool member) =>
        barakoCMS.Infrastructure.Viewers.ViewerAudience.TryRead(http, config, tenantSlug, out member);

    /// <summary>Published entries of a type at the audience's level: Public, and Members too for a viewer.</summary>
    public static IQueryable<ContentDoc> PublishedFor(IQuerySession session, string type, bool member)
    {
        var published = session.Query<ContentDoc>()
            .Where(c => c.ContentType == type && c.Status == ContentStatus.Published);
        return member
            ? published.Where(c => c.Sensitivity == SensitivityLevel.Public || c.Sensitivity == SensitivityLevel.Members)
            : published.Where(c => c.Sensitivity == SensitivityLevel.Public);
    }

    /// <summary>The cache headers for a read: the shared ones, or private and no-store when it was built for a viewer.</summary>
    public static void SetCache(HttpContext http, IEnumerable<CacheScope> scopes, bool member)
    {
        if (member)
            DeliveryCache.Private(
                http,
                barakoCMS.Infrastructure.Multitenancy.TenantResolutionMiddleware.TenantHeader,
                barakoCMS.Infrastructure.Viewers.ViewerToken.Header);
        else
            SetCache(http, scopes);
    }

    /// <summary>Whether a field's value is delivered: Public, not a token, and not one an owner can hide.</summary>
    public static bool IsDeliveredField(FieldDefinition field) => IsDeliveredField(field, member: false);

    /// <summary>Whether a field's value is delivered to a viewer when <paramref name="member"/>, else to anonymous.</summary>
    /// <remarks>
    /// Public delivery has no owner to list a field for it, so a field with
    /// <c>ShownWhenListedIn</c> is never served here, whatever its sensitivity.
    /// </remarks>
    public static bool IsDeliveredField(FieldDefinition field, bool member) =>
        barakoCMS.Core.Validation.LookupRules.IsReturnable(field)
        || (member
            && field.Sensitivity == SensitivityLevel.Members
            && field.VisibleToRoles is not { Count: > 0 }
            && !barakoCMS.Core.Validation.TokenFields.IsToken(field.Type)
            && !barakoCMS.Core.Validation.PublicFields.IsOwnerHidden(field));

    /// <summary>
    /// Projects a Published, document-Public entry for anonymous delivery, exposing ONLY the fields the
    /// content type marks Public, or null if it must not be exposed at all. Robust to a missing content
    /// type definition: with no schema to say which fields are Public, nothing is delivered (fail closed).
    /// </summary>
    /// <remarks>
    /// A reference field still holds the ids it was stored with, drafts included, since this reads
    /// nothing. What a response serves goes through <see cref="PublicReferenceFields.FilterAsync(IReadOnlyList{PublicContentResponse}, ContentTypeDefinition, IQuerySession, CancellationToken)"/> as well.
    /// </remarks>
    public static PublicContentResponse? ToPublic(
        ContentDoc c, ContentTypeDefinition? def, string? slugField, bool allowUnpublished = false, bool member = false)
    {
        /* Draft preview (allowUnpublished) skips ONLY the Published gate — a valid, tenant-scoped
         * preview token has already authorized it. The document-Sensitivity gate and the field
         * allowlist below still apply, so a preview never exposes a Sensitive doc or a non-Public field. */
        if (!allowUnpublished && c.Status != ContentStatus.Published) return null;
        /* doc-level: never public. A Members entry is served only to a verified viewer (#912). */
        if (c.Sensitivity != SensitivityLevel.Public && !(member && c.Sensitivity == SensitivityLevel.Members)) return null;
        if (def is null) return null;                              /* no schema -> fail closed */
        /* Type-level opt-in. Endpoints refuse an un-opted-in type outright; this is the backstop, so
         * that a delivery path added later cannot leak by forgetting the check. */
        if (!def.IsPubliclyDeliverable) return null;

        /*
         * Allowlist, not denylist: emit only keys that match a schema field explicitly marked Public.
         * A denylist ("start with all Data, remove the sensitive ones") fails open on any key with no
         * matching current field — an orphan left by a renamed/removed field, or a value stored under a
         * differently-cased key than the schema (validation matches names case-insensitively) — and
         * would leak it. Case-insensitive comparison closes the casing gap too.
         */
        var publicNames = def.Fields
            .Where(f => IsDeliveredField(f, member))
            .Select(f => f.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var data = c.Data
            .Where(kv => publicNames.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        // Whatever reaches a renderer's <img src> from here is a data URI of an allowed image type.
        barakoCMS.Core.Validation.InlineImageFields.DropUndeliverable(data, def);

        // Resolved off the projected data, not the document, so a field the type marked non-Public
        // cannot reach a frontend through this block after being scrubbed out of Data.
        var seo = barakoCMS.Features.Seo.SeoFields.IsOptedIn(def)
            ? barakoCMS.Features.Seo.SeoFields.Resolve(data, def)
            : null;

        return new PublicContentResponse(
            c.Id, c.ContentType, SlugValue(c, slugField), data, c.CreatedAt, c.UpdatedAt, seo);
    }

    /*
     * Short cache window: long enough for a CDN to absorb bursts, short enough that a publish shows up
     * quickly. A publish-triggered rebuild (SSG) is the real freshness mechanism.
     *
     * Vary: X-Tenant, because TenantResolutionMiddleware reads that header before it reads Host, and
     * the response is built entirely from the resolved tenant. A shared cache keyed on URL alone,
     * fronting a header- or path-routed deployment (the front end sets X-Tenant from the URL handle;
     * see docs/multi-tenancy.md), would serve one tenant's response to another. A conforming cache
     * only has to honour Vary if it is configured to: see docs/deploy-in-production.md.
     *
     * The class, tags and Last-Modified come from DeliveryCache (#973). Cache-Control stays the
     * 60 second hint it always was, so a deployment that sets nothing caches exactly as long as before.
     */
    public static void SetCache(HttpContext http, IEnumerable<CacheScope> scopes, DateTimeOffset? lastModified = null)
    {
        http.Response.Headers.CacheControl = "public, max-age=60";
        http.Response.Headers.Vary = new[]
        {
            barakoCMS.Infrastructure.Multitenancy.TenantResolutionMiddleware.TenantHeader,
            barakoCMS.Infrastructure.Viewers.ViewerToken.Header,
        };
        DeliveryCache.Shared(http, DeliveryCacheClass.Short, scopes, lastModified);
    }

    /// <summary>
    /// The type, then every type the response refers to or includes, then every entry it was built
    /// from, included ones too, so publishing any of them can purge it.
    /// </summary>
    /// <remarks>
    /// Type tags come before entry tags because the bounds in <see cref="DeliveryCache"/> drop from
    /// the end. With the default 32 tags a page of twenty with includes loses entry tags, and a publish
    /// of an included author still reaches the list through the author type's tag. A deployment that
    /// raises <c>Delivery:CacheTags:MaxTags</c> and <c>MaxHeaderLength</c> keeps every entry tag.
    /// </remarks>
    public static IEnumerable<CacheScope> Scopes(
        string type, IEnumerable<PublicContentResponse> items, ContentTypeDefinition? def = null)
    {
        var list = items.ToList();
        var included = list.SelectMany(Included).ToList();

        yield return CacheScope.Type(type);

        // A reference with no declared target type can point at any type, so no type tag names what
        // it resolves to. Every content commit evicts this tag, which is what drops a target that
        // was unpublished from a cached list.
        if (def?.Fields.Any(f => string.Equals(f.Type, "reference", StringComparison.OrdinalIgnoreCase)
                                 && f.Sensitivity == SensitivityLevel.Public
                                 && string.IsNullOrEmpty(f.ReferenceType)) == true)
            yield return CacheScope.Named(DeliveryResponseCacheListener.UntypedReferences);

        var referenced = def?.Fields
            .Where(f => string.Equals(f.Type, "reference", StringComparison.OrdinalIgnoreCase)
                        && f.Sensitivity == SensitivityLevel.Public
                        && !string.IsNullOrEmpty(f.ReferenceType))
            .Select(f => f.ReferenceType!) ?? [];
        foreach (var name in referenced.Concat(included.Select(i => i.ContentType)).Distinct(StringComparer.Ordinal))
            yield return CacheScope.Type(name);

        foreach (var item in list)
            yield return CacheScope.Entry(item.Id);
        foreach (var item in included)
            yield return CacheScope.Entry(item.Id);
    }

    private static IEnumerable<PublicContentResponse> Included(PublicContentResponse item)
    {
        foreach (var value in item.Data.Values)
        {
            if (value is PublicContentResponse one)
                yield return one;
            else if (value is IEnumerable<PublicContentResponse> many)
                foreach (var listed in many)
                    yield return listed;
        }
    }
}

internal sealed class PublicListRequest : PaginatedRequest
{
    /// <summary>Only entries updated after this instant. Optional.</summary>
    /// <remarks>
    /// For a build that fetches what changed since its last run. It answers additions and edits of
    /// published entries only: an entry unpublished, archived, made non-Public or deleted is not in
    /// a published list, and a change to the type's fields does not move <c>updatedAt</c>. See
    /// docs/delivery-api.md for how a build learns of those.
    /// </remarks>
    public DateTimeOffset? ChangedSince { get; set; }
}

/// <summary>GET /api/public/{type} — paged Published entries of a content type, masked and cacheable.</summary>
internal class ListPublishedEndpoint(
    IQuerySession session,
    IConfiguration config,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : Endpoint<PublicListRequest, PaginatedResponse<PublicContentResponse>>
{
    public override void Configure()
    {
        Get("/api/public/{type}");
        AllowAnonymous();
        Options(PublicDelivery.DeliveryOptions);
    }

    public override async Task HandleAsync(PublicListRequest req, CancellationToken ct)
    {
        var type = Route<string>("type") ?? string.Empty;
        var def = await PublicDelivery.LoadDeliverableAsync(session, type, ct);
        if (def is null) { await Send.NotFoundAsync(ct); return; }
        var slugField = PublicDelivery.SlugField(def!);
        if (!PublicDelivery.ReadAudience(HttpContext, config, tenant.Slug, out var member)) { await Send.UnauthorizedAsync(ct); return; }

        /*
         * Parsed and refused before any SQL is built, and only against fields the type marks
         * Public. Filtering on a field the caller cannot read is an oracle: the value never appears
         * in a response, but which entries match reveals it.
         */
        // Each repeat is its own filter. StringValues.ToString() joins them with commas, which
        // turned ?filter[x][eq]=a&filter[x][eq]=b into one filter for the literal "a,b": it matches
        // nothing, and it lets a caller slip past MaxFilters by repeating a single key.
        var query = DeliveryQuery.Parse(
            HttpContext.Request.Query.SelectMany(kv =>
                kv.Value.Select(v => new KeyValuePair<string, string?>(kv.Key, v))),
            def,
            DeliveryQuery.MaxRadiusKm(config));

        if (!query.IsValid)
        {
            AddError(query.Error!);
            await Send.ErrorsAsync(400, ct);
            return;
        }

        // A reference filter answers against what delivery shows, not the stored ids.
        query = await query.WithDeliverableReferencesAsync(session, ct);

        var (includes, includeError) = PublicDelivery.ParseIncludes(
            HttpContext.Request.Query["include"].FirstOrDefault(), def);
        if (includeError is not null)
        {
            AddError(includeError);
            await Send.ErrorsAsync(400, ct);
            return;
        }

        var (page, total) = await PageAsync(type, query, req, member, ct);

        var items = page
            .Select(c => PublicDelivery.ToPublic(c, def, slugField, member: member))
            .OfType<PublicContentResponse>()
            .ToList();

        // Read off the projected data, which the field has already survived: a near filter is only
        // accepted on a Public field, so the point is in there.
        if (query.Near is { } centre)
            items = items.Select(i => i with { DistanceKm = DeliveryQuery.DistanceKm(i.Data, centre) }).ToList();

        // Resolved after projection, never before. Projecting first means the reference id being
        // resolved has already survived the field allowlist, so a Sensitive reference field is not
        // resolvable by asking for it.
        var included = PublicDelivery.IncludedIds(items, includes).Count;
        if (included > PublicDelivery.MaxIncludedEntries)
        {
            AddError($"This page would resolve {included} referenced entries, and one request resolves at most "
                     + $"{PublicDelivery.MaxIncludedEntries}. Ask for a smaller pageSize or fewer include fields.");
            await Send.ErrorsAsync(400, ct);
            return;
        }

        var files = Resolve<barakoCMS.Core.Interfaces.IFileStore>();
        items = await PublicFileFields.ResolveAsync(items, def!, files, ct);
        items = await PublicReferenceFields.FilterAsync(items, def!, session, ct);
        items = await PublicDelivery.ResolveIncludesAsync(items, includes, def, session, ct, files);

        PublicDelivery.SetCache(HttpContext, PublicDelivery.Scopes(type, items, def), member);
        await Send.ResponseAsync(new PaginatedResponse<PublicContentResponse>
        {
            Items = items,
            Page = req.Page,
            PageSize = req.PageSize,
            TotalItems = total,
        }, cancellation: ct);
    }

    /// <summary>One page of the matching entries in the requested order, and the total.</summary>
    /// <remarks>
    /// A plain list on a database with the list columns is <see cref="PublicListSql"/>, and what
    /// follows is every other list.
    ///
    /// The total comes back on the page's own rows (count(*) over the whole match), so a list is one
    /// round trip. A page past the end has no row to carry it, and only then is it counted on its
    /// own, from a fresh query: Stats marks the query it is called on, and a count made from that
    /// same query is refused.
    /// </remarks>
    private async Task<(IReadOnlyList<ContentDoc> Page, int Total)> PageAsync(
        string type, DeliveryQuery query, PublicListRequest req, bool member, CancellationToken ct)
    {
        var plain = query is { Filters.Count: 0, Sort: null, Near: null } && req.ChangedSince is null;
        if (plain && barakoCMS.Infrastructure.Schema.ListColumns.IsReady(session.DocumentStore))
        {
            return await PublicListSql.ReadAsync(session, type, member, req.Skip, req.Take, ct);
        }

        var baseQuery = Matching(type, query, req.ChangedSince, member);

        /*
         * A requested sort replaces the default rather than adding to it. CreatedAt stays as the
         * tiebreaker inside the fragment, so a page boundary cannot move between two entries that
         * compare equal. Without that, paging a list sorted on a field with duplicates can show the
         * same entry twice and skip another, which reads as data loss rather than as an ordering
         * question.
         */
        var ordered = query switch
        {
            { Near: { } n, DistanceSortDescending: { } desc } => baseQuery.OrderBySql(DeliveryQuery.DistanceOrderBySql(n, desc)),
            { Sort: { } sort } => baseQuery.OrderBySql(DeliveryQuery.ToOrderBySql(sort)),
            _ => baseQuery.OrderByDescending(c => c.CreatedAt).ThenBy(c => c.Id),
        };

        var page = await ordered
            .Stats(out var stats)
            .Skip(req.Skip)
            .Take(req.Take)
            .ToListAsync(ct);
        var total = page.Count == 0 && req.Skip > 0
            ? await Matching(type, query, req.ChangedSince, member).CountAsync(ct)
            : (int)stats.TotalResults;
        return (page, total);
    }

    private IQueryable<ContentDoc> Matching(string type, DeliveryQuery query, DateTimeOffset? changedSince, bool member)
    {
        /* Published + document-Public only (Members too for a viewer); the DB filters the rest out. */
        var matching = PublicDelivery.PublishedFor(session, type, member);

        /*
         * Applied on top of the published/public predicate, never instead of it, so no filter can
         * widen what is visible. The integration test asserts that directly: a Draft matching the
         * filter must still not come back.
         */
        matching = query.ApplyTo(matching);

        if (changedSince is { } since)
        {
            var after = since.UtcDateTime;
            matching = matching.Where(c => c.UpdatedAt > after);
        }

        // The same predicate again on the list columns, only with the tenant wall on: row level security
        // then keeps the jsonb comparisons of PublishedFor out of index conditions. With the wall off
        // they can be, and these conditions moved the planner to a slower plan.
        if (session.DocumentStore.Options is StoreOptions { RlsTenantSessionSetting: not null }
            && barakoCMS.Infrastructure.Schema.ListColumns.IsReady(session.DocumentStore))
        {
            var columns = PublicListSql.Published("?", member);
            matching = matching.Where(c => c.MatchesSql(columns, type));
        }

        return matching;
    }
}

/// <summary>
/// Search results, deliberately not the paginated envelope every other collection uses.
/// </summary>
/// <remarks>
/// Decision recorded for #291, which asks that the exceptions be chosen rather than left as an
/// accident. This shape echoes the query back and reports how many of a bounded, ranked scan
/// matched. It is not a page of a larger set: there is no stable ordering to page through, no total
/// beyond the scan cap, and a caller asking for page 3 of a relevance ranking would get something
/// that changes under it. When this endpoint moves to Postgres full-text search, with a real total
/// and a stable order, it should take the envelope like everything else.
/// </remarks>
internal sealed record PublicSearchResponse(IReadOnlyList<PublicContentResponse> Results, int Count, string Query);

/// <summary>
/// GET /api/public/{type}/search?q=…&amp;limit=… — top public matches for a query. The literal "search"
/// segment wins over the {slug} route. Matching runs ONLY over allowlisted public fields (the entry is
/// projected to its public shape first), so a draft, a document-Sensitive entry, or a non-Public field
/// can never surface a result. A title/name hit outranks a body hit. Scans a bounded, recent window;
/// swap in Postgres full-text search for larger corpora. Takes the list route's
/// <c>filter[field][op]=value</c> parameters, applied in the query before the scan cap and the limit.
/// </summary>
internal class PublicSearchEndpoint(IQuerySession session, IConfiguration config) : EndpointWithoutRequest<PublicSearchResponse>
{
    private const int MaxResults = 50;
    private const int ScanCap = 1000;

    public override void Configure()
    {
        Get("/api/public/{type}/search");
        AllowAnonymous();
        Options(PublicDelivery.DeliveryOptions);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var type = Route<string>("type") ?? string.Empty;
        var q = (Query<string>("q", isRequired: false) ?? string.Empty).Trim();
        var limit = Math.Clamp(Query<int?>("limit", isRequired: false) ?? 20, 1, MaxResults);

        /* Eligibility first. Answering the short-query case before this gate returned 200 for a type
         * that is not deliverable, which confirms the type exists — the existence oracle the 404 is
         * meant to close. */
        var def = await PublicDelivery.LoadDeliverableAsync(session, type, ct);
        if (def is null) { await Send.NotFoundAsync(ct); return; }
        var slugField = PublicDelivery.SlugField(def!);

        // Checked before the short-query answer, so a refused filter is a 400 whatever q holds.
        // sort is not read here: results are ranked, and the route has always ignored it. With no
        // filter key nothing is parsed, so a request without one answers as it did before filters.
        var filterPairs = DeliveryQuery.FilterPairs(HttpContext.Request.Query);
        var filters = filterPairs.Count == 0
            ? new DeliveryQuery()
            : DeliveryQuery.Parse(filterPairs, def, DeliveryQuery.MaxRadiusKm(config));
        if (!filters.IsValid)
        {
            AddError(filters.Error!);
            await Send.ErrorsAsync(400, ct);
            return;
        }

        filters = await filters.WithDeliverableReferencesAsync(session, ct);

        if (q.Length < 2)
        {
            // Otherwise this 200 went out with no cache header at all, the same gap #546 closed
            // for the stream: nothing here says whether or how an intermediary may store it.
            PublicDelivery.SetCache(HttpContext, [CacheScope.Type(type)]);
            await Send.OkAsync(new PublicSearchResponse(Array.Empty<PublicContentResponse>(), 0, q), ct);
            return;
        }
        var matches = session.Query<ContentDoc>()
                    .Where(c => c.ContentType == type
                                && c.Status == ContentStatus.Published
                                && c.Sensitivity == SensitivityLevel.Public
                                && c.SearchText != null
                                && c.SearchText.NgramSearch(q));

        // In the query, ahead of the scan cap and the limit. Filtering the ranked page instead
        // would return fewer than limit, or nothing, while matches sit past the cut.
        matches = filters.ApplyTo(matches);

        var candidates = await matches
                    .OrderByNgramRank(c => c.SearchText!, q)
                    .Take(ScanCap)
                    .ToListAsync(ct);

        var results = candidates
            .Select(c => PublicDelivery.ToPublic(c, def, slugField)) /* project first: only public fields remain */
            .Where(r => r is not null).Select(r => r!)
            .Select(r => new { r, score = Score(r, q) })
            .OrderByDescending(x => x.score) // Title/field exact matches boost to the top; other n-gram matches follow
            .Take(limit)
            .Select(x => x.r)
            .ToList();

        // After the ranking, which reads the stored values, and for the returned entries only.
        results = await PublicFileFields.ResolveAsync(
            results, def!, Resolve<barakoCMS.Core.Interfaces.IFileStore>(), ct);
        results = await PublicReferenceFields.FilterAsync(results, def!, session, ct);

        PublicDelivery.SetCache(HttpContext, PublicDelivery.Scopes(type, results, def));
        await Send.OkAsync(new PublicSearchResponse(results, results.Count, q), ct);
    }

    private static int Score(PublicContentResponse r, string q)
    {
        var score = 0;
        foreach (var (key, value) in r.Data)
        {
            var text = value?.ToString();
            if (string.IsNullOrEmpty(text)) continue;
            if (text.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0) continue;
            var isTitle = key.Equals("Title", StringComparison.OrdinalIgnoreCase)
                          || key.Equals("Name", StringComparison.OrdinalIgnoreCase);
            score += isTitle ? 10 : 1;
        }
        return score;
    }
}

/// <summary>
/// GET /api/public/{type}/{slug} — a single Published entry by slug; 404 if draft/archived/sensitive/missing.
/// With a valid <c>?preview=&lt;token&gt;</c> (see <see cref="barakoCMS.Infrastructure.Preview.PreviewToken"/>),
/// an unpublished entry is returned too — the token authorizes only that one entry, and the response is
/// still projected to Public fields and marked no-store. An invalid token falls back to published-only.
/// </summary>
internal class GetBySlugEndpoint(
    IQuerySession session,
    IConfiguration config,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : EndpointWithoutRequest<PublicContentResponse>
{
    public override void Configure()
    {
        Get("/api/public/{type}/{slug}");
        AllowAnonymous();
        Options(PublicDelivery.DeliveryOptions);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var type = Route<string>("type") ?? string.Empty;
        var slug = Route<string>("slug") ?? string.Empty;

        var def = await PublicDelivery.LoadDeliverableAsync(session, type, ct);
        if (def is null) { await Send.NotFoundAsync(ct); return; }
        var slugField = PublicDelivery.SlugField(def!);
        if (slugField is null) { await Send.NotFoundAsync(ct); return; } /* not slug-addressable */

        if (!PublicDelivery.ReadAudience(HttpContext, config, tenant.Slug, out var member)) { await Send.UnauthorizedAsync(ct); return; }
        /* A preview token valid for exactly this tenant+type+slug identifies ONE entry by id, lifting only
         * the Published gate. Binding to the id (not just the slug) means a duplicate-slug draft can't be
         * substituted for the one the token was minted for. */
        var previewToken = Query<string>(barakoCMS.Infrastructure.Preview.PreviewToken.QueryParam, isRequired: false);

        /* What POST /api/preview hands out is the key of an entry share link, looked up in this
         * tenant, so the preview ends when the row does. Only a link that route issued is
         * taken from the query: a key an editor made can last 90 days, and a query string is logged.
         * A JWT from before the route issued links is still verified until it runs out, 30 minutes
         * at most; a share key holds no dot, which is how the two are told apart.
         *
         * A link names an entry, not a slug. At any other slug it is no token at all and the read
         * is the ordinary published one, which is what a JWT for another slug always got. */
        Guid? previewId = null;
        barakoCMS.Models.SiteShareLink? previewLink = null;
        var previewNow = DateTimeOffset.UtcNow;
        if (!string.IsNullOrEmpty(previewToken) && (previewToken.Contains('.') || previewToken.Contains('~')))
        {
            previewId = await barakoCMS.Infrastructure.Preview.PreviewToken.ValidatedEntryIdAsync(
                Resolve<barakoCMS.Core.Interfaces.ISignedLinkService>(), config, previewToken, tenant.Slug, type, slug, ct);
        }
        else if (!string.IsNullOrEmpty(previewToken)
                 && await barakoCMS.Features.Site.ShareLinks.ShareLinkKeys.FindActiveEntryAsync(session, previewToken, previewNow, ct)
                     is { Preview: true, EntryId: { } linkedId } found
                 && await session.LoadAsync<ContentDoc>(linkedId, ct) is { } linked
                 && linked.ContentType == type
                 && string.Equals(PublicDelivery.SlugValue(linked, slugField), slug, StringComparison.OrdinalIgnoreCase))
        {
            previewLink = found;
            previewId = linkedId;
        }

        ContentDoc? match;
        if (previewId is Guid id)
        {
            /* Serve exactly the authorized entry (tenant-scoped session), and re-check it still matches. */
            var entry = await session.LoadAsync<ContentDoc>(id, ct);
            match = entry is not null
                    && entry.ContentType == type
                    && string.Equals(PublicDelivery.SlugValue(entry, slugField), slug, StringComparison.OrdinalIgnoreCase)
                ? entry : null;
        }
        else
        {
            /* The slug match runs in Postgres. This used to pull every published entry of the type
             * back and match in memory, so a blog with 20k posts deserialized 20k documents to
             * answer one request, and a 404 probe cost exactly the same. */
            var (sql, parameters) = DeliveryQuery.EntryBySlugSql(session, type, slugField, slug);

            /* Oldest first, with the id as the tiebreak, because a slug is only unique going
             * forward (#717). Authoring refuses a new duplicate, but a deployment that already had
             * two entries on one slug still has them, and an unordered FirstOrDefaultAsync let
             * Postgres choose: the same URL answered with either page, and could change its mind
             * between requests after a vacuum or a plan change. Ordering does not make the data
             * unambiguous, it makes the answer stable, and the entry that held the slug first is
             * the one whose links are already out there. */
            match = await PublicDelivery.PublishedFor(session, type, member)
                .Where(c => c.MatchesSql(sql, parameters))
                .OrderBy(c => c.CreatedAt)
                .ThenBy(c => c.Id)
                .FirstOrDefaultAsync(ct);
        }

        var projected = match is null ? null : PublicDelivery.ToPublic(match, def, slugField, allowUnpublished: previewId is not null, member: member);
        if (projected is null) { await Send.NotFoundAsync(ct); return; }

        projected = (await PublicFileFields.ResolveAsync(
            [projected], def!, Resolve<barakoCMS.Core.Interfaces.IFileStore>(), ct))[0];
        projected = (await PublicReferenceFields.FilterAsync([projected], def!, session, ct))[0];

        // Last, off what this response sends, so a value the steps above left out is not in it.
        projected = PublicStructuredData.Attach(projected, def!, StructuredDataBaseUrl());

        if (previewLink is not null)
        {
            // Best effort. The draft is already read, and a failed timestamp is no reason to
            // answer 500 for it. The type alone is logged: the message can quote the statement.
            try
            {
                var write = Resolve<IDocumentSession>();
                barakoCMS.Features.Site.ShareLinks.ShareLinkKeys.RecordUse(write, previewLink, previewNow);
                await write.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Resolve<ILogger<GetBySlugEndpoint>>().LogWarning(
                    "Recording the use of a preview token failed with {ExceptionType}", ex.GetType().Name);
            }
        }

        // Never cache a draft, and give a shared cache nothing to file it under. No Last-Modified on
        // a published read: a referenced entry or a file can change what is sent without moving any
        // timestamp here, so only the ETag, which hashes the body, can say whether it changed.
        if (previewId is not null && !member)
            DeliveryCache.NoStore(HttpContext);
        else
            PublicDelivery.SetCache(HttpContext, PublicDelivery.Scopes(type, [projected], def), member);
        await Send.OkAsync(projected, ct);
    }

    // The API's own address, which a public file's site-relative URL is served under, resolved the
    // way the feed and the sitemap resolve theirs. A malformed App:BaseUrl leaves a relative image
    // out of the block rather than failing the read; the feed and the sitemap report that setting.
    private string? StructuredDataBaseUrl()
    {
        try
        {
            return barakoCMS.Infrastructure.Security.CanonicalHost.BaseUrl(config, HttpContext.Request);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
