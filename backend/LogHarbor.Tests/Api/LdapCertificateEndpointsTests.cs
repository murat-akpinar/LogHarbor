using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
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
}
