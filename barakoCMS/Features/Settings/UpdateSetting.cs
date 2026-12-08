using FastEndpoints;
using Marten;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;

namespace barakoCMS.Features.Settings;

internal class UpdateSettingRequest
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

internal class UpdateSettingResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
}

internal class UpdateSettingEndpoint(
    IDocumentSession session, IConfiguration configuration, IEnumerable<IBarakoModule> modules)
    : Endpoint<UpdateSettingRequest, UpdateSettingResponse>
{
    public override void Configure()
    {
        Post("/api/settings");
        Definition.RequireCapability(SystemCapabilities.ManageSettings, "SuperAdmin", "Admin");
    }

    public override async Task HandleAsync(UpdateSettingRequest req, CancellationToken ct)
    {
        // SystemSetting is one table for the whole deployment, so a tenant's administrator holding
        // manage_settings through a membership must not write it.
        if (!await PlatformScope.HoldsGloballyAsync(
                session, User, configuration, SystemCapabilities.ManageSettings, ["SuperAdmin", "Admin"], ct))
        {
            ThrowError(PlatformScope.DeploymentWideMessage, 403);
        }

        // Nothing makes a key unique, so the read and the insert share one transaction under a lock
        // on the key, and two first saves of one key cannot both find nothing.
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, $"barakocms:setting:{req.Key}");

        var setting = await session.Query<SystemSetting>()
            .FirstOrDefaultAsync(s => s.Key == req.Key, ct);

        RefuseUnloadedModuleSetting(req, setting);

        // Everything stored here is written in plaintext and handed back in full by GET
        // /api/settings. That is fine for a feature flag and wrong for a credential, and the screen
        // invites it: a box labelled Value next to a key called Email:ApiKey is going to get an API
        // key typed into it. Refusing names the endpoint that encrypts, rather than leaving the
        // operator to discover the difference from a database dump.
        //
        // The one save let through is an empty value for a row that already exists. No route deletes
        // a setting, so without it a value stored before its key was refused could never be removed
        // through the API.
        var clearsStoredValue = setting is not null && req.Value == string.Empty;

        if (CredentialNames.IsCredential(req.Key) && !clearsStoredValue)
        {
            ThrowError(
                $"'{req.Key}' looks like a credential, and settings stored here are kept in plaintext and "
              + "returned by GET /api/settings. Email credentials go to PUT /api/settings/email, which "
              + "encrypts them and never hands them back. A value stored earlier under this key can be "
              + "cleared by saving it with an empty value.", 400);
            return;
        }

        if (setting == null)
        {
            setting = new SystemSetting
            {
                Id = Guid.NewGuid(),
                Key = req.Key,
                Value = req.Value,
                Category = DetermineCategory(req.Key),
                Description = GetDescription(req.Key),
                UpdatedAt = DateTime.UtcNow
            };
            session.Store(setting);
        }
        else
        {
            setting.Value = req.Value;
            setting.UpdatedAt = DateTime.UtcNow;
            session.Update(setting);
        }

        await session.SaveChangesAsync(ct);

        await Send.ResponseAsync(new UpdateSettingResponse
        {
            Success = true,
            Message = "Setting updated successfully"
        }, cancellation: ct);
    }

    // A setting of a module that is not loaded changes nothing, and saving it would read as if it
    // had. Refused before anything is stored, naming the package that makes it work. Clearing a
    // value, or saving false, still goes through for a row that already exists: one stored while the
    // module was loaded has no other way out once it is gone. A new row would only be junk.
    private void RefuseUnloadedModuleSetting(UpdateSettingRequest req, SystemSetting? existing)
    {
        var turnsOffStoredRow = existing is not null && KubernetesModuleCheck.TurnsOff(req.Value);
        if (KubernetesModuleCheck.IsModuleSetting(req.Key)
            && !turnsOffStoredRow
            && !KubernetesModuleCheck.IsLoaded(modules))
        {
            ThrowError(KubernetesModuleCheck.RefusalFor(req.Key), 400);
        }
    }

    private static SettingCategory DetermineCategory(string key)
    {
        if (key.StartsWith("Kubernetes")) return SettingCategory.Monitoring;
        if (key.StartsWith("HealthChecks")) return SettingCategory.Monitoring;
        if (key.StartsWith("Serilog")) return SettingCategory.Logging;
        return SettingCategory.Features;
    }

    private static string GetDescription(string key)
    {
        return key switch
        {
            "Kubernetes__Enabled" => "Enable Kubernetes cluster monitoring",
            "HealthChecksUI__Enabled" => "Enable HealthChecks UI dashboard",
            "Serilog__WriteToFile" => "Enable file-based logging",
            _ => $"Configuration for {key}"
        };
    }
}
