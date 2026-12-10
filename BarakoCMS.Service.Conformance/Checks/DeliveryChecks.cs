using System.Globalization;

namespace BarakoCMS.Service.Conformance;

/// <summary>barakoCMS delivers at least once, so the same message id can arrive again.</summary>
internal sealed class DuplicateHandledOnce : Check
{
    public override string Id => "duplicate-handled-once";

    public override async Task<string?> RunAsync(Run run)
    {
        var id = Guid.NewGuid();
        var firstDelivery = run.Valid(id, "the first delivery of a message");
        var first = await run.SendAsync(firstDelivery);
        var failure = Run.Accepted(first, "Its signature, timestamp, tenant and payload are all right.");
        if (failure is not null)
        {
            return failure;
        }

        var again = run.Valid(id, "a second delivery of the same message id, with a fresh timestamp and signature", at: Next(firstDelivery));
        var second = await run.SendAsync(again);
        return Run.Accepted(second, "barakoCMS sends a message again when it did not see the answer, and expects it answered as done.")
            ?? run.Writes(second, 1, "A message id handled already must not be handled again. A repeat is answered 2xx and writes nothing.");
    }

    /// <summary>One second after the first delivery's timestamp, so the repeat is signed differently.</summary>
    public static long Next(Delivery delivery) => long.Parse(delivery.Timestamp!, CultureInfo.InvariantCulture) + 1;
}

/// <summary>A copy that arrives while the first is still being handled must not count as done: the first can still fail.</summary>
internal sealed class ConcurrentCopyNotLost : Check
{
    public override string Id => "concurrent-copy-not-lost";

    public override async Task<string?> RunAsync(Run run)
    {
        var id = Guid.NewGuid();
        var firstDelivery = run.Valid(id, "the first delivery of a message");
        run.Sink.HoldNext();
        var firstReply = run.SendAsync(firstDelivery);

        if (!await run.Sink.WaitForHeldAsync(firstReply, run.Options.AttemptTimeout, run.Ct))
        {
            var early = await firstReply;
            return $"{early.Describe()} without its write reaching barakoCMS, so the concurrent copy check could not run. A valid delivery has to be handled: its result is written to POST /api/contents.";
        }

        var copy = await run.SendAsync(run.Valid(id, "a copy of the same message while the first copy is still being written", at: DuplicateHandledOnce.Next(firstDelivery)));
        run.Sink.Release(503);
        await firstReply;

        if (copy.Kind == Answer.Accepted)
        {
            return $"{copy.Describe()} while the first copy's write had not finished. barakoCMS would count the message delivered, and if the first copy then fails the result is lost. Answer a copy that arrives while the message is being handled with a retryable status such as 503.";
        }

        var notRetryable = Run.Retryable(copy, "The first copy's write had not finished, so the message was not done and the first copy could still fail. A refusal is permanent, so barakoCMS would never send this copy again.");
        if (notRetryable is not null)
        {
            return notRetryable;
        }

        var retry = await run.SendAsync(run.Valid(id, "the message again, after its first write failed", at: DuplicateHandledOnce.Next(firstDelivery) + 1));
        return Run.Accepted(retry, "The first copy's write failed, so the message was not handled and has to be handled now. A service that kept the id when the write failed drops it.")
            ?? run.SuccessfulWrites(retry, 1, "The message has to end with exactly one result written.");
    }
}

/// <summary>A failed write is answered with a retryable status, and the retry is handled, not dropped as a repeat.</summary>
internal sealed class RetryAfterFailureHandled : Check
{
    public override string Id => "retry-after-failure-handled";

    public override async Task<string?> RunAsync(Run run)
    {
        var id = Guid.NewGuid();
        var firstDelivery = run.Valid(id, "a delivery whose write to barakoCMS fails with 503");
        run.Sink.FailNext(503);
        var first = await run.SendAsync(firstDelivery);
        var failure = Run.Retryable(first, "The result was not written, so the message is not done. Answering 2xx tells barakoCMS to stop, and the result is lost.");
        if (failure is not null)
        {
            return failure;
        }

        // Inside one attempt barakoCMS resends the very same request, timestamp and signature included.
        var again = firstDelivery with { What = "the identical request again (same timestamp and signature), as barakoCMS resends it after a 503" };
        var second = await run.SendAsync(again);
        return Run.Accepted(second, "barakoCMS retries a failed message with the same id, and inside one attempt it sends the same bytes, timestamp and signature again. A service that remembered the id before its write finished and kept it when the write failed drops this retry, and so does one that refuses a signature it has seen.")
            ?? run.SuccessfulWrites(second, 1, "The retry has to write the result, once.")
            ?? SameWriteBody(run);
    }

    /// <summary>barakoCMS answers 422 to a write whose Idempotency-Key was used with another body, so a retry has to send the same one.</summary>
    private static string? SameWriteBody(Run run)
    {
        var writes = run.Sink.Writes();
        return writes.Count < 2 || writes[0].Body.AsSpan().SequenceEqual(writes[^1].Body)
            ? null
            : "The retry wrote a different body to POST /api/contents than the failed write did, under the same Idempotency-Key. barakoCMS answers 422 to that, so the retry's result is lost. Do not put a timestamp or a random value in the write.";
    }
}
