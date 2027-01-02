using LogHarbor.Core.Events;

namespace LogHarbor.Core.Auth;

/// <summary>How far one server got, which decides whether another one may be asked.</summary>
public enum LdapContact
{
    /// <summary>The password was sent and not accepted, or may have been sent. Final: sent to a second
    /// server too, one typo would count twice and could lock the account.</summary>
    NotAccepted,

    /// <summary>The server accepted the password, whatever came after.</summary>
    Accepted,

    /// <summary>The server could not be asked, and the password was not sent to it.</summary>
    Unreachable,

    /// <summary>The server is ready, and the password was kept from it on purpose. Test only.</summary>
    Withheld,
}

/// <summary>
/// The outcome of one directory sign-in attempt.
/// </summary>
/// <remarks>
/// Failure and Groups go to different places. The login endpoint answers 401 with neither of
/// them: "no such user" and "in none of the LogHarbor groups" are both answers an attacker
/// would like. Failure goes to the server log, and Groups only to the admin-only test button —
/// a real directory puts a person in a dozen groups naming their department and projects, and
/// a failed login must not write that profile into a log file.
///
/// Both hold text the directory chose, so this is where it is cleaned and cut, whoever reads it
/// afterwards. The role is decided before, on the groups as they were sent: a cleaned name could
/// match a configured group that the real one does not.
/// </remarks>
public sealed record LdapAuthResult
{
    /// <summary>About Active Directory's own limit for one sign-in (1,015 security groups), so an
    /// ordinary account has none left out.</summary>
    private const int MaxGroups = 1000;

    /// <summary>Room for a name of 64 characters, AD's limit, under six OUs as long.</summary>
    private const int MaxGroupLength = 512;

    /// <summary>LogHarbor's own longest sentence, a base DN and the library's text fit.</summary>
    internal const int MaxTextLength = 1000;

    private LdapAuthResult(bool bound, string? role, IReadOnlyList<string> groups, string? failure)
    {
        Bound = bound;
        Role = role;
        // once each: with nested groups on, the directory reports a direct one twice
        var distinct = groups.Distinct().ToList();
        Groups = [.. distinct.Take(MaxGroups).Select(group => DisplayName.Clean(group, MaxGroupLength))];
        GroupsOmitted = distinct.Count - Groups.Count;
        Failure = failure is null ? null : DisplayName.Clean(failure, MaxTextLength);
    }

    public bool Bound { get; }

    public string? Role { get; }

    /// <summary>The groups the directory reported, for showing only: cleaned, cut and not always all
    /// of them. Personal data — see the remarks above.</summary>
    public IReadOnlyList<string> Groups { get; }

    /// <summary>How many more groups there were than <see cref="Groups"/> holds.</summary>
    public int GroupsOmitted { get; }

    /// <summary>Why this attempt produced no session. Safe to log; never sent to the caller.</summary>
    public string? Failure { get; }

    /// <summary>Whether the directory's certificate was checked on the connection that signed in. False
    /// beside <see cref="Bound"/> means the success says nothing about the certificate or the CA.</summary>
    public bool CertificateVerified { get; init; }

    /// <summary>TLS failed while the certificate was being checked, so it is the likely reason.
    /// <see cref="LdapCertificateProbe"/> can look closer.</summary>
    public bool CertificateSuspected { get; init; }

    /// <summary>Why <see cref="Groups"/> may lack some that are reached only through other groups; null
    /// when nothing went wrong. The role then rests on those the directory did return. Safe to log.</summary>
    public string? NestedGroupsProblem
    {
        get;
        init => field = value is null ? null : DisplayName.Clean(value, MaxTextLength);
    }

    public LdapContact Contact { get; init; }

    /// <summary>The server did not answer, rather than answering with a refusal.</summary>
    internal bool TimedOut { get; init; }

    /// <summary>The server this is the answer of; null when only one is configured. Safe to log.</summary>
    public string? Server
    {
        get;
        init => field = value is null ? null : DisplayName.Clean(value, MaxGroupLength);
    }

    /// <summary>The servers that could not be asked before <see cref="Server"/> was, each with the reason.
    /// Safe to log.</summary>
    public IReadOnlyList<string> Unreachable
    {
        get;
        init => field = [.. value.Select(line => DisplayName.Clean(line, MaxTextLength))];
    } = [];

    public bool Succeeded => Bound && Role is not null;

    public static LdapAuthResult Success(string role, IReadOnlyList<string> groups) =>
        new(bound: true, role, groups, failure: null);

    public static LdapAuthResult NoRole(IReadOnlyList<string> groups) =>
        new(bound: true, role: null, groups,
            failure: $"in none of the configured groups ({groups.Count} membership(s) found)");

    public static LdapAuthResult Failed(string failure) => new(bound: false, null, [], failure);
}

public interface ILdapAuthenticator
{
    /// <summary>
    /// Binds as the user and reads their groups back. A bad password or an unreachable
    /// directory comes back as a failed result rather than an exception. A further server is asked
    /// only while the one before is <see cref="LdapContact.Unreachable"/>.
    /// </summary>
    Task<LdapAuthResult> AuthenticateAsync(
        LdapSettings settings, string username, string password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Looks at every server by itself, in the order of the settings, for the admin's Test button. Once
    /// one has not accepted the password, the others are only connected to.
    /// </summary>
    Task<IReadOnlyList<LdapAuthResult>> TestAsync(
        LdapSettings settings, string username, string password, CancellationToken cancellationToken = default);
}
