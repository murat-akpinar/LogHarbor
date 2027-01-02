using System.Collections.Concurrent;
using System.Diagnostics;
using System.DirectoryServices.Protocols;
using System.Net;
using System.Reflection;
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

    /// <summary>For one address to accept the connection, and for its TLS handshake. Shorter than
    /// <see cref="Timeout"/> so that a name with one dead address still reaches the next one.</summary>
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long a server may take to be ready for the password while another can be asked
    /// instead. Two that are silent cost 6 s, and the third still has the whole <see cref="Timeout"/>.
    /// Three seconds is one lost packet and its repetition. Nothing in libldap can be set for one
    /// connection (the package offers no such option on Linux), so the wait ends here, not there.</summary>
    private static readonly TimeSpan HandOverAfter = TimeSpan.FromSeconds(3);

    /// <summary>For each of several servers in a Test, which visits all of them: the card waits 30 s.</summary>
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(8);

    /// <summary>How long a server that did not answer is asked after the others instead of in its turn.</summary>
    private static readonly TimeSpan SilenceRemembered = TimeSpan.FromMinutes(1);

    /// <summary>When each server last failed to answer, in <see cref="Environment.TickCount64"/>.</summary>
    private readonly ConcurrentDictionary<(string Host, int Port), long> _silentAt = new();

    /// <summary>When a connection still in use is cut, and how often that is tried again. Later than
    /// <see cref="Timeout"/>, so that the caller already has its answer and not the error this causes.</summary>
    private static readonly TimeSpan CutAfter = Timeout + TimeSpan.FromSeconds(2), CutAgainAfter = TimeSpan.FromSeconds(1);

    /// <summary>How many attempts at one directory may hold a thread and a socket at once. Sign-ins are
    /// public, and a directory that stalls keeps its thread until the connection is cut.</summary>
    private const int MaxAttempts = 16;

    /// <summary>By host and port, so that a stuck directory cannot keep out the one that replaces it.
    /// Only an admin can name a new one, so this does not grow with sign-ins.</summary>
    private readonly ConcurrentDictionary<(string Host, int Port), SemaphoreSlim> _places = new();

    /// <summary>Longer than any real account name; the value is unvalidated network input that
    /// ends up in a DN, a search filter and a log line.</summary>
    private const int MaxUsernameLength = 256;

    /// <summary>AD's "walk the group tree" matching rule. No other directory implements it.</summary>
    private const string NestedGroupRule = "1.2.840.113556.1.4.1941";

    /// <summary>Active Directory's default limit for one answer; a larger page would be cut to it.</summary>
    private const int NestedPageSize = 1000;

    /// <summary>Ten times the groups an Active Directory sign-in can hold, and an end for a directory
    /// that always promises more.</summary>
    private const int MaxNestedPages = 10;

    private const string NestedGroupsOutOfTime = "the directory did not list them in time";

    private const int InvalidCredentials = 49;

    private const int ServerDown = 81;

    /// <summary>LDAP_TIMEOUT, as Windows and .NET number it and as libldap does.</summary>
    private const int TimeLimit = 85, LibldapTimeLimit = -5;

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
    /// Gives libldap the time limits it does not have by itself.
    /// </summary>
    /// <remarks>
    /// On Linux a bind and StartTLS wait for as long as libldap does, which is forever, and the package
    /// has no property for libldap's own limits. NETWORK_TIMEOUT covers the connect and the TLS
    /// handshake, TIMEOUT the answer to a bind or to StartTLS. What they do not cover is ended by
    /// <see cref="CutWhenOverdue"/>.
    /// In the static constructor because libldap reads them once, before its first connection.
    /// </remarks>
    static LdapAuthenticator()
    {
        SetLibraryDefault("LDAPNETWORK_TIMEOUT", $"{NetworkTimeout.TotalSeconds:0}");
        SetLibraryDefault("LDAPTIMEOUT", $"{Timeout.TotalSeconds:0}");
        SetLibraryDefault("LDAPKEEPALIVE_IDLE", "10");
        SetLibraryDefault("LDAPKEEPALIVE_INTERVAL", "5");
        SetLibraryDefault("LDAPKEEPALIVE_PROBES", "3");
    }

    /// <summary>
    /// Makes <see cref="LdapSettings.AllowInvalidCertificate"/> work on Linux, where verification
    /// belongs to libldap rather than to .NET. Must run before the process opens its first LDAP
    /// connection: libldap reads this once, when it initialises.
    /// </summary>
    public static void AllowUntrustedCertificates() => SetLibraryVariable(RequireCertificateVariable, "never");

    /// <summary>
    /// Makes libldap check certificates whatever an ldap.conf or .ldaprc on the machine says: the
    /// environment wins over those files. A value the operator set is kept. Same timing as
    /// <see cref="AllowUntrustedCertificates"/>.
    /// </summary>
    public static void RequireTrustedCertificates() => SetLibraryDefault(RequireCertificateVariable, "demand");

    private static void SetLibraryDefault(string name, string value)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
        {
            SetLibraryVariable(name, value);
        }
    }

    private static void SetLibraryVariable(string name, string value)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        // through libc: on Unix the managed call updates .NET's own copy of the environment and never
        // calls setenv, so getenv inside libldap would still see nothing
        try
        {
            if (SetEnv(name, value, 1) == 0)
            {
                // only now, so that a failure is never reported as a checked certificate
                Environment.SetEnvironmentVariable(name, value);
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

    public async Task<LdapAuthResult> AuthenticateAsync(
        LdapSettings settings, string username, string password,
        CancellationToken cancellationToken = default)
    {
        var hosts = SilentOnesLast(settings);
        var unreachable = new List<string>();
        foreach (var host in hosts.SkipLast(1))
        {
            var early = await AskAsync(
                new Question(settings with { Host = host }, username, password, HandOverAfter, Timeout), cancellationToken);
            if (early.Contact != LdapContact.Unreachable)
            {
                return early with { Server = host, Unreachable = unreachable };
            }
            unreachable.Add($"{host}: {early.Failure}");
        }
        var result = await AskAsync(
            new Question(settings with { Host = hosts[^1] }, username, password, Timeout, Timeout), cancellationToken);
        return hosts.Count == 1 ? result : result with { Server = hosts[^1], Unreachable = unreachable };
    }

    /// <summary>The configured order, except that a server that was silent a moment ago waits until the
    /// others have failed: otherwise every sign-in would wait for a dead first server.</summary>
    private List<string> SilentOnesLast(LdapSettings settings)
    {
        var now = Environment.TickCount64;
        return [.. settings.Hosts.OrderBy(host => _silentAt.TryGetValue((host, settings.Port), out var at)
            && now - at < SilenceRemembered.TotalMilliseconds)];
    }

    public async Task<IReadOnlyList<LdapAuthResult>> TestAsync(
        LdapSettings settings, string username, string password, CancellationToken cancellationToken = default)
    {
        if (settings.Hosts.Count == 1)
        {
            return [await AuthenticateAsync(settings, username, password, cancellationToken)];
        }
        var results = new List<LdapAuthResult>();
        var mayCountAgainstTheAccount = false;
        foreach (var host in settings.Hosts)
        {
            var result = await AskAsync(new Question(settings with { Host = host }, username,
                mayCountAgainstTheAccount ? null : password, HandOverAfter, TestTimeout), cancellationToken);
            results.Add(result with { Server = host });
            mayCountAgainstTheAccount |= result.Contact == LdapContact.NotAccepted;
        }
        return results;
    }

    /// <param name="Settings">Its Host is the one server to ask.</param>
    /// <param name="Password">Null only connects.</param>
    /// <param name="ReadyWithin">When to give up on a server that has not been sent the password yet.</param>
    /// <param name="EndWithin">When to give up in any case.</param>
    private sealed record Question(
        LdapSettings Settings, string Username, string? Password, TimeSpan ReadyWithin, TimeSpan EndWithin);

    /// <summary>What the thread that asks and the one that waits for it have to agree on.</summary>
    private sealed class Progress
    {
        private int _decided;

        /// <summary>True for the first caller only: either the password is sent, or the server is given up
        /// on and never gets it. Without this a server that wakes up late would judge it too.</summary>
        public bool TryDecide() => Interlocked.Exchange(ref _decided, 1) == 0;

        public volatile bool Accepted;

        /// <summary>The groups read before a wait for nested ones, so that the deadline does not cost them.</summary>
        public volatile LdapAuthResult? SoFar;
    }

    private async Task<LdapAuthResult> AskAsync(Question question, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var server = (question.Settings.Host, question.Settings.Port);
        var places = _places.GetOrAdd(server, _ => new SemaphoreSlim(MaxAttempts));
        if (!places.Wait(0, CancellationToken.None))
        {
            return LdapAuthResult.Failed($"too many directory sign-ins are waiting for an answer already ({MaxAttempts}), "
                + "so the directory was not asked") with { Contact = LdapContact.Unreachable };
        }

        using var deadline = new CancellationTokenSource(question.EndWithin);
        var token = deadline.Token;
        var progress = new Progress();
        // the library is synchronous and may block for long: a thread of its own, so that the pool
        // every other request runs on loses none
        Task<LdapAuthResult> attempt;
        try
        {
            attempt = Task.Factory.StartNew(() =>
            {
                try
                {
                    return Authenticate(question, progress, token);
                }
                finally
                {
                    // not at the deadline: until here the thread and the socket are still in use
                    places.Release();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (TaskSchedulerException exception)
        {
            // the system gave no thread, so nothing above will ever run to give the place back
            places.Release();
            return LdapAuthResult.Failed($"no thread could be started to ask the directory: {exception.InnerException?.Message}")
                with { Contact = LdapContact.Unreachable };
        }
        var result = await WaitAsync(attempt, question, progress, token);
        if (result.TimedOut)
        {
            _silentAt[server] = Environment.TickCount64;
        }
        else
        {
            _silentAt.TryRemove(server, out _);
        }
        return result;
    }

    private static async Task<LdapAuthResult> WaitAsync(
        Task<LdapAuthResult> attempt, Question question, Progress progress, CancellationToken deadline)
    {
        try
        {
            if (question.ReadyWithin < question.EndWithin)
            {
                await Task.WhenAny(attempt, Task.Delay(question.ReadyWithin, deadline));
                if (!attempt.IsCompleted && progress.TryDecide())
                {
                    return NoAnswer() with { Contact = LdapContact.Unreachable };
                }
            }
            return await attempt.WaitAsync(deadline);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            var contact = progress.TryDecide() ? LdapContact.Unreachable
                : progress.Accepted ? LdapContact.Accepted
                : LdapContact.NotAccepted;
            return (progress.SoFar ?? NoAnswer()) with { Contact = contact };
        }
    }

    private static LdapAuthResult NoAnswer() => LdapAuthResult.Failed(
        "the directory did not answer in time, so this looks like the network or the directory itself: its name does "
        + "not resolve, a firewall drops the connection, it is overloaded, or this port belongs to something else")
        with { TimedOut = true };

    private static LdapAuthResult Authenticate(Question question, Progress progress, CancellationToken deadline)
    {
        var (settings, username, password, _, _) = question;
        if (!settings.Enabled)
        {
            return LdapAuthResult.Failed("LDAP sign-in is not enabled");
        }
        if (!IsPlausibleUsername(username) || password?.Length == 0)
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
        var sent = false;
        // for an end that came from the directory or the way there, not from what is stored here
        LdapAuthResult Ended(LdapAuthResult result) => result with
        {
            Contact = progress.Accepted ? LdapContact.Accepted : sent ? LdapContact.NotAccepted : LdapContact.Unreachable,
        };
        var clock = Stopwatch.StartNew();
        try
        {
            // owned here, so that a connect that fails or times out closes its socket too
            using var connection = new LdapConnection(new LdapDirectoryIdentifier(LibraryHost(settings), settings.Port))
            {
                AuthType = AuthType.Basic,
                Timeout = Timeout,
            };
            using var overdue = CutWhenOverdue(connection);
            Connect(connection, settings);
            connected = true;
            if (password is null)
            {
                return LdapAuthResult.Failed("the server is ready, but the password was not sent to it") with
                {
                    Contact = LdapContact.Withheld, CertificateVerified = ChecksCertificate(settings),
                };
            }
            // nobody waits for the result any more, so the password is not sent
            deadline.ThrowIfCancellationRequested();
            sent = progress.TryDecide();
            if (!sent)
            {
                throw new OperationCanceledException("another server is asked by now");
            }
            connection.Bind(new NetworkCredential(bindName, password));
            progress.Accepted = true;
            // called before each wait for nested groups, so that the deadline does not cost the rest
            void Keep(LdapAuthResult result)
            {
                deadline.ThrowIfCancellationRequested();
                progress.SoFar = result with { CertificateVerified = ChecksCertificate(settings) };
            }
            return Ended(ReadRole(connection, settings, username, bindName, Keep))
                with { CertificateVerified = ChecksCertificate(settings) };
        }
        catch (LdapException exception)
        {
            if (exception.ErrorCode == InvalidCredentials)
            {
                // unsent, it is about the anonymous bind. With StartTLS that one comes before TLS, so taking
                // it for an answer would let anybody at this address stop every sign-in
                return Ended(LdapAuthResult.Failed(sent
                    ? "the directory rejected the credentials"
                    : "the directory refused the anonymous bind that comes before the password, so the password was not sent"));
            }
            // libldap reports a connect or a handshake that ran out of time as "server down"
            if (exception.ErrorCode is TimeLimit or LibldapTimeLimit
                || (!connected && exception.ErrorCode == ServerDown && clock.Elapsed >= NetworkTimeout))
            {
                return Ended(NoAnswer());
            }
            if (!connected && exception.ErrorCode is ServerDown or ConnectError
                && settings.Security != LdapSecurity.None && !OperatingSystem.IsWindows())
            {
                return Ended(ConnectionFailed(exception, settings));
            }
            return Ended(LdapAuthResult.Failed($"LDAP error {exception.ErrorCode}: {exception.Message}"));
        }
        catch (TlsOperationException exception)
        {
            return Ended(LdapAuthResult.Failed("the directory refused StartTLS, most likely because it has no certificate: "
                + DisplayName.Clean(exception.Message, MaxLibraryTextLength)));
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
        // ArgumentException: a list of servers, stored before the field was checked
        catch (Exception exception) when (exception is DirectoryOperationException
                                              or InvalidOperationException or COMException or ArgumentException)
        {
            return Ended(LdapAuthResult.Failed($"{exception.GetType().Name}: {exception.Message}"));
        }
    }

    /// <summary>
    /// Ends the waits that no time limit of libldap ends, by shutting the socket down under it.
    /// </summary>
    /// <remarks>
    /// There are two. Inside a TLS answer libldap reads from a blocking socket. And a search may wait
    /// for ever, because up to 11.0.1 the package hands its timeout over as two 32-bit numbers where
    /// 64-bit Linux reads two 64-bit ones, the second from whatever lies behind (dotnet/runtime#135873).
    /// Neither the package nor LdapConnection gives the socket out, hence the private members; without
    /// them a stalled attempt waits for the directory as before, and LdapWaitingSignInsTests fails.
    /// Repeated, because a slow name server can make the connection start after the first try.
    /// </remarks>
    private static Timer? CutWhenOverdue(LdapConnection connection)
    {
        if (OperatingSystem.IsWindows()
            || ConnectionHandle?.GetValue(connection) is not SafeHandle handle || ReadIntOption is null)
        {
            return null;
        }
        var descriptor = Enum.ToObject(ReadIntOption.GetParameters()[0].ParameterType, DescriptorOption);
        return new Timer(_ => Cut(connection, handle, descriptor), null, CutAfter, CutAgainAfter);
    }

    private static void Cut(LdapConnection connection, SafeHandle handle, object descriptor)
    {
        var held = false;
        try
        {
            // held, so that disposing the connection cannot close the socket, and the system reuse its
            // number, in between. ponytail: libldap also closes it by itself when a handshake fails; if
            // that falls between the next two calls, an unrelated connection could be dropped. Closing
            // that gap takes a libldap connection callback (LDAP_OPT_CONNECT_CB).
            handle.DangerousAddRef(ref held);
            if (ReadIntOption!.Invoke(connection.SessionOptions, [descriptor]) is int socket and >= 0)
            {
                // the result does not matter: a socket that is not connected yet is tried again
                _ = ShutDown(socket, ShutDownBothWays);
            }
        }
        catch (Exception exception) when (exception is ObjectDisposedException or TargetInvocationException)
        {
            // the attempt ended by itself just now, which is all this is for
        }
        finally
        {
            if (held)
            {
                handle.DangerousRelease();
            }
        }
    }

    private static readonly FieldInfo? ConnectionHandle =
        typeof(LdapConnection).GetField("_ldapHandle", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly MethodInfo? ReadIntOption =
        typeof(LdapSessionOptions).GetMethod("GetIntValueHelper", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>LDAP_OPT_DESC: the socket of the connection, -1 when there is none.</summary>
    private const int DescriptorOption = 0x0001;

    /// <summary>SHUT_RDWR.</summary>
    private const int ShutDownBothWays = 2;

    [DllImport("libc", EntryPoint = "shutdown")]
    private static extern int ShutDown(int socket, int how);

    /// <summary>
    /// The host as the library wants it.
    /// </summary>
    /// <remarks>
    /// On Linux the package pastes it into a URL for libldap, where an IPv6 address needs brackets. It
    /// adds the port only when the host has no colon, so here the port has to come along (measured with
    /// 10.0.16, 2027-01-01). Anything else goes through unchanged, whatever was stored.
    /// </remarks>
    private static string LibraryHost(LdapSettings settings) =>
        settings.Host.Contains(':') && !settings.Host.StartsWith('[') && IPAddress.TryParse(settings.Host, out _)
            ? $"[{settings.Host}]:{settings.Port}"
            : settings.Host;

    private static LdapAuthResult ReadRole(
        LdapConnection connection, LdapSettings settings, string username, string boundAs, Action<LdapAuthResult> keep)
    {
        var matches = settings.UsesDnBind ? [boundAs] : FindUserDns(connection, settings, username);
        if (matches.Count == 0)
        {
            return LdapAuthResult.Failed($"no entry found under {settings.BaseDn} for this account");
        }
        if (matches.Count > 1)
        {
            // the groups decide the role, so guessing which entry signed in could grant admin
            return LdapAuthResult.Failed($"more than one entry under {settings.BaseDn} matches this account");
        }

        var groups = new List<string>(ReadAttribute(connection, matches[0], "memberOf"));
        var problem = settings.NestedGroups
            ? ReadNestedGroups(connection, settings, matches[0], groups,
                beforePage: () => keep(Outcome(settings, groups, NestedGroupsOutOfTime)))
            : null;
        return Outcome(settings, groups, problem);
    }

    private static LdapAuthResult Outcome(LdapSettings settings, List<string> groups, string? problem)
    {
        var role = settings.RoleFor(groups);
        return (role is null ? LdapAuthResult.NoRole(groups) : LdapAuthResult.Success(role, groups))
            with { NestedGroupsProblem = problem };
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
    /// libldap takes trusted certificates only as files. The image's libldap is built on GnuTLS and
    /// reads the folder when the TLS context is made; it is kept until the handshake is over so that
    /// nothing here depends on that moment. One built on OpenSSL is untested. On Windows the
    /// certificate belongs in the system store; the option does not exist there, and the connection is
    /// verified against that store as before.
    /// </remarks>
    private static void Connect(LdapConnection connection, LdapSettings settings)
    {
        if (settings.CaCertificatePem is null || settings.Security == LdapSecurity.None
            || OperatingSystem.IsWindows())
        {
            Open(connection, settings, trustedCertificates: null);
            return;
        }

        // libldap skips a file it cannot read, and the sign-in would then blame the network
        LdapCertificates.Describe(settings.CaCertificatePem);
        // random name, readable by this account alone
        var folder = Directory.CreateTempSubdirectory("logharbor-ldap-ca-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "ca.pem"), settings.CaCertificatePem);
            Open(connection, settings, folder.FullName);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static void Open(LdapConnection connection, LdapSettings settings, string? trustedCertificates)
    {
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
        return Names(response).ToList();
    }

    private static IEnumerable<string> Names(SearchResponse response) =>
        response.Entries.Cast<SearchResultEntry>().Select(entry => entry.DistinguishedName);

    /// <summary>
    /// Adds the groups reached through other groups, which memberOf does not report. Returns why some
    /// may be missing, or null.
    /// </summary>
    /// <remarks>
    /// Only Active Directory implements the matching rule. Anywhere else the search returns
    /// nothing or errors, and neither may cost a login that direct memberOf already earned. What was
    /// read before an error counts: a missing group can only take a role away.
    /// </remarks>
    private static string? ReadNestedGroups(
        LdapConnection connection, LdapSettings settings, string userDn, List<string> groups, Action beforePage)
    {
        // not critical: a directory that cannot page then answers as if it had not been asked to
        var paging = new PageResultRequestControl(NestedPageSize) { IsCritical = false };
        var request = new SearchRequest(settings.BaseDn,
            $"(member:{NestedGroupRule}:={EscapeFilter(userDn)})", SearchScope.Subtree, "distinguishedName");
        request.Controls.Add(paging);
        try
        {
            for (var page = 0; page < MaxNestedPages; page++)
            {
                beforePage();
                var response = (SearchResponse)connection.SendRequest(request);
                groups.AddRange(Names(response));
                // a referral does not throw
                if (response.ResultCode != ResultCode.Success)
                {
                    return Refusal(response);
                }
                paging.Cookie = response.Controls.OfType<PageResultResponseControl>().FirstOrDefault()?.Cookie ?? [];
                if (paging.Cookie.Length == 0)
                {
                    return null;
                }
            }
            return $"there are more than {MaxNestedPages} pages of them, and the rest was not read";
        }
        catch (DirectoryOperationException exception) when (exception.Response is SearchResponse partial)
        {
            groups.AddRange(Names(partial));
            return Refusal(partial);
        }
        catch (LdapException exception)
        {
            return exception.ErrorCode is TimeLimit or LibldapTimeLimit
                ? NestedGroupsOutOfTime
                : $"LDAP error {exception.ErrorCode}: {exception.Message}";
        }
        // DirectoryException: also a paging answer that cannot be decoded
        catch (DirectoryException exception)
        {
            return $"{exception.GetType().Name}: {exception.Message}";
        }
    }

    private static string Refusal(SearchResponse response) =>
        $"LDAP result {(int)response.ResultCode} ({response.ResultCode}) {response.ErrorMessage}".TrimEnd();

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
