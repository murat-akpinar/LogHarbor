using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LogHarbor.Core.Auth;
using LogHarbor.Core.Storage;
using LogHarbor.Tests.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LogHarbor.Tests.Api;

public sealed class LdapSettingsEndpointsTests : IAsyncLifetime
{
    private readonly LogHarborApiFactory _factory = new();
    private HttpClient _admin = null!;

    private HttpClient NewClient() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

    public async Task InitializeAsync()
    {
        _admin = NewClient();
        var created = await _admin.PostAsJsonAsync("/api/users",
            new { username = "alice", password = "password123", role = "admin" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var login = await _admin.PostAsJsonAsync("/api/auth/login",
            new { username = "alice", password = "password123" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private static Dictionary<string, object?> Valid() => new()
    {
        ["enabled"] = true,
        ["host"] = "192.168.1.132",
        ["port"] = 389,
        ["security"] = "starttls",
        ["baseDn"] = "dc=test,dc=local",
        ["userDnPattern"] = "uid={0},ou=users,dc=test,dc=local",
        ["adminGroup"] = "logharbor-admin",
        ["viewerGroup"] = "logharbor-viewer",
        ["nestedGroups"] = false,
    };

    [Fact]
    public async Task Unconfigured_ReadsBackDisabled()
    {
        var settings = await _admin.GetFromJsonAsync<JsonElement>("/api/settings/ldap");
        Assert.False(settings.GetProperty("enabled").GetBoolean());
        // the defaults the card starts from, so an operator does not have to know the names
        Assert.Equal("logharbor-admin", settings.GetProperty("adminGroup").GetString());
        Assert.Equal("logharbor-viewer", settings.GetProperty("viewerGroup").GetString());
    }

    [Fact]
    public async Task Saved_ReadsBack()
    {
        var put = await _admin.PutAsJsonAsync("/api/settings/ldap", Valid());
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var settings = await _admin.GetFromJsonAsync<JsonElement>("/api/settings/ldap");
        Assert.True(settings.GetProperty("enabled").GetBoolean());
        Assert.Equal("192.168.1.132", settings.GetProperty("host").GetString());
        Assert.Equal("uid={0},ou=users,dc=test,dc=local", settings.GetProperty("userDnPattern").GetString());
    }

    /// <summary>Nothing about the directory is stored that could leak — the response must never
    /// grow a password field, however the feature evolves.</summary>
    [Fact]
    public async Task Response_CarriesNoSecret()
    {
        await _admin.PutAsJsonAsync("/api/settings/ldap", Valid());
        var body = await _admin.GetStringAsync("/api/settings/ldap");
        Assert.DoesNotContain("password", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", body, StringComparison.OrdinalIgnoreCase);
    }

    // a half-filled card saved with the feature off is someone still typing; refusing it
    // throws their work away for no gain
    [Fact]
    public async Task Disabled_SavesWithoutTheRequiredFields()
    {
        var response = await _admin.PutAsJsonAsync("/api/settings/ldap",
            new Dictionary<string, object?> { ["enabled"] = false, ["host"] = "" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("host", "")]
    [InlineData("baseDn", "")]
    public async Task Enabled_RequiresTheConnectionFields(string field, string value)
    {
        var body = Valid();
        body[field] = value;
        var response = await _admin.PutAsJsonAsync("/api/settings/ldap", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(field, await response.Content.ReadAsStringAsync());
    }

    // with neither there is nothing to bind as, and every sign-in fails identically
    [Fact]
    public async Task Enabled_RequiresAUpnSuffixOrADnPattern()
    {
        var body = Valid();
        body["userDnPattern"] = "";
        body["upnSuffix"] = "";
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _admin.PutAsJsonAsync("/api/settings/ldap", body)).StatusCode);
    }

    [Fact]
    public async Task UpnSuffixAlone_IsEnough()
    {
        var body = Valid();
        body["userDnPattern"] = "";
        body["upnSuffix"] = "corp.example";
        Assert.Equal(HttpStatusCode.OK,
            (await _admin.PutAsJsonAsync("/api/settings/ldap", body)).StatusCode);
    }

    [Fact]
    public async Task DnPatternWithoutThePlaceholder_IsRejected()
    {
        var body = Valid();
        body["userDnPattern"] = "uid=admin,ou=users,dc=test,dc=local";
        var response = await _admin.PutAsJsonAsync("/api/settings/ldap", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("{0}", await response.Content.ReadAsStringAsync());
    }

    // both blank means no directory user can ever earn a role, so a correct password still
    // answers 401 — the most confusing way to misconfigure this
    [Fact]
    public async Task Enabled_WithNoGroupsAtAll_IsRejected()
    {
        var body = Valid();
        body["adminGroup"] = "";
        body["viewerGroup"] = "";
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _admin.PutAsJsonAsync("/api/settings/ldap", body)).StatusCode);
    }

    [Fact]
    public async Task UnknownSecurity_IsRejected()
    {
        var body = Valid();
        body["security"] = "tls-ish";
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _admin.PutAsJsonAsync("/api/settings/ldap", body)).StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    public async Task PortOutOfRange_IsRejected(int port)
    {
        var body = Valid();
        body["port"] = port;
        Assert.Equal(HttpStatusCode.BadRequest,
            (await _admin.PutAsJsonAsync("/api/settings/ldap", body)).StatusCode);
    }

    /// <summary>It describes somebody else's infrastructure — the directory host, the base DN and
    /// the name of the group that grants admin — which a read-only account has no use for.</summary>
    [Fact]
    public async Task Viewer_CannotReadOrWriteIt()
    {
        Assert.Equal(HttpStatusCode.Created, (await _admin.PostAsJsonAsync("/api/users",
            new { username = "bob", password = "password123", role = "viewer" })).StatusCode);
        var viewer = NewClient();
        await viewer.PostAsJsonAsync("/api/auth/login", new { username = "bob", password = "password123" });

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/settings/ldap")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await viewer.PutAsJsonAsync("/api/settings/ldap", Valid())).StatusCode);
        // the archive settings stay readable, so this is a deliberate difference and not a
        // blanket lockout that happened to catch LDAP too
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/settings/archive")).StatusCode);
    }

    /// <summary>Status has to advertise it before anyone has signed in, or the login page cannot
    /// know whether to offer the directory tab.</summary>
    [Fact]
    public async Task Status_ReportsWhetherLdapIsOffered()
    {
        var anonymous = NewClient();
        var before = await anonymous.GetFromJsonAsync<JsonElement>("/api/auth/status");
        Assert.False(before.GetProperty("ldapEnabled").GetBoolean());

        await _admin.PutAsJsonAsync("/api/settings/ldap", Valid());

        var after = await anonymous.GetFromJsonAsync<JsonElement>("/api/auth/status");
        Assert.True(after.GetProperty("ldapEnabled").GetBoolean());
    }

    [Theory]
    [InlineData("security", "ldap+tls")]
    [InlineData("port", 70000)]
    public async Task Test_RefusesAConnectionItDoesNotKnow_BeforeAnyPasswordIsSent(string field, object value)
    {
        var settings = Valid();
        settings["host"] = "127.0.0.1";
        settings["port"] = 1;
        settings[field] = value;
        var response = await _admin.PostAsJsonAsync("/api/settings/ldap/test",
            new { username = "ali", password = "password", settings });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _));
    }

    // arrays and not theories: every case of a theory would start a server of its own
    private static readonly string[] HostsThatAreRefused =
    [
        "ldaps://dc01.corp.local:636", "ldap://dc01", "dc01:636", "10.0.0.5:636", "dc01/", "dc01/dc=corp", "admin@dc01",
        "dc01 dc02", "dc01,dc02", "dc01\tdc02", "dc01\ndc02", "dc01\0", "dc01?x", "dc01#x", "dc01%20dc02", "*.corp.local",
        // .NET reads both as an IPv6 address and drops the port without a word
        "[2001:db8::1]:636", "[2001:db8::1]",
        // libldap cannot take a zone
        "fe80::1%eth0", "fe80::1%1", "2001:db8::1/64", "2001:db8::1::2",
        // .NET and the resolver read these as some other IPv4 address, or as a name that cannot exist
        "1", "0x7f.1", "010.0.0.1", "256.1.1.1", "10.0.0.5.", "1.2.3.4.5",
        // libldap compares the final dot with the certificate too, so TLS could never work
        "dc01.corp.local.", "dc..corp", ".corp", "dc01..", "-dc01", "d\u00e701.corp", new string('a', 64), Name(254),
    ];

    /// <summary>A host name of this many characters, in labels of 49.</summary>
    private static string Name(int length) =>
        string.Join('.', Enumerable.Repeat(new string('a', 49), 5)) + "." + new string('b', length - 250);

    private async Task<HttpResponseMessage> TestHostAsync(object? settings) =>
        await _admin.PostAsJsonAsync("/api/settings/ldap/test",
            new { username = "ali", password = "password", settings });

    private static async Task AssertHostRefusedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        var message = problem.GetProperty("errors").GetProperty("host")[0].GetString();
        Assert.Contains("one DNS name or IP address", message);
        Assert.Contains("port", message);
    }

    [Fact]
    public Task AHostThatIsNotOneNameOrAddress_IsRefusedOnSaveAndTest() =>
        Assert.AllAsync(HostsThatAreRefused, async host =>
        {
            var body = Valid();
            body["host"] = host;
            await AssertHostRefusedAsync(await _admin.PutAsJsonAsync("/api/settings/ldap", body));
            await AssertHostRefusedAsync(await TestHostAsync(body));
            Assert.Equal("", (await _admin.GetFromJsonAsync<JsonElement>("/api/settings/ldap"))
                .GetProperty("host").GetString());
        });

    private static readonly string[] HostsThatAreAccepted =
    [
        "dc01", "dc01.corp.local", "dc_01.corp.local", "DC01.Corp.Local", "1dc", "xn--d01-1la.corp",
        "10.0.0.5", "2001:db8::1", "2001:DB8:0:0:0:0:0:1", "::1", "::ffff:10.0.0.5", Name(253),
    ];

    [Fact]
    public Task OneNameOrAddress_IsSavedAsTyped() =>
        Assert.AllAsync(HostsThatAreAccepted, async host =>
        {
            var body = Valid();
            body["host"] = $" {host} ";
            Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync("/api/settings/ldap", body)).StatusCode);
            Assert.Equal(host, (await _admin.GetFromJsonAsync<JsonElement>("/api/settings/ldap"))
                .GetProperty("host").GetString());
        });

    private Task StoreAsync(LdapSettings settings) =>
        _factory.Services.GetRequiredService<ISettingsStore>().SaveLdapSettingsAsync(settings);

    private static LdapSettings Stored(string host, int port) => new()
    {
        Enabled = true, Host = host, Port = port, Security = "none", BaseDn = "dc=corp,dc=example",
        UserDnPattern = "uid={0},dc=corp,dc=example",
    };

    private async Task<HttpStatusCode> SignInAsync() => (await NewClient().PostAsJsonAsync("/api/auth/login",
        new { username = "ali", password = "password", method = "ldap" })).StatusCode;

    // saved before hosts were checked; the library takes a port that is part of the host and ignores the other
    [Fact]
    public async Task AStoredHostThatWouldBeRefusedToday_StillSignsIn_AndLdapCanBeSwitchedOff()
    {
        using var directory = new FakeDirectory(new DirectoryEntry("uid=ali,dc=corp,dc=example",
            ("memberOf", "cn=logharbor-admin,dc=corp,dc=example")));
        var host = $"127.0.0.1:{directory.Port}";
        await StoreAsync(Stored(host, port: 1));

        Assert.Equal(HttpStatusCode.OK, await SignInAsync());

        await AssertHostRefusedAsync(await TestHostAsync(null));
        var body = Valid();
        body["host"] = host;
        await AssertHostRefusedAsync(await _admin.PutAsJsonAsync("/api/settings/ldap", body));
        body["enabled"] = false;
        Assert.Equal(HttpStatusCode.OK, (await _admin.PutAsJsonAsync("/api/settings/ldap", body)).StatusCode);
    }

    // the library refuses a list itself, by throwing
    [Fact]
    public async Task AStoredListOfServers_RefusesTheSignIn_InsteadOfFailing()
    {
        await StoreAsync(Stored("127.0.0.1 127.0.0.2", port: 1));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync());
    }
}
