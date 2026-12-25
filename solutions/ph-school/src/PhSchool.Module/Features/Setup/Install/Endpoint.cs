using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Modules;
using FastEndpoints;
using Marten;
using PhSchool.Module.Install;

namespace PhSchool.Module.Features.Setup.Install;

/// <summary>
/// POST /api/schools/setup. Adds the school content types and fields the caller's tenant does not have. A
/// module's seed reaches the default tenant only, so each new school runs this once, and again after an
/// upgrade. Running it when nothing is missing changes nothing.
/// </summary>
internal sealed class Endpoint(IDocumentSession session, SchoolInstaller installer, TenantContext tenant) : EndpointWithoutRequest<Response>
{
    public override void Configure()
    {
        Post("/api/schools/setup");
        Definition.RequireCapability(SchoolCapabilities.SetUp);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var report = await installer.StageAsync(ct);
        report.Refused.ToList().ForEach(r => AddError(r));
        ThrowIfAnyErrors(409);

        if (report.HasChanges)
        {
            User.TryGetUserId(out var userId);
            await AuditLog.RecordAsync(session, tenant.Slug, "school.set_up", userId, User.FindFirst("Username")?.Value,
                metadata: new Dictionary<string, object>
                {
                    ["created"] = string.Join(", ", report.Created),
                    ["fieldsAdded"] = string.Join(", ", report.FieldsAdded),
                    ["rulesTakenOver"] = string.Join(", ", report.RulesTakenOver),
                    ["gradesKept"] = string.Join("; ", report.Grades.Kept),
                }, ct: ct);
            await session.SaveChangesAsync(ct);
        }

        SchoolUpdater.Say(Logger, tenant.Slug, report.Grades);
        await Send.OkAsync(new Response(report.Created, report.FieldsAdded, report.AlreadyThere, report.LeftAsIs, report.RulesTakenOver, report.Grades.Kept), ct);
    }
}
