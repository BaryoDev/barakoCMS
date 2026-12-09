using barakoCMS.Infrastructure.Auth;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

public class OtpChallengeTests
{
    [Fact]
    public void A_new_challenge_matches_its_own_hash_and_the_hash_is_not_the_challenge()
    {
        var (challenge, hash) = OtpChallenge.New();

        challenge.Should().NotBeNullOrEmpty();
        hash.Should().NotBe(challenge);
        OtpChallenge.Matches(challenge, hash).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_missing_or_empty_challenge_matches_nothing(string? presented)
    {
        var (_, hash) = OtpChallenge.New();

        OtpChallenge.Matches(presented, hash).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_missing_or_empty_stored_hash_matches_nothing(string? stored)
    {
        var (challenge, _) = OtpChallenge.New();

        OtpChallenge.Matches(challenge, stored).Should().BeFalse();
        OtpChallenge.Matches(string.Empty, stored).Should().BeFalse();
    }

    [Fact]
    public void A_tampered_hash_or_challenge_does_not_match()
    {
        var (challenge, hash) = OtpChallenge.New();
        var flipped = (hash[0] == 'A' ? 'B' : 'A') + hash[1..];

        OtpChallenge.Matches(challenge, flipped).Should().BeFalse();
        OtpChallenge.Matches(challenge, hash[..^1]).Should().BeFalse("a shorter hash is not a match");
        OtpChallenge.Matches(challenge + "x", hash).Should().BeFalse();
        OtpChallenge.Matches(hash, hash).Should().BeFalse("the hash is not accepted as the challenge");
        OtpChallenge.Matches(OtpChallenge.New().Challenge, hash).Should().BeFalse("another challenge does not match");
    }
}
