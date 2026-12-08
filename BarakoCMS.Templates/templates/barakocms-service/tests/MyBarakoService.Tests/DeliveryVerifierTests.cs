using System.Text;
using MyBarakoService;
using Xunit;

namespace MyBarakoService.Tests;

public class DeliveryVerifierTests
{
    // HMAC-SHA256 of "1700000000." + body, keyed with Rig.Secret, computed with Python's hmac module
    // from the recipe in docs/webhooks.md, not with this project's own Sign:
    //   hmac.new(b"whsec_test_not_a_real_secret", b'1700000000.{"messageId":"x"}', hashlib.sha256).hexdigest()
    // If Sign and this value ever disagree, the service no longer verifies what barakoCMS sends.
    private const string Vector = "sha256=2c9e20bf2a050d7415aa8932b565676f1269c91620a1b47c6699ef030f23a539";

    private static readonly byte[] VectorBody = Encoding.UTF8.GetBytes("""{"messageId":"x"}""");

    [Fact]
    public void The_signature_matches_a_value_computed_outside_this_code()
    {
        Assert.Equal(Vector, DeliveryVerifier.Sign(Rig.Secret, 1_700_000_000, VectorBody));
    }

    [Fact]
    public void The_vector_verifies()
    {
        var check = DeliveryVerifier.Verify(
            Rig.Secret, "1700000000", Vector, VectorBody, Rig.Now, DeliveryVerifier.DefaultTolerance);

        Assert.Equal(DeliveryCheck.Ok, check);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-300, true)]
    [InlineData(300, true)]
    [InlineData(-301, false)]
    [InlineData(301, false)]
    [InlineData(-86_400, false)]
    public void The_timestamp_must_be_within_the_window_either_way(int offsetSeconds, bool accepted)
    {
        var ts = 1_700_000_000 + offsetSeconds;
        var signature = DeliveryVerifier.Sign(Rig.Secret, ts, VectorBody);

        var check = DeliveryVerifier.Verify(
            Rig.Secret, ts.ToString(), signature, VectorBody, Rig.Now, DeliveryVerifier.DefaultTolerance);

        Assert.Equal(accepted ? DeliveryCheck.Ok : DeliveryCheck.OutsideWindow, check);
    }

    [Fact]
    public void A_timestamp_with_no_number_in_it_is_refused()
    {
        var check = DeliveryVerifier.Verify(
            Rig.Secret, "yesterday", Vector, VectorBody, Rig.Now, DeliveryVerifier.DefaultTolerance);

        Assert.Equal(DeliveryCheck.BadTimestamp, check);
    }

    [Fact]
    public void A_timestamp_too_large_for_a_number_is_refused_not_thrown_on()
    {
        var check = DeliveryVerifier.Verify(
            Rig.Secret, "99999999999999999999999", Vector, VectorBody, Rig.Now, DeliveryVerifier.DefaultTolerance);

        Assert.Equal(DeliveryCheck.BadTimestamp, check);
    }

    [Fact]
    public void A_signature_over_another_timestamp_is_refused()
    {
        // The timestamp is part of the signed string: moving the header without re-signing fails.
        var check = DeliveryVerifier.Verify(
            Rig.Secret, "1700000001", Vector, VectorBody, Rig.Now, DeliveryVerifier.DefaultTolerance);

        Assert.Equal(DeliveryCheck.BadSignature, check);
    }

    [Fact]
    public void A_signature_without_the_sha256_prefix_is_refused()
    {
        var check = DeliveryVerifier.Verify(
            Rig.Secret, "1700000000", Vector["sha256=".Length..], VectorBody, Rig.Now, DeliveryVerifier.DefaultTolerance);

        Assert.Equal(DeliveryCheck.BadSignature, check);
    }

    [Fact]
    public void A_missing_header_is_refused()
    {
        Assert.Equal(
            DeliveryCheck.MissingHeader,
            DeliveryVerifier.Verify(Rig.Secret, null, Vector, VectorBody, Rig.Now, DeliveryVerifier.DefaultTolerance));
        Assert.Equal(
            DeliveryCheck.MissingHeader,
            DeliveryVerifier.Verify(Rig.Secret, "1700000000", null, VectorBody, Rig.Now, DeliveryVerifier.DefaultTolerance));
    }
}
