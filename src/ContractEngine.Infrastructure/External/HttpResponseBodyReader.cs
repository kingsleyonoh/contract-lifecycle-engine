using System.Text;
using ContractEngine.Core.Observability;

namespace ContractEngine.Infrastructure.External;

/// <summary>
/// Bounded HTTP response body reader for upstream error diagnostics. Caps bytes read so a
/// misbehaving upstream returning a huge HTML/JSON error page cannot cause memory spikes, and
/// sanitizes secrets before storing the snippet in exceptions or logs.
/// </summary>
internal static class HttpResponseBodyReader
{
    internal const int DefaultMaxErrorBytes = 4096;

    internal static async Task<string?> ReadSanitizedErrorSnippetAsync(
        HttpContent? content,
        CancellationToken cancellationToken,
        int maxBytes = DefaultMaxErrorBytes)
    {
        if (content is null)
        {
            return null;
        }

        try
        {
            await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[maxBytes];
            var totalRead = 0;

            while (totalRead < maxBytes)
            {
                var read = await stream
                    .ReadAsync(buffer.AsMemory(totalRead, maxBytes - totalRead), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                totalRead += read;
            }

            if (totalRead == 0)
            {
                return null;
            }

            var raw = Encoding.UTF8.GetString(buffer, 0, totalRead);
            return ErrorSanitizer.Sanitize(raw, maxLength: 500);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
