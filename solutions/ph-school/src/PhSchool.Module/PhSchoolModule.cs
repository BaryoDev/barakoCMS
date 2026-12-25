using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Features.Forms;
using PhSchool.Module.Features.Assessment.GradeLevel;
using PhSchool.Module.Features.Classes;
using PhSchool.Module.Features.Enrolments.List;
using PhSchool.Module.Features.Learners;
using PhSchool.Module.Features.Learners.ReleaseCheck;
using PhSchool.Module.Features.Ledger;
using PhSchool.Module.Forms;
using PhSchool.Module.Grading;
using PhSchool.Module.Guards;
using PhSchool.Module.Hooks;
using PhSchool.Module.Install;
using PhSchool.Module.Loading;
using PhSchool.Module.Roles;
using PhSchool.Module.Vouchers;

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
        services.AddScoped<IContentLifecycleHook, LearnerDocumentHook>();
        services.AddScoped<IContentLifecycleHook, ClassRecordItemHook>();
        services.AddScoped<IContentLifecycleHook, ScoreHook>();
        services.AddScoped<IContentLifecycleHook, AttendanceHook>();
        services.AddScoped<IContentLifecycleHook, HealthRecordHook>();
        services.AddScoped<IContentLifecycleHook, LedgerEntryHook>();

        services.AddScoped<IContentLifecycleHook, SchoolYearHook>();
        services.AddScoped<IContentLifecycleHook>(_ => new FixedFieldsHook(SchoolTypes.Section, "SchoolYear", "GradeLevel"));

        services.AddScoped<IContentLifecycleHook, ClassHook>();
        services.AddScoped<IContentLifecycleHook, SubjectHook>();
        services.AddScoped<IContentLifecycleHook, SchoolTermHook>();
        services.AddScoped<IContentLifecycleHook, GradingPolicyHook>();
        services.AddScoped<IContentLifecycleHook, ApprovedWeightsHook>();
        services.AddScoped<IContentLifecycleHook, ScoreExcuseHook>();
        services.AddScoped<IContentLifecycleHook, LearningRatingHook>();
        services.AddScoped<IContentLifecycleHook, YearEndRatingHook>();
        services.AddScoped<IContentLifecycleHook, OutsideGradeHook>();
        services.AddScoped<IContentLifecycleHook, TermLockHook>();
        services.AddScoped<IContentLifecycleHook, TermReopeningHook>();
        services.AddScoped<IContentLifecycleHook, MovedTermDecisionHook>();
        services.AddScoped<IContentLifecycleHook, HeadDecisionHook>();
        services.AddScoped<IContentLifecycleHook, RemedialMarkHook>();
        services.AddScoped<IContentLifecycleHook>(_ => new FixedFieldsHook(SchoolTypes.AwardClearance, "Enrolment"));
        services.AddScoped<IContentLifecycleHook, ReportCardIssueHook>();

        services.AddScoped<IContentLifecycleHook>(_ => new FixedFieldsHook(SchoolTypes.SubsidyGrant, "Enrolment", "Program"));
        services.AddScoped<IContentLifecycleHook, BillingStatementHook>();
        services.AddScoped<IContentLifecycleHook>(_ => new FixedFieldsHook(SchoolTypes.Instalment, "Enrolment", "Number"));
        services.AddScoped<IContentLifecycleHook>(_ => new FixedFieldsHook(SchoolTypes.BillingSummaryLine, "Statement"));
        services.AddScoped<IContentLifecycleHook>(_ => new FixedFieldsHook(SchoolTypes.TransferRecord, "Learner"));
        services.AddScoped<IContentLifecycleHook>(_ => new FixedFieldsHook(SchoolTypes.TuitionIncrease, "SchoolYear"));
        services.AddScoped<IContentLifecycleHook>(_ => new FixedFieldsHook(SchoolTypes.TuitionIncreaseUse, "Increase"));
        services.AddScoped<IContentLifecycleHook, ProgrammeTermHook>();
        services.AddScoped<IContentLifecycleHook, BillingLineHook>();

        services.AddScoped<BatchLocks>();
        services.AddScoped<OldLocks>();
        services.AddScoped<SchoolInstaller>();
        services.AddScoped<SchoolUpdater>();
        services.AddScoped<VoucherLoader>();
        services.AddScoped<FormFilling>();
        services.AddScoped<FormLoader>();
        services.AddScoped<GradeLevelAssessment>();
        services.AddScoped<EnrolmentChecks>();
        services.AddScoped<LedgerPosting>();
        services.AddScoped<SchoolEntries>();
        services.AddScoped<SchoolCaller>();
        services.AddScoped<LedgerPoster>();
        services.AddScoped<ReleaseAdvice>();
        services.AddScoped<SchoolWriter>();
        services.AddScoped<ManyEntries>();
        services.AddScoped<GradeAccess>();
        services.AddScoped<SectionRoster>();
        services.AddScoped<EnrolmentList>();
        services.AddScoped<LearnerNames>();
        services.AddScoped<RecordLabels>();
        services.AddScoped<GradeSheets>();
        services.AddScoped<TermSteps>();
        services.AddScoped<CardMaker>();
        services.AddScoped<CardIssuing>();
        services.AddScoped<LisList>();
        services.AddScoped<LearnerSight>();
        services.AddScoped<FormStays>();
        services.AddScoped<WholeSchoolForms>();
        services.AddSingleton(new FormCatalog(OfficialForms.All));
        services.TryAddSingleton(TimeProvider.System);

        services.ConfigureMarten(options =>
        {
            options.Listeners.Add(new SchoolRecordGuard());
            EntryIndexes.LeaveAlone(options);
        });
    }

    public void ConfigureSchema(IModuleSchema schema)
    {
        schema.For<LockedTerm>().MultiTenanted().DocumentAlias("phschool_locked_terms");
        schema.TenantExport<LockedTerm>(TenantExportMode.Include);
        schema.For<OfferedFields>().SingleTenanted().DocumentAlias("phschool_offered_fields");
        schema.NotTenantOwned<OfferedFields>("The school roles are one set for the whole installation, and so is what they were given to read.");
    }

    public void ConfigureApp(IApplicationBuilder app)
    {
        NoStore.Use(app);
        NoFile.Use(app);
        SchoolRecordRefusals.Use(app);
        BatchLocks.Use(app);
    }

    public async Task SeedAsync(IModuleSeedContext context, CancellationToken ct)
    {
        var logger = context.Services.GetRequiredService<ILogger<PhSchoolModule>>();
        await EntryIndexes.CreateMissingAsync(context.Services.GetRequiredService<IDocumentStore>(), logger, ct);

        // Seeds the default tenant. Every other school gets its types from POST /api/schools/setup, and what a later
        // version adds from the updater.
        var report = await context.Services.GetRequiredService<SchoolInstaller>().StageAsync(ct);
        foreach (var refused in report.Refused)
        {
            logger.LogWarning("School types were not installed in the default tenant: {Reason}", refused);
        }

        // The session the host commits after this returns.
        await SchoolRoleSeeder.SeedAsync(context.Services.GetRequiredService<IDocumentSession>(), ct);

        await CapabilityDefaults.For(SchoolCapabilities.SetUp).GrantedTo(SystemRoles.Admin).GrantAsync(context, ct);
        await context.Services.GetRequiredService<SchoolUpdater>().UpdateAllAsync(ct);
    }
}
