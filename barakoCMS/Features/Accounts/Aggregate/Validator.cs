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
        RuleFor(r => r.Measures).Must(m => m is null || m.Count <= Queries.Run.AggregateQuery.MaxMeasures)
            .WithMessage($"Too many measures. At most {Queries.Run.AggregateQuery.MaxMeasures} are allowed.");

        // Written as plain rules on the list, so the served schema keeps tenants optional and does not
        // read the per-handle length as a limit on the array.
        RuleFor(r => r.Tenants).Must(t => t is null || t.Count <= AccountAggregateRunner.MaxTenants)
            .WithMessage($"Name at most {AccountAggregateRunner.MaxTenants} tenants.");
        RuleFor(r => r.Tenants).Must(t => t is null || t.All(h => !string.IsNullOrWhiteSpace(h) && h.Length <= 64))
            .WithMessage("Every tenant is a handle of at most 64 characters.");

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
