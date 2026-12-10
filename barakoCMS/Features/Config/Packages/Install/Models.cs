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
    }

    private static bool IsHash(string? value) =>
        value is { Length: 64 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F'));
}
