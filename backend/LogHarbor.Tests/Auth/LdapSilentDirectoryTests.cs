using System.Diagnostics;
using LogHarbor.Core.Auth;

namespace LogHarbor.Tests.Auth;

/// <summary>
/// A directory that accepts the connection and then says nothing. The login that waits for it is
/// public, so the wait has to end, and the number of them waiting has to have a limit.
/// </summary>
public sealed class LdapSilentDirectoryTests
{
    /// <summary>The documented 10 s, and some room for a busy test machine.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(14);

    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(5);

    internal static LdapSettings Settings(FakeDirectory directory, string security) => new()
    {
        Enabled = true,
        Host = "127.0.0.1",
        Port = directory.Port,
        Security = security,
        BaseDn = "dc=corp,dc=example",
        UserDnPattern = "uid={0},dc=corp,dc=example",
        AdminGroup = "logharbor-admin",
    };

    // side by side, because each of them takes as long as the limit it is about
    [Fact]
    public async Task SilenceAtAnyPoint_EndsTheSignInWithAReason()
    {
        var outcomes = await Task.WhenAll(
            OutcomeAsync(LdapSecurity.Ldaps, Silence.FromAccept),
            OutcomeAsync(LdapSecurity.Ldaps, Silence.InsideTlsAnswer),
            OutcomeAsync(LdapSecurity.StartTls, Silence.FromAccept),
            OutcomeAsync(LdapSecurity.StartTls, Silence.AtStartTls),
            OutcomeAsync(LdapSecurity.StartTls, Silence.AfterStartTlsAnswer),
            OutcomeAsync(LdapSecurity.StartTls, Silence.InsideTlsAnswer),
            OutcomeAsync(LdapSecurity.None, Silence.AtBind),
            OutcomeAsync(LdapSecurity.None, Silence.AtSearch),
            OutcomeAsync(LdapSecurity.None, Silence.InsideSearchAnswer),
            OutcomeAsync(LdapSecurity.StartTls, Silence.AtSearch),
            OutcomeAsync(LdapSecurity.Ldaps, Silence.InsideSearchAnswer));

        Assert.All(outcomes, outcome => Assert.Contains("the directory did not answer in time", outcome));
        // silence says nothing about the certificate, and suspecting it opens a second connection
        Assert.All(outcomes, outcome => Assert.DoesNotContain("suspected", outcome));
        Assert.All(outcomes, outcome => Assert.DoesNotContain("left open", outcome));
    }

    private static async Task<string> OutcomeAsync(string security, Silence silence)
    {
        using var authority = TestCertificates.Authority();
        using var directory = new FakeDirectory
        {
            Certificate = TestCertificates.ForLoopback(authority), StartTls = security != LdapSecurity.Ldaps,
        }.FallSilent(silence);
        var attempt = new LdapAuthenticator().AuthenticateAsync(
            Settings(directory, security) with { CaCertificatePem = authority.ExportCertificatePem() }, "ali", "password");
        try
        {
            var result = await attempt.WaitAsync(Limit);
            var clock = Stopwatch.StartNew();
            while (directory.ClosedByClient == 0 && clock.Elapsed < CloseLimit)
            {
                await Task.Delay(50);
            }
            var leftOpen = directory.ClosedByClient == 0;
            return $"{security} {silence}: {(leftOpen ? "(socket left open) " : "")}"
                + $"{(result.CertificateSuspected ? "(suspected) " : "")}{result.Failure}";
        }
        catch (TimeoutException)
        {
            return $"{security} {silence}: still waiting after {Limit.TotalSeconds} s";
        }
    }
}

/// <summary>Its own class so that it runs beside the one above.</summary>
public sealed class LdapWaitingSignInsTests
{
    // the silence libldap never ends by itself
    [Fact]
    public async Task OnlySoManyWait_AndTheirPlacesComeBackWithoutTheDirectoryClosingAnything()
    {
        const int places = 16;
        var ali = new DirectoryEntry("uid=ali,dc=corp,dc=example", ("memberOf", "cn=logharbor-admin,dc=corp,dc=example"));
        using var directory = new FakeDirectory(ali).FallSilent(Silence.InsideTlsAnswer);
        using var replacement = new FakeDirectory(ali);
        var authenticator = new LdapAuthenticator();
        Task<LdapAuthResult> SignInAsync(string security) => authenticator.AuthenticateAsync(
            LdapSilentDirectoryTests.Settings(directory, security), "ali", "password");

        var waiting = Enumerable.Range(0, places).Select(_ => SignInAsync(LdapSecurity.Ldaps)).ToList();
        var clock = Stopwatch.StartNew();
        var refused = await SignInAsync(LdapSecurity.Ldaps).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("too many directory sign-ins", refused.Failure);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"refused only after {clock.Elapsed}");

        await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(14));
        Assert.Contains("too many directory sign-ins", (await SignInAsync(LdapSecurity.Ldaps)).Failure);
        Assert.Equal(places, directory.Connections);

        // an admin who points the settings at a working directory must not wait for the stuck one
        var elsewhere = await authenticator.AuthenticateAsync(
            LdapSilentDirectoryTests.Settings(replacement, LdapSecurity.None), "ali", "password");
        Assert.True(elsewhere.Succeeded, elsewhere.Failure);

        directory.FallSilent(Silence.None); // for new connections; the old ones stay open and silent
        LdapAuthResult result;
        do
        {
            await Task.Delay(50);
            result = await SignInAsync(LdapSecurity.None);
        }
        while (!result.Succeeded && clock.Elapsed < TimeSpan.FromSeconds(25));
        Assert.True(result.Succeeded, result.Failure);
    }
}
