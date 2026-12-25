using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Services;
using FastEndpoints;
using Microsoft.Extensions.DependencyInjection;
using PhSchool.Module.Features.Learners;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Assessment.GradeLevel;

/// <summary>
/// POST /api/schools/assessments. Charges the fee schedule to every learner of a grade level, puts active
/// grants on their accounts, and sets the due dates. All of it is stored or none of it, and running it
/// again does only what is missing. A learner who left and came back in the same year is passed over and named.
/// </summary>
internal sealed class Endpoint(IContentBatchRunner batches, LearnerNames names) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/schools/assessments");
        Definition.RequireCapability(SchoolCapabilities.AssessGradeLevel);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        try
        {
            var outcome = await batches.RunAsync(
                async (services, token) =>
                {
                    var done = await services.GetRequiredService<GradeLevelAssessment>().RunAsync(HttpContext, req, token);
                    return new ContentBatchOutcome<AssessmentOutcome>(done, done.Problems.Count == 0 && !req.DryRun);
                },
                ct);
            (await names.InWordsAsync(User, outcome.Problems, ct)).ToList().ForEach(p => AddError(p));
            ThrowIfAnyErrors(outcome.Forbidden ? 403 : 409);
            var called = await names.OfAsync(User, outcome.Assessed.Select(a => a.LearnerId), ct);
            var assessed = outcome.Assessed.Select(a => a with { DisplayName = called.GetValueOrDefault(a.LearnerId) }).OrderBy(a => a.DisplayName, FilipinoNameOrder.Instance);
            await Send.OkAsync(new Response(!req.DryRun, [.. assessed], outcome.AlreadyDone, outcome.LeftOut, outcome.NotDone, outcome.ChargedForAnotherGrade), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }
}
