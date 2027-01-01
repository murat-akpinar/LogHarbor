using System.Diagnostics;
using LogHarbor.Core.Auth;
using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Auth;

/// <summary>
/// Groups reached through other groups. A directory that cannot list them all must not cost the login
/// that the others earned, and the result has to say that some may be missing.
/// </summary>
public sealed class LdapNestedGroupsTests
{
    private const string AdminGroup = "cn=logharbor-admin,dc=corp,dc=example";
    private const string ViewerGroup = "cn=logharbor-viewer,dc=corp,dc=example";

    private const byte Referral = 10, InsufficientAccess = 50;

    private static readonly DirectoryEntry Viewer = new("uid=ali,dc=corp,dc=example", ("memberOf", ViewerGroup));

    private static IEnumerable<string> Others(int count) =>
        Enumerable.Range(0, count).Select(number => $"cn=group {number},dc=corp,dc=example");

    private static Task<LdapAuthResult> SignInAsync(FakeDirectory directory) =>
        new LdapAuthenticator().AuthenticateAsync(
            LdapSilentDirectoryTests.Settings(directory, LdapSecurity.None) with
            {
                ViewerGroup = "logharbor-viewer", NestedGroups = true,
            }, "ali", "password");

    [Fact]
    public async Task AGroupPastTheDirectorysPageLimit_StillCounts()
    {
        using var directory = new FakeDirectory(Viewer) { NestedGroups = [.. Others(2500), AdminGroup] };

        var result = await SignInAsync(directory);

        Assert.Equal(UserRole.Admin, result.Role);
        Assert.Null(result.NestedGroupsProblem);
        Assert.Equal(3, directory.NestedSearches);
    }

    [Theory]
    [InlineData(InsufficientAccess)]
    [InlineData(Referral)] // what Active Directory answers when the base DN is another domain's
    public async Task ARefusal_KeepsTheDirectRole_AndIsReported(byte code)
    {
        using var directory = new FakeDirectory(Viewer) { HealthyPages = 0, NestedResult = code };

        var result = await SignInAsync(directory);

        Assert.Equal(UserRole.Viewer, result.Role);
        Assert.Contains($"LDAP result {code}", result.NestedGroupsProblem);
    }

    [Fact]
    public async Task ARefusalAfterTheFirstPage_KeepsWhatWasRead()
    {
        using var directory = new FakeDirectory(Viewer)
        {
            NestedGroups = [AdminGroup, .. Others(2500)], HealthyPages = 1, NestedResult = InsufficientAccess,
        };

        var result = await SignInAsync(directory);

        Assert.Equal(UserRole.Admin, result.Role);
        Assert.Contains("LDAP result 50", result.NestedGroupsProblem);
    }

    [Fact]
    public async Task SilenceAfterTheFirstPage_KeepsWhatWasRead_WithinTheDeadline()
    {
        using var directory = new FakeDirectory(Viewer)
        {
            NestedGroups = [AdminGroup, .. Others(2500)], HealthyPages = 1,
        };
        var clock = Stopwatch.StartNew();

        var result = await SignInAsync(directory);

        Assert.True(result.Role == UserRole.Admin, $"role {result.Role ?? "none"}: {result.Failure}");
        Assert.Contains("in time", result.NestedGroupsProblem);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task ADirectoryWithoutPaging_CountsWhatItSendsBeforeItsLimit()
    {
        using var small = new FakeDirectory(Viewer) { Pages = false, NestedGroups = [AdminGroup] };
        var complete = await SignInAsync(small);
        Assert.Equal(UserRole.Admin, complete.Role);
        Assert.Null(complete.NestedGroupsProblem);

        using var large = new FakeDirectory(Viewer) { Pages = false, NestedGroups = [AdminGroup, .. Others(1000)] };
        var partial = await SignInAsync(large);
        Assert.Equal(UserRole.Admin, partial.Role);
        Assert.Contains("LDAP result 4", partial.NestedGroupsProblem);
    }

    [Fact]
    public async Task PagesWithoutEnd_AreCutOff_AndReported()
    {
        using var directory = new FakeDirectory(Viewer) { PageLimit = 2, NestedGroups = [.. Others(100), AdminGroup] };

        var result = await SignInAsync(directory);

        Assert.Equal(UserRole.Viewer, result.Role);
        Assert.Contains("10 pages", result.NestedGroupsProblem);
        Assert.Equal(10, directory.NestedSearches);
    }

    [Fact]
    public async Task AMalformedPagingAnswer_IsReported_AndDoesNotBreakTheSignIn()
    {
        using var directory = new FakeDirectory(Viewer) { PagingAnswer = [0x30, 0x05, 0x02] };

        var result = await SignInAsync(directory);

        Assert.Equal(UserRole.Viewer, result.Role);
        Assert.NotNull(result.NestedGroupsProblem);
    }

    [Fact]
    public async Task ADirectoryWithoutTheRule_IsNotAProblem()
    {
        using var directory = new FakeDirectory(Viewer);

        var result = await SignInAsync(directory);

        Assert.Equal(UserRole.Viewer, result.Role);
        Assert.Null(result.NestedGroupsProblem);
        Assert.Equal(1, directory.NestedSearches);
    }
}
