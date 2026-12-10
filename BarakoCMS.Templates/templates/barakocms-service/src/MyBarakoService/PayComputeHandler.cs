using System.Globalization;

namespace MyBarakoService;

/// <summary>
/// The one handler: <c>pay.compute</c>. It reads <c>entryId</c>, <c>hours</c> and <c>rate</c> from the
/// payload, works out the pay, and writes a result entry. Replace the arithmetic with your own rules;
/// keep the write, which is what makes a repeat harmless.
/// </summary>
public sealed class PayComputeHandler(IResultWriter writer)
{
    public const string MessageType = "pay.compute";

    private const decimal RegularHours = 8m;
    private const decimal OvertimeFactor = 1.5m;

    /// <summary>Throws <see cref="InvalidMessageException"/> for a payload that cannot be computed.</summary>
    public async Task HandleAsync(MessageEnvelope message, string resultContentType, CancellationToken ct)
    {
        var entryId = Text(message, "entryId");
        var hours = Number(message, "hours");
        var rate = Number(message, "rate");
        if (hours < 0 || rate < 0) throw new InvalidMessageException("hours and rate cannot be negative.");

        var regular = Math.Min(hours, RegularHours);
        var overtime = Math.Max(hours - RegularHours, 0m);

        decimal gross;
        try
        {
            gross = regular * rate + overtime * rate * OvertimeFactor;
        }
        catch (OverflowException)
        {
            // decimal arithmetic is always checked. A payload this large is wrong, not a fault to retry.
            throw new InvalidMessageException("hours and rate are too large to compute.");
        }

        // Deterministic: the same message gives the same body on every try, which an Idempotency-Key
        // needs (a different body under one key is refused with 422).
        var data = new Dictionary<string, object>
        {
            ["EntryId"] = entryId,
            ["Gross"] = gross.ToString("0.00", CultureInfo.InvariantCulture),
            ["OvertimeHours"] = overtime.ToString("0.##", CultureInfo.InvariantCulture),
        };

        await writer.WriteAsync(resultContentType, data, message.MessageId, message.Tenant, ct);
    }

    private static string Text(MessageEnvelope message, string name) =>
        message.Payload.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidMessageException($"The payload has no '{name}'.");

    private static decimal Number(MessageEnvelope message, string name) =>
        decimal.TryParse(Text(message, name), NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidMessageException($"'{name}' is not a number.");
}

/// <summary>The message is wrong in itself, so sending it again will not help.</summary>
public sealed class InvalidMessageException(string message) : Exception(message);
