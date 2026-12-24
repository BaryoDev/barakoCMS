using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using PhSchool.Module.Forms;

namespace PhSchool.Module.Features.Forms.Available;

/// <summary>GET /api/schools/forms. The official blanks this version can fill, and the layouts of our own.</summary>
internal sealed class Endpoint : EndpointWithoutRequest<Response>
{
    public override void Configure()
    {
        Get("/api/schools/forms");
        Definition.RequireCapability(SchoolCapabilities.FillOfficialForms);
    }

    public override async Task HandleAsync(CancellationToken ct) =>
        await Send.OkAsync(new Response([.. OfficialForms.All.Select(AvailableForm.From)]), ct);
}
