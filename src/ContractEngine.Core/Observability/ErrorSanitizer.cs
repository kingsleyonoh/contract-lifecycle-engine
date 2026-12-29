using System.Text.RegularExpressions;

namespace ContractEngine.Core.Observability;

/// <summary>
/// Redacts secrets, credentials, API keys, signed URL query strings, and connection-string
/// passwords from diagnostic error messages before they are persisted to database columns (e.g.
/// <c>extraction_jobs.error_message</c>) or written to logs/API envelopes.
/// </summary>
public static partial class ErrorSanitizer
{
    public const string Redacted = "[REDACTED]";
    public const int DefaultMaxLength = 500;

    /// <summary>
    /// Scrubs common secret patterns from <paramref name="message"/>, normalises line breaks,
    /// and truncates to <paramref name="maxLength"/> characters.
    /// </summary>
    public static string Sanitize(string? message, int maxLength = DefaultMaxLength)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        var cleaned = message;
        cleaned = UrlUserInfoRegex().Replace(cleaned, "$1[REDACTED]@");
        cleaned = UrlQueryRegex().Replace(cleaned, "$1?[REDACTED]");
        cleaned = BearerTokenRegex().Replace(cleaned, "$1 [REDACTED]");
        cleaned = KnownApiKeyRegex().Replace(cleaned, Redacted);
        cleaned = KeyValueSecretRegex().Replace(cleaned, "$1$2[REDACTED]");

        cleaned = cleaned.Replace("\r", " ").Replace("\n", " ").Trim();

        if (maxLength > 3 && cleaned.Length > maxLength)
        {
            return cleaned[..(maxLength - 3)] + "...";
        }

        return cleaned;
    }

    // https://user:pass@host -> https://[REDACTED]@host
    [GeneratedRegex(@"(https?://)([^/\s@]+)@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlUserInfoRegex();

    // https://host/path?sig=abc&token=xyz -> https://host/path?[REDACTED]
    [GeneratedRegex(@"(https?://[^\s?#]+)\?[^\s""'<>)]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlQueryRegex();

    // Bearer / Basic auth tokens
    [GeneratedRegex(@"\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    // Engine keys (cle_live_*, cle_test_*), OpenAI/Stripe-like sk-*, GitHub ghp_*, Slack xox*
    [GeneratedRegex(@"\b(?:cle_(?:live|test)_[A-Za-z0-9]+|sk-[A-Za-z0-9_\-]{12,}|ghp_[A-Za-z0-9]{20,}|xox[baprs]-[A-Za-z0-9\-]{10,})\b", RegexOptions.CultureInvariant)]
    private static partial Regex KnownApiKeyRegex();

    // Connection strings and key=value / key: value secrets (Password=..., api_key=..., etc.)
    [GeneratedRegex(
        @"\b(password|pwd|api[_-]?key|x-api-key|x-tenant-api-key|x-webhook-signature|secret|token|authorization|credential)\b(\s*[=:]\s*)([^\s;,""'}\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();
}
