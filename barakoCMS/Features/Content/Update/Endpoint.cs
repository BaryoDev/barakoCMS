using barakoCMS.Core.Interfaces;
using FastEndpoints;
using Marten;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using System.Security.Claims;

namespace barakoCMS.Features.Content.Update;

internal class Endpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Services.IPermissionResolver permissionResolver,
    barakoCMS.Infrastructure.Services.IContentValidatorService validator,
    IContentWriter contentWriter,
    IContentSourcingPolicy sourcing,
    IConfiguration configuration,
    ILogger<Endpoint> logger) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Put("/api/contents/{id}");
    }

    /// <summary>
    /// Runs the type's save rules on the data as it will be stored, which an update replaces whole.
    /// A refusal answers 422. Fields a rule wrote go into the request, before the schema checks
    /// them, and the Update rule is asked again of the entry they leave behind; false means it
    /// does not hold.
    /// </summary>
    private async Task<bool> RulesAllowAsync(User user, barakoCMS.Models.Content existing, Request req, Guid userId, CancellationToken ct)
    {
        var outcome = await ContentSaveChecks.RunRulesAsync(Resolve<IRuleEngine>(), existing, req.Data, userId, session, ct);
        if (outcome.Refusal is { } refusal)
        {
            AddError(new FluentValidation.Results.ValidationFailure("rules", refusal));
            ThrowIfAnyErrors(422);
        }

        return outcome.Derived == 0 || await permissionResolver.AllowsWrittenEntryAsync(user, existing, "update", req.Data, ct);
    }

    /// <summary>
    /// DOMAIN RULES: must run on update too, or an invariant enforced at create (a balanced journal
    /// entry) could simply be edited into an illegal state afterwards.
    /// </summary>
    private async Task RefuseOnHooksAsync(barakoCMS.Models.Content existing, Request req, Guid userId, CancellationToken ct)
    {
        var hookErrors = await ContentSaveChecks.BeforeSaveErrorsAsync(
            Resolve<barakoCMS.Infrastructure.Services.IContentLifecycleRunner>(), session, existing, req.Data, userId, ct);
        foreach (var error in hookErrors)
        {
            AddError(error);
        }

        ThrowIfAnyErrors();
    }

    /// <summary>
    /// The events for a status field that differs from the stored status. A pending publish time is
    /// dropped with the move.
    /// </summary>
    private static List<object> StatusEvents(barakoCMS.Models.Content existing, ContentStatus newStatus, Guid userId) =>
        barakoCMS.Features.Content.ChangeStatus.ScheduleClearing.With(
            existing, new barakoCMS.Events.ContentStatusChanged(existing.Id, newStatus, userId, DateTime.UtcNow), newStatus, userId);

    /// <summary>Refuses a status field on a type with a lifecycle. It runs before a dry run returns, so a dry run answers as the real call does.</summary>
    private async Task RefuseStatusOnLifecycleAsync(barakoCMS.Models.Content existing, CancellationToken ct)
    {
        var definition = await session.Query<ContentTypeDefinition>().FirstNamedAsync(existing.ContentType, ct);
        if (definition?.Lifecycle is not null)
        {
            ThrowError(barakoCMS.Features.Content.ChangeStatus.LifecycleGuard.StatusRefusal(existing.ContentType), 400);
        }
    }

    /// <summary>
    /// Takes the type's lock, reads the entry again, then puts back what the caller may not change.
    /// Answers 404 or 403 itself and returns null when the fresh copy is not the caller's to update.
    /// </summary>
    /// <remarks>
    /// The lock comes before the put-back, the validator and the hooks, so a field change that
    /// starts waits for this write and a write that starts waits for the change, as a create does.
    /// The type and the entry are read after it: a change that finished while this request waited
    /// has rewritten the entry, and the copy loaded before the lock holds its old shape. The access
    /// checks run again on the fresh copy. No version is bound to the copy, so a caller that sends
    /// no If-Match is accepted as before. The put-back is WRITE-PATH SENSITIVITY: a caller who may
    /// not see a field may not change it, so any such field is reverted to its stored value, and a
    /// change to a field the Update rule granting this entry does not let the caller set is refused.
    /// </remarks>
    private async Task<barakoCMS.Models.Content?> LockAndReloadAsync(User user, string contentType, Request req, CancellationToken ct)
    {
        await barakoCMS.Infrastructure.Jobs.FieldChanges.LockTypeSharedAsync(session, contentType, ct);

        var fresh = await session.LoadAsync<barakoCMS.Models.Content>(req.Id, ct);
        if (fresh == null || !await Resolve<barakoCMS.Infrastructure.Services.IBranchScopeGuard>().MayAccessAsync(User, fresh, ct))
        {
            await Send.NotFoundAsync(ct);
            return null;
        }

        if (!await permissionResolver.CanPerformActionAsync(user, fresh.ContentType, "update", fresh, ct))
        {
            await Send.ForbiddenAsync(ct);
            return null;
        }

        await Resolve<barakoCMS.Core.Interfaces.ISensitivityService>().ApplyWriteAsync(fresh, req.Data, HttpContext, ct);
        return fresh;
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        // A person or a service principal. Neither claim present answers 401, never a 400.
        var user = await barakoCMS.Infrastructure.Auth.ActingCaller.LoadAsync(session, User, ct);
        if (user == null)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var userId = user.Id;

        var existingContent = await session.LoadAsync<barakoCMS.Models.Content>(req.Id, ct);
        if (existingContent == null || !await Resolve<barakoCMS.Infrastructure.Services.IBranchScopeGuard>().MayAccessAsync(User, existingContent, ct))
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (!await permissionResolver.CanPerformActionAsync(user, existingContent.ContentType, "update", existingContent, ct))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        existingContent = await LockAndReloadAsync(user, existingContent.ContentType, req, ct);
        if (existingContent is null)
        {
            return;
        }

        // After the put-back above, so what is judged is the data that will be stored.
        if (!await permissionResolver.AllowsWrittenEntryAsync(user, existingContent, "update", req.Data, ct))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        if (!await RulesAllowAsync(user, existingContent, req, userId, ct))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        // DYNAMIC VALIDATION - Validate data against ContentType schema
        var validationResult = await validator.ValidateAsync(
            existingContent.ContentType, req.Data, existing: existingContent, caller: User);
        if (!validationResult.IsValid)
        {
            foreach (var error in validationResult.Errors)
            {
                AddError(error);
            }

            ThrowIfAnyErrors();
        }

        await RefuseOnHooksAsync(existingContent, req, userId, ct);

        // An omitted Status means "leave it alone". Comparing against a defaulted enum instead made
        // a data-only edit look like a move to Draft and un-published the item.
        bool statusChanged = req.Status.HasValue && existingContent.Status != req.Status.Value;
        if (statusChanged)
        {
            await RefuseStatusOnLifecycleAsync(existingContent, ct);
        }

        if (req.DryRun)
        {
            await Send.ResponseAsync(new Response
            {
                Id = req.Id, DryRun = true, Changes = await DryRunChangesAsync(user, existingContent, req.Data, ct),
            });
            return;
        }

        var searchText = await ContentSearchText.BuildAsync(session, existingContent.ContentType, req.Data, ct);

        var events = new List<object>();

        // 1. Data Update Event
        var updateEvent = new barakoCMS.Events.ContentUpdated(req.Id, req.Data, userId, searchText, DateTime.UtcNow);
        events.Add(updateEvent);

        // 2. Status Change Event (if changed)
        if (statusChanged)
        {
            events.AddRange(StatusEvents(existingContent, req.Status!.Value, userId));
        }

        // Which contract this request is answered under is the commit's to say: an event-sourced type
        // is on expected-version and answers 409, and every other type keeps last-write-wins plus the
        // If-Match check (documented in docs/event-sourced-content-types.md).
        var committed = await ContentUpdateCommit.CommitAsync(
            session, contentWriter, sourcing, configuration, logger, existingContent, events,
            req.Version, HttpContext.Request.Headers.IfMatch.ToString(), ct);

        if (committed.Refusal is { } refusal)
        {
            if (refusal.OnVersion)
            {
                ThrowError(e => e.Version, refusal.Message, refusal.Status);
            }
            else
            {
                ThrowError(refusal.Message, refusal.Status);
            }
        }

        if (committed.ETag is not null)
        {
            HttpContext.Response.Headers.ETag = committed.ETag;
        }

        // Workflows are triggered out-of-band by the async WorkflowProjection reacting to the
        // committed ContentUpdated/ContentStatusChanged events — deliberately NOT awaited here.

        await Send.ResponseAsync(new Response
        {
            Id = req.Id,
            Version = committed.Version,
        });
    }

    /// <summary>The text anonymous search matches: the entry's Public values, as stored with the write.</summary>
    /// <summary>What a dry run answers the update would change, as far as the caller may read the entry.</summary>
    /// <remarks>
    /// A diff of stored values would answer with values the caller is not shown, and an Update rule
    /// without a Read rule writes blind. So a caller who may read the entry sees each value as its GET
    /// shows it, with a field it hides left out. A caller who may not is told only what it sent, with
    /// no "from" and every field listed, since even which fields differ would say what is stored.
    /// </remarks>
    private async Task<List<barakoCMS.Core.Validation.FieldDiff>> DryRunChangesAsync(
        User user, barakoCMS.Models.Content existing, Dictionary<string, object> data, CancellationToken ct)
    {
        if (!await permissionResolver.CanPerformActionAsync(user, existing.ContentType, "read", existing, ct))
        {
            return data.Select(kv => new barakoCMS.Core.Validation.FieldDiff(kv.Key, null, kv.Value)).ToList();
        }

        var sensitivity = Resolve<barakoCMS.Core.Interfaces.ISensitivityService>();
        var before = new Dictionary<string, object>(existing.Data);
        var after = new Dictionary<string, object>(data);
        await sensitivity.ApplyAsync(existing, before, HttpContext, ct);
        await sensitivity.ApplyAsync(existing, after, HttpContext, ct);

        static string? Key(Dictionary<string, object> view, string field) =>
            barakoCMS.Infrastructure.Jobs.FieldChanges.KeyOf(view, field);

        return barakoCMS.Core.Validation.DryRuns.Between(existing.Data, data)
            .Where(d => (d.From is null || Key(before, d.Field) is not null) && (d.To is null || Key(after, d.Field) is not null))
            .Select(d => new barakoCMS.Core.Validation.FieldDiff(
                d.Field, d.From is null ? null : before[Key(before, d.Field)!], d.To is null ? null : after[Key(after, d.Field)!]))
            .ToList();
    }
}
