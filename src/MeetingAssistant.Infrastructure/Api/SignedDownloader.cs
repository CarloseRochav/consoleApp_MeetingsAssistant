using MeetingAssistant.Core.Abstractions;

namespace MeetingAssistant.Infrastructure.Api;

/// <summary>
/// <see cref="ISignedDownloader"/> por HTTP, sólo en memoria. El enlace es una credencial: un fallo se
/// contesta con null, sin la excepción (su texto puede traer la URL).
/// </summary>
public sealed class SignedDownloader(HttpClient http) : ISignedDownloader
{
    public async Task<byte[]?> DownloadAsync(string url, int maxBytes, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback)) return null;

        try
        {
            using HttpResponseMessage response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes) return null;

            await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var output = new MemoryStream();
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (output.Length + read > maxBytes) return null;
                output.Write(buffer, 0, read);
            }

            return output.ToArray();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return null;
        }
    }
}