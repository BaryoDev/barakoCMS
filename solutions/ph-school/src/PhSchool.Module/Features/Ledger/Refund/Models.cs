using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Ledger.Refund;

internal sealed class Request
{
    public Guid Id { get; set; }

    /// <summary>Pesos, with at most two decimals.</summary>
    public decimal Amount { get; set; }

    public DateOnly RefundedOn { get; set; }

    public string Reason { get; set; } = string.Empty;

    /// <summary>The number of the voucher or cheque it was paid with. Left out, it is named after its date.</summary>
    public string? ReferenceNumber { get; set; }

    public string? Method { get; set; }

    /// <summary>The subsidy program it goes back to. Left out for the family's own money.</summary>
    public string? Program { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.Amount).GreaterThan(0).PrecisionScale(18, 2, true);
        RuleFor(r => r.RefundedOn).NotEmpty();
        RuleFor(r => r.Reason).NotEmpty().MaximumLength(500);
    }
}
