using System.Text.Json;
using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Config.Packages.Plan;

internal sealed class Request
{
    /// <summary>A solution package: a configuration document with a <c>package</c> header.</summary>
    public JsonElement Document { get; set; }
}

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.Document.ValueKind).Equal(JsonValueKind.Object)
            .WithName("document")
            .WithMessage("document must be a solution package, a JSON object.");
    }
}
