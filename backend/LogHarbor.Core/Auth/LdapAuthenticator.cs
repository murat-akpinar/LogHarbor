using System.DirectoryServices.Protocols;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using LogHarbor.Core.Events;

namespace LogHarbor.Core.Auth;

/// <summary>
/// Signs in against a directory by binding as the user themselves, so there is no service
/// account and no stored password. The role is re-read on every login rather than mirrored
/// locally, because a copy goes stale the moment somebody is moved out of a group.
/// </summary>
public sealed class LdapAuthenticator : ILdapAuthenticator
{
    /// <summary>A directory that stops answering must not take the login page down with it.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>Longer than any real account name; the value is unvalidated network input that
    /// ends up in a DN, a search filter and a log line.</summary>
    private const int MaxUsernameLength = 256;

    /// <summary>AD's "walk the group tree" matching rule. No other directory implements it.</summary>
    private const string NestedGroupRule = "1.2.840.113556.1.4.1941";

    private const int InvalidCredentials = 49;

    private const int ServerDown = 81;

    /// <summary>LDAP_CONNECT_ERROR: what libldap reports when StartTLS was agreed and TLS then failed.</summary>
    private const int ConnectError = 91;

    /// <summary>GnuTLS has no text for libldap's own "certificate not accepted".</summary>
    private const string NoReasonGiven = "(unknown error code)";

    private const int MaxLibraryTextLength = 200;

    private const string RequireCertificateVariable = "LDAPTLS_REQCERT";

    /// <summary>The server's own entry, which answers questions about the connection.</summary>
    private const string RootDse = "";

    /// <summary>DOMAIN\name. On the rootDSE, who opened this connection (MS-ADTS 3.1.1.3.2.38); on an
    /// account, that account (3.1.1.4.5.27). Active Directory only.</summary>
    private const string PrincipalName = "msDS-PrincipalName";

    /// <summary>
    /// Makes <see cref="LdapSettings.AllowInvalidCertificate"/> work on Linux, where verification
    /// belongs to libldap rather than to .NET. Must run before the process opens its first LDAP
    /// connection: libldap reads this once, when it initialises.
    /// </summary>
    public static void AllowUntrustedCertificates() => SetCertificateRequirement("never");

    /// <summary>
    /// Makes libldap check certificates whatever an ldap.conf or .ldaprc on the machine says: the
    /// environment wins over those files. A value the operator set is kept. Same timing as
    /// <see cref="AllowUntrustedCertificates"/>.
    /// </summary>
    public static void RequireTrustedCertificates()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(RequireCertificateVariable)))
        {
            SetCertificateRequirement("demand");
        }
    }

    private static void SetCertificateRequirement(string value)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        // through libc: on Unix the managed call updates .NET's own copy of the environment and never
        // calls setenv, so getenv inside libldap would still see nothing
        try
        {
            if (SetEnv(RequireCertificateVariable, value, 1) == 0)
            {
                // only now, so that a failure is never reported as a checked certificate
                Environment.SetEnvironmentVariable(RequireCertificateVariable, value);
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // no libc: libldap keeps its own default, and UntrustedCertificatesAllowed assumes the worst
        }
    }

    [DllImport("libc", EntryPoint = "setenv", CharSet = CharSet.Ansi)]
    private static extern int SetEnv(string name, string value, int overwrite);

    /// <summary>Whether libldap may be checking nothing in this process. Read from the variable rather
    /// than remembered, because whoever starts the server can set it too; a value libldap does not
    /// know leaves the decision to its files, so only the ones that do check count.</summary>
    private static bool UntrustedCertificatesAllowed =>
        Environment.GetEnvironmentVariable(RequireCertificateVariable)?.ToLowerInvariant()
            is not ("demand" or "hard" or "try");

    private static bool ChecksCertificate(LdapSettings settings) =>
        settings.Security != LdapSecurity.None
        && !(OperatingSystem.IsWindows() ? settings.AllowInvalidCertificate : UntrustedCertificatesAllowed);

    public Task<LdapAuthResult> AuthenticateAsync(
        LdapSettings settings, string username, string password,
        CancellationToken cancellationToken = default)
        // the library is synchronous; keep the blocking calls off the request thread
        => Task.Run(() => Authenticate(settings, username, password), cancellationToken);

    private static LdapAuthResult Authenticate(LdapSettings settings, string username, string password)
    {
        if (!settings.Enabled)
        {
            return LdapAuthResult.Failed("LDAP sign-in is not enabled");
        }
        if (!IsPlausibleUsername(username) || password.Length == 0)
        {
            // an empty password with AuthType.Basic is an anonymous bind on many directories,
            // which succeeds and would hand a session to anyone who knows a username
            return LdapAuthResult.Failed("username and password are both required");
        }
        var bindName = settings.BindNameFor(username);
        if (bindName is null)
        {
            return LdapAuthResult.Failed(
                "neither a UPN suffix nor a user DN pattern is configured, so there is nothing to bind as");
        }

        var connected = false;
        try
        {
            using var connection = Connect(settings);
            connected = true;
            return SignIn(connection, settings, username, new NetworkCredential(bindName, password))
                with { CertificateVerified = ChecksCertificate(settings) };
        }
        catch (LdapException exception)
        {
            if (exception.ErrorCode == InvalidCredentials)
            {
                return LdapAuthResult.Failed("the directory rejected the credentials");
            }
            if (!connected && exception.ErrorCode is ServerDown or ConnectError
                && settings.Security != LdapSecurity.None && !OperatingSystem.IsWindows())
            {
                return ConnectionFailed(exception, settings);
            }
            return LdapAuthResult.Failed($"LDAP error {exception.ErrorCode}: {exception.Message}");
        }
        catch (TlsOperationException exception)
        {
            return LdapAuthResult.Failed("the directory refused StartTLS, most likely because it has no certificate: "
                + DisplayName.Clean(exception.Message, MaxLibraryTextLength));
        }
        catch (LdapCertificateException exception)
        {
            return LdapAuthResult.Failed($"the stored CA certificate cannot be read: {exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return LdapAuthResult.Failed(
                $"the stored CA certificate could not be handed to the LDAP library: {exception.Message}");
        }
        catch (Exception exception) when (exception is DirectoryOperationException
                                              or InvalidOperationException or COMException)
        {
            return LdapAuthResult.Failed($"{exception.GetType().Name}: {exception.Message}");
        }
    }

    private static LdapAuthResult SignIn(
        LdapConnection connection, LdapSettings settings, string username, NetworkCredential credential)
    {
        connection.Bind(credential);

        var matches = settings.UsesDnBind ? [credential.UserName] : FindUserDns(connection, settings, username);
        if (matches.Count == 0)
        {
            return LdapAuthResult.Failed($"no entry found under {settings.BaseDn} for this account");
        }
        if (matches.Count > 1)
        {
            // the groups decide the role, so guessing which entry signed in could grant admin
            return LdapAuthResult.Failed($"more than one entry under {settings.BaseDn} matches this account");
        }

        var groups = ReadGroups(connection, settings, matches[0]);
        var role = settings.RoleFor(groups);
        return role is null ? LdapAuthResult.NoRole(groups) : LdapAuthResult.Success(role, groups);
    }

    /// <summary>
    /// Tells a TLS failure from a network one; libldap's error number and message are the same for both.
    /// </summary>
    /// <remarks>
    /// The difference is in its diagnostic text, which only TLS sets. For a refused certificate that
    /// text has no reason in it (measured in the image, 2027-01-01).
    /// </remarks>
    private static LdapAuthResult ConnectionFailed(LdapException exception, LdapSettings settings)
    {
        var text = DisplayName.Clean(exception.ServerErrorMessage ?? "", MaxLibraryTextLength).TrimEnd('.');
        if (text.Length == 0 && exception.ErrorCode != ConnectError)
        {
            return LdapAuthResult.Failed($"LDAP error {exception.ErrorCode}: {exception.Message} No TLS error was "
                + "reported, so this looks like the network: the name does not resolve, or the port is closed or blocked");
        }
        var suspected = ChecksCertificate(settings);
        var reason = text.Length > 0 && text != NoReasonGiven ? text
            : suspected ? "the directory's certificate was most likely not accepted"
            : "no reason was given, and certificates are not checked";
        return LdapAuthResult.Failed($"TLS failed (LDAP error {exception.ErrorCode}): {reason}{PendingRestartHint(settings)}")
            with { CertificateSuspected = suspected };
    }

    /// <summary>
    /// Rejects what no directory would accept anyway.
    /// </summary>
    /// <remarks>
    /// The local user table validates its usernames; this path bypassed that entirely, so the
    /// value arrived straight off the wire at unbounded length. A newline in it would forge a
    /// second line in the server log, where the refusal reason is written.
    /// </remarks>
    private static bool IsPlausibleUsername(string username)
        => username.Length is > 0 and <= MaxUsernameLength && !username.Any(char.IsControl);

    /// <summary>
    /// Names the likeliest cause of a connection error nobody would otherwise guess.
    /// </summary>
    /// <remarks>
    /// Turning on "accept an untrusted certificate" and pressing Test straight away reports
    /// "the connection cannot be established" — a network problem, as far as the message goes,
    /// on a directory that is answering perfectly well. The setting only reaches libldap at
    /// startup, and this is the moment somebody finds that out.
    /// </remarks>
    private static string PendingRestartHint(LdapSettings settings)
        => settings.AllowInvalidCertificate && ChecksCertificate(settings)
            ? " — this server has not been restarted since \"accept an untrusted certificate\" "
              + "was turned on, and on Linux that setting only takes effect at startup"
            : "";

    /// <summary>
    /// Connects, checking the directory against the uploaded CA certificate when there is one.
    /// </summary>
    /// <remarks>
    /// libldap takes trusted certificates only as files. The image's libldap is built on GnuTLS
    /// and reads the folder when the TLS context is made; it is kept until the handshake is over so
    /// that nothing here depends on that moment. One built on OpenSSL is untested. On Windows the certificate belongs in the system store; the
    /// option does not exist there, and the connection is verified against that store as before.
    /// </remarks>
    private static LdapConnection Connect(LdapSettings settings)
    {
        if (settings.CaCertificatePem is null || settings.Security == LdapSecurity.None
            || OperatingSystem.IsWindows())
        {
            return Open(settings, trustedCertificates: null);
        }

        // libldap skips a file it cannot read, and the sign-in would then blame the network
        LdapCertificates.Describe(settings.CaCertificatePem);
        // random name, readable by this account alone
        var folder = Directory.CreateTempSubdirectory("logharbor-ldap-ca-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "ca.pem"), settings.CaCertificatePem);
            return Open(settings, folder.FullName);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static LdapConnection Open(LdapSettings settings, string? trustedCertificates)
    {
        var connection = new LdapConnection(new LdapDirectoryIdentifier(settings.Host, settings.Port))
        {
            AuthType = AuthType.Basic,
            Timeout = Timeout,
        };
        connection.SessionOptions.ProtocolVersion = 3;
        // chasing a referral is another server's problem and another round trip mid-login
        connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;

        // Windows only, and not a formality: on Linux setting this callback breaks the
        // connection outright — even a plain ldap:// bind then fails as "server unavailable".
        // Linux gets the same behaviour from AllowUntrustedCertificates.
        if (settings.AllowInvalidCertificate && OperatingSystem.IsWindows())
        {
            connection.SessionOptions.VerifyServerCertificate = (_, _) => true;
        }
        if (settings.Security == LdapSecurity.Ldaps)
        {
            connection.SessionOptions.SecureSocketLayer = true;
        }
        if (trustedCertificates is not null && !OperatingSystem.IsWindows())
        {
            connection.SessionOptions.TrustedCertificatesDirectory = trustedCertificates;
            // without a context of its own the connection keeps the process-wide one
            connection.SessionOptions.StartNewTlsSessionContext();
        }

        connection.Bind(new NetworkCredential());  // anonymous, so StartTLS can negotiate first
        if (settings.Security == LdapSecurity.StartTls)
        {
            connection.SessionOptions.StartTransportLayerSecurity(null);
        }
        return connection;
    }

    /// <summary>
    /// Where the account lives, for a UPN bind that never said.
    /// </summary>
    /// <remarks>
    /// The UPN is asked for alone first, because the directory resolves the bind by it before
    /// anything else, and somebody else's short name may be the same.
    ///
    /// An account can also sign in by its short name without having that UPN. But finding no such
    /// UPN does not prove that is what happened: its owner's entry may be outside the base DN, in a
    /// child domain or hidden. So an entry found by short name counts only when the directory says
    /// it is the one that opened this connection; otherwise its role could be lent to a stranger.
    /// </remarks>
    private static IReadOnlyList<string> FindUserDns(LdapConnection connection, LdapSettings settings, string username)
    {
        var upn = EscapeFilter($"{username}@{settings.UpnSuffix.TrimStart('@')}");
        var byUpn = FindDns(connection, settings, $"(userPrincipalName={upn})");
        if (byUpn.Count > 0)
        {
            return byUpn;
        }

        var boundAs = ReadAttribute(connection, RootDse, PrincipalName).FirstOrDefault();
        if (boundAs is null)
        {
            return [];
        }
        var escaped = EscapeFilter(username);
        return FindDns(connection, settings, $"(|(sAMAccountName={escaped})(uid={escaped}))")
            .Where(dn => ReadAttribute(connection, dn, PrincipalName).Contains(boundAs, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    private static IReadOnlyList<string> FindDns(LdapConnection connection, LdapSettings settings, string filter)
    {
        var request = new SearchRequest(settings.BaseDn, filter, SearchScope.Subtree, "distinguishedName");
        var response = (SearchResponse)connection.SendRequest(request);
        return response.Entries.Cast<SearchResultEntry>().Select(entry => entry.DistinguishedName).ToList();
    }

    private static IReadOnlyList<string> ReadGroups(
        LdapConnection connection, LdapSettings settings, string userDn)
    {
        var groups = new List<string>(ReadAttribute(connection, userDn, "memberOf"));
        if (settings.NestedGroups)
        {
            groups.AddRange(ReadNestedGroups(connection, settings, userDn));
        }
        return groups;
    }

    /// <summary>
    /// Groups reached through other groups, which memberOf does not report.
    /// </summary>
    /// <remarks>
    /// Only Active Directory implements the matching rule. Anywhere else the search returns
    /// nothing or errors, and neither may cost a login that direct memberOf already earned.
    /// </remarks>
    private static IReadOnlyList<string> ReadNestedGroups(
        LdapConnection connection, LdapSettings settings, string userDn)
    {
        try
        {
            return FindDns(connection, settings, $"(member:{NestedGroupRule}:={EscapeFilter(userDn)})");
        }
        catch (Exception exception) when (exception is LdapException or DirectoryOperationException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> ReadAttribute(LdapConnection connection, string dn, string attribute)
    {
        var request = new SearchRequest(dn, "(objectClass=*)", SearchScope.Base, attribute);
        var response = (SearchResponse)connection.SendRequest(request);
        return response.Entries.Count > 0 ? Values(response.Entries[0].Attributes[attribute]).ToList() : [];
    }

    private static IEnumerable<string> Values(DirectoryAttribute? attribute)
    {
        if (attribute is null)
        {
            yield break;
        }
        foreach (var value in attribute.GetValues(typeof(string)))
        {
            if (value is string text)
            {
                yield return text;
            }
        }
    }

    /// <summary>RFC 4515 escaping. Unescaped, a `*` in the username matches every account and
    /// `)(` closes the filter and opens another.</summary>
    private static string EscapeFilter(string value)
    {
        var escaped = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': escaped.Append("\\5c"); break;
                case '*': escaped.Append("\\2a"); break;
                case '(': escaped.Append("\\28"); break;
                case ')': escaped.Append("\\29"); break;
                case '\0': escaped.Append("\\00"); break;
                case '/': escaped.Append("\\2f"); break;
                default: escaped.Append(c); break;
            }
        }
        return escaped.ToString();
    }
}
