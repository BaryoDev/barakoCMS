using FastEndpoints;
using FluentValidation;

namespace MyBarakoModule.Features.Notes.Create;

internal sealed record Request(string Title);

internal sealed record Response(Guid Id);

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(x => x.Title).NotEmpty().MaximumLength(200);
    }
}
