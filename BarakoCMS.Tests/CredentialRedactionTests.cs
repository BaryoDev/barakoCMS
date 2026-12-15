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

    /// <summary>Each value the masking let through in review, and what it must come out as.</summary>
    public static TheoryData<string, string> Leaks => new()
    {
        { "cookie: session=\"abc;hunter2\"", "cookie: [redacted]" },
        { "Cookie: a=1; sid=hunter2", "Cookie: [redacted]" },
        { "set-cookie: session=hunter2; Path=/", "set-cookie: [redacted]" },
        { "Set-Cookie: sid=\"a;hunter2\"; HttpOnly", "Set-Cookie: [redacted]" },
        { "x-api-key: k1 Cookie: a=1; sid=hunter2", "x-api-key: [redacted]" },
        { "x-api-key: k1 cookie: session=\"abc\nhunter2\"", "x-api-key: [redacted]" },
        { "session=\"abc;hunter2;more\\", "session=[redacted]" },
        { "session=\"abc;hunter2\\\nmore\";tail", "session=[redacted];tail" },
        { "session=\"abc;hunter2;\\\nmore;hunter3", "session=[redacted]" },
        { "session=\"abc;hunter2;\\\r\nmore;hunter3\\", "session=[redacted]" },
        { "\"cookie\": \"sid=hunter2\"", "\"cookie\": [redacted]" },
        { "\\\"cookie\\\":\\\"a=1; sid=hunter2\\\"", "\\\"cookie\\\":[redacted]" },
        { "'cookie': 'a=1; sid=hunter2'", "'cookie': [redacted]" },
        { "\"cookie\": \"a=1\"; sid=hunter2", "\"cookie\": [redacted]" },
        { "{\"cookie\": [\"a=1\", \"sid=hunter2\"], \"x\": 1}", "{\"cookie\": [redacted], \"x\": 1}" },
        { "\"cookie\": [\"a=1\", \"sid=hunter2", "\"cookie\": [redacted]" },
        { "{\\\"cookie\\\": [\\\"a=1\\\", \\\"sid=hunter2\\\"], \\\"x\\\": 1}", "{\\\"cookie\\\": [redacted], \\\"x\\\": 1}" },
        { "\\\"cookie\\\": [\\\"a=1\\\", \\\"sid=hunter2", "\\\"cookie\\\": [redacted]" },
        { "{\\\\\\\"cookie\\\\\\\": [\\\\\\\"sid=hunter2\\\\\\\"], \\\\\\\"x\\\\\\\": 1}", "{\\\\\\\"cookie\\\\\\\": [redacted], \\\\\\\"x\\\\\\\": 1}" },
        { "Cookie: sid=\"abc\nhunter2\"; x=1\nAccept: text/html", "Cookie: [redacted]\nAccept: text/html" },
        { "password=\"abc\nhunter2, more", "password=[redacted]" },
        { "config {\"password\": \"abc,hunter2,more", "config {\"password\": [redacted]" },
        { "password='abc;hunter2;more", "password=[redacted]" },
        { "{\\\"token\\\": \\\"abc;hunter2;more", "{\\\"token\\\": [redacted]" },
        { "password=\"\"hunter2", "password=[redacted]" },
        { "password=\"\"hunter2; next", "password=[redacted]; next" },
        { "Authorization: Bearer [redacted]", "Authorization: [redacted]" },
        { "{\"msg\": \"see token=abc\", \"password\": \"x;hunter2\"}", "{\"msg\": \"see token=[redacted]}" },
        { "{\\\"msg\\\": \\\"see token=abc\\\", \\\"password\\\": \\\"x;hunter2\\\"}", "{\\\"msg\\\": \\\"see token=[redacted]}" },
        { "{\"log\": \"password='a\\\\' b;hunter2' then\"}", "{\"log\": \"password=[redacted] then\"}" },
        { "password=\\'abc' hunter2\\' then", "password=[redacted] then" },
        { "password=\\'abc\\' hunter2' then", "password=[redacted] then" },
        { "password=\\'abc' hunter2", "password=[redacted]" },
        { "password=\\\\'abc' hunter2\\\\' end", "password=[redacted] end" },
        { "password=\\\\'abc\\\\' hunter2' end", "password=[redacted] end" },
        { "password=\\\\'abc' hunter2", "password=[redacted]" },
        { "connect https://u:pw;token=x@db.example.com/; refused", "connect https://[redacted]; refused" },
        { "connect https://otp:hunter2@db.example.com/, next", "connect https://[redacted], next" },
        { "connect https://auth=1;pw:hunter2@db.example.com/ refused", "connect https://[redacted]@db.example.com/ refused" },
    };

    [Theory]
    [MemberData(nameof(Leaks))]
    public void A_value_the_masking_once_let_through_is_masked_whole(string text, string expected)
    {
        var once = CredentialRedaction.RedactCredentials(text);

        once.Should().Be(expected);
        CredentialRedaction.RedactCredentials(once).Should().Be(once, "masking twice changes nothing");
    }

    [Theory]
    [InlineData("session=\"abc;def\" and then more; text", "session=[redacted] and then more; text")]
    [InlineData("{\"password\":\"abc\",\"x\":1}", "{\"password\":[redacted],\"x\":1}")]
    [InlineData("{\\\"token\\\":\\\"a\\\\\\\"b\\\",\\\"x\\\":1}", "{\\\"token\\\":[redacted],\\\"x\\\":1}")]
    [InlineData("password='it\\'s' then; more", "password=[redacted] then; more")]
    public void A_quote_that_is_closed_ends_at_its_quote_and_the_text_after_it_is_kept(string text, string expected)
    {
        CredentialRedaction.RedactCredentials(text).Should().Be(expected);
    }

    [Fact]
    public void A_cookie_header_ends_at_its_line_and_the_lines_around_it_are_kept()
    {
        var redacted = CredentialRedaction.RedactCredentials("GET / HTTP/1.1; ok\r\nCookie: a=1; sid=hunter2\r\nAccept: text/html; q=1");

        redacted.Should().Be("GET / HTTP/1.1; ok\r\nCookie: [redacted]\r\nAccept: text/html; q=1");
    }

    [Theory]
    [InlineData("Cookie: [redacted]")]
    [InlineData("password=[redacted] and more")]
    [InlineData("{\"cookie\": [redacted], \"x\": 1}")]
    [InlineData("https://x.test/?token=[redacted]&a=[redacted]")]
    public void Text_that_is_already_masked_is_not_masked_again(string text)
    {
        CredentialRedaction.RedactCredentials(text).Should().Be(text);
    }

    [Fact]
    public void A_text_with_many_keys_inside_each_others_values_is_masked_whole()
    {
        var text = string.Concat(Enumerable.Repeat("token: \"", 200)) + "hunter2";

        CredentialRedaction.RedactCredentials(text).Should().Be("token: [redacted]");
    }

    [Fact]
    public void A_name_a_caller_adds_masks_its_value_by_the_same_rules()
    {
        var rule = CredentialRedaction.PairRuleFor(["MobileNumber"]);

        CredentialRedaction.RedactCredentials("{\"MobileNumber\": [\"+63 917\", \"555;0101\"], \"x\": 1}", rule)
            .Should().Be("{\"MobileNumber\": [redacted], \"x\": 1}");
        CredentialRedaction.RedactCredentials("MobileNumber=\"0917;5550101", rule)
            .Should().Be("MobileNumber=[redacted]");
        CredentialRedaction.RedactCredentials("password=hunter2", rule)
            .Should().Be("password=[redacted]", "the credential names still count");
    }

    // Every secret is marked at its start, middle and end, so a piece of one that survives is found too.
    private static readonly string[] Markers = ["Zq7", "Mm5", "Wk9"];

    // Bare means the secret holds no comma, semicolon, ampersand, closing bracket or line end, so it can be written
    // unquoted.
    private static readonly (string Secret, bool Bare)[] Secrets =
    [
        ("Zq7hunter2Mm5Wk9", true),
        ("Zq7 two Mm5 words Wk9", true),
        ("Zq7=a:b token=Mm5 x Wk9", true),
        ("Zq7[redacted]Mm5Wk9", true),
        ("Zq7\"quoted\"Mm5'apos'Wk9", true),
        ("Zq7\\back\\Mm5slash\\\"Wk9", true),
        ("Zq7;semi,Mm5&amp}]Wk9", false),
        ("Zq7\nnew\nMm5line\\\nWk9", false),
    ];

    private static string Json(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r") + "\"";

    // The inside of a JSON string holding text: JSON written into JSON, one level deeper.
    private static string Escaped(string text) => Json(text)[1..^1];

    private static string Plain(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string Single(string s) => s.Replace("\\", "\\\\").Replace("'", "\\'");

    private static readonly Func<string, string>[] AnySecret =
    [
        s => "{\"password\": " + Json(s) + ", \"x\": 1}",
        s => "body: " + Escaped("{\"password\": " + Json(s) + ", \"x\": 1}"),
        s => "body: " + Escaped(Escaped("{\"password\": " + Json(s) + ", \"x\": 1}")),
        s => "{\"cookie\": [\"a=1\", " + Json(s) + "], \"x\": 1}",
        s => "body: " + Escaped("{\"cookie\": [\"a=1\", " + Json(s) + "], \"x\": 1}"),
        s => "body: " + Escaped(Escaped("{\"cookie\": [{\"a\": " + Json(s) + "}], \"x\": 1}")),
        s => "password=\"" + Plain(s) + "\" and more; tail",
        s => "password='" + Single(s) + "' and more; tail",
        s => "{'token': '" + Single(s) + "'}",
        s => "password=" + Single("'" + Single(s) + "'") + " and more; tail",
        s => "password=" + Escaped(Single("'" + Single(s) + "'")) + " and more; tail",
        s => "password=" + Single(Single("'" + Single(s) + "'")) + " and more; tail",
        s => "api key: \"" + Plain(s) + "\" refused",
        s => "Cookie: a=1; sid=\"" + Plain(s) + "\"; x=1\nAccept: text/html",
        s => "Set-Cookie: sid=\"" + Plain(s) + "\"; Path=/\nok",
        s => "\"cookie\": \"a=1\"; sid=\"" + Plain(s) + "\"\nok",
        s => "password=\"" + Plain(s),
        s => "session=\"abc;" + Plain(s) + "\\",
    ];

    private static readonly Func<string, string>[] BareSecret =
    [
        s => "password=" + s + "; next",
        s => "password=\"\"" + s + "; next",
        s => "Cookie: a=1; sid=" + s + "\nAccept: text/html",
        s => "set-cookie: session=" + s + "; Path=/",
        s => "x-auth-token: " + s + ", then",
    ];

    // Text before the secret's key. Some put a credential key inside a string, whose value read on its own runs
    // over the quotes around it and into the key that follows.
    private static readonly string[] Before =
    [
        "",
        "x-api-key: k1 ",
        "session=abc; ",
        "note: ok, auth: x, ",
        "{\"msg\": \"see token=abc\", ",
        "{\\\"msg\\\": \\\"see token=abc\\\", ",
        "msg \"auth: x\" then ",
        "'otp=1' and ",
        "\"a password=\" ",
        "{\"m\": [\"token=\", \"x\"], ",
    ];

    // Every text is also tried written into a JSON string, so each wrapper is tried nested a level deeper.
    private static readonly Func<string, string>[] Outer =
    [
        t => t,
        t => "{\"log\": " + Json(t) + ", \"n\": 1}",
    ];

    private static IEnumerable<string> Shapes()
    {
        foreach (var (secret, bare) in Secrets)
        {
            foreach (var wrap in bare ? AnySecret.Concat(BareSecret) : AnySecret)
            {
                foreach (var before in Before)
                {
                    yield return before + wrap(secret);
                }

                foreach (var outer in Outer.Skip(1))
                {
                    yield return outer(wrap(secret));
                    yield return outer(Before[4] + wrap(secret));
                }
            }
        }
    }

    [Fact]
    public void No_part_of_a_secret_survives_in_any_shape_or_any_cut_of_one()
    {
        var failures = new List<string>();
        var checkedTexts = 0;
        foreach (var text in Shapes())
        {
            for (var cut = 0; cut <= text.Length; cut++)
            {
                var input = text[..cut];
                var output = CredentialRedaction.RedactCredentials(input)!;
                checkedTexts++;
                if (Markers.Any(output.Contains))
                {
                    failures.Add($"leaked: {input} => {output}");
                }
            }
        }

        checkedTexts.Should().BeGreaterThan(50_000);
        failures.Should().BeEmpty();
    }

    // URL-safe secrets: no space, slash, @ or quote, so all of one is user info.
    private static readonly string[] UrlSecrets =
        ["Zq7hunter2Mm5Wk9", "Zq7;token=Mm5Wk9", "Zq7otp=Mm5&auth=Wk9", "Zq7,pwd:Mm5]Wk9", "Zq7%40sid=Mm5Wk9"];

    private static readonly Func<string, string>[] UrlWrappers =
    [
        s => "connect https://u:" + s + "@db.example.com/x; next",
        s => "https://token:" + s + "@h/",
        s => "https://" + s + "@h/, then",
        s => "{\"url\": \"https://u:" + s + "@h/\"}",
        s => "url=https://auth:" + s + "@h/?a=1",
    ];

    /// <remarks>
    /// Cut only after the @: without it, user info cannot be told from a host and a port.
    /// </remarks>
    [Fact]
    public void No_part_of_a_password_in_a_url_survives_when_it_holds_a_key()
    {
        var failures = new List<string>();
        var checkedTexts = 0;
        foreach (var secret in UrlSecrets)
        {
            foreach (var wrap in UrlWrappers)
            {
                foreach (var before in Before)
                {
                    var text = before + wrap(secret);
                    for (var cut = text.IndexOf('@') + 1; cut <= text.Length; cut++)
                    {
                        var output = CredentialRedaction.RedactCredentials(text[..cut])!;
                        checkedTexts++;
                        if (Markers.Any(output.Contains))
                        {
                            failures.Add($"leaked: {text[..cut]} => {output}");
                        }
                    }
                }
            }
        }

        checkedTexts.Should().BeGreaterThan(1_000);
        failures.Should().BeEmpty();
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
