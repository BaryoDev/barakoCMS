using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Ledger.Pay;

internal sealed class Request
{
    public Guid Id { get; set; }

    /// <summary>Pesos, with at most two decimals.</summary>
    public decimal Amount { get; set; }

    public DateOnly PaidOn { get; set; }

    /// <summary>The number of the receipt, when the school writes its own. Left out, the payment goes by its system number.</summary>
    public string? ReceiptNumber { get; set; }

    /// <summary>Post it although another payment has the receipt number, as when one receipt covers two siblings.</summary>
    public bool? AcceptUsedReceipt { get; set; }

    public string? Method { get; set; }

    /// <summary>The subsidy program that paid. Left out for the family's own money.</summary>
    public string? Program { get; set; }

    public string? Description { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.Amount).GreaterThan(0).PrecisionScale(18, 2, true);
        RuleFor(r => r.PaidOn).NotEmpty();
    }
}
