using LogHarbor.Core.Auth;
using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Auth;

/// <summary>
/// A UPN bind does not say which entry it signed in, so the entry is searched for, and its groups
/// decide the role. Reading somebody else's entry hands out somebody else's role.
/// </summary>
public sealed class LdapUserLookupTests
{
    private const string AdminGroup = "cn=logharbor-admin,dc=corp,dc=example";
    private const string ViewerGroup = "cn=logharbor-viewer,dc=corp,dc=example";

    private const string PrincipalName = "msDS-PrincipalName";

    /// <summary>Active Directory's answer to "who opened this connection" (MS-ADTS 3.1.1.3.2.38).</summary>
    private static DirectoryEntry BoundAs(string principal) => new("", (PrincipalName, principal));

    private static async Task<LdapAuthResult> SignInAsync(params DirectoryEntry[] entries)
    {
        using var directory = new FakeDirectory(entries);
        return await new LdapAuthenticator().AuthenticateAsync(new LdapSettings
        {
            Enabled = true,
            Host = "127.0.0.1",
            Port = directory.Port,
            Security = LdapSecurity.None,
            BaseDn = "dc=corp,dc=example",
            UpnSuffix = "corp.example",
            AdminGroup = "logharbor-admin",
            ViewerGroup = "logharbor-viewer",
            NestedGroups = false,
        }, "ali", "password");
    }

    /// <summary>The directory resolves ali@corp.example by userPrincipalName first, so that is who signed in.</summary>
    [Fact]
    public async Task AnotherAccountWithTheSameShortName_DoesNotLendItsRole()
    {
        var result = await SignInAsync(
            new DirectoryEntry("cn=Ali Admin,dc=corp,dc=example",
                ("sAMAccountName", "ali"), ("userPrincipalName", "ali.admin@corp.example"), ("memberOf", AdminGroup)),
            new DirectoryEntry("cn=Ali Viewer,dc=corp,dc=example",
                ("sAMAccountName", "ali2"), ("userPrincipalName", "ali@corp.example"), ("memberOf", ViewerGroup)));

        Assert.Equal(UserRole.Viewer, result.Role);
    }

    [Fact]
    public async Task AnAccountWithoutThatUpn_IsFoundByItsShortName()
    {
        var result = await SignInAsync(
            BoundAs("CORP\\ali"),
            new DirectoryEntry("cn=Ali,dc=corp,dc=example",
                ("sAMAccountName", "ali"), (PrincipalName, "CORP\\ali"), ("memberOf", AdminGroup)));

        Assert.Equal(UserRole.Admin, result.Role);
    }

    [Fact]
    public async Task OfTwoAccountsWithThatName_TheOneThatSignedInCounts()
    {
        var result = await SignInAsync(
            BoundAs("CORP\\ali"),
            new DirectoryEntry("cn=Ali Admin,dc=corp,dc=example",
                ("uid", "ali"), (PrincipalName, "CORP\\ali.admin"), ("memberOf", AdminGroup)),
            new DirectoryEntry("cn=Ali Viewer,dc=corp,dc=example",
                ("sAMAccountName", "ali"), (PrincipalName, "CORP\\ali"), ("memberOf", ViewerGroup)));

        Assert.Equal(UserRole.Viewer, result.Role);
    }

    /// <summary>The entry with that UPN may be outside the base DN, in a child domain or hidden from
    /// its owner, so not finding it does not make the short name's owner the one who signed in.</summary>
    [Theory]
    [InlineData("CORP\\ali2")]
    [InlineData("CHILD\\ali")]
    [InlineData(null)] // a directory that cannot say
    public async Task AnAccountWhoseEntryIsNotFound_DoesNotGetSomebodyElsesRole(string? boundAs)
    {
        var admin = new DirectoryEntry("cn=Ali Admin,dc=corp,dc=example",
            ("sAMAccountName", "ali"), (PrincipalName, "CORP\\ali"), ("memberOf", AdminGroup));

        var result = await (boundAs is null ? SignInAsync(admin) : SignInAsync(BoundAs(boundAs), admin));

        Assert.False(result.Succeeded);
        Assert.Equal("no entry found under dc=corp,dc=example for this account", result.Failure);
    }

    [Fact]
    public async Task TwoEntriesWithTheSameUpn_AreRefused()
    {
        var result = await SignInAsync(
            new DirectoryEntry("cn=A,dc=corp,dc=example",
                ("userPrincipalName", "ali@corp.example"), ("memberOf", AdminGroup)),
            new DirectoryEntry("cn=B,dc=corp,dc=example",
                ("userPrincipalName", "ali@corp.example"), ("memberOf", ViewerGroup)));

        Assert.False(result.Succeeded);
        Assert.Equal("more than one entry under dc=corp,dc=example matches this account", result.Failure);
    }
}
