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
        cleaned = KeyValueSecretRegex().Replace(cleaned, static match =>
        {
            var prefix = $"{match.Groups["q1"].Value}{match.Groups["key"].Value}{match.Groups["q1"].Value}{match.Groups["sep"].Value}";
            if (match.Groups["dq"].Success)
            {
                return $"{prefix}\"{Redacted}\"";
            }

            if (match.Groups["sq"].Success)
            {
                return $"{prefix}'{Redacted}'";
            }

            return $"{prefix}{Redacted}";
        });

        cleaned = cleaned.Replace("\r", " ").Replace("\n", " ").Trim();

        if (maxLength > 3 && cleaned.Length > maxLength)
        {
            return cleaned[..(maxLength - 3)] + "...";
        }

        return cleaned;
    }

    // Any URI scheme with userinfo (https://, postgres://, nats://, redis://:pass@host, etc.)
    [GeneratedRegex(@"([a-z][a-z0-9+.-]*://)([^/\s@""'<>?#]+)@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlUserInfoRegex();

    // Any URI scheme with query string (https://host/path?sig=abc, postgres://host/db?password=xyz)
    [GeneratedRegex(@"([a-z][a-z0-9+.-]*://[^\s?#""'<>]+)\?[^\s""'<>)]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlQueryRegex();

    // Bearer / Basic auth tokens
    [GeneratedRegex(@"\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    // Engine keys (cle_live_*, cle_test_*), OpenAI/Stripe-like sk-*, GitHub ghp_*, Slack xox*
    [GeneratedRegex(@"\b(?:cle_(?:live|test)_[A-Za-z0-9]+|sk-[A-Za-z0-9_\-]{12,}|ghp_[A-Za-z0-9]{20,}|xox[baprs]-[A-Za-z0-9\-]{10,})\b", RegexOptions.CultureInvariant)]
    private static partial Regex KnownApiKeyRegex();

    // Connection strings, key=value / key: value, and JSON secrets including compound keys
    // (client_secret, webhook_secret, api_key, access_token, Password=..., {"webhook_secret":"bar"}).
    [GeneratedRegex(
        @"(?<q1>[""']?)\b(?<key>[A-Za-z0-9_-]*(?:password|pwd|passphrase|api[_-]?key|secret|token|authorization|credentials?|webhook[_-]?signature))\b\k<q1>(?<sep>\s*[=:]\s*)(?:""(?<dq>(?:[^""\\]|\\.)*)""|'(?<sq>(?:[^'\\]|\\.)*)'|(?<uq>[^\s;,""'}\]]+))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretRegex();
}
