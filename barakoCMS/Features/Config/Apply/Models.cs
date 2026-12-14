using System.Text.Json;
using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Config.Apply;

internal sealed class Request
{
    /// <summary>A configuration document, as <c>GET /api/config/export</c> returns one.</summary>
    public JsonElement Document { get; set; }

    /// <summary>
    /// Allow the changes the plan marks destructive. Left out, an apply holding one is refused with
    /// 409 and nothing is written.
    /// </summary>
    public bool AllowDestructive { get; set; }

    /// <summary>
    /// Run the tenant's test cases first and refuse the apply, with nothing written, when one fails or does not run. Left
    /// out, <c>Config:Tests:RequireOnApply</c> decides, and it is off unless an operator turns it on. Sent, it wins either way.
    /// </summary>
    public bool? RequireTests { get; set; }
}

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.Document.ValueKind).Equal(JsonValueKind.Object)
            .WithName("document")
            .WithMessage("document must be a configuration document, a JSON object.");
    }
}
