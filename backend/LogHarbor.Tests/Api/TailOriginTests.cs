using System.Net;

namespace LogHarbor.Tests.Api;

/// <summary>
/// SameSite looks at the site and ignores the port, and WebSockets have no CORS: a page of another
/// application on this host could open the live tail with the visitor's cookie and read every log.
/// </summary>
public sealed class TailOriginTests : IDisposable
{
    private readonly LogHarborApiFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private async Task<HttpStatusCode> OpenAsync(string host, string? origin, string? fetchSite)
    {
        var socket = _factory.Server.CreateWebSocketClient();
        socket.ConfigureRequest = request =>
        {
            request.Host = new Microsoft.AspNetCore.Http.HostString(host);
            if (origin is not null)
            {
                request.Headers.Origin = origin;
            }
            if (fetchSite is not null)
            {
                request.Headers["Sec-Fetch-Site"] = fetchSite;
            }
        };
        try
        {
            using var opened = await socket.ConnectAsync(new Uri("ws://localhost/hubs/tail"), CancellationToken.None);
            return HttpStatusCode.SwitchingProtocols;
        }
        catch (InvalidOperationException refused) when (refused.Message.Contains("403"))
        {
            return HttpStatusCode.Forbidden;
        }
    }

    [Theory]
    [InlineData("http://192.168.1.50:3000", null)] // another application on the same host
    [InlineData("http://evil.example", null)]
    [InlineData("null", null)] // a sandboxed frame or a local file
    [InlineData("http://192.168.1.50:5000", "same-site")]
    [InlineData(null, "cross-site")]
    public async Task APageFromAnotherOrigin_IsRefused(string? origin, string? fetchSite)
    {
        Assert.Equal(HttpStatusCode.Forbidden, await OpenAsync("192.168.1.50:5000", origin, fetchSite));
    }

    [Theory]
    [InlineData("192.168.1.50:5000", "http://192.168.1.50:5000", null)]
    [InlineData("logs.example", "https://logs.example", null)] // TLS ends at the proxy
    [InlineData("Logs.Example", "https://logs.example", null)]
    [InlineData("127.0.0.1:5000", "https://logs.example", "same-origin")] // a proxy that rewrites Host
    [InlineData("192.168.1.50:5000", null, null)] // not a browser
    public async Task ItsOwnPage_AndOtherClients_StillConnect(string host, string? origin, string? fetchSite)
    {
        Assert.Equal(HttpStatusCode.SwitchingProtocols, await OpenAsync(host, origin, fetchSite));
    }

    [Fact]
    public async Task TheOtherTransports_AreRefusedToo()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/hubs/tail/negotiate?negotiateVersion=1");
        request.Headers.Add("Origin", "http://localhost:3000");

        Assert.Equal(HttpStatusCode.Forbidden, (await _factory.CreateClient().SendAsync(request)).StatusCode);
    }
}
