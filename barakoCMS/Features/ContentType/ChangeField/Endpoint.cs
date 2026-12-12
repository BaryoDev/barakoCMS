using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.ContentType.ChangeField;

/// <summary>
/// POST /api/content-types/{name}/fields/{field}/change: changes one field of a type that may
/// already hold entries, and says what kind of change it was.
/// </summary>
/// <remarks>
/// A label is additive: it touches no entry and is applied at once (200). A rename, a convert (a
/// new type, with a mapping for the stored values) and a remove touch every entry, so each is a
/// <see cref="FieldChange"/> applied by a job (202), whose progress
/// <c>GET /api/content-types/field-changes/{id}</c> reports and which
/// <c>POST /api/content-types/field-changes/{id}/resume</c> runs again after it stopped. A stuck
/// recompute, and no other kind, is stopped with <c>.../abandon</c>.
///
/// While a change runs, the field is read under its old name: the job copies every value to the
/// new name first, then renames the field, then drops the old key. Entry writes to the type are
/// refused until it completes, so no write lands between two batches in a shape the job has
/// already passed. One change at a time per type.
///
/// A rename carries every block binding that sorts or filters on the field along, in the step that
/// renames the field on the type. A remove is refused with 409 while a binding names the field.
///
/// A change that drops stored values is destructive: a remove always, and a convert when some value
/// neither maps to nor reads as a value of the new type. It is refused unless the request says
/// <c>allowDestructive</c>, and the refusal names how many entries hold a value it would drop.
/// </remarks>
internal sealed class Endpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Services.IContentTypeValidatorService validator,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/content-types/{name}/fields/{field}/change");
        Definition.RequireCapability(SystemCapabilities.ManageContentTypes, "SuperAdmin", "Admin");
        Definition.RefusesWhileFieldChangeRuns();
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var lowered = (Route<string>("name") ?? string.Empty).ToLower();
        var definition = await session.Query<ContentTypeDefinition>().FirstOrDefaultAsync(d => d.Name.ToLower() == lowered, ct);
        var fieldName = Route<string>("field") ?? string.Empty;
        var field = definition?.Fields.FieldNamed(fieldName);
        if (definition is null || field is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (req.NewName is not null || req.Remove)
        {
            await RefuseWhileGrantedAsync(definition, field, ct);
        }

        if (req.NewName is not null || req.Remove || req.ToType is not null)
        {
            RefuseUnlessPublic(field);
        }

        if (req.Remove)
        {
            RefuseWhileOwnerHidden(field);
        }

        if (req.NewName is not null)
        {
            await RenameAsync(definition, field, req.NewName.Trim(), req.DryRun, ct);
            return;
        }

        if (req.Remove || req.ToType is not null)
        {
            await ReshapeAsync(definition, field, req, ct);
            return;
        }

        if (string.IsNullOrWhiteSpace(req.DisplayName))
        {
            AddError("Send newName, or displayName on its own.");
            ThrowIfAnyErrors();
        }

        if (req.DryRun)
        {
            await Send.OkAsync(new Response
            {
                Classification = "additive", DryRun = true,
                Changes = [new barakoCMS.Core.Validation.FieldDiff(field.Name, field.DisplayName, req.DisplayName!.Trim())],
            }, ct);
            return;
        }

        field.DisplayName = req.DisplayName!.Trim();
        definition.UpdatedAt = DateTimeOffset.UtcNow;
        session.Store(definition);
        await AuditAsync(definition, field.Name, "additive", null, ct);
        await session.SaveChangesAsync(ct);
        await Send.OkAsync(new Response { Classification = "additive" }, ct);
    }

    /// <summary>Refuses a change to a field that another type's lines name on this type: its parent field or its line amount.</summary>
    private async Task RefuseWhileHeaderNamesAsync(ContentTypeDefinition definition, FieldDefinition field, CancellationToken ct)
    {
        var type = barakoCMS.Core.ContentTypeName.Normalize(definition.Name);
        var headers = (await session.Query<ContentTypeDefinition>().ToListAsync(ct))
            .Where(h => h.Lines is { } l
                && barakoCMS.Core.ContentTypeName.Normalize(l.ContentType) == type
                && (string.Equals(l.ParentField, field.Name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(l.LineAmountField, field.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(h => $"the lines of '{h.Name}'")
            .ToList();
        if (headers.Count > 0)
        {
            AddError($"'{field.Name}' is named by {string.Join(", ", headers)}. Take it out of them first.");
            ThrowIfAnyErrors();
        }
    }

    private async Task RenameAsync(ContentTypeDefinition definition, FieldDefinition field, string newName, bool dryRun, CancellationToken ct)
    {
        await RefuseWhileHeaderNamesAsync(definition, field, ct);
        var renamedField = barakoCMS.Features.Public.Events.ContentChangeListener.WithSensitivity(field, field.Sensitivity);
        renamedField.Name = newName;
        await RefuseWhileRolledUpAsync(definition, field, renamedField, ct);
        if (string.Equals(newName, field.Name, StringComparison.OrdinalIgnoreCase))
        {
            AddError($"'{newName}' differs from '{field.Name}' only in case, and fields are matched ignoring case.");
            ThrowIfAnyErrors();
        }

        // The type as it would be, through the same validator create runs, so a name that is not
        // PascalCase or that another field already has is refused for the same reason.
        var renamed = definition.Fields
            .Select(f => f == field ? new FieldDefinition { Name = newName, DisplayName = f.DisplayName, Type = "string" } : f)
            .ToList();
        // Only the errors the rename brings: a type created before some rule existed may break it
        // already, and that is no reason to refuse a rename.
        var (_, before) = validator.Validate(definition.Name, definition.DisplayName, definition.Fields, definition.Fields);
        var (_, after) = validator.Validate(definition.Name, definition.DisplayName, renamed, definition.Fields);
        foreach (var error in after.Except(before))
        {
            AddError(error);
        }

        ThrowIfAnyErrors();

        if (dryRun)
        {
            // The check StartAsync makes, without the job it starts.
            if (await FieldChanges.RunningAsync(session, definition.Name, ct) is { } running)
            {
                RefuseBusy(running);
            }

            await Send.OkAsync(new Response
            {
                Classification = "rename", DryRun = true,
                Changes = [new barakoCMS.Core.Validation.FieldDiff(field.Name, field.Name, newName)],
            }, ct);
            return;
        }

        var change = new FieldChange
        {
            ContentType = definition.Name,
            Field = field.Name,
            Kind = FieldChangeKind.Rename,
            NewName = newName,
            RequestedBy = ActorId(),
        };
        if (await FieldChanges.StartAsync(session, change, ct) is { } busy)
        {
            RefuseBusy(busy);
        }

        await AuditAsync(definition, field.Name, "rename", change, ct);
        await session.SaveChangesAsync(ct);
        await Send.ResponseAsync(new Response { Classification = "rename", Change = FieldChangeResponse.From(change) }, 202, ct);
    }

    /// <summary>
    /// Refuses a rename, a convert or a remove of a field that is not Public, or that holds a token.
    /// </summary>
    /// <remarks>
    /// Reads of an entry mask a field by the name the type declares. While a rename or a remove runs
    /// the value sits under a name the type no longer declares, where nothing masks it. After a
    /// remove it stays under that name in every history event written before it. A field has to be
    /// Public, so there is nothing to mask, before its values move. History masks the earlier names
    /// of a renamed field by the field's current level, but the refusal stays for the read while the
    /// job runs.
    /// </remarks>
    private void RefuseUnlessPublic(FieldDefinition field)
    {
        if (barakoCMS.Core.Validation.TokenFields.IsToken(field.Type))
        {
            AddError($"'{field.Name}' holds a token. A token field is not renamed, converted or removed by a field change.");
        }
        else if (field.Sensitivity != SensitivityLevel.Public)
        {
            AddError($"'{field.Name}' is {field.Sensitivity}. Its values would sit under a name the type does not declare, "
                + "where reads do not mask them, so only a Public field is renamed, converted or removed.");
        }

        ThrowIfAnyErrors();
    }

    /// <summary>
    /// Refuses a remove of a field its owner can hide. It is Public by level, so
    /// <see cref="RefuseUnlessPublic"/> lets it through, and the values the owner left unlisted are
    /// hidden only while the type declares the field.
    /// </summary>
    private void RefuseWhileOwnerHidden(FieldDefinition field)
    {
        if (barakoCMS.Core.Validation.PublicFields.IsOwnerHidden(field))
        {
            AddError($"'{field.Name}' is shown only while '{field.ShownWhenListedIn}' lists it. Removing it would serve the values "
                + "already stored in it unmasked, so clear its ShownWhenListedIn first.");
        }

        ThrowIfAnyErrors();
    }

    /// <summary>A convert or a remove: refused while the type's rules name the field, and when it drops values, unless allowed.</summary>
    private async Task ReshapeAsync(ContentTypeDefinition definition, FieldDefinition field, Request req, CancellationToken ct)
    {
        await RefuseWhileHeaderNamesAsync(definition, field, ct);
        if (barakoCMS.Core.Validation.FieldNames.NamedBy(definition, field.Name) is { Count: > 0 } named)
        {
            AddError($"'{field.Name}' is named by {string.Join(", ", named)}. Take it out of them first.");
            ThrowIfAnyErrors();
        }

        if (req.Remove)
        {
            await RefuseWhileBindingsNameAsync(definition, field, ct);
        }

        var change = new FieldChange
        {
            ContentType = definition.Name,
            Field = field.Name,
            Kind = req.Remove ? FieldChangeKind.Remove : FieldChangeKind.Convert,
            ToType = req.ToType?.Trim().ToLowerInvariant(),
            Options = req.Options,
            Mapping = req.Mapping,
            RequestedBy = ActorId(),
        };

        if (change.Kind == FieldChangeKind.Convert)
        {
            ConvertErrors(definition, field, change);
        }

        await RefuseWhileRolledUpAsync(definition, field, req.Remove ? null : Retyped(field, change), ct);

        change.ValuesLost = await ChangeFieldValues.LostAsync(session, definition, change, ct);
        var destructive = change.Kind == FieldChangeKind.Remove || change.ValuesLost > 0;
        if (destructive && !req.AllowDestructive)
        {
            var what = change.Kind == FieldChangeKind.Remove ? $"Removing '{field.Name}'" : $"Converting '{field.Name}' to {change.ToType}";
            AddError($"{what} drops the value {change.ValuesLost} {(change.ValuesLost == 1 ? "entry holds" : "entries hold")}. "
                + "Resend with allowDestructive set to true to go ahead.");
            ThrowIfAnyErrors();
        }

        var classification = destructive ? "destructive" : "convert";
        if (req.DryRun)
        {
            if (await FieldChanges.RunningAsync(session, definition.Name, ct) is { } running)
            {
                RefuseBusy(running);
            }

            await Send.OkAsync(new Response
            {
                Classification = classification, DryRun = true, ValuesLost = change.ValuesLost,
                Changes = [new barakoCMS.Core.Validation.FieldDiff(field.Name, field.Type, req.Remove ? null : change.ToType)],
            }, ct);
            return;
        }

        if (await FieldChanges.StartAsync(session, change, ct) is { } busy)
        {
            RefuseBusy(busy);
        }

        await AuditAsync(definition, field.Name, classification, change, ct);
        await session.SaveChangesAsync(ct);
        await Send.ResponseAsync(new Response { Classification = classification, Change = FieldChangeResponse.From(change) }, 202, ct);
    }

    private static FieldDefinition Retyped(FieldDefinition field, FieldChange change)
    {
        var copy = barakoCMS.Features.Public.Events.ContentChangeListener.WithSensitivity(field, field.Sensitivity);
        barakoCMS.Core.Validation.FieldConversion.Retype(copy, change);
        return copy;
    }

    /// <summary>Refuses, with 409, a change to a field that a rollup over this type reads or reaches its entries through.</summary>
    /// <param name="replacement">The field as it would be, or null when it is removed.</param>
    private async Task RefuseWhileRolledUpAsync(
        ContentTypeDefinition definition, FieldDefinition field, FieldDefinition? replacement, CancellationToken ct)
    {
        var fields = definition.Fields
            .Select(f => f == field ? replacement : f)
            .OfType<FieldDefinition>()
            .ToList();
        var proposed = new ContentTypeDefinition { Name = definition.Name, Fields = fields, Lines = definition.Lines };
        foreach (var error in await barakoCMS.Core.Validation.RollupFields.BreaksAsync(session, definition.Name, proposed, ct))
        {
            AddError(error);
        }

        ThrowIfAnyErrors(StatusCodes.Status409Conflict);
    }

    /// <summary>Refuses, with 409, removing or renaming a field a connector is granted.</summary>
    /// <remarks>
    /// Under the type's field-change lock, so a grant saved while this request runs is either found
    /// here or refused where it is saved. A grant left naming a field that is gone fails closed, but
    /// it is better to say so now than to leave a connector that no longer sends what it was set up to.
    /// </remarks>
    private async Task RefuseWhileGrantedAsync(ContentTypeDefinition definition, FieldDefinition field, CancellationToken ct)
    {
        await FieldChanges.LockTypeAsync(session, definition.Name, ct);
        if (await barakoCMS.Infrastructure.Connectors.ConnectorGrants.NamingAsync(session, definition.Name, field.Name, ct) is { Count: > 0 } connectors)
        {
            AddError(barakoCMS.Infrastructure.Connectors.ConnectorGrants.Refusal($"'{definition.Name}.{field.Name}'", connectors));
            ThrowIfAnyErrors(StatusCodes.Status409Conflict);
        }
    }

    /// <summary>Refuses, with 409, removing a field a block binding sorts or filters on.</summary>
    /// <remarks>
    /// Under the type's field-change lock, which the binding route takes too, so a binding saved
    /// while this request runs is either found here or refused there.
    /// </remarks>
    private async Task RefuseWhileBindingsNameAsync(ContentTypeDefinition definition, FieldDefinition field, CancellationToken ct)
    {
        await FieldChanges.LockTypeAsync(session, definition.Name, ct);
        if (await barakoCMS.Features.Blocks.Bindings.BindingFields.NamingAsync(session, definition.Name, field.Name, ct) is { Count: > 0 } bindings)
        {
            AddError(barakoCMS.Features.Blocks.Bindings.BindingFields.Refusal(field.Name, bindings));
            ThrowIfAnyErrors(StatusCodes.Status409Conflict);
        }
    }

    /// <summary>Refuses a convert the field or its target cannot take, through the validator create runs.</summary>
    private void ConvertErrors(ContentTypeDefinition definition, FieldDefinition field, FieldChange change)
    {
        if (!barakoCMS.Core.Validation.FieldConversion.Targets.Contains(change.ToType!))
        {
            AddError($"A field converts to one of {string.Join(", ", barakoCMS.Core.Validation.FieldConversion.Targets)}.");
        }
        else if (field.Rollup is not null)
        {
            AddError($"'{field.Name}' is a rollup the server sets, so it does not convert. Remove it and add it again as the type you want.");
        }
        else if (!barakoCMS.Core.Validation.FieldConversion.Sources.Contains(field.Type.ToLowerInvariant()) || field.Multiple)
        {
            AddError($"'{field.Name}' is a {field.Type}{(field.Multiple ? " holding a list" : string.Empty)}, which does not convert. "
                + "A field holding one plain value does.");
        }
        else
        {
            var target = new FieldDefinition { Name = field.Name, DisplayName = field.DisplayName, Sensitivity = field.Sensitivity, Computed = field.Computed };
            barakoCMS.Core.Validation.FieldConversion.Retype(target, change);
            var fields = definition.Fields.Select(f => f == field ? target : f).ToList();
            var (valid, errors) = validator.Validate(definition.Name, definition.DisplayName, fields, definition.Fields);
            foreach (var error in valid ? [] : errors.Where(e => e.Contains($"'{field.Name}'", StringComparison.OrdinalIgnoreCase)))
            {
                AddError(error);
            }
        }

        ThrowIfAnyErrors();
    }

    private void RefuseBusy(FieldChange running)
    {
        AddError(FieldChanges.Busy(running));
        ThrowIfAnyErrors(StatusCodes.Status409Conflict);
    }

    private Guid ActorId() => ActingCaller.IdOf(User) ?? Guid.Empty;

    private Task AuditAsync(ContentTypeDefinition definition, string field, string classification, FieldChange? change, CancellationToken ct)
    {
        var metadata = new Dictionary<string, object> { ["field"] = field, ["classification"] = classification };
        if (change is not null)
        {
            metadata["change"] = change.Id.ToString();
            metadata["entries"] = change.Total;
            if (change.NewName is not null)
            {
                metadata["newName"] = change.NewName;
            }

            if (change.ToType is not null)
            {
                metadata["toType"] = change.ToType;
            }

            if (change.Kind is FieldChangeKind.Remove or FieldChangeKind.Convert)
            {
                metadata["valuesLost"] = change.ValuesLost;
            }
        }

        var actor = ActorId();
        return AuditLog.RecordAsync(session, tenant.Slug, "contenttype.field_changed", actor == Guid.Empty ? null : actor,
            User.FindFirst("Username")?.Value, targetType: nameof(ContentTypeDefinition), targetId: definition.Name,
            metadata: metadata, ct: ct);
    }
}
