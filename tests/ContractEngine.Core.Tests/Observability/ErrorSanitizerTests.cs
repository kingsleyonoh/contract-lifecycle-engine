using ContractEngine.Core.Observability;
using FluentAssertions;
using Xunit;

namespace ContractEngine.Core.Tests.Observability;

public class ErrorSanitizerTests
{
    [Fact]
    public void Sanitize_RedactsApiKeysBearerTokensAndConnectionStrings()
    {
        var raw = "Failed connecting Host=db;Password=supersecret123; Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.abc "
                  + "key=cle_live_0123456789abcdef0123456789abcdef api_key=sk-test_secret_123456789012";

        var cleaned = ErrorSanitizer.Sanitize(raw);

        cleaned.Should().NotContain("supersecret123");
        cleaned.Should().NotContain("eyJhbGciOiJIUzI1NiJ9");
        cleaned.Should().NotContain("cle_live_0123456789abcdef0123456789abcdef");
        cleaned.Should().NotContain("sk-test_secret_123456789012");
        cleaned.Should().Contain("[REDACTED]");
    }

    [Fact]
    public void Sanitize_RedactsUrlCredentialsAndQueryStrings()
    {
        var raw = "GET https://alice:hunter2@storage.example.com/signed.pdf?X-Amz-Signature=deadbeef&token=secret failed";

        var cleaned = ErrorSanitizer.Sanitize(raw);

        cleaned.Should().NotContain("alice:hunter2");
        cleaned.Should().NotContain("deadbeef");
        cleaned.Should().NotContain("secret");
        cleaned.Should().Contain("https://[REDACTED]@storage.example.com/signed.pdf?[REDACTED]");
    }

    [Fact]
    public void Sanitize_RedactsNonHttpSchemeCredentialsAndPasswordOnlyUrls()
    {
        var raw = "Dial failed for postgres://u:p@h/db, nats://u:p@h:4222, and redis://:onlypass@cache.internal:6379";

        var cleaned = ErrorSanitizer.Sanitize(raw);

        cleaned.Should().NotContain("u:p@");
        cleaned.Should().NotContain(":onlypass@");
        cleaned.Should().Contain("postgres://[REDACTED]@h/db");
        cleaned.Should().Contain("nats://[REDACTED]@h:4222");
        cleaned.Should().Contain("redis://[REDACTED]@cache.internal:6379");
    }

    [Fact]
    public void Sanitize_RedactsCompoundKeySecretsPlainAndJsonQuoted()
    {
        var raw = """auth failed client_secret=foo access_token=tok_xyz api_key=mykey payload={"webhook_secret":"bar","client_secret": "baz","access_token":"qux","safe":"ok"}""";

        var cleaned = ErrorSanitizer.Sanitize(raw);

        cleaned.Should().NotContain("=foo");
        cleaned.Should().NotContain("tok_xyz");
        cleaned.Should().NotContain("mykey");
        cleaned.Should().NotContain("\"bar\"");
        cleaned.Should().NotContain("\"baz\"");
        cleaned.Should().NotContain("\"qux\"");
        cleaned.Should().Contain("client_secret=[REDACTED]");
        cleaned.Should().Contain("\"webhook_secret\":\"[REDACTED]\"");
        cleaned.Should().Contain("\"client_secret\": \"[REDACTED]\"");
        cleaned.Should().Contain("\"access_token\":\"[REDACTED]\"");
        cleaned.Should().Contain("\"safe\":\"ok\"");
    }

    [Fact]
    public void Sanitize_TruncatesLongMessagesAndCollapsesNewlines()
    {
        var raw = "line1\r\nline2\n" + new string('x', 1000);

        var cleaned = ErrorSanitizer.Sanitize(raw, maxLength: 100);

        cleaned.Length.Should().BeLessOrEqualTo(100);
        cleaned.Should().EndWith("...");
        cleaned.Should().NotContain("\n").And.NotContain("\r");
    }
}
