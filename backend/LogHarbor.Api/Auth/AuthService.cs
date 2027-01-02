using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using LogHarbor.Core.Auth;
using LogHarbor.Core.Storage;

namespace LogHarbor.Api.Auth;

/// <summary>
/// Auth is enabled when at least one local user exists, or when LDAP sign-in is configured.
/// The flag is cached because the gate middleware asks on every request; user create/delete
/// and a settings save invalidate it.
/// </summary>
/// <remarks>
/// The LDAP half is not a nicety. Counting local users was the whole test, and an LDAP-only
/// install legitimately has none — so /api/auth/status answered authRequired=false, the SPA
/// never showed a login page, and every endpoint behind the gate opened to anyone who could
/// reach the port. Turning directory sign-in on has to turn authentication on with it.
/// </remarks>
public sealed class AuthService
{
    /// <summary>The id claim of a session that came from the directory rather than the users
    /// table. Local ids start at 1, so it can never collide with a real account.</summary>
    public const string DirectoryPrincipalId = "0";

    public static bool IsDirectorySession(ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClaimTypes.NameIdentifier) == DirectoryPrincipalId;

    private readonly IUserStore _users;
    private readonly ISettingsStore _settings;

    /// <summary>What a session was opened under: the password of a local account (User.SessionStamp),
    /// LdapSettings.SessionStamp for a directory one.</summary>
    public const string SessionStampClaim = "logharbor:session_stamp";

    /// <summary>What the gate has looked up so far; null means not asked yet. Stamps: id -> current
    /// stamp, null when the account is gone.</summary>
    private sealed class SessionFacts
    {
        public StrongBox<bool>? AuthEnabled { get; set; }
        public ConcurrentDictionary<long, string?> Stamps { get; } = new();
        public LdapSettings? Directory { get; set; }
    }

    // Replaced whenever a user, a password or the LDAP settings change, so the change takes effect
    // on the very next request. Replaced, not cleared: a read that started before the change then
    // lands in the discarded copy. Every reader takes the copy once, for the same reason.
    private volatile SessionFacts _facts = new();

    public AuthService(IUserStore users, ISettingsStore settings)
    {
        _users = users;
        _settings = settings;
    }

    public async ValueTask<bool> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        var facts = _facts;
        var enabled = facts.AuthEnabled ??= new(
            await _users.CountAsync(cancellationToken) > 0 || await IsLdapEnabledAsync(cancellationToken));
        return enabled.Value;
    }

    /// <summary>Whether directory sign-in is offered, so the login page can show the choice.</summary>
    public async ValueTask<bool> IsLdapEnabledAsync(CancellationToken cancellationToken = default)
        => (await _settings.GetLdapSettingsAsync(cancellationToken)).Enabled;

    /// <summary>
    /// Whether the signed-in principal still corresponds to a real account and its current password.
    /// </summary>
    /// <remarks>
    /// Identity and role ride in the cookie so the gate costs no database read per request, but
    /// nothing re-checked that the account still existed: a deleted user kept working, with its
    /// original role, for the life of the cookie — seven days, renewed indefinitely by an open tab.
    /// Firing someone did not lock them out. This adds one cached lookup per user, not a read per
    /// request; the cache is invalidated on any create, delete or password change. The password half
    /// is there because changing it is what somebody does about a stolen session, and the stolen
    /// one used to carry on. A cookie from before the stamp existed has none and is refused.
    /// </remarks>
    public async ValueTask<bool> SessionIsCurrentAsync(
        ClaimsPrincipal principal, CancellationToken cancellationToken = default)
    {
        var facts = _facts;
        // A directory principal has no local row by design, so asking the users table whether it
        // still exists always answers no — and the gate would sign them straight back out on the
        // request after the one that logged them in. Their membership was checked at login and is
        // re-checked at the next one, so what is left to ask is whether the directory still decides
        // who gets in at all: with LDAP turned off, nobody could sign in this way again.
        if (IsDirectorySession(principal))
        {
            var directory = facts.Directory ??= await _settings.GetLdapSettingsAsync(cancellationToken);
            return directory.Enabled && principal.FindFirstValue(SessionStampClaim) == directory.SessionStamp;
        }
        if (!long.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id))
        {
            return false;
        }
        if (!facts.Stamps.TryGetValue(id, out var current))
        {
            current = (await _users.FindAsync(id, cancellationToken))?.SessionStamp;
            facts.Stamps[id] = current;
        }
        return current is not null && principal.FindFirstValue(SessionStampClaim) == current;
    }

    /// <summary>
    /// The gate's question, asked again for a connection that is already open. An anonymous one
    /// passes only while authentication is off, so it ends when the first account is created.
    /// </summary>
    public async ValueTask<bool> MayStayConnectedAsync(
        ClaimsPrincipal? principal, CancellationToken cancellationToken = default) =>
        !await IsEnabledAsync(cancellationToken)
        || (principal is not null && await SessionIsCurrentAsync(principal, cancellationToken));

    public void Invalidate() => _facts = new();
}
