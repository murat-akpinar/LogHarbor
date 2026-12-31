using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using LogHarbor.Api.Auth;
using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Api;

public sealed class UserEndpointsTests : IDisposable
{
    private readonly LogHarborApiFactory _factory = new();

    private HttpClient NewClient() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

    public void Dispose() => _factory.Dispose();

    private static async Task LoginAsync(HttpClient client, string username, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { username, password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static Task<HttpResponseMessage> CreateUserAsync(
        HttpClient client, string username, string password, string role) =>
        client.PostAsJsonAsync("/api/users", new { username, password, role });

    [Fact]
    public async Task Bootstrap_FirstUserMustBeAdmin_AndEnablesAuth()
    {
        var client = NewClient();

        // no users yet: the API is open and the first account must be an admin
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/users")).StatusCode);
        var viewerFirst = await CreateUserAsync(client, "eve", "password123", "viewer");
        Assert.Equal(HttpStatusCode.BadRequest, viewerFirst.StatusCode);

        var adminFirst = await CreateUserAsync(client, "alice", "password123", "admin");
        Assert.Equal(HttpStatusCode.Created, adminFirst.StatusCode);

        // auth is now on: the same (cookieless-session) client is locked out until it logs in
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/users")).StatusCode);
        await LoginAsync(client, "alice", "password123");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/users")).StatusCode);
    }

    [Fact]
    public async Task CreatedUser_ComesBackWithoutItsSessionStamp()
    {
        var created = await CreateUserAsync(NewClient(), "alice", "password123", "admin");

        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("alice", body.GetProperty("username").GetString());
        Assert.False(body.TryGetProperty("sessionStamp", out _));
    }

    [Fact]
    public async Task Viewer_IsReadOnly_AndCannotManageUsers()
    {
        var admin = NewClient();
        Assert.Equal(HttpStatusCode.Created, (await CreateUserAsync(admin, "alice", "password123", "admin")).StatusCode);
        await LoginAsync(admin, "alice", "password123");
        Assert.Equal(HttpStatusCode.Created, (await CreateUserAsync(admin, "bob", "password123", "viewer")).StatusCode);

        var viewer = NewClient();
        await LoginAsync(viewer, "bob", "password123");

        // reads and filter validation stay available
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/events")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/signals")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await viewer.PostAsJsonAsync("/api/query/validate", new { filter = "@Level = 'Error'" })).StatusCode);

        // mutations and user management are admin-only
        Assert.Equal(HttpStatusCode.Forbidden,
            (await viewer.PostAsJsonAsync("/api/signals", new { title = "x", filter = "@Level = 'Error'" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await CreateUserAsync(viewer, "mallory", "password123", "admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await viewer.PutAsJsonAsync("/api/settings/archive",
                new { compressAfterDays = 1, hydrationKeepDays = 1, retentionDays = 1 })).StatusCode);
    }

    [Fact]
    public async Task LastAdmin_CannotBeDeleted()
    {
        var admin = NewClient();
        var created = await CreateUserAsync(admin, "alice", "password123", "admin");
        var adminId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
        await LoginAsync(admin, "alice", "password123");

        var blocked = await admin.DeleteAsync($"/api/users/{adminId}");
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);

        // with a second admin present the first one can go
        Assert.Equal(HttpStatusCode.Created, (await CreateUserAsync(admin, "carol", "password123", "admin")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{adminId}")).StatusCode);
    }

    /// <summary>
    /// Two admins removing each other at the same moment both saw two admins and both succeeded, and
    /// a server with no accounts has no login. The accounts go straight into the store so the gate
    /// still counts none and both requests reach the endpoint. Repeated, because it is a race.
    /// </summary>
    [Fact]
    public async Task LastAdmin_SurvivesTwoDeletesAtTheSameMoment()
    {
        const int rounds = 25;
        var client = NewClient();
        var store = _factory.Services.GetRequiredService<IUserStore>();
        var auth = _factory.Services.GetRequiredService<AuthService>();
        for (var round = 0; round < rounds; round++)
        {
            auth.Invalidate();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/signals")).StatusCode);
            var alice = await store.CreateAsync("alice", "password123", UserRole.Admin);
            var carol = await store.CreateAsync("carol", "password123", UserRole.Admin);

            await Task.WhenAll(
                client.DeleteAsync($"/api/users/{alice.Id}"), client.DeleteAsync($"/api/users/{carol.Id}"));

            var left = Assert.Single(await store.ListAsync());
            await store.DeleteAsync(left.Id);
        }
    }

    /// <summary>
    /// Regression: identity and role ride in the cookie and nothing re-checked that the account
    /// still existed, so a deleted user kept working — with their original role — for the life of
    /// the cookie: seven days, renewed indefinitely by an open tab. Firing someone did not lock
    /// them out.
    /// </summary>
    [Fact]
    public async Task DeletedUser_LosesAccessOnTheNextRequest()
    {
        var admin = NewClient();
        Assert.Equal(HttpStatusCode.Created, (await CreateUserAsync(admin, "alice", "password123", "admin")).StatusCode);
        await LoginAsync(admin, "alice", "password123");
        var created = await CreateUserAsync(admin, "bob", "password123", "viewer");
        var bobId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();

        var bob = NewClient();
        await LoginAsync(bob, "bob", "password123");
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync("/api/events")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{bobId}")).StatusCode);

        // same cookie, still unexpired, now worthless
        Assert.Equal(HttpStatusCode.Unauthorized, (await bob.GetAsync("/api/events")).StatusCode);
        // and the surviving admin is unaffected
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/events")).StatusCode);
    }

    [Theory]
    [InlineData("", "password123", "admin")]
    [InlineData("bad name", "password123", "admin")]
    [InlineData("alice", "short", "admin")]
    [InlineData("alice", "password123", "root")]
    public async Task Create_InvalidInput_Returns400(string username, string password, string role)
    {
        var client = NewClient();

        var response = await CreateUserAsync(client, username, password, role);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_DuplicateUsername_Returns400()
    {
        var client = NewClient();
        Assert.Equal(HttpStatusCode.Created, (await CreateUserAsync(client, "alice", "password123", "admin")).StatusCode);
        await LoginAsync(client, "alice", "password123");

        var duplicate = await CreateUserAsync(client, "ALICE", "password456", "viewer");

        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
    }
    // asked for 2026-08-01: a person who has signed in should be in this list, with the date,
    // and a directory sign-in should be marked as one
    [Fact]
    public async Task List_RecordsWhenEachAccountLastSignedIn()
    {
        var client = NewClient();
        Assert.Equal(HttpStatusCode.Created, (await CreateUserAsync(client, "alice", "password123", "admin")).StatusCode);
        await LoginAsync(client, "alice", "password123");
        Assert.Equal(HttpStatusCode.Created, (await CreateUserAsync(client, "bob", "password123", "viewer")).StatusCode);

        var users = await ListUsersAsync(client);
        var alice = users.Single(user => user.GetProperty("username").GetString() == "alice");
        var bob = users.Single(user => user.GetProperty("username").GetString() == "bob");

        Assert.Equal("local", alice.GetProperty("source").GetString());
        var stamp = alice.GetProperty("lastLoginAt").GetString();
        Assert.False(string.IsNullOrEmpty(stamp));
        // the stamp is the sign-in, not the account: it has to be at or after the creation
        Assert.True(string.CompareOrdinal(stamp, alice.GetProperty("createdAt").GetString()) >= 0);
        // bob has an account and has never used it, which is a different thing from having no row
        Assert.Equal(JsonValueKind.Null, bob.GetProperty("lastLoginAt").ValueKind);
    }

    [Fact]
    public async Task List_DoesNotStampAnythingForARejectedPassword()
    {
        var client = NewClient();
        Assert.Equal(HttpStatusCode.Created, (await CreateUserAsync(client, "alice", "password123", "admin")).StatusCode);
        await LoginAsync(client, "alice", "password123");
        var signedIn = (await ListUsersAsync(client))[0].GetProperty("lastLoginAt").GetString();

        var refused = await client.PostAsJsonAsync("/api/auth/login", new { username = "alice", password = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        Assert.Equal(signedIn, (await ListUsersAsync(client))[0].GetProperty("lastLoginAt").GetString());
    }

    private static async Task<List<JsonElement>> ListUsersAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/users");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<List<JsonElement>>())!;
    }
}
