using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LogHarbor.Tests.Api;

/// <summary>
/// What a refused ingestion request writes to the server log. It needs no key, so everything on
/// that line is text anybody who can reach the port chose.
/// </summary>
public sealed class IngestRejectionLoggingTests : IDisposable
{
    private readonly LogHarborApiFactory _factory = new();
    private readonly CapturingLoggerProvider _logs = new();
    private readonly HttpClient _client;

    public IngestRejectionLoggingTests()
    {
        _client = _factory.CreateClient();
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(_logs);
    }

    private async Task<string> RejectedLineAsync(string path, string? forwardedFor = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        if (forwardedFor is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(request)).StatusCode);
        return Assert.Single(_logs.Messages, message => message.Contains("Ingestion rejected"));
    }

    [Fact]
    public async Task OverlongForwardedFor_IsCutInTheLogAndInTheStoredRow()
    {
        var line = await RejectedLineAsync("/api/events/raw", new string('9', 20_000));

        Assert.True(line.Length < 500, $"log line was {line.Length} characters");
        var stats = await _client.GetFromJsonAsync<JsonElement>("/api/stats/ingest-rejections");
        var client = Assert.Single(stats.GetProperty("rejections").EnumerateArray()).GetProperty("lastClient").GetString()!;
        Assert.True(client.Length <= 200, $"stored client was {client.Length} characters");
    }

    [Fact]
    public async Task OverlongPath_IsCutInTheLog()
    {
        var line = await RejectedLineAsync("/v1/" + new string('a', 5_000));

        Assert.True(line.Length < 500, $"log line was {line.Length} characters");
    }

    [Fact]
    public async Task EncodedNewlineInThePath_CannotForgeALogLine()
    {
        var line = await RejectedLineAsync("/v1/logs%0Afail:%20forged%20entry");

        Assert.DoesNotContain('\n', line);
    }

    public void Dispose() => _factory.Dispose();
}
