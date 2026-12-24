using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Features.Ledger;
using PhSchool.Module.Guards;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Roles;

namespace PhSchool.Module;

/// <summary>Philippine private school records. One tenant is one school.</summary>
public sealed class PhSchoolModule : IBarakoModule
{
    public string Name => "PhSchool";

    public int ContractVersion => ModuleContract.Version;

    public int HttpContractVersion => 1;

    public string? Description => "Enrolment, class records and accounts for Philippine private schools.";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IContentLifecycleHook, SchoolEntryHook>();
        services.AddScoped<IContentLifecycleHook, LearnerNumberHook>();
        services.AddScoped<IContentLifecycleHook, EnrolmentHook>();
        services.AddScoped<IContentLifecycleHook, ClassRecordItemHook>();
        services.AddScoped<IContentLifecycleHook, ScoreHook>();
        services.AddScoped<IContentLifecycleHook, AttendanceHook>();
        services.AddScoped<IContentLifecycleHook, LedgerEntryHook>();

        services.AddScoped<IContentLifecycleHook>(_ => new FixedFieldsHook(SchoolTypes.SchoolYear, "StartYear"));
        services.AddScoped<IContentLifecycleHook>(_ => new FixedFieldsHook(SchoolTypes.Section, "SchoolYear", "GradeLevel"));
        services.AddScoped<IContentLifecycleHook>(_ => new FixedFieldsHook(SchoolTypes.Class, "Section", "Subject"));

        services.AddScoped<EnrolmentChecks>();
        services.AddScoped<LedgerPosting>();
        services.AddScoped<SchoolEntries>();
        services.AddScoped<SchoolCaller>();
        services.AddScoped<LedgerPoster>();
        services.TryAddSingleton(TimeProvider.System);

        services.ConfigureMarten(options => options.Listeners.Add(new SchoolRecordGuard()));
    }

    public void ConfigureApp(IApplicationBuilder app) => SchoolRecordRefusals.Use(app);

    public async Task SeedAsync(IModuleSeedContext context, CancellationToken ct)
    {
        // Seeds the default tenant only. Every other school gets its types from POST /api/schools/setup.
        foreach (var type in SchoolTypeDefinitions.All())
        {
            await context.EnsureContentTypeAsync(type, ct);
        }

        // The session the host commits after this returns.
        await SchoolRoleSeeder.SeedAsync(context.Services.GetRequiredService<IDocumentSession>(), ct);

        await CapabilityDefaults.For(SchoolCapabilities.SetUp).GrantedTo(SystemRoles.Admin).GrantAsync(context, ct);
    }
}
