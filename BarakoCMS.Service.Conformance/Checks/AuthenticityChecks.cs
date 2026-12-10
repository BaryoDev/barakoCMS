namespace BarakoCMS.Service.Conformance;

/// <summary>A good delivery is handled once.</summary>
internal sealed class ValidDeliveryAccepted : Check
{
    public override string Id => "valid-delivery-accepted";

    public override async Task<string?> RunAsync(Run run)
    {
        var reply = await run.SendAsync(run.Valid(Guid.NewGuid(), "a correctly signed delivery"));
        return Run.Accepted(reply, "Its signature, timestamp, tenant and payload are all right.")
            ?? run.Writes(reply, 1, "A handled message writes its result once, to POST /api/contents.");
    }
}

/// <summary>The signature is over the bytes received, not over a copy of the body that was parsed and written back.</summary>
internal sealed class RawBodyIsVerified : Check
{
    public override string Id => "raw-body-is-verified";

    public override async Task<string?> RunAsync(Run run)
    {
        var reply = await run.SendAsync(run.Pretty(Guid.NewGuid(), "a correctly signed body with indentation, CRLF line ends and a \\u00e9 escape"));
        return Run.Accepted(reply, "The signature is over the exact bytes that were sent. A service that parses the body and serialises it again before it checks the signature checks different bytes.");
    }
}

internal sealed class BadSignatureRefused : Check
{
    public override string Id => "bad-signature-refused";

    public override async Task<string?> RunAsync(Run run)
    {
        var delivery = run.Valid(Guid.NewGuid(), "a delivery signed with another secret").SignedWith(run.Options.Secret + "-another");
        var reply = await run.SendAsync(delivery);
        return run.Refused(reply, "Its signature was made with a secret the service does not hold.");
    }
}

internal sealed class TamperedBodyRefused : Check
{
    public override string Id => "tampered-body-refused";

    public override async Task<string?> RunAsync(Run run)
    {
        var id = Guid.NewGuid();
        var signed = run.Valid(id, "a delivery whose body was changed by one character after it was signed");
        var changed = Envelope.Tampered(run.Options.Payload);
        if (changed is null)
        {
            return "ConformanceOptions.Payload has no letter or digit to change, so this check cannot alter the body. Give it a payload with one.";
        }

        var tampered = run.Valid(id, signed.What, payload: changed) with { Timestamp = signed.Timestamp, Signature = signed.Signature };
        var reply = await run.SendAsync(tampered);
        return run.Refused(reply, "The body is not the one the signature covers, so it was altered on the way.");
    }
}

internal sealed class MissingHeaderRefused : Check
{
    public override string Id => "missing-header-refused";

    public override async Task<string?> RunAsync(Run run)
    {
        var noSignature = run.Valid(Guid.NewGuid(), "a delivery with no X-Barako-Signature header") with { Signature = null };
        var first = await run.SendAsync(noSignature);
        var failure = run.Refused(first, "Nothing proves who sent it.");
        if (failure is not null)
        {
            return failure;
        }

        var noTimestamp = run.Valid(Guid.NewGuid(), "a delivery with no X-Barako-Timestamp header") with { Timestamp = null };
        var second = await run.SendAsync(noTimestamp);
        return run.Refused(second, "Without a timestamp the service cannot tell a replay from a new message.");
    }
}

/// <summary>A signature proves the body came from barakoCMS, not which tenant it was meant for.</summary>
internal sealed class WrongTenantRefused : Check
{
    public override string Id => "wrong-tenant-refused";

    public override async Task<string?> RunAsync(Run run)
    {
        var delivery = run.Valid(Guid.NewGuid(), "a correctly signed delivery whose body names the tenant other-tenant-x", bodyTenant: "other-tenant-x");
        var reply = await run.SendAsync(delivery);
        return run.Refused(reply, $"The service answers for tenant {run.Options.Tenant}. Whoever holds the secret can sign a body naming any tenant, so the service has to compare the tenant in the signed body with its own.");
    }
}
