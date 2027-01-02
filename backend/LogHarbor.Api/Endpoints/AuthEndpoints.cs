using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using LogHarbor.Api.Auth;
using LogHarbor.Core.Auth;
using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;

namespace LogHarbor.Api.Endpoints;

public static class AuthEndpoints
{
    public const string LoginRateLimitPolicy = "login";
    public const int MinPasswordLength = 8;

    /// <summary>Method is "standard" (the local user table) or "ldap"; absent means standard,
    /// so a client written before directory sign-in existed keeps working.</summary>
    public sealed record LoginRequest(string? Username, string? Password, string? Method);

    public const string LdapMethod = "ldap";

    /// <summary>Where a user came from, as the users list and the status name it.</summary>
    public const string LocalSource = "local";
    public const string DirectorySource = "ldap";

    private const int MaxLoggedUsernameLength = 64;

    private const int Ipv6NetworkBytes = 64 / 8;

    private const string AuthLogCategory = "LogHarbor.Auth";

    public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);

    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth");

        group.MapPost("/login", LoginAsync).RequireRateLimiting(LoginRateLimitPolicy);
        // cast: a lone HttpContext parameter would otherwise bind to the RequestDelegate overload, discarding the result
        group.MapPost("/logout", (Delegate)LogoutAsync);
        // rate limited like login: it verifies the current password, so it is a guessing oracle too
        group.MapPost("/password", ChangePasswordAsync).RequireRateLimiting(LoginRateLimitPolicy);
        group.MapGet("/status", async (HttpContext context, AuthService authService, CancellationToken cancellationToken) =>
        {
            var enabled = await authService.IsEnabledAsync(cancellationToken);
            var authenticated = !enabled || (context.User.Identity?.IsAuthenticated ?? false);
            return Results.Ok(new
            {
                authRequired = enabled,
                authenticated,
                username = authenticated ? context.User.Identity?.Name : null,
                role = enabled
                    ? context.User.FindFirstValue(ClaimTypes.Role)
                    : UserRole.Admin, // no accounts yet: everyone can do everything
                mustChangePassword = AuthPolicy.MustChangePassword(context),
                // whose password this is, so Settings offers a change only to a local account
                source = enabled && authenticated
                    ? AuthService.IsDirectorySession(context.User) ? DirectorySource : LocalSource
                    : null,
                // unauthenticated on purpose: the login page has to know whether to offer the
                // directory tab before anyone has signed in, and "this server can talk to a
                // directory" is not something an attacker learns anything from
                ldapEnabled = await authService.IsLdapEnabledAsync(cancellationToken),
            });
        });
    }

    /// <summary>Whose attempts add up under a per-client limit. Only for counting: a log line names
    /// the full address (<see cref="IngestRejectionRecorder.ClientOf"/>).</summary>
    /// <remarks>
    /// One IPv6 host normally owns a whole /64, so counting single addresses would give it a fresh
    /// allowance for every attempt. The zone stays in the key because fe80::/64 exists on every link.
    /// </remarks>
    public static string ClientLimitKey(IPAddress? address)
    {
        if (address is null)
        {
            // one shared bucket: a client that cannot be told apart must not escape the limit
            return "unknown";
        }
        if (address.IsIPv4MappedToIPv6)
        {
            // how a dual-stack socket reports IPv4; all of them share one /64, so a single client
            // could lock everybody out
            address = address.MapToIPv4();
        }
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }
        var network = address.GetAddressBytes();
        Array.Clear(network, Ipv6NetworkBytes, network.Length - Ipv6NetworkBytes);
        return new IPAddress(network, address.ScopeId).ToString();
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request,
        HttpContext context,
        AuthService authService,
        IUserStore userStore,
        ISettingsStore settingsStore,
        ILdapAuthenticator ldap,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!await authService.IsEnabledAsync(cancellationToken))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Auth is not enabled", detail: "No users exist; create one under Settings.");
        }
        if (string.IsNullOrEmpty(request.Username) || string.IsNullOrEmpty(request.Password))
        {
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid credentials");
        }

        var viaDirectory = string.Equals(request.Method, LdapMethod, StringComparison.OrdinalIgnoreCase);
        var user = viaDirectory
            ? await AuthenticateLdapAsync(
                request, IngestRejectionRecorder.ClientOf(context), settingsStore, ldap,
                loggerFactory.CreateLogger("LogHarbor.Ldap"), cancellationToken)
            : await userStore.AuthenticateAsync(request.Username, request.Password, cancellationToken);
        if (user is null)
        {
            if (!viaDirectory)
            {
                loggerFactory.CreateLogger(AuthLogCategory).LogWarning(
                    "Sign-in refused for {Username} from {Client}: wrong username or password",
                    ForLog(request.Username), IngestRejectionRecorder.ClientOf(context));
            }
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid credentials");
        }

        // after the credentials are accepted and before the cookie goes out: a failed attempt
        // must not stamp anything, and "last signed in" has to mean the session actually started
        if (viaDirectory)
        {
            await userStore.RecordDirectoryLoginAsync(user.Username, user.Role, cancellationToken);
        }
        else
        {
            await userStore.RecordLoginAsync(user.Id, cancellationToken);
        }

        await SignInAsync(context, user);
        return Results.Ok(new
        {
            authenticated = true,
            username = user.Username,
            role = user.Role,
            mustChangePassword = user.MustChangePassword,
        });
    }

    /// <summary>
    /// A directory user as a <see cref="User"/>, without a row in the users table.
    /// </summary>
    /// <remarks>
    /// Nothing is written locally on purpose: there is no password to keep, and the role has to
    /// be re-read from the directory on every login anyway — a mirrored copy goes stale the
    /// moment somebody is moved out of a group, and then LogHarbor is enforcing a membership the
    /// directory no longer agrees with. Id 0 marks a principal with no local row, which is why
    /// SessionIsCurrentAsync has to let it through.
    /// </remarks>
    private static async Task<User?> AuthenticateLdapAsync(
        LoginRequest request,
        string? client,
        ISettingsStore settingsStore,
        ILdapAuthenticator ldap,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var settings = await settingsStore.GetLdapSettingsAsync(cancellationToken);
        var result = await ldap.AuthenticateAsync(
            settings, request.Username!, request.Password!, cancellationToken);
        if (result.Succeeded)
        {
            LogAnsweringServer(result, request.Username, client, logger);
            // an admin can gain nothing from the missing groups, so only the others get a line
            if (result.NestedGroupsProblem is not null && result.Role != UserRole.Admin)
            {
                logger.LogWarning(
                    "Nested groups could not all be read for {Username} from {Client}, signed in as {Role}: {Reason}",
                    ForLog(request.Username), client, result.Role, result.NestedGroupsProblem);
            }
            // the stamp from before the bind: LDAP switched off while it ran ends this session too
            return new User(0, request.Username!, result.Role!, "", MustChangePassword: false,
                SessionStamp: settings.SessionStamp);
        }

        // the caller gets 401 and nothing else whichever of these it was; the operator needs to
        // know which, or a misconfigured baseDn is indistinguishable from a typo'd password
        logger.LogWarning(
            "LDAP sign-in refused for {Username} from {Client}: {Reason}",
            ForLog(request.Username), client, string.Join("; ", RefusalReasons(result)));
        return null;
    }

    private static IEnumerable<string> RefusalReasons(LdapAuthResult result)
    {
        foreach (var line in result.Unreachable)
        {
            yield return line;
        }
        yield return result.Server is null ? $"{result.Failure}" : $"{result.Server}: {result.Failure}";
        if (result.NestedGroupsProblem is not null)
        {
            yield return $"nested groups could not all be read: {result.NestedGroupsProblem}";
        }
    }

    /// <summary>With one server there is nothing to tell apart, and nothing is logged.</summary>
    private static void LogAnsweringServer(LdapAuthResult result, string? username, string? client, ILogger logger)
    {
        if (result.Unreachable.Count > 0)
        {
            logger.LogWarning(
                "LDAP sign-in for {Username} from {Client} answered by {Server}, because another could not be asked: {Reason}",
                ForLog(username), client, result.Server, string.Join("; ", result.Unreachable));
        }
        else if (result.Server is not null)
        {
            logger.LogInformation("LDAP sign-in for {Username} from {Client} answered by {Server}",
                ForLog(username), client, result.Server);
        }
    }

    /// <summary>
    /// A rejected username is still attacker-supplied text on its way into the log.
    /// </summary>
    /// <remarks>
    /// A newline in it produced a convincing second entry — "LDAP sign-in refused for kotu" then
    /// "fail: SAHTE LOG SATIRI: ..." on its own line. The authenticator refuses such a username,
    /// but refusing it is exactly the path that logs it.
    /// </remarks>
    private static string ForLog(string? username)
    {
        if (string.IsNullOrEmpty(username))
        {
            return "(empty)";
        }
        return DisplayName.Clean(username, MaxLoggedUsernameLength);
    }

    private static async Task<IResult> LogoutAsync(HttpContext context)
    {
        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.NoContent();
    }

    /// <summary>Changes the signed-in user's own password. Clears MustChangePassword, which is what
    /// lets an account still on the old admin/admin default out of the gate (AuthPolicy).</summary>
    private static async Task<IResult> ChangePasswordAsync(
        ChangePasswordRequest request,
        HttpContext context,
        IUserStore userStore,
        AuthService authService,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var username = context.User.Identity?.Name;
        if (context.User.Identity?.IsAuthenticated != true || username is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Authentication required");
        }
        // the store knows accounts by name, and a local account may have the same one: with its
        // password, this session would change somebody else's account and then become it
        if (AuthService.IsDirectorySession(context.User))
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden,
                title: "Password is kept in the directory",
                detail: "This session was signed in through the directory; change the password there.");
        }
        if (string.IsNullOrEmpty(request.CurrentPassword) || string.IsNullOrEmpty(request.NewPassword))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid request", detail: "currentPassword and newPassword are required.");
        }
        if (request.NewPassword.Length < MinPasswordLength)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid request", detail: $"Password must be at least {MinPasswordLength} characters.");
        }
        if (request.NewPassword == request.CurrentPassword)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid request", detail: "The new password must differ from the current one.");
        }

        // re-verifying beats trusting the cookie: a walked-away-from browser cannot be used to lock the owner out
        var user = await userStore.AuthenticateAsync(username, request.CurrentPassword, cancellationToken);
        if (user is null)
        {
            loggerFactory.CreateLogger(AuthLogCategory).LogWarning(
                "Password change refused for {Username} from {Client}: wrong current password",
                ForLog(username), IngestRejectionRecorder.ClientOf(context));
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid credentials");
        }

        var updated = await userStore.SetPasswordAsync(user, request.NewPassword, cancellationToken);
        if (updated is null)
        {
            // somebody else changed it after the check above, so the password given is the old one
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid credentials");
        }
        authService.Invalidate();
        // every session of this account just ended, this one included: re-issue its cookie with the
        // new stamp and without the must-change claim
        await SignInAsync(context, updated);
        return Results.NoContent();
    }

    /// <summary>
    /// How long a directory sign-in is good for before the person has to prove themselves again.
    ///
    /// <para>This number exists because there is no other lever. A directory principal's role is
    /// whatever the directory answered at the moment they signed in, and LogHarbor cannot ask a
    /// second time: it binds as the person signing in and never keeps their password, so
    /// re-checking group membership would need a stored service credential this product
    /// deliberately does not have (docs/ldap.md). Their session expiring *is* the re-check.</para>
    ///
    /// <para>A working day, so somebody removed from the admin group in the morning has lost it
    /// by the evening. Local accounts need none of this — deleting one ends its session on the
    /// very next request, and there is no endpoint that changes a local role at all.</para>
    /// </summary>
    public static readonly TimeSpan DirectorySessionLifetime = TimeSpan.FromHours(12);

    private static Task SignInAsync(HttpContext context, User user)
    {
        var claims = new List<Claim>
        {
            // 0 for a directory principal (AuthService.DirectoryPrincipalId): no local row to point at
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Username),
            new(ClaimTypes.Role, user.Role),
        };
        if (user.MustChangePassword)
        {
            claims.Add(new Claim(AuthPolicy.MustChangePasswordClaim, "true"));
        }
        if (user.SessionStamp is not null)
        {
            claims.Add(new Claim(AuthService.SessionStampClaim, user.SessionStamp));
        }

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        if (user.Id.ToString() != AuthService.DirectoryPrincipalId)
        {
            // a local account keeps the scheme's own 7-day sliding session: its revocation path
            // is the users table, and that lands on the next request
            return context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
        }

        // AllowRefresh = false is the half of this that matters. The scheme slides, so an open
        // tab renewed a directory session forever and "the cookie lifetime is the window" bounded
        // nothing at all. A fixed expiry makes the window real.
        return context.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            principal,
            new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = DateTimeOffset.UtcNow + DirectorySessionLifetime,
                AllowRefresh = false,
            });
    }
}
