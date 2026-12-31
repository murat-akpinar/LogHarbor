using System.Text;
using LogHarbor.Core.Alerting;

namespace LogHarbor.Api.Alerting;

public sealed class HttpWebhookSender : IWebhookSender
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly IHttpClientFactory _httpClientFactory;

    public HttpWebhookSender(IHttpClientFactory httpClientFactory) => _httpClientFactory = httpClientFactory;

    public async Task<string?> SendAsync(string url, string jsonPayload, CancellationToken cancellationToken = default)
    {
        var client = _httpClientFactory.CreateClient(nameof(HttpWebhookSender));
        client.Timeout = Timeout;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json"),
            };
            // headers only: the status is all that is used, and the receiver decides how long the body is
            using var response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return DescribeFailure((int)response.StatusCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException)
        {
            return $"webhook call failed: {ex.Message}";
        }
    }

    private static string? DescribeFailure(int status) => status switch
    {
        >= 200 and < 300 => null,
        >= 300 and < 400 => $"webhook answered HTTP {status}; redirects are not followed, enter the final address",
        _ => $"webhook answered HTTP {status}",
    };
}
