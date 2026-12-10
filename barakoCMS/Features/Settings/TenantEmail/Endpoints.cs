using barakoCMS.Features.Settings.Email;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using Marten;

namespace barakoCMS.Features.Settings.TenantEmail;

/// <summary>
/// A tenant's mail override. There is no field that could hold the API key.
/// </summary>
internal sealed class TenantEmailSettingsResponse
{
    public string Tenant { get; set; } = string.Empty;
    public bool ApiKeySet { get; set; }
    public string FromAddress { get; set; } = string.Empty;
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

internal static class TenantEmailSettingsMap
{
    internal static TenantEmailSettingsResponse ToResponse(string tenant, EmailSettings? row) => new()
    {
        Tenant = tenant,
        ApiKeySet = !string.IsNullOrEmpty(row?.ProtectedApiKey),
        FromAddress = row?.FromAddress ?? string.Empty,
        UpdatedAt = row?.UpdatedAt,
        UpdatedBy = row?.UpdatedBy,
    };

    internal const string DefaultTenantMessage =
        "The default tenant has no override. Its mail settings are the host default, at /api/settings/email.";

    /// <summary>The override of the named tenant, as the routes that read it answer.</summary>
    /// <remarks>
    /// The row is one document per tenant under an id derived from the slug, in a table the whole
    /// deployment shares, so the slug is the only thing that says whose it is. Both the route of the
    /// caller's own tenant and the one a platform admin uses for another tenant read through here.
    /// </remarks>
    internal static async Task<TenantEmailSettingsResponse> ReadAsync(IQuerySession session, string slug, CancellationToken ct) =>
        ToResponse(slug, await session.LoadAsync<EmailSettings>(EmailSettings.IdForTenant(slug), ct));

    /// <summary>
    /// Applies a write to the named tenant's override and records what changed in that tenant's
    /// audit log, then answers with the stored override.
    /// </summary>
    internal static async Task<TenantEmailSettingsResponse> WriteAsync(
        IDocumentSession session, ISecretProtector protector, string slug,
        string? apiKey, string? fromAddress, System.Security.Claims.ClaimsPrincipal user, CancellationToken ct)
    {
        // The row is read and written back whole, so the read and the write share one transaction under
        // a lock on the row, and two saves of different fields cannot overwrite each other.
        var id = EmailSettings.IdForTenant(slug);
        await EmailSettingsLock.TakeAsync(session, id, ct);

        var row = await session.LoadAsync<EmailSettings>(id, ct)
            ?? new EmailSettings { Id = id, TenantSlug = slug };
        await EmailSettingsLock.AfterReadAsync(id, ct);

        var changed = new List<string>();

        if (apiKey is not null)
        {
            var trimmed = apiKey.Trim();
            row.ProtectedApiKey = trimmed.Length == 0 ? string.Empty : protector.Protect(trimmed);
            changed.Add(trimmed.Length == 0 ? "apiKey.cleared" : "apiKey.set");
        }

        if (fromAddress is not null)
        {
            var trimmed = fromAddress.Trim();
            if (!string.Equals(row.FromAddress, trimmed, StringComparison.Ordinal))
            {
                row.FromAddress = trimmed;
                changed.Add("fromAddress");
            }
        }

        if (changed.Count > 0)
        {
            row.UpdatedAt = DateTime.UtcNow;
            row.UpdatedBy = user.FindFirst("Username")?.Value ?? user.Identity?.Name;
            session.Store(row);

            Guid? actorId = Guid.TryParse(user.FindFirst("UserId")?.Value, out var uid) ? uid : null;
            await AuditLog.RecordAsync(session, slug, "settings.email.tenant.changed",
                actorId, row.UpdatedBy,
                targetType: nameof(EmailSettings), targetId: id.ToString(),
                metadata: new() { ["fields"] = string.Join(", ", changed) },
                ct: ct);

            await session.SaveChangesAsync(ct);
        }

        return ToResponse(slug, row);
    }
}

internal sealed class GetTenantEmailSettingsEndpoint(IQuerySession session, TenantContext tenant)
    : EndpointWithoutRequest<TenantEmailSettingsResponse>
{
    public override void Configure()
    {
        Get("/api/tenant-settings/email");
        Definition.RequireCapability(SystemCapabilities.ManageSettings, "SuperAdmin", "Admin");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (tenant.IsDefault)
        {
            ThrowError(TenantEmailSettingsMap.DefaultTenantMessage, 400);
        }

        await Send.ResponseAsync(await TenantEmailSettingsMap.ReadAsync(session, tenant.Slug, ct), cancellation: ct);
    }
}

internal sealed class UpdateTenantEmailSettingsRequest
{
    /// <summary>Null leaves the stored key alone; empty clears it, so the host default applies again.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Null leaves it alone; empty clears it, so the host default applies again.</summary>
    public string? FromAddress { get; set; }
}

internal sealed class UpdateTenantEmailSettingsValidator : Validator<UpdateTenantEmailSettingsRequest>
{
    public UpdateTenantEmailSettingsValidator() =>
        TenantEmailRules.Apply(this, x => x.FromAddress, x => x.ApiKey);
}

/// <summary>The rules a write to a tenant's mail override is held to, for each request that carries one.</summary>
internal static class TenantEmailRules
{
    public static void Apply<T>(
        AbstractValidator<T> validator,
        System.Linq.Expressions.Expression<Func<T, string?>> fromAddress,
        System.Linq.Expressions.Expression<Func<T, string?>> apiKey)
    {
        var read = fromAddress.Compile();
        validator.RuleFor(fromAddress)
            .MaximumLength(320)
            .Must(BeAMailbox)
            .When(x => !string.IsNullOrWhiteSpace(read(x)))
            .WithMessage("FromAddress must be a single valid email address, optionally with a display name.");
        validator.RuleFor(apiKey).MaximumLength(2048);
    }

    private static bool BeAMailbox(string? value) =>
        value is not null
        && value.AsSpan().IndexOfAny(['\r', '\n', ',', ';']) < 0
        && System.Net.Mail.MailAddress.TryCreate(value.Trim(), out _);
}

internal sealed class UpdateTenantEmailSettingsEndpoint(
    IDocumentSession session,
    ISecretProtector protector,
    TenantContext tenant) : Endpoint<UpdateTenantEmailSettingsRequest, TenantEmailSettingsResponse>
{
    public override void Configure()
    {
        Put("/api/tenant-settings/email");
        Definition.RequireCapability(SystemCapabilities.ManageSettings, "SuperAdmin", "Admin");
    }

    public override async Task HandleAsync(UpdateTenantEmailSettingsRequest req, CancellationToken ct)
    {
        if (tenant.IsDefault)
        {
            ThrowError(TenantEmailSettingsMap.DefaultTenantMessage, 400);
        }

        await Send.ResponseAsync(
            await TenantEmailSettingsMap.WriteAsync(session, protector, tenant.Slug, req.ApiKey, req.FromAddress, User, ct), cancellation: ct);
    }
}
