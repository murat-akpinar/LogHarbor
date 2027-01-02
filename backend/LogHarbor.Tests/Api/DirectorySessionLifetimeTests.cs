using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LogHarbor.Api.Endpoints;
using LogHarbor.Core.Auth;
using LogHarbor.Core.Storage;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LogHarbor.Tests.Api;

/// <summary>
/// A directory principal's role is whatever the directory said at sign-in, and LogHarbor cannot
/// ask again — it binds as the person signing in and keeps no password, so re-reading group
/// membership would need a stored service credential this product does not have. The session
/// expiring is therefore the entire mechanism by which somebody removed from the admin group
/// stops being an admin here.
///
/// <para>Which is why it has to actually expire. The cookie scheme slides, so before this the
/// window was not seven days, it was forever: any open tab renewed the ticket past its own
/// deadline, and a revoked admin kept the role for as long as they left a page open.</para>
/// </summary>
public sealed class DirectorySessionLifetimeTests : IAsyncLifetime
{
    private readonly LogHarborApiFactory _factory = new();
    private readonly StubDirectory _directory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _client = _factory
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                services.AddSingleton<ILdapAuthenticator>(_directory)))
            .CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        await _factory.Services.GetRequiredService<ISettingsStore>().SaveLdapSettingsAsync(new LdapSettings
        {
            Enabled = true,
            Host = "directory.test",
            Port = 389,
            Security = LdapSecurity.None,
            BaseDn = "dc=test,dc=local",
            UserDnPattern = "uid={0},ou=users,dc=test,dc=local",
        });
        _factory.Services.GetRequiredService<LogHarbor.Api.Auth.AuthService>().Invalidate();
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private async Task<System.Net.Http.Headers.HttpResponseHeaders> LoginAsync(object body)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers;
    }

    private static string SessionCookie(System.Net.Http.Headers.HttpResponseHeaders headers) =>
        Assert.Single(headers.GetValues("Set-Cookie"), c => c.StartsWith("logharbor_session="));

    [Fact]
    public async Task ADirectorySession_CarriesADeadline()
    {
        var headers = await LoginAsync(new { username = "alice", password = "whatever", method = "ldap" });

        var cookie = SessionCookie(headers);
        var expires = System.Text.RegularExpressions.Regex.Match(cookie, @"expires=([^;]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        Assert.True(expires.Success, $"no expiry on a directory session: {cookie}");

        var deadline = DateTimeOffset.Parse(expires.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var window = deadline - DateTimeOffset.UtcNow;
        // the configured working day, give or take the time this test took to run
        Assert.InRange(
            window,
            AuthEndpoints.DirectorySessionLifetime - TimeSpan.FromMinutes(5),
            AuthEndpoints.DirectorySessionLifetime + TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task ALocalSession_IsLeftAlone()
    {
        // straight into the store: enabling LDAP above turned authentication on, so POST
        // /api/users would need a session, and the session is what this test is about
        await _factory.Services.GetRequiredService<IUserStore>()
            .CreateAsync("bob", "password123", UserRole.Admin, mustChangePassword: false);

        var headers = await LoginAsync(new { username = "bob", password = "password123" });

        // a browser-session cookie, as before: a local account's revocation is the users table,
        // which lands on the next request, so there is nothing here for a deadline to buy
        Assert.DoesNotContain("expires=", SessionCookie(headers), StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? cookie, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie.Split(';')[0]);
        }
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return await _client.SendAsync(request);
    }

    private static readonly object LdapOff = new { enabled = false };

    [Fact]
    public async Task TurningLdapOff_EndsDirectorySessionsOnTheNextRequest_AndNoOthers()
    {
        await _factory.Services.GetRequiredService<IUserStore>()
            .CreateAsync("bob", "password123", UserRole.Admin, mustChangePassword: false);
        var alice = SessionCookie(await LoginAsync(new { username = "alice", password = "whatever", method = "ldap" }));
        var bob = SessionCookie(await LoginAsync(new { username = "bob", password = "password123" }));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/signals", alice)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/settings/ldap", bob, LdapOff)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/signals", alice)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/signals", bob)).StatusCode);
    }

    private static readonly object LdapOn = new
    {
        enabled = true,
        host = "directory.test",
        port = 389,
        security = "none",
        baseDn = "dc=test,dc=local",
        userDnPattern = "uid={0},ou=users,dc=test,dc=local",
        adminGroup = "logharbor-admin",
    };

    /// <summary>Off and on again is how an operator cuts everybody off. No request comes from the
    /// old session in between, so nothing but the server can know that it ended. A save that leaves
    /// LDAP on ends nobody's session.</summary>
    [Fact]
    public async Task LdapOffAndOnAgain_DoesNotBringOldDirectorySessionsBack()
    {
        await _factory.Services.GetRequiredService<IUserStore>()
            .CreateAsync("bob", "password123", UserRole.Admin, mustChangePassword: false);
        var bob = SessionCookie(await LoginAsync(new { username = "bob", password = "password123" }));
        var credentials = new { username = "alice", password = "whatever", method = "ldap" };
        var old = SessionCookie(await LoginAsync(credentials));

        await SaveLdapAsync(LdapOff);
        await SaveLdapAsync(LdapOn);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/signals", old)).StatusCode);

        var fresh = SessionCookie(await LoginAsync(credentials));
        await SaveLdapAsync(LdapOn);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/signals", fresh)).StatusCode);

        // the stamp decides who is let in, so it stays on the server
        var shown = await (await SendAsync(HttpMethod.Get, "/api/settings/ldap", bob)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("stamp", shown, StringComparison.OrdinalIgnoreCase);

        async Task SaveLdapAsync(object settings) => Assert.Equal(
            HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, "/api/settings/ldap", bob, settings)).StatusCode);
    }

    /// <summary>With no local account, LDAP is all that keeps authentication on: saving it as off
    /// opened every page to anyone who could reach the port.</summary>
    [Fact]
    public async Task TurningLdapOff_WithNoLocalAdmin_IsRefused_AndTheServerStaysClosed()
    {
        var alice = SessionCookie(await LoginAsync(new { username = "alice", password = "whatever", method = "ldap" }));

        var refused = await SendAsync(HttpMethod.Put, "/api/settings/ldap", alice, LdapOff);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Get, "/api/signals", cookie: null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/signals", alice)).StatusCode);
    }

    /// <summary>The name alone does not say whose password it is: the directory's alice and a local
    /// alice are two people as far as LogHarbor knows.</summary>
    [Fact]
    public async Task ADirectorySession_CannotChangeThePasswordOfTheLocalAccountWithItsName()
    {
        const string localPassword = "password123";
        await _factory.Services.GetRequiredService<IUserStore>()
            .CreateAsync("alice", localPassword, UserRole.Viewer, mustChangePassword: false);
        var directory = SessionCookie(await LoginAsync(new { username = "alice", password = "whatever", method = "ldap" }));

        var refused = await SendAsync(HttpMethod.Post, "/api/auth/password", directory,
            new { currentPassword = localPassword, newPassword = "another-password" });

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("application/problem+json", refused.Content.Headers.ContentType?.MediaType);
        // no new cookie: this stays the directory's session, with the role the directory gave it
        Assert.False(refused.Headers.Contains("Set-Cookie"));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/users", directory)).StatusCode);
        await LoginAsync(new { username = "alice", password = localPassword });
    }

    /// <summary>A wrong password gets the same answer, or the endpoint would tell the two apart.</summary>
    [Fact]
    public async Task ADirectorySession_IsRefusedBeforeAnyPasswordIsChecked()
    {
        await _factory.Services.GetRequiredService<IUserStore>()
            .CreateAsync("alice", "password123", UserRole.Viewer, mustChangePassword: false);
        var directory = SessionCookie(await LoginAsync(new { username = "alice", password = "whatever", method = "ldap" }));

        var refused = await SendAsync(HttpMethod.Post, "/api/auth/password", directory,
            new { currentPassword = "not-the-password", newPassword = "another-password" });

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task Status_SaysWhereTheSessionCameFrom_AndNothingToAnAnonymousCaller()
    {
        // same name and role, so neither can be what the answer is taken from
        await _factory.Services.GetRequiredService<IUserStore>()
            .CreateAsync("alice", "password123", UserRole.Admin, mustChangePassword: false);
        var directory = SessionCookie(await LoginAsync(new { username = "alice", password = "whatever", method = "ldap" }));
        var local = SessionCookie(await LoginAsync(new { username = "alice", password = "password123" }));

        Assert.Equal("ldap", await SourceAsync(directory));
        Assert.Equal("local", await SourceAsync(local));
        Assert.Null(await SourceAsync(cookie: null));

        async Task<string?> SourceAsync(string? cookie)
        {
            var status = await (await SendAsync(HttpMethod.Get, "/api/auth/status", cookie))
                .Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(status.TryGetProperty("source", out var source), "no source in the status");
            return source.GetString();
        }
    }

    private sealed class StubDirectory : ILdapAuthenticator
    {
        public Task<LdapAuthResult> AuthenticateAsync(
            LdapSettings settings, string username, string password,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(LdapAuthResult.Success(
                UserRole.Admin, ["cn=logharbor-admin,ou=groups,dc=test,dc=local"]));

        public Task<IReadOnlyList<LdapAuthResult>> TestAsync(
            LdapSettings settings, string username, string password,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
