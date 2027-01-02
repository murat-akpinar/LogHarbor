using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LogHarbor.Core.Auth;
using LogHarbor.Core.Storage;
using LogHarbor.Tests.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LogHarbor.Tests.Api;

/// <summary>A second and a third directory server: what is stored, tested, logged and shown.</summary>
public sealed class LdapSpareServersTests : IAsyncLifetime
{
    private const string Url = "/api/settings/ldap";

    private const byte InvalidCredentials = 49;

    private static readonly DirectoryEntry Ali =
        new("uid=ali,dc=corp,dc=example", ("memberOf", "cn=logharbor-admin,dc=corp,dc=example"));

    private readonly LogHarborApiFactory _factory = new();
    private readonly CapturingLoggerProvider _logs = new();
    private HttpClient _admin = null!;

    private HttpClient NewClient() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

    public async Task InitializeAsync()
    {
        _admin = NewClient();
        await _admin.PostAsJsonAsync("/api/users", new { username = "alice", password = "password123", role = "admin" });
        var login = await _admin.PostAsJsonAsync("/api/auth/login", new { username = "alice", password = "password123" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(_logs);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private static Dictionary<string, object?> Body(string host, int port, params string?[]? spares)
    {
        var body = new Dictionary<string, object?>
        {
            ["enabled"] = true, ["host"] = host, ["port"] = port, ["security"] = "none",
            ["baseDn"] = "dc=corp,dc=example", ["userDnPattern"] = "uid={0},dc=corp,dc=example",
            ["adminGroup"] = "logharbor-admin",
        };
        if (spares is not null)
        {
            body["spareHosts"] = spares;
        }
        return body;
    }

    private async Task<string[]> SavedAsync(Dictionary<string, object?> body)
    {
        var put = await _admin.PutAsJsonAsync(Url, body);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var read = await SparesAsync();
        Assert.Equal(read, Spares(await put.Content.ReadFromJsonAsync<JsonElement>()));
        return read;
    }

    private static string[] Spares(JsonElement settings) =>
        [.. settings.GetProperty("spareHosts").EnumerateArray().Select(host => host.GetString()!)];

    private async Task<string[]> SparesAsync() => Spares(await _admin.GetFromJsonAsync<JsonElement>(Url));

    // --- storing ---

    [Fact]
    public async Task Spares_AreTrimmed_AndGapsAreClosed()
    {
        Assert.Equal(["dc02", "dc03"], await SavedAsync(Body("dc01", 636, " dc02 ", "dc03")));
        Assert.Equal(["dc03"], await SavedAsync(Body("dc01", 636, " ", "dc03")));
        Assert.Equal(["dc03"], await SavedAsync(Body("dc01", 636, null, "dc03")));
        Assert.Empty(await SavedAsync(Body("dc01", 636, "", "")));
    }

    // as maxDatabaseBytes: a client that does not know the field must not drop what somebody set
    [Fact]
    public async Task AClientThatDoesNotKnowTheField_KeepsTheStoredSpares()
    {
        await SavedAsync(Body("dc01", 636, "dc02"));
        Assert.Equal(["dc02"], await SavedAsync(Body("dc09", 636, spares: null)));
        Assert.Empty(await SavedAsync(Body("dc09", 636, [])));
    }

    [Theory]
    [InlineData("spareHosts[0]", "one DNS name", "dc02 dc03", "")]
    [InlineData("spareHosts[1]", "one DNS name", "", "dc02,dc03")]
    [InlineData("spareHosts[1]", "one DNS name", "dc02", "ldaps://dc03")]
    [InlineData("spareHosts[0]", "already", "DC01", "")]
    [InlineData("spareHosts[1]", "already", "dc02", "Dc02")]
    [InlineData("spareHosts", "two", "dc02", "dc03", "dc04")]
    public async Task AWrongName_IsRefusedOnItsOwnField_OnSaveAndTest(string field, string message, params string[] spares)
    {
        var body = Body("dc01", 636, spares);
        foreach (var response in new[]
        {
            await _admin.PutAsJsonAsync(Url, body),
            await _admin.PostAsJsonAsync($"{Url}/test", new { username = "ali", password = "password", settings = body }),
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = Assert.Single((await response.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("errors").EnumerateObject());
            Assert.Equal(field, error.Name);
            Assert.Contains(message, error.Value[0].GetString());
        }
        Assert.Empty(await SparesAsync());
    }

    private async Task StoreTextAsync(string json)
    {
        using var connection = _factory.Services.GetRequiredService<LogHarborDb>().OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO settings (key, value) VALUES ('ldap', @value)";
        command.Parameters.AddWithValue("@value", json);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task SettingsStoredBeforeThereWereSpares_KeepSigningIn()
    {
        using var directory = new FakeDirectory(Ali);
        await StoreTextAsync($$"""
            {"enabled":true,"host":"127.0.0.1","port":{{directory.Port}},"security":"none","baseDn":"dc=corp,dc=example",
             "upnSuffix":"","userDnPattern":"uid={0},dc=corp,dc=example","adminGroup":"logharbor-admin",
             "viewerGroup":"logharbor-viewer","nestedGroups":false,"allowInvalidCertificate":false,"usesDnBind":true}
            """);
        Assert.Empty(await SparesAsync());
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(NewClient())).StatusCode);
        Assert.DoesNotContain(_logs.Messages, message => message.Contains("LDAP sign-in"));
    }

    // --- signing in ---

    private static Task<HttpResponseMessage> SignInAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/auth/login", new { username = "ali", password = "password", method = "ldap" });

    [Fact]
    public async Task AddingASpare_SignsNobodyOut()
    {
        using var directory = new FakeDirectory(Ali);
        await SavedAsync(Body("127.0.0.1", directory.Port));
        var ali = NewClient();
        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(ali)).StatusCode);

        await SavedAsync(Body("127.0.0.1", directory.Port, "127.0.0.2"));

        Assert.Equal(HttpStatusCode.OK, (await ali.GetAsync(Url)).StatusCode);
    }

    [Fact]
    public async Task TheLog_NamesTheServerThatAnsweredAndTheOneThatFailed()
    {
        using var second = new FakeDirectory(IPAddress.Parse("127.0.0.2"), Ali);
        await SavedAsync(Body("127.0.0.1", second.Port, "127.0.0.2")); // nothing listens on the first

        Assert.Equal(HttpStatusCode.OK, (await SignInAsync(NewClient())).StatusCode);

        var line = Assert.Single(_logs.Messages, message => message.Contains("LDAP sign-in"));
        Assert.Contains("ali", line);
        Assert.Contains("answered by 127.0.0.2", line);
        Assert.Contains("127.0.0.1: LDAP error 81", line);
    }

    [Fact]
    public async Task ARefusal_IsLoggedPerServer_Cleaned_AndTellsTheCallerNothing()
    {
        using var second = new FakeDirectory(IPAddress.Parse("127.0.0.2"), Ali)
        {
            PasswordResult = 53, Diagnostic = "no\u202E\nfail: FORGED LINE",
        };
        await SavedAsync(Body("127.0.0.1", second.Port, "127.0.0.2"));

        var login = await SignInAsync(NewClient());

        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.DoesNotContain("127.0.0", await login.Content.ReadAsStringAsync());
        var line = Assert.Single(_logs.Messages, message => message.Contains("LDAP sign-in refused"));
        Assert.Contains("127.0.0.1: LDAP error 81", line);
        Assert.Contains("127.0.0.2: ", line);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\u202E', line);
    }

    // --- the Test button ---

    private async Task<JsonElement> TestAsync(Dictionary<string, object?> settings, byte[]? certificate = null)
    {
        var response = await _admin.PostAsJsonAsync($"{Url}/test",
            new { username = "ali", password = "password", settings, certificate });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Test_OfOneServer_AnswersAsBefore()
    {
        using var directory = new FakeDirectory(Ali);
        Assert.False((await TestAsync(Body("127.0.0.1", directory.Port))).TryGetProperty("servers", out _));
    }

    [Fact]
    public async Task Test_ShowsEveryServer_AndWhatASignInWouldGet()
    {
        using var second = new FakeDirectory(IPAddress.Parse("127.0.0.2"), Ali) { PasswordResult = InvalidCredentials };
        using var third = new FakeDirectory(IPAddress.Parse("127.0.0.3"), second.Port, Ali);

        var result = await TestAsync(Body("127.0.0.1", second.Port, "127.0.0.2", "127.0.0.3"));

        Assert.Equal("the directory rejected the credentials", result.GetProperty("detail").GetString());
        var servers = result.GetProperty("servers").EnumerateArray().ToList();
        Assert.Equal(["127.0.0.1", "127.0.0.2", "127.0.0.3"], servers.Select(server => server.GetProperty("host").GetString()));
        Assert.Contains("LDAP error 81", servers[0].GetProperty("detail").GetString());
        Assert.Equal([false, false, true], servers.Select(server => server.GetProperty("passwordWithheld").GetBoolean()));
        Assert.Empty(third.Passwords);
    }

    [Fact]
    public async Task Test_ExplainsTheCertificateOfEachServer()
    {
        using var authority = TestCertificates.Authority();
        FakeDirectory Server(int number, int port, int named) => new(IPAddress.Parse($"127.0.0.{number}"), port, Ali)
        {
            Certificate = TestCertificates.ForServer(authority, names => names.AddIpAddress(IPAddress.Parse($"127.0.0.{named}")),
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)),
        };
        using var first = Server(1, 0, named: 1);
        using var second = Server(2, first.Port, named: 1);
        var body = Body("127.0.0.1", first.Port, "127.0.0.2");
        body["security"] = "ldaps";

        var result = await TestAsync(body, authority.RawData);

        Assert.True(result.GetProperty("succeeded").GetBoolean());
        var servers = result.GetProperty("servers").EnumerateArray().ToList();
        Assert.True(servers[0].GetProperty("succeeded").GetBoolean());
        Assert.Contains("is for 127.0.0.1, not for 127.0.0.2", servers[1].GetProperty("detail").GetString());
    }
}
