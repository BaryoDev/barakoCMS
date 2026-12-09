using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Accounts.Aggregate;

internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.ContentType).NotEmpty().MaximumLength(128);
        RuleFor(r => r.Measures).NotNull().Must(m => m is { Count: > 0 })
            .WithMessage("An aggregate needs at least one measure.");

        RuleFor(r => r.Tenants).Must(t => t is null || t.Count <= AccountAggregateRunner.MaxTenants)
            .WithMessage($"Name at most {AccountAggregateRunner.MaxTenants} tenants.");
        RuleForEach(r => r.Tenants).NotEmpty().MaximumLength(64);

        RuleFor(r => r.From).Must(IsDay).When(r => r.From is not null)
            .WithMessage("from must be written yyyy-MM-dd, in the years 2 to 9998.");
        RuleFor(r => r.To).Must(IsDay).When(r => r.To is not null)
            .WithMessage("to must be written yyyy-MM-dd, in the years 2 to 9998.");
    }

    private static bool IsDay(string? value) =>
        string.IsNullOrWhiteSpace(value)
        || (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day)
            && Queries.Run.AggregateQuery.IsSupportedDay(day));
}
