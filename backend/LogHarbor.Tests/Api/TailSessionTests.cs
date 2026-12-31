using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using LogHarbor.Core.Events;

namespace LogHarbor.Tests.Api;

/// <summary>
/// The gate checks the session when a live-tail connection opens, and one connection stays open for
/// days. Nothing asked again, so somebody whose account was deleted kept reading every new log line.
/// </summary>
public sealed class TailSessionTests : IAsyncLifetime
{
    private const string Password = "password123";
    private const string Received = "received";
    private const string Closed = "closed";
    private const string StillOpen = "still open";
    private static readonly TimeSpan OutcomeTimeout = TimeSpan.FromSeconds(30);

    private readonly LogHarborApiFactory _factory = new();
    private readonly List<HubConnection> _connections = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var connection in _connections)
        {
            await connection.DisposeAsync();
        }
        _factory.Dispose();
    }

    private static HttpClient NewClient(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

    private static async Task<long> CreateUserAsync(HttpClient client, string username, string role)
    {
        var response = await client.PostAsJsonAsync("/api/users", new { username, password = Password, role });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    /// <summary>Signs in and returns the session cookie as a request header value.</summary>
    private static async Task<string> LoginAsync(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { username, password = Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("logharbor_session=")).Split(';')[0];
    }

    private static async Task IngestAsync(HttpClient admin)
    {
        var key = await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "tail" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/events/raw")
        {
            Content = new StringContent(
                """{"@t":"2026-07-13T10:00:00Z","@m":"after the change"}""", Encoding.UTF8, "application/vnd.serilog.clef"),
        };
        request.Headers.Add("X-LogHarbor-ApiKey", key.GetProperty("token").GetString());
        (await admin.SendAsync(request)).EnsureSuccessStatusCode();
    }

    /// <summary>Tails everything; the returned call answers what happened to the connection first.
    /// WebSockets, as browsers do: the other transports send the cookie again with every ping.</summary>
    private async Task<Func<Task<string>>> TailAsync(WebApplicationFactory<Program> app, string? cookie)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, "hubs/tail"), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var socket = app.Server.CreateWebSocketClient();
                    socket.ConfigureRequest = request => request.Headers.Cookie = cookie;
                    return await socket.ConnectAsync(context.Uri, cancellationToken);
                };
            })
            .Build();
        _connections.Add(connection);

        var outcomes = Channel.CreateUnbounded<string>();
        connection.On<IReadOnlyList<Event>>("EventsArrived", _ => outcomes.Writer.TryWrite(Received));
        connection.Closed += _ =>
        {
            outcomes.Writer.TryWrite(Closed);
            return Task.CompletedTask;
        };
        await connection.StartAsync();
        await connection.InvokeAsync("Subscribe", (string?)null);

        return async () =>
        {
            using var timeout = new CancellationTokenSource(OutcomeTimeout);
            try
            {
                return await outcomes.Reader.ReadAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                return StillOpen;
            }
        };
    }

    [Fact]
    public async Task DeletedAccount_ReceivesNothingMore_AndOthersStillDo()
    {
        var admin = NewClient(_factory);
        await CreateUserAsync(admin, "alice", "admin");
        var aliceCookie = await LoginAsync(admin, "alice");
        var bobId = await CreateUserAsync(admin, "bob", "viewer");
        var bob = await TailAsync(_factory, await LoginAsync(NewClient(_factory), "bob"));
        var alice = await TailAsync(_factory, aliceCookie);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{bobId}")).StatusCode);
        await IngestAsync(admin);

        Assert.Equal(Closed, await bob());
        Assert.Equal(Received, await alice());
    }

    [Fact]
    public async Task ChangedPassword_EndsTheTailOpenedUnderTheOldOne()
    {
        var admin = NewClient(_factory);
        await CreateUserAsync(admin, "alice", "admin");
        var tail = await TailAsync(_factory, await LoginAsync(admin, "alice"));

        var changed = await admin.PostAsJsonAsync(
            "/api/auth/password", new { currentPassword = Password, newPassword = "another-password" });
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        await IngestAsync(admin);

        Assert.Equal(Closed, await tail());
    }

    [Fact]
    public async Task AnonymousTail_EndsWhenAuthenticationIsTurnedOn()
    {
        var admin = NewClient(_factory);
        var tail = await TailAsync(_factory, cookie: null);

        await CreateUserAsync(admin, "alice", "admin");
        await LoginAsync(admin, "alice");
        await IngestAsync(admin);

        Assert.Equal(Closed, await tail());
    }

    /// <summary>Nothing is ingested here: the deadline has to close the connection by itself.</summary>
    [Fact]
    public async Task ExpiredSession_ClosesTheTail()
    {
        var app = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.PostConfigure<CookieAuthenticationOptions>(
                CookieAuthenticationDefaults.AuthenticationScheme,
                options => options.ExpireTimeSpan = TimeSpan.FromSeconds(8))));
        var admin = NewClient(app);
        await CreateUserAsync(admin, "alice", "admin");
        var tail = await TailAsync(app, await LoginAsync(admin, "alice"));

        Assert.Equal(Closed, await tail());
    }
}
