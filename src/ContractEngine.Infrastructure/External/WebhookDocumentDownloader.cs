using System.Net;
using ContractEngine.Core.Integrations.Webhooks;
using ContractEngine.Core.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ContractEngine.Infrastructure.External;

/// <summary>
/// Streams signed-contract bytes from the URL supplied in the webhook payload. Enforces SSRF
/// protection (HTTPS-only + private/loopback/link-local/metadata IP blocking via
/// <see cref="WebhookUrlValidator"/>), manual redirect validation (max 3 hops, every redirect
/// target re-validated), response disposal, and a maximum download size ceiling.
/// </summary>
public sealed class WebhookDocumentDownloader : IWebhookDocumentDownloader
{
    public const int MaxRedirects = 3;
    public const long DefaultMaxDownloadBytes = 25L * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly ILogger<WebhookDocumentDownloader> _logger;
    private readonly WebhookUrlValidator _urlValidator;
    private readonly long _maxDownloadBytes;

    public WebhookDocumentDownloader(
        HttpClient http,
        ILogger<WebhookDocumentDownloader> logger,
        IConfiguration? configuration = null,
        WebhookUrlValidator? urlValidator = null)
    {
        _http = http;
        _logger = logger;

        var allowPrivate = IsEnabled(configuration, "WEBHOOK_ALLOW_PRIVATE_DOWNLOAD_URLS");
        _urlValidator = urlValidator ?? new WebhookUrlValidator(allowPrivateForTesting: allowPrivate);

        var configuredMax = configuration?.GetValue<long?>("MAX_REQUEST_BODY_BYTES");
        _maxDownloadBytes = configuredMax is > 0 ? configuredMax.Value : DefaultMaxDownloadBytes;
    }

    public async Task<Stream> DownloadAsync(string downloadUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            throw new ArgumentException("downloadUrl must not be empty", nameof(downloadUrl));
        }

        var currentUri = await ValidateUrlOrThrowAsync(downloadUrl, cancellationToken).ConfigureAwait(false);

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            HttpResponseMessage resp;
            try
            {
                resp = await _http.GetAsync(
                    currentUri,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(
                    "Signed-contract download connection blocked by SSRF guard: {Reason}",
                    ex.Message);
                throw new WebhookDownloadException(
                    StatusCodes.Status400BadRequest,
                    $"Signed-contract download URL blocked: {ex.Message}",
                    ex);
            }
            catch (HttpRequestException ex) when (ex.InnerException is InvalidOperationException blocked)
            {
                _logger.LogWarning(
                    "Signed-contract download connection blocked by SSRF guard: {Reason}",
                    blocked.Message);
                throw new WebhookDownloadException(
                    StatusCodes.Status400BadRequest,
                    $"Signed-contract download URL blocked: {blocked.Message}",
                    blocked);
            }

            if (IsRedirectStatus(resp.StatusCode))
            {
                var location = resp.Headers.Location;
                resp.Dispose();

                if (location is null || hop == MaxRedirects)
                {
                    _logger.LogWarning(
                        "Signed-contract download rejected redirect (hop {Hop}, hasLocation={HasLocation})",
                        hop, location is not null);
                    throw new WebhookDownloadException(
                        StatusCodes.Status400BadRequest,
                        "Signed-contract download redirect rejected.");
                }

                var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                currentUri = await ValidateUrlOrThrowAsync(nextUri.AbsoluteUri, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            if (!resp.IsSuccessStatusCode)
            {
                var statusCode = (int)resp.StatusCode;
                resp.Dispose();

                // Do NOT log the URL itself — it may contain signed credentials.
                _logger.LogWarning(
                    "Signed-contract download returned non-success status {StatusCode}",
                    statusCode);

                throw new WebhookDownloadException(
                    statusCode,
                    $"Signed-contract download returned HTTP {statusCode}");
            }

            if (resp.Content.Headers.ContentLength is { } contentLength && contentLength > _maxDownloadBytes)
            {
                resp.Dispose();
                _logger.LogWarning(
                    "Signed-contract download rejected: Content-Length {ContentLength} exceeds limit {MaxBytes}",
                    contentLength, _maxDownloadBytes);
                throw new WebhookDownloadException(
                    StatusCodes.Status413PayloadTooLarge,
                    $"Signed-contract download exceeds maximum allowed size of {_maxDownloadBytes} bytes.");
            }

            try
            {
                var inner = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                return new BoundedResponseStream(resp, inner, _maxDownloadBytes);
            }
            catch
            {
                resp.Dispose();
                throw;
            }
        }

        throw new WebhookDownloadException(
            StatusCodes.Status400BadRequest,
            "Signed-contract download exceeded maximum redirects.");
    }

    private async Task<Uri> ValidateUrlOrThrowAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            return await _urlValidator.ValidateAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning("Signed-contract download URL blocked by SSRF guard: {Reason}", ex.Message);
            throw new WebhookDownloadException(
                StatusCodes.Status400BadRequest,
                $"Signed-contract download URL blocked: {ex.Message}",
                ex);
        }
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsEnabled(IConfiguration? configuration, string key)
    {
        var raw = configuration?[key];
        return !string.IsNullOrWhiteSpace(raw) && bool.TryParse(raw.Trim(), out var parsed) && parsed;
    }

    private static class StatusCodes
    {
        public const int Status400BadRequest = 400;
        public const int Status413PayloadTooLarge = 413;
    }

    /// <summary>
    /// Wraps the upstream HTTP response stream so (1) the parent <see cref="HttpResponseMessage"/>
    /// is always disposed when the caller disposes the stream, and (2) reading past
    /// <see cref="_maxBytes"/> fails fast rather than exhausting disk or memory.
    /// </summary>
    private sealed class BoundedResponseStream : Stream
    {
        private readonly HttpResponseMessage _response;
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _totalRead;

        public BoundedResponseStream(HttpResponseMessage response, Stream inner, long maxBytes)
        {
            _response = response;
            _inner = inner;
            _maxBytes = maxBytes;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _totalRead;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            EnforceLimit(read);
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            EnforceLimit(read);
            return read;
        }

        public override async Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            EnforceLimit(read);
            return read;
        }

        private void EnforceLimit(int bytesRead)
        {
            _totalRead += bytesRead;
            if (_totalRead > _maxBytes)
            {
                throw new WebhookDownloadException(
                    StatusCodes.Status413PayloadTooLarge,
                    $"Signed-contract download exceeded maximum allowed size of {_maxBytes} bytes.");
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _response.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            _response.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
