using barakoCMS.Models;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Ledger.Pay;

/// <summary>
/// The 409 for a receipt number another payment already has. It has the shape of the other refusals, with a code
/// the screen can act on. <c>UsedBy</c> is empty for a caller who may not read payments, and never says whose they are.
/// </summary>
internal sealed record UsedReceipt(
    string Type, string Title, int Status, string Instance, string TraceId, string Code, IReadOnlyList<ReasonGiven> Errors, IReadOnlyList<UsedOn> UsedBy)
{
    public static UsedReceipt From(HttpContext http, IEnumerable<Content> shown) => new(
        "about:blank", "Conflict", StatusCodes.Status409Conflict, http.Request.Path, http.TraceIdentifier, ReceiptNumbers.Used,
        [new ReasonGiven("receiptNumber", ReceiptNumbers.UsedMessage, ReceiptNumbers.Used)],
        [.. shown.Select(UsedOn.From).OrderBy(u => u.Date)]);
}

internal sealed record ReasonGiven(string Name, string Reason, string Code);

internal sealed record UsedOn(DateOnly Date, decimal Amount)
{
    public static UsedOn From(Content payment)
    {
        var read = new EntryReader(payment, SchoolTypes.LedgerEntry);
        return new UsedOn(read.RequiredDate("EntryDate"), read.RequiredPesos("Amount").Pesos);
    }
}
