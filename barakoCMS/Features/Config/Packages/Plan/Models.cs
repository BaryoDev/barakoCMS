using System.Text.Json;
using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Config.Packages.Plan;

internal sealed class Request
{
    /// <summary>A solution package: a configuration document with a <c>package</c> header.</summary>
    public JsonElement Document { get; set; }

    /// <summary>
    /// The solution package the tenant runs now, for a plan of another version when the record keeps no
    /// file of it. Its hash has to be the one the record holds. Optional.
    /// </summary>
    public JsonElement From { get; set; }
}

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.Document.ValueKind).Equal(JsonValueKind.Object)
            .WithName("document")
            .WithMessage("document must be a solution package, a JSON object.");

        RuleFor(r => r.From.ValueKind).Must(kind => kind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object)
            .WithName("from")
            .WithMessage("from must be a solution package, a JSON object, or left out.");
    }
}
