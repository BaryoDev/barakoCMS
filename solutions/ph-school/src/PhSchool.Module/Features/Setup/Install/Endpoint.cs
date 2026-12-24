using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using barakoCMS.Modules;
using FastEndpoints;
using Marten;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Features.Setup.Install;

/// <summary>
/// POST /api/schools/setup. Creates the school content types in the caller's tenant. A module's seed
/// reaches the default tenant only, so each new school runs this once. Running it again changes nothing.
/// </summary>
internal sealed class Endpoint(IDocumentSession session, IContentSourcingPolicy sourcing, TenantContext tenant)
    : EndpointWithoutRequest<Response>
{
    public override void Configure()
    {
        Post("/api/schools/setup");
        Definition.RequireCapability(SchoolCapabilities.SetUp);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var wanted = SchoolTypeDefinitions.All();
        var names = wanted.Select(t => t.Name).ToArray();
        var stored = await session.Query<ContentTypeDefinition>().Where(t => t.Name.ToLower().IsOneOf(names)).ToListAsync(ct);

        foreach (var type in wanted)
        {
            await RefuseClashAsync(type, stored.FirstOrDefault(s => string.Equals(s.Name, type.Name, StringComparison.OrdinalIgnoreCase)), ct);
        }

        ThrowIfAnyErrors(409);

        var created = wanted.Where(t => stored.All(s => s.Name != t.Name)).ToList();
        foreach (var type in created)
        {
            session.Store(type);
            await sourcing.DecideAsync(type.Name, eventSourced: false, ct);
        }

        if (created.Count > 0)
        {
            User.TryGetUserId(out var userId);
            await AuditLog.RecordAsync(session, tenant.Slug, "school.set_up", userId, User.FindFirst("Username")?.Value,
                metadata: new Dictionary<string, object> { ["created"] = string.Join(", ", created.Select(t => t.Name)) }, ct: ct);
            await session.SaveChangesAsync(ct);
        }

        await Send.OkAsync(new Response([.. created.Select(t => t.Name)], [.. stored.Select(t => t.Name)]), ct);
    }

    /// <summary>A type of the same name that is not ours would take school entries under other rules.</summary>
    private async Task RefuseClashAsync(ContentTypeDefinition type, ContentTypeDefinition? stored, CancellationToken ct)
    {
        if (await sourcing.IsEventSourcedAsync(type.Name, ct))
        {
            AddError($"'{type.Name}' was created here before as an event sourced type, which cannot hold school records.");
        }

        if (stored is not null && (stored.Name != type.Name || !type.Fields.All(f => stored.Fields.Any(s => Same(s, f)))))
        {
            AddError($"This tenant already has another content type named '{type.Name}'.");
        }
    }

    private static bool Same(FieldDefinition stored, FieldDefinition wanted) =>
        stored.Name == wanted.Name && string.Equals(stored.Type, wanted.Type, StringComparison.OrdinalIgnoreCase);
}
