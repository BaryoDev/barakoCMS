using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Screens.Create;

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(x => x.Slug).Must(ScreenShape.IsSlug).WithMessage(ScreenShape.SlugMessage);

        RuleFor(x => x).Custom((request, context) =>
        {
            foreach (var (property, message) in ScreenShape.Errors(request))
                context.AddFailure(property, message);
        });
    }
}
