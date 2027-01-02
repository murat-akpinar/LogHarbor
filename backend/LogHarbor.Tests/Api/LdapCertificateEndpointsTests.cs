using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using LogHarbor.Core.Auth;
using LogHarbor.Core.Storage;
using LogHarbor.Tests.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LogHarbor.Tests.Api;

/// <summary>The directory's CA certificate: who may touch it, what is accepted, and that a
/// connection really is checked against it.</summary>
public sealed class LdapCertificateEndpointsTests : IAsyncLifetime
{
    private const string Url = "/api/settings/ldap/certificate";

    private readonly LogHarborApiFactory _factory = new();
    private HttpClient _admin = null!;

    private HttpClient NewClient() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

    public async Task InitializeAsync()
    {
        var anyone = NewClient();
        await anyone.PostAsJsonAsync("/api/users",
            new { username = "alice", password = "password123", role = "admin" });
        _admin = await SignedInAsync("alice");
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private async Task<HttpClient> SignedInAsync(string username)
    {
        var client = NewClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username, password = "password123" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return client;
    }

    private static byte[] Pem(params X509Certificate2[] certificates) =>
        Encoding.ASCII.GetBytes(string.Join('\n', certificates.Select(c => c.ExportCertificatePem())));

    private Task<HttpResponseMessage> UploadAsync(byte[] content) =>
        _admin.PutAsync(Url, new ByteArrayContent(content));

    private async Task UploadedAsync(byte[] content)
    {
        var response = await UploadAsync(content);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"upload answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private async Task<JsonElement[]> StoredAsync()
    {
        var response = await _admin.GetAsync(Url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return [.. body.GetProperty("certificates").EnumerateArray()];
    }

    private async Task AssertRefusedAsync(byte[] content, string reason)
    {
        var response = await UploadAsync(content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(reason, problem.GetProperty("errors").GetProperty("certificate")[0].GetString());
        Assert.Empty(await StoredAsync());
    }

    private string? StoredText(string? databasePath = null)
    {
        using var connection = databasePath is null
            ? _factory.Services.GetRequiredService<LogHarborDb>().OpenConnection()
            : new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False");
        if (databasePath is not null)
        {
            connection.Open();
        }
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = 'ldap-certificate'";
        return (string?)command.ExecuteScalar();
    }

    // --- who ---

    [Fact]
    public async Task Viewer_IsRefusedEverywhere()
    {
        await _admin.PostAsJsonAsync("/api/users",
            new { username = "bob", password = "password123", role = "viewer" });
        await AssertAllRefusedAsync(await SignedInAsync("bob"), HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Anonymous_IsRefusedEverywhere() =>
        await AssertAllRefusedAsync(NewClient(), HttpStatusCode.Unauthorized);

    private async Task AssertAllRefusedAsync(HttpClient client, HttpStatusCode expected)
    {
        using var authority = TestCertificates.Authority();
        await UploadedAsync(Pem(authority));

        Assert.Equal(expected, (await client.GetAsync(Url)).StatusCode);
        Assert.Equal(expected, (await client.PutAsync(Url, new ByteArrayContent(Pem(authority)))).StatusCode);
        Assert.Equal(expected, (await client.DeleteAsync(Url)).StatusCode);
        Assert.Single(await StoredAsync());
    }

    // --- what is accepted ---

    [Fact]
    public async Task NothingUploaded_ReadsBackAsAnEmptyList() => Assert.Empty(await StoredAsync());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PemAndDer_AreBothAcceptedAndDescribed(bool pem)
    {
        var from = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var to = new DateTimeOffset(2049, 1, 2, 3, 4, 5, TimeSpan.Zero);
        using var authority = TestCertificates.Authority("Corp Root", from, to);

        await UploadedAsync(pem ? Pem(authority) : authority.RawData);

        var stored = Assert.Single(await StoredAsync());
        Assert.Equal("CN=Corp Root", stored.GetProperty("subject").GetString());
        Assert.Equal("CN=Corp Root", stored.GetProperty("issuer").GetString());
        Assert.Equal("2020-01-02T03:04:05Z", stored.GetProperty("notBefore").GetString());
        Assert.Equal("2049-01-02T03:04:05Z", stored.GetProperty("notAfter").GetString());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(authority.RawData)),
            stored.GetProperty("sha256").GetString());
    }

    [Fact]
    public async Task RootWithItsIntermediate_IsKeptWhole()
    {
        using var root = TestCertificates.Authority("Root");
        using var intermediate = TestCertificates.Authority("Intermediate");
        await UploadedAsync(Pem(root, intermediate));
        Assert.Equal(["CN=Root", "CN=Intermediate"],
            (await StoredAsync()).Select(c => c.GetProperty("subject").GetString()));
    }

    [Fact]
    public async Task TextAroundTheCertificate_IsNotStored()
    {
        using var authority = TestCertificates.Authority();
        await UploadedAsync([.. "note to self\n"u8, .. Pem(authority), .. "\ntrailing note"u8]);
        Assert.Equal(authority.ExportCertificatePem(), StoredText()?.Trim());
    }

    [Fact]
    public async Task HostileNames_AreCleanedAndShortened()
    {
        using var authority = TestCertificates.Authority("evil\u202E\u0007" + new string('a', 1000));
        await UploadedAsync(Pem(authority));
        var subject = Assert.Single(await StoredAsync()).GetProperty("subject").GetString()!;
        Assert.DoesNotContain('\u202E', subject);
        Assert.DoesNotContain('\u0007', subject);
        Assert.Equal(256, subject.Length);
    }

    // --- what is refused ---

    [Fact]
    public Task Empty_IsRefused() => AssertRefusedAsync([], "empty");

    [Fact]
    public Task TooLarge_IsRefused() => AssertRefusedAsync(new byte[64 * 1024 + 1], "64 KB");

    [Fact]
    public Task SomethingElse_IsRefused() => AssertRefusedAsync("hello"u8.ToArray(), "not a certificate");

    [Fact]
    public async Task PrivateKeyBesideTheCertificate_IsRefused()
    {
        using var authority = TestCertificates.Authority();
        var key = authority.GetRSAPrivateKey()!.ExportPkcs8PrivateKeyPem();
        await AssertRefusedAsync([.. Pem(authority), .. Encoding.ASCII.GetBytes("\n" + key)], "private key");
    }

    [Fact]
    public async Task Pkcs12_IsRefusedAsAPrivateKey()
    {
        using var authority = TestCertificates.Authority();
        await AssertRefusedAsync(authority.Export(X509ContentType.Pkcs12), "private key");
    }

    [Fact]
    public async Task BytesAfterADerCertificate_AreRefused()
    {
        using var authority = TestCertificates.Authority();
        var key = authority.GetRSAPrivateKey()!.ExportPkcs8PrivateKey();
        await AssertRefusedAsync([.. authority.RawData, .. key], "not a certificate");
    }

    [Fact]
    public async Task Expired_IsRefused()
    {
        var now = DateTimeOffset.UtcNow;
        using var authority = TestCertificates.Authority("Old", now.AddYears(-2), now.AddDays(-1));
        await AssertRefusedAsync(Pem(authority), "expired");
    }

    [Fact]
    public async Task NotYetValid_IsRefused()
    {
        var now = DateTimeOffset.UtcNow;
        using var authority = TestCertificates.Authority("Early", now.AddDays(1), now.AddYears(1));
        await AssertRefusedAsync(Pem(authority), "not valid yet");
    }

    [Fact]
    public async Task ServerCertificate_IsRefused()
    {
        using var server = TestCertificates.NotAnAuthority();
        await AssertRefusedAsync(Pem(server), "not a CA certificate");
    }

    [Fact]
    public async Task OneBadMember_RefusesTheWholeChain()
    {
        using var authority = TestCertificates.Authority();
        using var server = TestCertificates.NotAnAuthority();
        await AssertRefusedAsync(Pem(authority, server), "not a CA certificate");
    }

    [Fact]
    public async Task DamagedSecondBlock_IsRefusedRatherThanDropped()
    {
        using var authority = TestCertificates.Authority();
        await AssertRefusedAsync(
            [.. Pem(authority), .. "\n-----BEGIN CERTIFICATE-----\nMIIB"u8], "not a certificate");
    }

    [Fact]
    public async Task ABundleOfManyAuthorities_IsRefused()
    {
        using var authority = TestCertificates.Authority();
        await AssertRefusedAsync(Pem([.. Enumerable.Repeat(authority, 6)]), "at most 5");
    }

    [Fact]
    public async Task ARefusedUpload_LeavesTheStoredOneAlone()
    {
        using var authority = TestCertificates.Authority("Kept");
        await UploadedAsync(Pem(authority));
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync("hello"u8.ToArray())).StatusCode);
        Assert.Equal("CN=Kept", Assert.Single(await StoredAsync()).GetProperty("subject").GetString());
    }

    // --- where it lives ---

    [Fact]
    public async Task Delete_RemovesIt()
    {
        using var authority = TestCertificates.Authority();
        await UploadedAsync(Pem(authority));
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync(Url)).StatusCode);
        Assert.Empty(await StoredAsync());
        Assert.Null(StoredText());
    }

    [Fact]
    public async Task LdapSettings_NeitherReturnNorReplaceIt()
    {
        using var authority = TestCertificates.Authority();
        await UploadedAsync(Pem(authority));

        var put = await _admin.PutAsJsonAsync("/api/settings/ldap",
            new { enabled = false, host = "dc01", caCertificatePem = "replaced" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        Assert.Single(await StoredAsync());
        foreach (var body in new[]
            { await put.Content.ReadAsStringAsync(), await _admin.GetStringAsync("/api/settings/ldap") })
        {
            Assert.DoesNotContain("certificatePem", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("BEGIN", body);
        }
    }

    [Fact]
    public async Task Backup_ContainsIt()
    {
        using var authority = TestCertificates.Authority();
        await UploadedAsync(Pem(authority));

        using var zip = new ZipArchive(await _admin.GetStreamAsync("/api/admin/backup"));
        var restored = Path.Combine(Path.GetTempPath(), $"logharbor-restore-{Guid.NewGuid():N}.db");
        try
        {
            zip.GetEntry("logharbor.db")!.ExtractToFile(restored);
            Assert.Equal(authority.ExportCertificatePem(), StoredText(restored)?.Trim());
        }
        finally
        {
            File.Delete(restored);
        }
    }

    // --- the connection ---

    private static FakeDirectory Directory(X509Certificate2 authority) =>
        new(new DirectoryEntry("uid=ali,dc=corp,dc=example", ("memberOf", "cn=logharbor-admin,dc=corp,dc=example")))
        {
            Certificate = TestCertificates.ForLoopback(authority),
        };

    private static object Settings(FakeDirectory directory) => new
    {
        enabled = true,
        host = "127.0.0.1",
        port = directory.Port,
        security = "ldaps",
        baseDn = "dc=corp,dc=example",
        userDnPattern = "uid={0},dc=corp,dc=example",
        adminGroup = "logharbor-admin",
    };

    private async Task<bool> TestSucceedsAsync(object? settings, byte[]? certificate = null)
    {
        var response = await _admin.PostAsJsonAsync("/api/settings/ldap/test",
            new { username = "ali", password = "password", settings, certificate });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(System.IO.Directory.GetDirectories(Path.GetTempPath(), "logharbor-ldap-ca-*"));
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("succeeded").GetBoolean();
    }

    [Fact]
    public async Task OnlyTheUploadedAuthority_IsTrusted()
    {
        using var authority = TestCertificates.Authority("Right");
        using var stranger = TestCertificates.Authority("Wrong");
        using var directory = Directory(authority);

        Assert.False(await TestSucceedsAsync(Settings(directory)), "trusted without any CA");
        await UploadedAsync(Pem(stranger));
        Assert.False(await TestSucceedsAsync(Settings(directory)), "trusted with another CA");
        await UploadedAsync(Pem(stranger, authority));
        Assert.True(await TestSucceedsAsync(Settings(directory)), "on-screen settings ignored the stored CA");

        await _admin.PutAsJsonAsync("/api/settings/ldap", Settings(directory));
        Assert.True(await TestSucceedsAsync(settings: null), "stored settings ignored the stored CA");
        await _admin.DeleteAsync(Url);
        Assert.False(await TestSucceedsAsync(Settings(directory)), "still trusted after the CA was deleted");
    }

    [Fact]
    public async Task AnUnsavedCertificate_IsTestedButNotKept()
    {
        using var authority = TestCertificates.Authority();
        using var directory = Directory(authority);

        Assert.True(await TestSucceedsAsync(Settings(directory), authority.RawData));
        Assert.Empty(await StoredAsync());
        Assert.False(await TestSucceedsAsync(Settings(directory)));
    }

    [Fact]
    public async Task AnUnsavedCertificate_IsValidatedLikeAnUpload()
    {
        using var server = TestCertificates.NotAnAuthority();
        var response = await _admin.PostAsJsonAsync("/api/settings/ldap/test",
            new { username = "ali", password = "password", certificate = Pem(server) });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("not a CA certificate", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AnUnreadableStoredCertificate_RefusesSignInAndSaysWhy()
    {
        var logs = new CapturingLoggerProvider();
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);
        using var authority = TestCertificates.Authority();
        using var directory = Directory(authority);
        await _admin.PutAsJsonAsync("/api/settings/ldap", Settings(directory));
        await UploadedAsync(Pem(authority));
        using (var connection = _factory.Services.GetRequiredService<LogHarborDb>().OpenConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE settings SET value = 'damaged' WHERE key = 'ldap-certificate'";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var login = await NewClient().PostAsJsonAsync("/api/auth/login",
            new { username = "ali", password = "password", method = "ldap" });

        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.Contains("stored CA certificate",
            Assert.Single(logs.Messages, message => message.Contains("LDAP sign-in refused")));
        Assert.Equal(HttpStatusCode.InternalServerError, (await _admin.GetAsync(Url)).StatusCode);
    }

    // --- who may test, and with what ---

    [Theory]
    [InlineData(true, HttpStatusCode.Forbidden)]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    public async Task OnlyAnAdmin_CanMakeTheServerConnect(bool viewer, HttpStatusCode expected)
    {
        using var directory = Directory("none", certificate: null);
        await _admin.PostAsJsonAsync("/api/users",
            new { username = "bob", password = "password123", role = "viewer" });
        var client = viewer ? await SignedInAsync("bob") : NewClient();

        var response = await client.PostAsJsonAsync("/api/settings/ldap/test",
            new { username = "ali", password = "password", settings = Settings(directory.Port, "none") });

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(0, directory.Connections);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)] // no settings sent, and none stored
    public async Task ATestWithoutAServer_IsRefused(string? host)
    {
        var response = await _admin.PostAsJsonAsync("/api/settings/ldap/test", new
        {
            username = "ali", password = "password", settings = host is null ? null : Settings(636, "ldaps", host),
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(problem.GetProperty("errors").TryGetProperty("host", out _));
    }

    // --- why a connection failed ---

    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static FakeDirectory Directory(string security, X509Certificate2? certificate) =>
        new(new DirectoryEntry("uid=ali,dc=corp,dc=example", ("memberOf", "cn=logharbor-admin,dc=corp,dc=example")))
        {
            Certificate = certificate,
            StartTls = security == "starttls",
        };

    private static object Settings(int port, string security, string host = "127.0.0.1") => new
    {
        enabled = true,
        host,
        port,
        security,
        baseDn = "dc=corp,dc=example",
        userDnPattern = "uid={0},dc=corp,dc=example",
        adminGroup = "logharbor-admin",
        viewerGroup = "logharbor-viewer",
    };

    private async Task<JsonElement> TestAsync(object settings, X509Certificate2? authority = null)
    {
        var response = await _admin.PostAsJsonAsync("/api/settings/ldap/test",
            new { username = "ali", password = "password", settings, certificate = authority?.RawData });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<string> RefusalAsync(object settings, X509Certificate2? authority = null)
    {
        var result = await TestAsync(settings, authority);
        Assert.False(result.GetProperty("bound").GetBoolean());
        return result.GetProperty("detail").GetString()!;
    }

    [Theory]
    [InlineData("ldaps")]
    [InlineData("starttls")]
    public async Task AnUntrustedIssuer_IsNamed(string security)
    {
        using var authority = TestCertificates.Authority("Right\u202E CA");
        using var stranger = TestCertificates.Authority("Wrong CA");
        using var directory = Directory(security, TestCertificates.ForLoopback(authority));
        var settings = Settings(directory.Port, security);

        var withoutOne = await RefusalAsync(settings);
        Assert.Contains("issued by \"CN=Right CA\"", withoutOne);
        Assert.Contains("no CA certificate is uploaded", withoutOne);
        var withAnother = await RefusalAsync(settings, stranger);
        Assert.Contains("issued by \"CN=Right CA\"", withAnother);
        Assert.Contains("does not lead to the CA certificate", withAnother);
        // the one bind StartTLS has is the anonymous one before it, one per attempt
        Assert.Equal(security == "ldaps" ? 0 : 2, directory.Operations.Count(operation => operation == 0));
    }

    // a CA that was made again under its old name: the names match and the signature does not
    [Fact]
    public async Task AnotherAuthorityOfTheSameName_IsStillNotTheIssuer()
    {
        using var authority = TestCertificates.Authority("Corp CA");
        using var renewed = TestCertificates.Authority("Corp CA");
        using var directory = Directory("ldaps", TestCertificates.ForLoopback(authority));
        Assert.Contains("does not lead to the CA certificate",
            await RefusalAsync(Settings(directory.Port, "ldaps"), renewed));
    }

    [Theory]
    [InlineData("ldaps")]
    [InlineData("starttls")]
    public async Task AnExpiredCertificate_IsSaidToBeExpired(string security)
    {
        using var authority = TestCertificates.Authority("CA", Now.AddYears(-3), Now.AddYears(1));
        using var directory = Directory(security, TestCertificates.ForServer(authority,
            names => names.AddIpAddress(IPAddress.Loopback),
            new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2025, 3, 4, 0, 0, 0, TimeSpan.Zero)));
        var detail = await RefusalAsync(Settings(directory.Port, security), authority);
        Assert.Contains("expired on 2025-03-04", detail);
        Assert.DoesNotContain("issued by", detail);
    }

    [Theory]
    [InlineData("ldaps")]
    [InlineData("starttls")]
    public async Task ACertificateForAnotherName_SaysWhichNamesItHas(string security)
    {
        using var authority = TestCertificates.Authority();
        using var directory = Directory(security, TestCertificates.ForServer(authority,
            names => { names.AddDnsName("dc01.corp.example"); names.AddIpAddress(IPAddress.Parse("192.0.2.7")); },
            Now.AddDays(-1), Now.AddDays(30)));
        var detail = await RefusalAsync(Settings(directory.Port, security), authority);
        Assert.Contains("is for dc01.corp.example, 192.0.2.7, not for 127.0.0.1", detail);
        Assert.DoesNotContain("issued by", detail);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("ldaps")]
    [InlineData("starttls")]
    public async Task AnIpv6Address_IsReachedOnItsPort_AndCheckedAgainstTheCertificate(string security)
    {
        using var authority = TestCertificates.Authority();
        FakeDirectory Listening(IPAddress named) =>
            new(IPAddress.IPv6Loopback, new DirectoryEntry("uid=ali,dc=corp,dc=example",
                ("memberOf", "cn=logharbor-admin,dc=corp,dc=example")))
            {
                Certificate = security == "none" ? null : TestCertificates.ForServer(
                    authority, names => names.AddIpAddress(named), Now.AddDays(-1), Now.AddDays(30)),
                StartTls = security == "starttls",
            };

        using var right = Listening(IPAddress.IPv6Loopback);
        var signedIn = await TestAsync(Settings(right.Port, security, "::1"), authority);
        Assert.True(signedIn.GetProperty("succeeded").GetBoolean(), signedIn.GetProperty("detail").GetString());

        if (security != "none")
        {
            using var misnamed = Listening(IPAddress.Parse("2001:db8::7"));
            Assert.Contains("is for 2001:db8::7, not for ::1",
                await RefusalAsync(Settings(misnamed.Port, security, "::1"), authority));
        }
    }

    [Theory]
    [InlineData("ldaps", "without showing a certificate")]
    [InlineData("starttls", "refused StartTLS")]
    public async Task ADirectoryWithoutACertificate_IsSaidToHaveNone(string security, string expected)
    {
        using var directory = Directory(security, certificate: null);
        var detail = await RefusalAsync(Settings(directory.Port, security));
        Assert.Contains(expected, detail);
        Assert.DoesNotContain("..", detail);
    }

    // libldap looks for the machine's own name when told "localhost", .NET for "localhost" itself
    [Fact]
    public async Task ARefusalThatCannotBeExplained_IsNotGuessedAt()
    {
        using var authority = TestCertificates.Authority();
        using var directory = Directory("ldaps", TestCertificates.ForServer(
            authority, names => names.AddDnsName("localhost"), Now.AddDays(-1), Now.AddDays(30)));
        Assert.Contains("reason is not known",
            await RefusalAsync(Settings(directory.Port, "ldaps", "localhost"), authority));
        Assert.Empty(directory.Operations);
    }

    [Theory]
    [InlineData("ldaps", "127.0.0.1")]
    [InlineData("starttls", "127.0.0.1")]
    [InlineData("ldaps", "nosuch.invalid")]
    public async Task AnUnreachableDirectory_IsNotBlamedOnTheCertificate(string security, string host)
    {
        var detail = await RefusalAsync(Settings(port: 1, security, host));
        Assert.Contains("looks like the network", detail);
        Assert.DoesNotContain("certificate", detail);
    }

    // libldap accepts an intermediate as the only trusted certificate; the explanation must not disagree
    [Fact]
    public async Task AnUploadedIntermediate_IsNotCalledTheProblem()
    {
        using var root = TestCertificates.Authority("Root");
        using var intermediate = TestCertificates.Intermediate(root, "Issuing CA");
        using var right = Directory("ldaps", TestCertificates.ForLoopback(intermediate));
        Assert.True((await TestAsync(Settings(right.Port, "ldaps"), intermediate)).GetProperty("succeeded").GetBoolean());

        using var misnamed = Directory("ldaps", TestCertificates.ForServer(
            intermediate, names => names.AddDnsName("dc02"), Now.AddHours(-1), Now.AddDays(30)));
        var detail = await RefusalAsync(Settings(misnamed.Port, "ldaps"), intermediate);
        Assert.Contains("is for dc02, not for 127.0.0.1", detail);
        Assert.DoesNotContain("issued by", detail);
    }

    [Fact]
    public async Task ADirectoryThatRefusesTheAnonymousBind_IsNotReportedAsANetworkOrTlsFailure()
    {
        const byte invalidCredentials = 49;
        using var authority = TestCertificates.Authority();
        using var directory = new FakeDirectory
        {
            Certificate = TestCertificates.ForLoopback(authority), BindResult = invalidCredentials,
        };
        Assert.Equal("the directory refused the anonymous bind that comes before the password, so the password was not sent",
            await RefusalAsync(Settings(directory.Port, "ldaps"), authority));
        Assert.Equal(1, directory.Connections);
    }

    // called directly: Test does not ask for an explanation when the directory never answered
    [Fact]
    public async Task ASilentServer_CannotHoldTheExplanationUp()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var explanation = await LdapCertificateProbe.ExplainAsync(new LdapSettings
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)silent.LocalEndpoint).Port,
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains("timed out", explanation);
    }

    // called directly: no test machine has such an address, and a directory that refuses it is not needed
    [Theory]
    [InlineData("fd00::1", true)]
    [InlineData("2a00::1", true)]
    [InlineData("::1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("dc01.invalid", false)]
    public async Task AnIpv6AddressSentAsAServerName_IsNamedAsAPossibleReason(string host, bool named)
    {
        var explanation = await LdapCertificateProbe.ExplainAsync(
            new LdapSettings { Host = host, Port = 1 }, CancellationToken.None);
        Assert.Contains("reason is not known", explanation);
        Assert.Equal(named, explanation.Contains("use the directory's DNS name", StringComparison.Ordinal));
    }

    // anyone can send a login; only an admin may cause the second connection that finds the reason
    [Theory]
    [InlineData("ldaps")]
    [InlineData("starttls")]
    public async Task ALogin_LogsThatTheCertificateIsSuspected_WithoutASecondConnection(string security)
    {
        var logs = new CapturingLoggerProvider();
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);
        using var authority = TestCertificates.Authority();
        using var directory = Directory(security, TestCertificates.ForLoopback(authority));
        await _admin.PutAsJsonAsync("/api/settings/ldap", Settings(directory.Port, security));

        var login = await NewClient().PostAsJsonAsync("/api/auth/login",
            new { username = "ali", password = "password", method = "ldap" });

        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.DoesNotContain("certificate", await login.Content.ReadAsStringAsync());
        Assert.Contains("the directory's certificate was most likely not accepted",
            Assert.Single(logs.Messages, message => message.Contains("LDAP sign-in refused")));
        Assert.Equal(1, directory.Connections);
    }

    // --- text from the directory ---

    private static bool IsHostile(char c) => char.GetUnicodeCategory(c) is UnicodeCategory.Control
        or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    [Fact]
    public async Task HostileAndCountlessGroups_AreCleanedAndCut_ButTheRoleComesFromWhatWasSent()
    {
        string[] groups =
        [
            "cn=evil\u202E\u0007\u2028x," + new string('a', 600),
            "cn=logharbor-\u202Eadmin,dc=corp,dc=example", // the admin group only once it is cleaned
            "cn=group 0,dc=corp,dc=example", // twice, as with nested groups on
            .. Enumerable.Range(0, 1200).Select(number => $"cn=group {number},dc=corp,dc=example"),
            "cn=logharbor-viewer,dc=corp,dc=example", // past the cap
        ];
        using var directory = new FakeDirectory(new DirectoryEntry(
            "uid=ali,dc=corp,dc=example", [.. groups.Select(group => ("memberOf", group))]));

        var result = await TestAsync(Settings(directory.Port, "none"));

        Assert.Equal("viewer", result.GetProperty("role").GetString());
        var shown = result.GetProperty("groups").EnumerateArray().Select(group => group.GetString()!).ToList();
        Assert.Equal("cn=evilx," + new string('a', 503), shown[0]);
        Assert.Equal("cn=logharbor-admin,dc=corp,dc=example", shown[1]);
        Assert.Equal(1000, shown.Count);
        Assert.Equal(203, result.GetProperty("groupsOmitted").GetInt32());
    }

    [Fact]
    public async Task HostileErrorText_ReachesNeitherTheScreenNorTheLog()
    {
        const byte insufficientAccess = 50, unwillingToPerform = 53;
        var logs = new CapturingLoggerProvider();
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);
        var wrong = new List<string>();
        foreach (var (security, bind, search) in new (string, byte, byte)[]
            { ("none", unwillingToPerform, 0), ("none", 0, insufficientAccess), ("starttls", 0, 0) })
        {
            using var directory = new FakeDirectory
            {
                BindResult = bind,
                SearchResult = search,
                Diagnostic = "no\u202E\u0007\nfail: FORGED LINE" + new string('x', 5000),
            };
            var detail = (await TestAsync(Settings(directory.Port, security))).GetProperty("detail").GetString()!;
            await _admin.PutAsJsonAsync("/api/settings/ldap", Settings(directory.Port, security));
            await NewClient().PostAsJsonAsync("/api/auth/login",
                new { username = "ali", password = "password", method = "ldap" });
            var logged = logs.Messages.Last(message => message.Contains("LDAP sign-in refused"));
            wrong.AddRange(new[] { detail, logged }.Where(text => text.Any(IsHostile) || text.Length > 1100)
                .Select(text => $"{security}/{bind}/{search}, {text.Length} characters: {text[..Math.Min(150, text.Length)]}"));
        }
        Assert.Empty(wrong);
    }

    // --- nested groups that cannot be read ---

    [Theory]
    [InlineData("other", null, "in none of the configured groups (2 membership(s) found); nested groups")]
    [InlineData("logharbor-viewer", "viewer", "Nested groups could not all be read for ali")]
    [InlineData("logharbor-admin", "admin", null)] // no group could add anything, so nothing to log
    public async Task UnreadableNestedGroups_AreReportedToTheAdmin_AndLoggedWhenTheyCouldMatter(
        string directGroup, string? role, string? logged)
    {
        const byte unwillingToPerform = 53;
        var logs = new CapturingLoggerProvider();
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);
        using var directory = new FakeDirectory(new DirectoryEntry(
            "uid=ali,dc=corp,dc=example", ("memberOf", $"cn={directGroup},dc=corp,dc=example")))
        {
            HealthyPages = 0,
            NestedResult = unwillingToPerform,
            NestedGroups = ["cn=secret project,dc=corp,dc=example"],
            Diagnostic = "no\u202E\nfail: FORGED LINE",
        };
        var settings = new
        {
            enabled = true, host = "127.0.0.1", port = directory.Port, security = "none",
            baseDn = "dc=corp,dc=example", userDnPattern = "uid={0},dc=corp,dc=example",
            adminGroup = "logharbor-admin", viewerGroup = "logharbor-viewer", nestedGroups = true,
        };

        var result = await TestAsync(settings);
        Assert.Equal(role, result.GetProperty("role").GetString());
        var problem = result.GetProperty("nestedGroupsProblem").GetString()!;
        Assert.Contains("53", problem);
        Assert.DoesNotContain(problem, IsHostile);

        await _admin.PutAsJsonAsync("/api/settings/ldap", settings);
        var login = await NewClient().PostAsJsonAsync("/api/auth/login",
            new { username = "ali", password = "password", method = "ldap" });
        Assert.Equal(role is null ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, login.StatusCode);
        Assert.DoesNotContain("ested", await login.Content.ReadAsStringAsync());
        var lines = logs.Messages.Where(message => message.Contains("ested groups")).ToList();
        if (logged is null)
        {
            Assert.Empty(lines);
            return;
        }
        var line = Assert.Single(lines);
        Assert.Contains(logged, line);
        Assert.Contains(problem, line);
        Assert.DoesNotContain("secret project", line);
    }

    // the directory chooses how many certificates it shows, and each expired one adds a reason
    [Fact]
    public async Task ALongChain_DoesNotMakeTheExplanationLong()
    {
        var (from, to) = (Now.AddYears(-2), Now.AddYears(-1));
        var chain = new X509Certificate2Collection(TestCertificates.Authority(new string('r', 200), from, to));
        for (var depth = 0; depth < 12; depth++)
        {
            chain.Add(TestCertificates.Intermediate(chain[^1], $"{depth}{new string('i', 200)}", from, to));
        }
        using var directory = new FakeDirectory
        {
            Certificate = TestCertificates.ForServer(
                chain[^1], names => names.AddIpAddress(IPAddress.Loopback), from, to),
            Issuers = chain,
        };

        var detail = await RefusalAsync(Settings(directory.Port, "ldaps"));

        Assert.Contains("expired on", detail);
        Assert.InRange(detail.Length, 1, 1200);
    }

    // --- whether a success proves anything ---

    [Theory]
    [InlineData("ldaps", true)]
    [InlineData("starttls", true)]
    [InlineData("none", false)]
    public async Task ASignIn_SaysWhetherTheCertificateWasChecked(string security, bool expected)
    {
        using var authority = TestCertificates.Authority();
        using var directory = Directory(security, security == "none" ? null : TestCertificates.ForLoopback(authority));
        var result = await TestAsync(Settings(directory.Port, security), authority);
        Assert.True(result.GetProperty("succeeded").GetBoolean());
        Assert.Equal(expected, result.GetProperty("certificateVerified").GetBoolean());
    }

    // .NET keeps its own copy of the environment, so libldap in this process goes on checking
    [Theory]
    [InlineData("never")]
    [InlineData("ALLOW")]
    [InlineData("nonsense")] // libldap skips a value it does not know, and a file may then decide
    public async Task AProcessStartedWithoutChecking_SaysSo_WhateverTheCheckboxSays(string requirement)
    {
        using var authority = TestCertificates.Authority();
        using var directory = Directory("ldaps", TestCertificates.ForLoopback(authority));
        var before = Environment.GetEnvironmentVariable("LDAPTLS_REQCERT");
        Environment.SetEnvironmentVariable("LDAPTLS_REQCERT", requirement);
        try
        {
            var result = await TestAsync(Settings(directory.Port, "ldaps"), authority);
            Assert.True(result.GetProperty("succeeded").GetBoolean());
            Assert.False(result.GetProperty("certificateVerified").GetBoolean());
        }
        finally
        {
            Environment.SetEnvironmentVariable("LDAPTLS_REQCERT", before);
        }
    }

    // unset, an ldap.conf or .ldaprc could switch the check off without LogHarbor knowing
    [Theory]
    [InlineData(null, "demand")]
    [InlineData("allow", "allow")]
    public void Startup_RequiresACheck_UnlessTheOperatorChose(string? chosen, string expected)
    {
        var before = Environment.GetEnvironmentVariable("LDAPTLS_REQCERT");
        Environment.SetEnvironmentVariable("LDAPTLS_REQCERT", chosen);
        try
        {
            using var factory = new LogHarborApiFactory();
            factory.CreateClient().Dispose();
            Assert.Equal(expected, Environment.GetEnvironmentVariable("LDAPTLS_REQCERT"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LDAPTLS_REQCERT", before);
        }
    }
}
