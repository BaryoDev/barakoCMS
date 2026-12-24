using barakoCMS.Infrastructure;
using barakoCMS.Features.Connectors;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Models;
using FastEndpoints;
using Marten;
using Microsoft.Extensions.Hosting;

namespace barakoCMS.Features.Requests;

/// <summary>A request definition as the API describes it.</summary>
/// <remarks>
/// Every field here is configuration an operator typed. There is no credential anywhere in a request
/// definition, by construction: the connector holds those, encrypted, and they are attached to the
/// finished message after this has composed it.
/// </remarks>
internal sealed class RequestResponse
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
    public string ConnectorSlug { get; init; } = string.Empty;
    public string Method { get; init; } = "POST";
    public string PathTemplate { get; init; } = string.Empty;
    public Dictionary<string, string> HeaderTemplates { get; init; } = new();
    public string? BodyTemplate { get; init; }
    public string BodyContentType { get; init; } = "application/json";
    public string? QuerySlug { get; init; }
    public string Success { get; init; } = nameof(SuccessRule.TwoHundredRange);
    public string? SuccessJsonPath { get; init; }
    public Dictionary<string, string> Outputs { get; init; } = new();
    public string MissingOutput { get; init; } = nameof(MissingOutputRule.Fail);
    public int MaxOutputLength { get; init; } = RequestDefinition.DefaultMaxOutputLength;
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }

    /// <summary>When the request was deleted. Null on a live request, which is every one but those the deleted list returns.</summary>
    public DateTimeOffset? DeletedAt { get; init; }

    public static RequestResponse From(RequestDefinition r) => new()
    {
        Id = r.Id,
        Name = r.Name,
        Slug = r.Slug,
        ConnectorSlug = r.ConnectorSlug,
        Method = r.Method,
        PathTemplate = r.PathTemplate,
        HeaderTemplates = r.HeaderTemplates,
        BodyTemplate = r.BodyTemplate,
        BodyContentType = r.BodyContentType,
        QuerySlug = r.QuerySlug,
        Success = r.Success.ToString(),
        SuccessJsonPath = r.SuccessJsonPath,
        Outputs = r.Outputs,
        MissingOutput = r.MissingOutput.ToString(),
        MaxOutputLength = r.MaxOutputLength,
        CreatedAt = r.CreatedAt,
        UpdatedAt = r.UpdatedAt,
        DeletedAt = r.DeletedAt is { } deleted ? new DateTimeOffset(DateTime.SpecifyKind(deleted, DateTimeKind.Utc)) : null,
    };
}

internal class SaveRequestRequest
{
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string ConnectorSlug { get; set; } = string.Empty;
    public string Method { get; set; } = "POST";
    public string PathTemplate { get; set; } = string.Empty;
    public Dictionary<string, string> HeaderTemplates { get; set; } = new();
    public string? BodyTemplate { get; set; }
    public string BodyContentType { get; set; } = "application/json";
    public string? QuerySlug { get; set; }
    public string Success { get; set; } = nameof(SuccessRule.TwoHundredRange);
    public string? SuccessJsonPath { get; set; }

    /// <summary>Values to keep from the response as step outputs: name, and a plain JSON path such as <c>$.choices[0].message.content</c>.</summary>
    public Dictionary<string, string>? Outputs { get; set; }

    /// <summary>Fail (the default) or Empty: what a path that finds nothing does.</summary>
    public string? MissingOutput { get; set; }

    /// <summary>The longest an output may be, in characters. A longer one fails the step.</summary>
    public int? MaxOutputLength { get; set; }
}

/// <summary>What would be sent, without sending it.</summary>
internal sealed class DryRunResponse
{
    public bool WouldSend { get; init; }
    public string? Refusal { get; init; }
    public string Method { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public Dictionary<string, string> Headers { get; init; } = new();
    public string? Body { get; init; }

    /// <summary>A fixed line about what the preview leaves out, or null.</summary>
    public string? Note { get; init; }
}

internal static class RequestRules
{
    /// <summary>
    /// The names that gated request definitions before
    /// <see cref="SystemCapabilities.ManageRequests"/>, kept as the legacy fallback so an upgrade
    /// does not lock a deployment out.
    /// </summary>
    internal static readonly IReadOnlyList<string> LegacyRoles = CapabilityGate.AdminLegacyRoles;

    /// <summary>Methods a configured integration may use.</summary>
    /// <remarks>
    /// An allowlist rather than anything the caller types. `TRACE` against some proxies echoes
    /// request headers, including the Authorization header this attaches, which is a way to read a
    /// credential back out of a connector that never returns one.
    /// </remarks>
    internal static readonly string[] Methods = ["GET", "POST", "PUT", "PATCH", "DELETE"];

    internal static string? Check(SaveRequestRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) return "Name is required.";
        if (!Slugs.IsValid(req.Slug)) return "Slug must be lowercase letters, digits and hyphens.";
        if (!Slugs.IsValid(req.ConnectorSlug)) return "ConnectorSlug must name a connector.";

        if (!Methods.Contains(req.Method?.ToUpperInvariant()))
        {
            return $"Method must be one of: {string.Join(", ", Methods)}.";
        }

        if (!Enum.TryParse<SuccessRule>(req.Success, ignoreCase: true, out var rule))
        {
            return $"Success must be one of: {string.Join(", ", Enum.GetNames<SuccessRule>())}.";
        }

        if (rule == SuccessRule.TwoHundredAndJsonPathAbsent && string.IsNullOrWhiteSpace(req.SuccessJsonPath))
        {
            // Refused rather than silently behaving like TwoHundredRange. An operator who picked
            // this rule has a provider that lies about status codes, and a rule that quietly does
            // nothing would let it keep lying.
            return "SuccessJsonPath is required when Success is TwoHundredAndJsonPathAbsent.";
        }

        return CheckOutputs(req);
    }

    /// <summary>Copies a save onto the definition it writes.</summary>
    internal static void Apply(SaveRequestRequest req, RequestDefinition definition)
    {
        definition.Name = req.Name.Trim();
        definition.ConnectorSlug = req.ConnectorSlug.ToLowerInvariant();
        definition.Method = req.Method.ToUpperInvariant();
        definition.PathTemplate = req.PathTemplate;
        definition.HeaderTemplates = req.HeaderTemplates;
        definition.BodyTemplate = req.BodyTemplate;
        definition.BodyContentType = req.BodyContentType;
        definition.QuerySlug = req.QuerySlug;
        definition.Success = Enum.Parse<SuccessRule>(req.Success, ignoreCase: true);
        definition.SuccessJsonPath = req.SuccessJsonPath;
        ApplyOutputs(req, definition);
        definition.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>A stored request as the save that would write it, so the save's rules can judge it again.</summary>
    internal static SaveRequestRequest AsSave(RequestDefinition r) => new()
    {
        Name = r.Name,
        Slug = r.Slug,
        ConnectorSlug = r.ConnectorSlug,
        Method = r.Method,
        PathTemplate = r.PathTemplate,
        HeaderTemplates = r.HeaderTemplates,
        BodyTemplate = r.BodyTemplate,
        BodyContentType = r.BodyContentType,
        QuerySlug = r.QuerySlug,
        Success = r.Success.ToString(),
        SuccessJsonPath = r.SuccessJsonPath,
        Outputs = r.Outputs,
        MissingOutput = r.MissingOutput.ToString(),
        MaxOutputLength = r.MaxOutputLength,
    };

    private static string? CheckOutputs(SaveRequestRequest req)
    {
        if (req.Outputs is { Count: > ActionOutputs.MaxCaptured })
        {
            return $"Outputs may name at most {ActionOutputs.MaxCaptured} values.";
        }

        foreach (var (name, path) in req.Outputs ?? [])
        {
            if (!ActionOutputs.IsValidName(name))
            {
                return $"Outputs: '{name}' is not a name a later step can read. Use 1 to {ActionOutputs.MaxNameLength} letters, digits or underscores.";
            }

            if (!OutputPath.TryParse(path, out _, out var pathError))
            {
                return $"Outputs: the path for '{name}' is not usable. {pathError}";
            }
        }

        if (req.MissingOutput is not null && !TryMissingRule(req.MissingOutput, out _))
        {
            return $"MissingOutput must be one of: {string.Join(", ", Enum.GetNames<MissingOutputRule>())}.";
        }

        if (req.MaxOutputLength is < 1 or > ActionOutputs.MaxValueLength)
        {
            return $"MaxOutputLength must be between 1 and {ActionOutputs.MaxValueLength}, the most a workflow run keeps.";
        }

        return null;
    }

    /// <summary>Parses a rule by name. A number that parses but names no rule is refused.</summary>
    internal static bool TryMissingRule(string? value, out MissingOutputRule rule) =>
        Enum.TryParse(value, ignoreCase: true, out rule) && Enum.IsDefined(rule);

    /// <summary>
    /// Sets the output fields from a save. A field the request leaves out keeps what is stored, so a
    /// client that never heard of outputs does not wipe them; an empty set clears them.
    /// </summary>
    internal static void ApplyOutputs(SaveRequestRequest req, RequestDefinition definition)
    {
        if (req.Outputs is not null) definition.Outputs = req.Outputs;
        if (req.MissingOutput is not null && TryMissingRule(req.MissingOutput, out var missing)) definition.MissingOutput = missing;
        if (req.MaxOutputLength is { } max) definition.MaxOutputLength = max;
    }
}

/// <summary>A request list. <c>deleted=true</c> lists the deleted requests instead of the live ones.</summary>
internal sealed class ListRequestsRequest : ListRequest
{
    public bool? Deleted { get; set; }
}

internal sealed class ListRequestsEndpoint(
    IQuerySession session) : Endpoint<ListRequestsRequest, PaginatedResponse<RequestResponse>>
{
    public override void Configure()
    {
        Get("/api/requests");
        Definition.RequireCapability(SystemCapabilities.ManageRequests, RequestRules.LegacyRoles);
    }

    public override async Task HandleAsync(ListRequestsRequest req, CancellationToken ct)
    {
        // One capability gates the list, the delete and the restore, so the deleted list needs no more
        // than the live one does.
        var all = session.Query<RequestDefinition>();
        var wanted = req.Deleted == true ? all.Where(r => r.DeletedAt != null) : all.Live();
        var page = await wanted.OrderBy(r => r.Name).ThenBy(r => r.Id).ToPagedResponseAsync(req, ct);

        await Send.ResponseAsync(page.Map(RequestResponse.From), cancellation: ct);
    }
}

internal sealed class GetRequestEndpoint(IQuerySession session) : EndpointWithoutRequest<RequestResponse>
{
    public override void Configure()
    {
        Get("/api/requests/{slug}");
        Definition.RequireCapability(SystemCapabilities.ManageRequests, RequestRules.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;

        if (!Slugs.IsValid(slug))
        {
            ThrowError("That is not a request slug: lowercase letters, digits and hyphens only.", 400);
            return;
        }

        var found = await session.Query<RequestDefinition>().Live().FirstOrDefaultAsync(r => r.Slug == slug, ct);
        if (found is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        await Send.ResponseAsync(RequestResponse.From(found), cancellation: ct);
    }
}

internal sealed class SaveRequestEndpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : Endpoint<SaveRequestRequest, RequestResponse>
{
    public override void Configure()
    {
        Post("/api/requests");
        Definition.RequireCapability(SystemCapabilities.ManageRequests, RequestRules.LegacyRoles);
    }

    public override async Task HandleAsync(SaveRequestRequest req, CancellationToken ct)
    {
        var problem = RequestRules.Check(req);
        if (problem is not null)
        {
            ThrowError(problem, 400);
            return;
        }

        await RequestLock.TakeAsync(session, req.Slug, ct);

        // The connector's lock comes second, always: a connector delete takes only its own lock, so
        // without it this save could read the connector live and commit after the delete did. No
        // path takes a request lock while holding a connector or type lock, so the order cannot cycle.
        await ConnectorLock.TakeAsync(session, req.ConnectorSlug, ct);

        // The connector has to exist. A request naming one that does not is a workflow that fails at
        // run time with a message about something the operator cannot see from this screen.
        var connector = await session.Query<Connector>().Live()
            .FirstOrDefaultAsync(c => c.Slug == req.ConnectorSlug, ct);

        if (connector is null)
        {
            ThrowError($"No connector with the slug '{req.ConnectorSlug}'.", 400);
            return;
        }

        var existing = await session.Query<RequestDefinition>().Live().FirstOrDefaultAsync(r => r.Slug == req.Slug, ct);

        // A deleted request still holds its slug. Creating one with that slug erases the deleted one
        // first, in the same save, so the new request has a new id and keeps nothing of the old.
        if (existing is null)
        {
            await RequestErasure.ReleaseDeletedSlugAsync(session, tenant.Slug, req.Slug.ToLowerInvariant(), User, ct);
        }

        var definition = existing ?? new RequestDefinition { Id = Guid.NewGuid(), Slug = req.Slug.ToLowerInvariant() };

        RequestRules.Apply(req, definition);

        session.Store(definition);

        var actorId = ActingCaller.IdOf(User);
        await AuditLog.RecordAsync(session, tenant.Slug,
            existing is null ? "request.created" : "request.updated",
            actorId, User.FindFirst("Username")?.Value,
            targetType: nameof(RequestDefinition), targetId: definition.Id.ToString(),
            metadata: new Dictionary<string, object>
            {
                ["slug"] = definition.Slug,
                ["connector"] = definition.ConnectorSlug,
                ["method"] = definition.Method,
                // The path, not the body. A body template can carry an operator's own prose and it
                // is not what a reviewer is asking about; where the call goes is.
                ["path"] = definition.PathTemplate,
            }, ct: ct);

        await session.SaveChangesAsync(ct);

        await Send.ResponseAsync(RequestResponse.From(definition), cancellation: ct);
    }
}

internal sealed class DeleteRequestEndpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : EndpointWithoutRequest
{
    public override void Configure()
    {
        Delete("/api/requests/{slug}");
        Definition.RequireCapability(SystemCapabilities.ManageRequests, RequestRules.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;

        if (!Slugs.IsValid(slug))
        {
            ThrowError("That is not a request slug: lowercase letters, digits and hyphens only.", 400);
            return;
        }

        var found = await RequestLock.LoadLiveAsync(session, slug, ct);
        if (found is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        // Marked, not removed. Every reader skips a deleted request, so nothing runs it. Erase is
        // what removes it.
        found.DeletedAt = DateTime.UtcNow;
        session.Store(found);

        await RequestErasure.RecordAsync(session, tenant.Slug, "request.deleted", found, User, null, ct);

        await session.SaveChangesAsync(ct);
        await Send.NoContentAsync(ct);
    }
}

/// <summary>POST /api/requests/{slug}/restore: brings a deleted request back.</summary>
internal sealed class RestoreRequestEndpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : EndpointWithoutRequest<RequestResponse>
{
    public override void Configure()
    {
        Post("/api/requests/{slug}/restore");
        Definition.RequireCapability(SystemCapabilities.ManageRequests, RequestRules.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;

        if (!Slugs.IsValid(slug))
        {
            ThrowError("That is not a request slug: lowercase letters, digits and hyphens only.", 400);
            return;
        }

        await RequestLock.TakeAsync(session, slug, ct);

        var found = await session.Query<RequestDefinition>().FirstOrDefaultAsync(r => r.Slug == slug && r.DeletedAt != null, ct);
        if (found is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        // The checks a save makes. The rules may have tightened across an upgrade while this request
        // was deleted, and the connector may have been deleted or erased: a restored request that
        // names one is a workflow that fails at run time.
        var problem = RequestRules.Check(RequestRules.AsSave(found));
        if (problem is not null)
        {
            ThrowError(problem, 400);
            return;
        }

        await ConnectorLock.TakeAsync(session, found.ConnectorSlug, ct);

        if (!await session.Query<Connector>().Live().AnyAsync(c => c.Slug == found.ConnectorSlug, ct))
        {
            ThrowError($"No connector with the slug '{found.ConnectorSlug}'.", 400);
            return;
        }

        found.DeletedAt = null;
        found.UpdatedAt = DateTime.UtcNow;
        session.Store(found);

        await RequestErasure.RecordAsync(session, tenant.Slug, "request.restored", found, User, null, ct);

        await session.SaveChangesAsync(ct);
        await Send.ResponseAsync(RequestResponse.From(found), cancellation: ct);
    }
}

/// <summary>
/// DELETE /api/requests/{slug}/erase: removes a deleted request for good. It only takes a request
/// that is already deleted, so a live one cannot be destroyed in one call.
/// </summary>
internal sealed class EraseRequestEndpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : EndpointWithoutRequest
{
    public override void Configure()
    {
        Delete("/api/requests/{slug}/erase");
        Definition.RequireCapability(SystemCapabilities.ManageRequests, RequestRules.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;

        if (!Slugs.IsValid(slug))
        {
            ThrowError("That is not a request slug: lowercase letters, digits and hyphens only.", 400);
            return;
        }

        await RequestLock.TakeAsync(session, slug, ct);

        var found = await session.Query<RequestDefinition>().FirstOrDefaultAsync(r => r.Slug == slug && r.DeletedAt != null, ct);
        if (found is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        await RequestErasure.EraseAsync(session, tenant.Slug, found, User, reason: null, ct);

        await session.SaveChangesAsync(ct);
        await Send.NoContentAsync(ct);
    }
}

internal sealed class DryRunRequestQuery
{
    /// <summary>
    /// <c>callback</c> shows the request as a Request step with <c>ResumeOn</c> callback sends it: the
    /// <c>{{callback.url}}</c> and <c>{{callback.id}}</c> holes are filled with stand-ins, and no address is
    /// minted or stored. Left out, the holes are shown as written. Any other value is a 400.
    /// </summary>
    [QueryParam]
    public string? ResumeOn { get; set; }

    /// <summary>
    /// <c>true</c> shows the GET a polling <c>Wait</c> step sends, with <c>{{poll.job}}</c> filled with a
    /// stand-in. Left out or <c>false</c>, the hole is shown as written. Any other value is a 400.
    /// </summary>
    [QueryParam]
    public string? Poll { get; set; }
}

/// <summary>
/// Composes everything and returns the exact call, without making it.
/// </summary>
/// <remarks>
/// The most useful screen in this feature. A template is written against a schema and read by a
/// third party, and the gap between those is where an integration is wrong in ways nobody sees until
/// a customer does. Seeing the finished body before anything is sent closes it.
///
/// No credential appears here. The connector's secrets are attached by the sender, after this, so
/// there is nothing for this endpoint to redact: it never had one.
/// </remarks>
internal sealed class DryRunRequestEndpoint(
    IQuerySession session,
    IRequestComposer composer,
    barakoCMS.Core.Interfaces.ISensitivityService sensitivity,
    Microsoft.Extensions.Configuration.IConfiguration config,
    Microsoft.Extensions.Hosting.IHostEnvironment environment) : Endpoint<DryRunRequestQuery, DryRunResponse>
{
    public override void Configure()
    {
        Post("/api/requests/{slug}/dry-run/{contentId}");
        Definition.RequireCapability(SystemCapabilities.ManageRequests, RequestRules.LegacyRoles);

        // Binds the query alone. The default binder reads a JSON body whenever the Content-Type says
        // JSON, which would answer 400 to a POST with that header and no body, as before this took a query.
        RequestBinder(new QueryOnlyBinder());
    }

    private sealed class QueryOnlyBinder : IRequestBinder<DryRunRequestQuery>
    {
        public ValueTask<DryRunRequestQuery> BindAsync(BinderContext ctx, CancellationToken ct) =>
            ValueTask.FromResult(new DryRunRequestQuery
            {
                ResumeOn = ctx.HttpContext.Request.Query["resumeOn"].FirstOrDefault(),
                Poll = ctx.HttpContext.Request.Query["poll"].FirstOrDefault(),
            });
    }

    /// <summary>
    /// The preview fills the callback address without reading <c>App:BaseUrl</c>. A real send refuses when it
    /// is not an https URL (http in Development), so the preview says so when that would happen.
    /// </summary>
    private string? NoteFor(ComposedRequest composed, bool standInCallback)
    {
        if (!standInCallback || CallbackAttempts.BaseUrl(config, environment.IsDevelopment()) is not null)
        {
            return composed.Note;
        }

        var warning = $"The callback address is a stand-in. {barakoCMS.Infrastructure.Security.CanonicalHost.BaseUrlKey} is not set to an https URL, so a step that resumes on a callback would not send.";
        return composed.Note is null ? warning : $"{composed.Note} {warning}";
    }

    public override async Task HandleAsync(DryRunRequestQuery req, CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;

        if (!Slugs.IsValid(slug))
        {
            ThrowError("That is not a request slug: lowercase letters, digits and hyphens only.", 400);
            return;
        }

        if (!Guid.TryParse(Route<string>("contentId"), out var contentId))
        {
            ThrowError("The content id is not a GUID.", 400);
            return;
        }

        var standInCallback = AsksForCallbackStandIn(req.ResumeOn);
        var asPoll = AsksForPoll(req.Poll);

        var definition = await session.Query<RequestDefinition>().Live().FirstOrDefaultAsync(r => r.Slug == slug, ct);
        if (definition is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var connector = await session.Query<Connector>().Live()
            .FirstOrDefaultAsync(c => c.Slug == definition.ConnectorSlug, ct);

        if (connector is null)
        {
            await Send.ResponseAsync(new DryRunResponse
            {
                WouldSend = false,
                Refusal = $"Request '{slug}' names connector '{definition.ConnectorSlug}', which does not exist.",
            }, cancellation: ct);
            return;
        }

        var content = await session.LoadAsync<barakoCMS.Models.Content>(contentId, ct);
        if (content is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        // No workflow run behind a dry run, so no idempotency key exists to show: the preview
        // composes without one, the same as any other action invoked outside the runner.
        var composed = await ComposeAsync(definition, connector, content, standInCallback, asPoll, ct);

        await Send.ResponseAsync(new DryRunResponse
        {
            WouldSend = composed.Ok,
            Refusal = composed.Refusal,
            Method = composed.Method,
            Url = composed.Url,
            Headers = composed.Headers,
            Body = composed.Body,
            Note = NoteFor(composed, standInCallback),
        }, cancellation: ct);
    }

    /// <summary>
    /// Whether the caller asked to see the request as a Request step with <c>ResumeOn=callback</c> sends it,
    /// from <c>?resumeOn=callback</c>. Any other value is a 400.
    /// </summary>
    private bool AsksForCallbackStandIn(string? resumeOn)
    {
        if (string.IsNullOrWhiteSpace(resumeOn))
        {
            return false;
        }

        if (string.Equals(resumeOn.Trim(), CallbackAttempts.CallbackValue, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        ThrowError($"resumeOn must be '{CallbackAttempts.CallbackValue}'.", 400);
        return false;
    }

    /// <summary>Whether the caller asked for the GET a polling step sends, from <c>?poll=true</c>.</summary>
    private bool AsksForPoll(string? poll)
    {
        if (string.IsNullOrWhiteSpace(poll))
        {
            return false;
        }

        if (bool.TryParse(poll.Trim(), out var asked))
        {
            return asked;
        }

        ThrowError("poll must be 'true' or 'false'.", 400);
        return false;
    }

    /// <summary>
    /// A granted value the caller may not read is masked where it lands, per hole. A composer that
    /// cannot mask does not preview a connector that has grants: showing it would show the value.
    /// </summary>
    private async Task<ComposedRequest> ComposeAsync(
        RequestDefinition definition, Connector connector, barakoCMS.Models.Content content, bool standInCallback, bool asPoll,
        CancellationToken ct)
    {
        if (asPoll && !string.Equals(definition.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return ComposedRequest.Refused($"A poll sends only GET, and this request's method is {definition.Method}.");
        }

        if (composer is IPreviewRequestComposer preview)
        {
            return await preview.PreviewAsync(definition, connector, content,
                (type, field, entry) => sensitivity.MayReadFieldAsync(type, field, entry, User, ct), standInCallback, asPoll, ct);
        }

        if (asPoll)
        {
            return ComposedRequest.Refused("This host's composer cannot fill a poll job, so the preview is not shown.");
        }

        if (standInCallback)
        {
            return ComposedRequest.Refused("This host's composer cannot place a callback address, so the preview is not shown.");
        }

        return connector.AllowedFields is { Count: > 0 }
            ? ComposedRequest.Refused("This host's composer cannot mask granted fields, so the preview is not shown.")
            : await composer.ComposeAsync(definition, connector, content, idempotencyKey: null, ct);
    }
}
