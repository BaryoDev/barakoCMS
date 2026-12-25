using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Install;

/// <summary>Gives every school that was set up before the types and fields of this version, when the program starts.</summary>
/// <remarks>A tenant that was never set up as a school is left as it is.</remarks>
internal sealed class SchoolUpdater(IServiceProvider services, IDocumentStore store, ILogger<SchoolUpdater> logger)
{
    public async Task UpdateAllAsync(CancellationToken ct)
    {
        await using var registry = store.QuerySession();
        var schools = (await registry.Query<Tenant>().ToListAsync(ct)).Where(t => t.Erasure is null && t.Status != TenantStatus.Erased && t.Slug != Tenant.DefaultSlug);
        foreach (var school in schools)
        {
            try
            {
                await UpdateAsync(school.Slug, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // One school that cannot be brought up to date does not keep the others from starting.
                logger.LogError(e, "School {School} was not brought up to date. Send POST /api/schools/setup there to see why.", school.Slug);
            }
        }
    }

    private async Task UpdateAsync(string slug, CancellationToken ct)
    {
        using var scope = services.CreateScopeForTenant(slug);
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        if (!await session.Query<ContentTypeDefinition>().AnyAsync(t => t.Name == SchoolTypes.Enrolment, ct))
        {
            return;
        }

        var report = await scope.ServiceProvider.GetRequiredService<SchoolInstaller>().StageAsync(ct);
        if (report.Refused.Count > 0)
        {
            logger.LogError("School {School} was not brought up to date: {Reasons}", slug, string.Join(" ", report.Refused));
            return;
        }

        if (report.HasChanges)
        {
            await session.SaveChangesAsync(ct);
            logger.LogInformation("School {School} was brought up to date: {Added}", slug, string.Join(", ", report.Created.Concat(report.FieldsAdded).Concat(report.RulesTakenOver)));
        }

        Say(logger, slug, report.Grades);
    }

    public static void Say(ILogger logger, string slug, KeptAtUpdate grades)
    {
        if (grades.Kept.Count > 0)
        {
            logger.LogWarning(
                "School {School} had terms that were locked before grades were kept. Their grades are kept from now on as the records give them today: {Terms}",
                slug, string.Join("; ", grades.Kept));
        }

        if (grades.NotKept.Count > 0)
        {
            logger.LogError("School {School} has locked terms whose grades could not be kept, so they still change with their records: {Reasons}", slug, string.Join("; ", grades.NotKept));
        }
    }
}
