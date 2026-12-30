using System.Net;
using System.Text;
using Citus.Platform.Core.Webhooks;
using Microsoft.Extensions.Options;

namespace Citus.Platform.Infrastructure.Http;

/// <summary>
/// Outbound webhook HTTP client. Redirects are disabled at the handler level;
/// connect timeout is 5s and total send/read timeout is bounded by
/// <see cref="WebhookUrlGuardOptions.TimeoutSeconds"/> (default 10s).
/// </summary>
public sealed class HttpWebhookClient : IWebhookHttpClient
{
    private readonly HttpClient _client;
    private readonly WebhookUrlGuardOptions _options;

    public HttpWebhookClient(HttpClient client, IOptions<WebhookUrlGuardOptions> options)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options?.Value ?? new WebhookUrlGuardOptions();
    }

    public async Task<WebhookHttpResponse> PostAsync(
        Uri uri,
        IReadOnlyDictionary<string, string> headers,
        string rawBody,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_options.TimeoutSeconds, 1, 60)));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(rawBody, Encoding.UTF8, "application/json"),
            };
            foreach (var (name, value) in headers)
            {
                if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                request.Headers.TryAddWithoutValidation(name, value);
            }

            using var response = await _client.SendAsync(request, timeout.Token);
            var excerpt = await ReadExcerptAsync(response, timeout.Token);
            return new WebhookHttpResponse((int)response.StatusCode, excerpt, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new WebhookHttpResponse(null, null, "Webhook request timed out.");
        }
        catch (HttpRequestException ex)
        {
            return new WebhookHttpResponse(null, null, ex.Message);
        }
    }

    private static async Task<string?> ReadExcerptAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.Content is null)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[WebhookDispatcherEngine.MaxResponseExcerptLength];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        return read == 0 ? null : Encoding.UTF8.GetString(buffer, 0, read);
    }
}
