using System.Text.Json;
using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Config.Packages.Install;

internal sealed class Request
{
    /// <summary>A solution package: a configuration document with a <c>package</c> header.</summary>
    public JsonElement Document { get; set; }

    /// <summary>The <c>hash</c> a plan of this file returned, so only the file that was reviewed is installed.</summary>
    public string? ExpectHash { get; set; }

    /// <summary>
    /// Asks for an upgrade when the tenant runs another version of this package. Without it, another
    /// version is refused as it always was.
    /// </summary>
    public UpgradeOptions? Upgrade { get; set; }

    /// <summary>
    /// Run the tenant's test cases, with this file laid over its configuration, before anything is written, and refuse the
    /// install when one fails or does not run. A file may carry a <c>tests</c> section. Left out,
    /// <c>Config:Tests:RequireOnApply</c> decides, and it is off unless an operator turns it on. Sent, it wins either way.
    /// </summary>
    public bool? RequireTests { get; set; }
}

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.Document.ValueKind).Equal(JsonValueKind.Object)
            .WithName("document")
            .WithMessage("document must be a solution package, a JSON object.");

        RuleFor(r => r.ExpectHash).Cascade(CascadeMode.Stop).NotEmpty()
            .WithMessage("expectHash is required: the hash that POST /api/config/packages/plan returned for this file.")
            .Must(IsHash)
            .WithMessage("expectHash is the 64 hexadecimal characters of the hash a plan returned.");

        When(r => r.Upgrade is not null, () =>
        {
            RuleFor(r => r.Upgrade!.ExpectPlan).Cascade(CascadeMode.Stop).NotEmpty()
                .WithName("upgrade.expectPlan")
                .WithMessage("upgrade.expectPlan is required: the token that POST /api/config/packages/plan returned for this file and these resolutions.")
                .Must(IsHash)
                .WithMessage("upgrade.expectPlan is the 64 hexadecimal characters of the token a plan returned.");
            RuleFor(r => r.Upgrade!.Resolutions).Must(d => ResolutionRules.Problem(d) is null)
                .WithName("upgrade.resolutions")
                .WithMessage((_, d) => ResolutionRules.Problem(d)!);
            RuleFor(r => r.Upgrade!.From.ValueKind).Must(kind => kind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object)
                .WithName("upgrade.from")
                .WithMessage("upgrade.from must be a solution package, a JSON object, or left out.");
        });
    }

    private static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F'));
}
