namespace BarakoCMS.Service.Conformance;

/// <summary>barakoCMS gives up on an attempt after a timeout and sends the next one, so a slow write has to be answered before then.</summary>
internal sealed class SlowWriteAnswersInTime : Check
{
    public override string Id => "slow-write-answers-in-time";

    public override async Task<string?> RunAsync(Run run)
    {
        var id = Guid.NewGuid();
        var firstDelivery = run.Valid(id, "a delivery whose write to barakoCMS never answers");
        run.Sink.HoldNext();
        try
        {
            var first = await run.SendAsync(firstDelivery);
            var failure = Run.Retryable(first, $"The write to barakoCMS is slow. barakoCMS waits {run.Options.AttemptTimeout.TotalSeconds:0.##} seconds for one attempt and then sends the next, which would overlap this one still running. Time out the write sooner and answer a retryable status such as 503.");
            if (failure is not null)
            {
                return failure;
            }
        }
        finally
        {
            // Answered as a failed write: a service that gave up on it has gone, and one that is still
            // waiting must not see the write succeed after the message was retried.
            run.Sink.Release(503);
        }

        var again = run.Valid(id, "the same message after the slow write was given up on", at: DuplicateHandledOnce.Next(firstDelivery));
        var second = await run.SendAsync(again);
        return Run.Accepted(second, "The slow write did not finish the message, so the retry has to handle it.")
            ?? run.SuccessfulWrites(second, 1, "The message has to end with exactly one result written.");
    }
}

/// <summary>The write back carries the message id as its key, so barakoCMS folds a repeated write into one.</summary>
internal sealed class WriteCarriesIdempotencyKey : Check
{
    public override string Id => "write-carries-idempotency-key";

    public override async Task<string?> RunAsync(Run run)
    {
        var id = Guid.NewGuid();
        var reply = await run.SendAsync(run.Valid(id, "a correctly signed delivery"));
        var failure = Run.Accepted(reply, "Its signature, timestamp, tenant and payload are all right.");
        if (failure is not null)
        {
            return failure;
        }

        var writes = run.Sink.Writes();
        if (writes.Count == 0)
        {
            return $"{reply.Describe()}, and no write reached POST /api/contents. A handled message writes its result there.";
        }

        var wrong = writes.FirstOrDefault(w => !string.Equals(w.IdempotencyKey, id.ToString(), StringComparison.OrdinalIgnoreCase));
        if (wrong is not null)
        {
            return $"{reply.Describe()}, and its write to POST /api/contents carried the Idempotency-Key '{wrong.IdempotencyKey ?? "(none)"}', not the message id {id}. Without the message id as the key, every repeat of the message makes another entry.";
        }

        return writes.Any(w => !w.HasBearer)
            ? $"{reply.Describe()}, and its write to POST /api/contents had no bearer token. The write needs the service's API key as an Authorization: Bearer header."
            : null;
    }
}

/// <summary>A body past the cap is refused before it is read into memory. The refusal is permanent, since sending it again changes nothing.</summary>
internal sealed class OversizedBodyRefused : Check
{
    public override string Id => "oversized-body-refused";

    public override string? SkipReason(ConformanceOptions options) =>
        options.OversizeBytes is null ? "ConformanceOptions.OversizeBytes is null." : null;

    public override async Task<string?> RunAsync(Run run)
    {
        var size = run.Options.OversizeBytes!.Value;
        var reply = await run.SendAsync(run.Oversized(Guid.NewGuid(), $"a correctly signed, valid body of {size} bytes", size));
        return run.Refused(reply, $"A body that big is more than a service should read. Refuse it with 413 before it is parsed, and do it inside the attempt timeout of {run.Options.AttemptTimeout.TotalSeconds:0.##} seconds.");
    }
}
