using System.Diagnostics;
using System.Net;
using LogHarbor.Core.Auth;

namespace LogHarbor.Tests.Auth;

/// <summary>Two or three servers of one directory: 127.0.0.1, .2 and .3 on the same port.</summary>
public sealed class LdapFailoverTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const byte InvalidCredentials = 49;

    private static readonly DirectoryEntry Ali =
        new("uid=ali,dc=corp,dc=example", ("memberOf", "cn=logharbor-admin,dc=corp,dc=example"));

    private static IPAddress Address(int number) => IPAddress.Parse($"127.0.0.{number}");

    private static LdapSettings Settings(FakeDirectory first, int servers = 2, string security = LdapSecurity.None) =>
        LdapSilentDirectoryTests.Settings(first, security) with
        {
            SpareHosts = [.. Enumerable.Range(2, servers - 1).Select(number => $"{Address(number)}")],
        };

    private static Task<LdapAuthResult> SignInAsync(LdapSettings settings) =>
        new LdapAuthenticator().AuthenticateAsync(settings, "ali", "password");

    private static void AssertAnsweredBySecond(LdapAuthResult result, string reason)
    {
        Assert.True(result.Succeeded, result.Failure);
        Assert.Equal("127.0.0.2", result.Server);
        Assert.StartsWith("127.0.0.1: ", Assert.Single(result.Unreachable));
        Assert.Contains(reason, result.Unreachable[0]);
    }

    // --- the next one is asked ---

    [Fact]
    public async Task AClosedPort_MovesOn()
    {
        var first = new FakeDirectory();
        var settings = Settings(first);
        first.Dispose();
        using var second = new FakeDirectory(Address(2), settings.Port, Ali);
        AssertAnsweredBySecond(await SignInAsync(settings), "LDAP error 81");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SilenceBeforeThePassword_MovesOn(bool atTheAnonymousBind)
    {
        using var first = new FakeDirectory(Ali).FallSilent(atTheAnonymousBind ? Silence.AtBind : Silence.FromAccept);
        using var second = new FakeDirectory(Address(2), first.Port, Ali);
        var clock = Stopwatch.StartNew();
        AssertAnsweredBySecond(await SignInAsync(Settings(first)), "did not answer in time");
        Assert.InRange(clock.Elapsed.TotalSeconds, 2.5, 5);
        Assert.Empty(first.Passwords);
    }

    [Theory]
    [InlineData(LdapSecurity.Ldaps)]
    [InlineData(LdapSecurity.StartTls)]
    public async Task EachServer_IsCheckedAgainstItsOwnName(string security)
    {
        using var authority = TestCertificates.Authority();
        FakeDirectory Server(int number, int port, int named) => new(Address(number), port, Ali)
        {
            StartTls = security == LdapSecurity.StartTls,
            Certificate = TestCertificates.ForServer(authority, names => names.AddIpAddress(Address(named)),
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)),
        };
        using var first = Server(1, 0, named: 2);
        using var second = Server(2, first.Port, named: 2);
        using var third = Server(3, first.Port, named: 1);
        var settings = Settings(first, 2, security) with { CaCertificatePem = authority.ExportCertificatePem() };

        var result = await SignInAsync(settings);
        AssertAnsweredBySecond(result, "TLS failed");
        Assert.True(result.CertificateVerified);

        var refused = await SignInAsync(settings with { SpareHosts = ["127.0.0.3"] });
        Assert.False(refused.Bound);
        Assert.Contains("TLS failed", refused.Failure);
        Assert.Empty(first.Passwords);
        Assert.Empty(third.Passwords);
    }

    [Fact]
    public async Task ARefusedStartTls_MovesOn()
    {
        using var authority = TestCertificates.Authority();
        using var first = new FakeDirectory(Ali);
        using var second = new FakeDirectory(Address(2), first.Port, Ali)
        {
            StartTls = true,
            Certificate = TestCertificates.ForServer(authority, names => names.AddIpAddress(Address(2)),
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)),
        };
        AssertAnsweredBySecond(await SignInAsync(Settings(first, 2, LdapSecurity.StartTls) with
        {
            CaCertificatePem = authority.ExportCertificatePem(),
        }), "refused StartTLS");
        Assert.Empty(first.Passwords);
    }

    // with StartTLS this bind comes before TLS, so whoever answers it has not shown a certificate yet
    [Theory]
    [InlineData(LdapSecurity.StartTls)]
    [InlineData(LdapSecurity.Ldaps)]
    public async Task ARefusedAnonymousBind_MovesOn_InASignInAndInATest(string security)
    {
        using var authority = TestCertificates.Authority();
        FakeDirectory Server(int number, int port, byte anonymousResult, byte passwordResult) =>
            new(Address(number), port, Ali)
            {
                StartTls = security == LdapSecurity.StartTls,
                Certificate = TestCertificates.ForServer(authority, names => names.AddIpAddress(Address(number)),
                    DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)),
                BindResult = anonymousResult,
                PasswordResult = passwordResult,
            };
        using var first = Server(1, 0, InvalidCredentials, 0);
        using var second = Server(2, first.Port, 0, InvalidCredentials);
        var settings = Settings(first, 2, security) with { CaCertificatePem = authority.ExportCertificatePem() };

        var result = await SignInAsync(settings);

        Assert.Equal("127.0.0.2", result.Server);
        Assert.Equal("the directory rejected the credentials", result.Failure);
        Assert.Contains("the password was not sent", Assert.Single(result.Unreachable));
        Assert.Equal(["password"], second.Passwords);

        var tested = await TestAsync(settings);

        Assert.Equal([LdapContact.Unreachable, LdapContact.NotAccepted], tested.Select(server => server.Contact));
        Assert.Equal(["password", "password"], second.Passwords);
        Assert.Empty(first.Passwords);
    }

    [Fact]
    public async Task WhenAllPlacesAreTaken_TheNextIsAskedAtOnce()
    {
        using var first = new FakeDirectory(Ali).FallSilent(Silence.AtPassword);
        using var second = new FakeDirectory(Address(2), first.Port, Ali);
        var authenticator = new LdapAuthenticator();
        var one = LdapSilentDirectoryTests.Settings(first, LdapSecurity.None);
        var waiting = Enumerable.Range(0, 16)
            .Select(_ => authenticator.AuthenticateAsync(one, "ali", "password")).ToList();

        var clock = Stopwatch.StartNew();
        AssertAnsweredBySecond(
            await authenticator.AuthenticateAsync(Settings(first), "ali", "password"), "too many directory sign-ins");
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 2);
        await Task.WhenAll(waiting);
    }

    // given up on, and ready a second later: two servers would then have counted the same typo
    [Fact]
    public async Task AServerThatIsReadyTooLate_StillDoesNotGetThePassword()
    {
        using var first = new FakeDirectory(Ali) { Delay = TimeSpan.FromSeconds(4) };
        using var second = new FakeDirectory(Address(2), first.Port, Ali);
        AssertAnsweredBySecond(await SignInAsync(Settings(first)), "did not answer in time");
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.NotEmpty(first.Operations);
        Assert.Empty(first.Passwords);
    }

    // --- the answer is final ---

    public static TheoryData<string, string> Final => new()
    {
        { "wrong password", "rejected the credentials" },
        { "no entry", "no entry found" },
        { "no group", "in none of the configured groups" },
        { "hangs up", "LDAP error" },
        { "silent", "did not answer in time" },
        { "silent at the search", "did not answer in time" },
    };

    [Theory]
    [MemberData(nameof(Final))]
    public async Task OnceThePasswordWasSent_NoOtherServerIsAsked(string what, string reason)
    {
        DirectoryEntry[] entries = what switch
        {
            "no entry" => [],
            "no group" => [new DirectoryEntry(Ali.Dn, ("memberOf", "cn=other,dc=corp,dc=example"))],
            _ => [Ali],
        };
        using var first = new FakeDirectory(entries)
        {
            PasswordResult = what == "wrong password" ? InvalidCredentials : null,
            HangsUpAtPassword = what == "hangs up",
        }.FallSilent(what switch
        {
            "silent" => Silence.AtPassword,
            "silent at the search" => Silence.AtSearch,
            _ => Silence.None,
        });
        using var second = new FakeDirectory(Address(2), first.Port, Ali);
        var settings = Settings(first);

        var result = await SignInAsync(what == "no entry"
            ? settings with { UserDnPattern = "", UpnSuffix = "corp.example" } : settings);

        Assert.False(result.Succeeded);
        Assert.Contains(reason, result.Failure);
        Assert.Equal("127.0.0.1", result.Server);
        Assert.Empty(result.Unreachable);
        Assert.Equal(["password"], first.Passwords);
        Assert.Equal(0, second.Connections);
        Assert.Empty(second.Operations); // no bind, not even an anonymous one
    }

    [Fact]
    public async Task AServerThatAnswers_IsTheOnlyOneAsked()
    {
        using var first = new FakeDirectory(Ali);
        using var second = new FakeDirectory(Address(2), first.Port, Ali);
        var result = await SignInAsync(Settings(first));
        Assert.True(result.Succeeded, result.Failure);
        Assert.Equal("127.0.0.1", result.Server);
        Assert.Equal(0, second.Connections);
    }

    // --- time ---

    [Fact]
    public async Task TwoSilentServers_LeaveTimeForTheThird_AndAreSkippedForAWhile()
    {
        using var first = new FakeDirectory(Ali).FallSilent(Silence.FromAccept);
        using var second = new FakeDirectory(Address(2), first.Port, Ali).FallSilent(Silence.FromAccept);
        using var third = new FakeDirectory(Address(3), first.Port, Ali);
        var authenticator = new LdapAuthenticator();
        var settings = Settings(first, servers: 3);

        var clock = Stopwatch.StartNew();
        var result = await authenticator.AuthenticateAsync(settings, "ali", "password");
        output.WriteLine($"two silent, third answers: {clock.Elapsed.TotalSeconds:0.0} s");
        Assert.True(result.Succeeded, result.Failure);
        Assert.Equal("127.0.0.3", result.Server);
        Assert.Equal(2, result.Unreachable.Count);
        Assert.InRange(clock.Elapsed.TotalSeconds, 5, 8);

        clock.Restart();
        result = await authenticator.AuthenticateAsync(settings, "ali", "password");
        output.WriteLine($"the next sign-in: {clock.Elapsed.TotalSeconds:0.0} s");
        Assert.True(result.Succeeded, result.Failure);
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 1.5);
        Assert.Equal((1, 1), (first.Connections, second.Connections));

        // skipped is not forgotten
        third.Dispose();
        first.FallSilent(Silence.None);
        result = await authenticator.AuthenticateAsync(settings, "ali", "password");
        Assert.True(result.Succeeded, result.Failure);
        Assert.Equal("127.0.0.1", result.Server);
        Assert.StartsWith("127.0.0.3: ", Assert.Single(result.Unreachable));
    }

    [Fact]
    public async Task ThreeSilentServers_EndAfterTheDocumentedTime()
    {
        using var first = new FakeDirectory(Ali).FallSilent(Silence.FromAccept);
        using var second = new FakeDirectory(Address(2), first.Port, Ali).FallSilent(Silence.FromAccept);
        using var third = new FakeDirectory(Address(3), first.Port, Ali).FallSilent(Silence.AtPassword);
        var clock = Stopwatch.StartNew();
        var result = await SignInAsync(Settings(first, servers: 3));
        output.WriteLine($"two silent, third silent once it has the password: {clock.Elapsed.TotalSeconds:0.0} s");
        Assert.Contains("did not answer in time", result.Failure);
        Assert.Equal("127.0.0.3", result.Server);
        Assert.InRange(clock.Elapsed.TotalSeconds, 15, 18);
    }

    // --- the Test button ---

    private static Task<IReadOnlyList<LdapAuthResult>> TestAsync(LdapSettings settings) =>
        new LdapAuthenticator().TestAsync(settings, "ali", "password");

    [Fact]
    public async Task Test_AsksEveryServer_WhileThePasswordIsAccepted()
    {
        using var first = new FakeDirectory(Ali);
        using var second = new FakeDirectory(Address(2), first.Port); // no such account there
        using var third = new FakeDirectory(Address(3), first.Port, Ali);
        var results = await TestAsync(Settings(first, servers: 3) with { UserDnPattern = "", UpnSuffix = "corp.example" });
        Assert.Equal(["127.0.0.1", "127.0.0.2", "127.0.0.3"], results.Select(result => result.Server));
        Assert.All(results, result => Assert.Equal(LdapContact.Accepted, result.Contact));
        Assert.All(new[] { first, second, third }, server => Assert.Equal(["password"], server.Passwords));
    }

    [Theory]
    [InlineData("wrong password")]
    [InlineData("hangs up")]
    public async Task Test_KeepsThePasswordFromTheRest_OnceAServerDidNotAcceptIt(string what)
    {
        var first = new FakeDirectory();
        var settings = Settings(first, servers: 3);
        first.Dispose(); // down, which does not stop the test
        using var second = new FakeDirectory(Address(2), settings.Port, Ali)
        {
            PasswordResult = what == "wrong password" ? InvalidCredentials : null,
            HangsUpAtPassword = what == "hangs up",
        };
        using var third = new FakeDirectory(Address(3), settings.Port, Ali);

        var results = await TestAsync(settings);

        Assert.Equal([LdapContact.Unreachable, LdapContact.NotAccepted, LdapContact.Withheld],
            results.Select(result => result.Contact));
        Assert.Equal(["password"], second.Passwords);
        Assert.Equal(1, third.Connections);
        Assert.Empty(third.Passwords);
    }

    [Fact]
    public async Task Test_FindsABrokenSpare_AlsoWithoutSendingItThePassword()
    {
        using var first = new FakeDirectory(Ali) { PasswordResult = InvalidCredentials };
        var results = await TestAsync(Settings(first));
        Assert.Equal([LdapContact.NotAccepted, LdapContact.Unreachable], results.Select(result => result.Contact));
    }

    // the browser gives up on a request after 30 s
    [Fact]
    public async Task Test_OfThreeServersThatStallAfterThePassword_EndsInTime()
    {
        using var first = new FakeDirectory(Ali).FallSilent(Silence.AtSearch);
        using var second = new FakeDirectory(Address(2), first.Port, Ali).FallSilent(Silence.AtSearch);
        using var third = new FakeDirectory(Address(3), first.Port, Ali).FallSilent(Silence.AtSearch);
        var clock = Stopwatch.StartNew();
        var results = await TestAsync(Settings(first, servers: 3));
        output.WriteLine($"Test, three silent at the search: {clock.Elapsed.TotalSeconds:0.0} s");
        Assert.All(results, result => Assert.Contains("did not answer in time", result.Failure));
        Assert.All(results, result => Assert.Equal(LdapContact.Accepted, result.Contact));
        Assert.InRange(clock.Elapsed.TotalSeconds, 20, 26);
    }
}
