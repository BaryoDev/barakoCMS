using barakoCMS.Core.Interfaces;

namespace PhSchool.Module.Features.Enrolments;

internal static class StepRefusal
{
    public static int StatusOf(ContentTransitionOutcome outcome) => outcome switch
    {
        ContentTransitionOutcome.Forbidden => 403,
        ContentTransitionOutcome.Conflict => 409,
        ContentTransitionOutcome.RuleFailed => 422,
        _ => 400,
    };
}
