using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LogHarbor.Tests.Api;

/// <summary>
/// A page of another application on this host sends the visitor's cookie. CORS keeps the answers from
/// it, but a request that needs no preflight is still carried out.
/// </summary>
public sealed class ApiOriginTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly LogHarborApiFactory _factory = new(adminPassword: Password);
    private readonly HttpClient _client;

    public ApiOriginTests() => _client = _factory.CreateClient();

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<HttpStatusCode> SendAsync(
        HttpMethod method, string path, string? origin, string? fetchSite, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }
        if (fetchSite is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        }
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    private Task<HttpStatusCode> LoginAsync(string? origin = null) => SendAsync(
        HttpMethod.Post, "/api/auth/login", origin, null,
        JsonContent.Create(new { username = "admin", password = Password }));

    [Theory]
    [InlineData("http://localhost:3000", null)] // plain HTTP: the browser sends no verdict
    [InlineData("https://localhost:3000", "same-site")]
    public async Task AnotherPage_CannotSignTheVisitorOut(string origin, string? fetchSite)
    {
        Assert.Equal(HttpStatusCode.OK, await LoginAsync());

        Assert.Equal(HttpStatusCode.Forbidden,
            await SendAsync(HttpMethod.Post, "/api/auth/logout", origin, fetchSite));

        Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Get, "/api/signals", null, null));
    }

    // an <img> carries no Origin, so over plain HTTP this one cannot be told apart
    [Fact]
    public async Task AnotherPage_CannotStartABackup_WhereTheBrowserNamesTheSite()
    {
        Assert.Equal(HttpStatusCode.OK, await LoginAsync());

        Assert.Equal(HttpStatusCode.Forbidden,
            await SendAsync(HttpMethod.Get, "/api/admin/backup", null, "same-site"));
    }

    [Fact]
    public async Task AnotherPage_CannotUseUpTheVisitorsLoginAttempts()
    {
        for (var attempt = 0; attempt < LogHarborApiFactory.LoginRateLimitPerMinute; attempt++)
        {
            Assert.Equal(HttpStatusCode.Forbidden, await LoginAsync("http://localhost:3000"));
        }

        Assert.Equal(HttpStatusCode.OK, await LoginAsync());
    }

    [Theory]
    [InlineData("http://localhost", null)]
    [InlineData("http://localhost:5173", "same-origin")] // the dev server rewrites Host
    public async Task ItsOwnPage_StillSignsOut(string origin, string? fetchSite)
    {
        Assert.Equal(HttpStatusCode.OK, await LoginAsync("http://localhost"));

        Assert.Equal(HttpStatusCode.NoContent,
            await SendAsync(HttpMethod.Post, "/api/auth/logout", origin, fetchSite));
    }

    // a key authorizes ingestion, not the cookie: a web application may send its own logs
    [Fact]
    public async Task Ingestion_IsNotRefusedForItsOrigin()
    {
        Assert.Equal(HttpStatusCode.OK, await LoginAsync());
        var created = await _client.PostAsJsonAsync("/api/apikeys", new { title = "web app" });
        var key = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        using var content = new StringContent("""{"@t":"2027-01-01T10:00:00Z","@mt":"hello"}""");
        content.Headers.Add("X-Seq-ApiKey", key);

        Assert.Equal(HttpStatusCode.Created, await SendAsync(
            HttpMethod.Post, "/api/events/raw", "http://localhost:3000", "same-site", content));
    }
}
