using barakoCMS.Core;
using FluentAssertions;

namespace BarakoCMS.Tests;

public class CredentialRedactionTests
{
    [Theory]
    [InlineData("failed: Bearer abcDEF123456xyz was refused", "abcDEF123456xyz")]
    [InlineData("GET https://x.test/cb?token=s3cretValue99&a=1 returned 401", "s3cretValue99")]
    public void A_credential_in_a_message_is_removed_and_the_rest_is_kept(string message, string secret)
    {
        var redacted = CredentialRedaction.Redact(message);

        redacted.Should().NotBeNullOrEmpty();
        redacted.Should().NotContain(secret);
        redacted.Should().Contain(message[..6]);
    }

    [Theory]
    [InlineData("session=\"abc;hunter2;more", "hunter2")]
    [InlineData("config {\"password\": \"abc,hunter2,more", "hunter2")]
    [InlineData("password='abc;hunter2;more", "hunter2")]
    [InlineData("{\\\"token\\\": \\\"abc;hunter2;more", "hunter2")]
    public void A_quote_that_is_never_closed_runs_to_the_end_of_the_text(string message, string secret)
    {
        var redacted = CredentialRedaction.RedactCredentials(message);

        redacted.Should().NotContain(secret);
        redacted.Should().Contain(CredentialRedaction.Mask);
    }

    [Theory]
    [InlineData("session=\"abc;hunter2;more\\", "hunter2")]
    [InlineData("session=\"abc;hunter2;\\\nmore;hunter3", "hunter3")]
    [InlineData("session=\"abc;hunter2;\\\r\nmore;hunter3\\", "hunter3")]
    public void A_quote_that_is_never_closed_runs_to_the_end_when_it_holds_a_backslash_at_the_end_or_before_a_newline(string message, string secret)
    {
        var redacted = CredentialRedaction.RedactCredentials(message);

        redacted.Should().NotContain("hunter2").And.NotContain(secret);
        redacted.Should().Contain(CredentialRedaction.Mask);
    }

    [Fact]
    public void A_backslash_before_a_newline_inside_a_closed_quote_does_not_end_the_quote()
    {
        var redacted = CredentialRedaction.RedactCredentials("session=\"abc;hunter2\\\nmore\";tail");

        redacted.Should().NotContain("hunter2").And.NotContain("abc").And.NotContain("more");
        redacted.Should().EndWith(";tail");
    }

    [Theory]
    [InlineData("cookie: session=\"abc;hunter2\"")]
    [InlineData("Cookie: a=1; session=hunter2; b=2")]
    [InlineData("Cookie: a=1; sid=hunter2; b=2")]
    [InlineData("set-cookie: session=hunter2; Path=/")]
    [InlineData("Set-Cookie: sid=\"a;hunter2\"; HttpOnly")]
    public void A_cookie_header_is_masked_to_the_end_of_its_line(string header)
    {
        var redacted = CredentialRedaction.RedactCredentials(header);

        redacted.Should().NotContain("hunter2");
        redacted.Should().EndWith(": " + CredentialRedaction.Mask);
    }

    [Fact]
    public void A_cookie_header_ends_at_its_line_and_the_lines_around_it_are_kept()
    {
        var redacted = CredentialRedaction.RedactCredentials("GET / HTTP/1.1; ok\r\nCookie: a=1; sid=hunter2\r\nAccept: text/html; q=1");

        redacted.Should().Be("GET / HTTP/1.1; ok\r\nCookie: [redacted]\r\nAccept: text/html; q=1");
    }

    [Fact]
    public void A_cookie_header_with_a_quoted_value_is_masked_whole_and_the_text_after_it_on_its_line_goes_too()
    {
        var redacted = CredentialRedaction.RedactCredentials("cookie: session=\"abc;def\" and then more; text");

        redacted.Should().NotContain("abc").And.NotContain("def");
        redacted.Should().Be("cookie: " + CredentialRedaction.Mask);
    }

    [Fact]
    public void A_cookie_header_after_a_pair_on_its_line_is_masked_with_its_pairs()
    {
        var redacted = CredentialRedaction.RedactCredentials("x-api-key: k1 Cookie: a=1; sid=hunter2");

        redacted.Should().NotContain("hunter2").And.NotContain("k1");
        redacted.Should().Be("x-api-key: " + CredentialRedaction.Mask);
    }

    [Theory]
    [InlineData("\"cookie\": \"sid=hunter2\"", "\"cookie\": ")]
    [InlineData("\\\"cookie\\\":\\\"a=1; sid=hunter2\\\"", "\\\"cookie\\\":")]
    [InlineData("'cookie': 'a=1; sid=hunter2'", "'cookie': ")]
    public void A_cookie_in_quotes_is_masked_whole(string text, string kept)
    {
        var redacted = CredentialRedaction.RedactCredentials(text);

        redacted.Should().NotContain("hunter2").And.NotContain("a=1");
        redacted.Should().Be(kept + CredentialRedaction.Mask);
    }

    [Fact]
    public void A_cookie_that_is_an_array_is_masked_whole_and_the_text_after_it_is_kept()
    {
        var redacted = CredentialRedaction.RedactCredentials("{\"cookie\": [\"a=1\", \"sid=hunter2\"], \"x\": 1}");

        redacted.Should().NotContain("hunter2").And.NotContain("a=1");
        redacted.Should().Be("{\"cookie\": " + CredentialRedaction.Mask + ", \"x\": 1}");
    }

    [Fact]
    public void A_cookie_array_that_was_cut_before_its_end_is_masked_to_the_end()
    {
        var redacted = CredentialRedaction.RedactCredentials("\"cookie\": [\"a=1\", \"sid=hunter2");

        redacted.Should().NotContain("hunter2");
        redacted.Should().Be("\"cookie\": " + CredentialRedaction.Mask);
    }

    [Theory]
    [InlineData("Cookie: [redacted]")]
    [InlineData("password=[redacted] and more")]
    [InlineData("x-api-key: k1 Cookie: a=1; sid=hunter2")]
    public void Text_that_was_masked_once_is_not_changed_by_masking_it_again(string text)
    {
        var once = CredentialRedaction.RedactCredentials(text);

        CredentialRedaction.RedactCredentials(once).Should().Be(once);
    }

    [Fact]
    public void A_mask_after_a_header_name_is_not_followed_by_a_second_bracket()
    {
        CredentialRedaction.RedactCredentials("Cookie: [redacted]").Should().Be("Cookie: [redacted]");
    }

    [Fact]
    public void A_quote_that_is_closed_still_ends_at_its_quote_and_the_text_after_it_is_kept()
    {
        var redacted = CredentialRedaction.RedactCredentials("session=\"abc;def\" and then more; text");

        redacted.Should().NotContain("abc").And.NotContain("def");
        redacted.Should().EndWith(" and then more; text");
    }

    [Fact]
    public void Nothing_in_a_message_with_no_credential_changes()
    {
        CredentialRedaction.Redact("the provider answered 503").Should().Be("the provider answered 503");
    }

    [Fact]
    public void A_guid_shaped_value_in_a_message_is_masked_because_a_key_can_look_like_one()
    {
        var id = Guid.Parse("3f2b8c1d-9a4e-4b7f-8d21-5c6e0a9b1f34");

        var redacted = CredentialRedaction.Redact($"Content {id} not found");

        redacted.Should().NotContain(id.ToString());
        redacted.Should().Contain("not found");
    }

    [Fact]
    public void A_reason_that_only_contains_the_letters_auth_is_kept_and_an_authorization_header_is_not()
    {
        const string reason = "Unauthorized: invalid API credentials";

        CredentialRedaction.Redact(reason).Should().Be(reason);

        var header = CredentialRedaction.Redact("Authorization: Bearer abc");
        header.Should().NotContain("abc");
        header.Should().StartWith("Authorization");
    }

    [Theory]
    [InlineData("auth: hunter2value", "hunter2value")]
    [InlineData("auth_token=hunter2value", "hunter2value")]
    [InlineData("x-auth-token: hunter2value", "hunter2value")]
    [InlineData("Authorization: hunter2value", "hunter2value")]
    [InlineData("authKey: hunter2value", "hunter2value")]
    [InlineData("authCode=hunter2value", "hunter2value")]
    [InlineData("basicAuth: hunter2value", "hunter2value")]
    [InlineData("oauth=hunter2value", "hunter2value")]
    public void A_value_after_an_auth_key_is_removed(string message, string secret)
    {
        CredentialRedaction.Redact(message).Should().NotContain(secret);
    }
}
