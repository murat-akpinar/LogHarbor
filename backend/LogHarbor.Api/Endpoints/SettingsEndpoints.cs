using LogHarbor.Core.Auth;
using LogHarbor.Core.Storage;

namespace LogHarbor.Api.Endpoints;

public static class SettingsEndpoints
{
    public sealed record ArchiveSettingsRequest(
        int? CompressAfterDays, int? HydrationKeepDays, int? RetentionDays, long? MaxDatabaseBytes);

    public sealed record RedactionSettingsRequest(string[]? Properties);

    /// <summary>A deny-list is read by a person; past a screenful nobody can say what it does.</summary>
    public const int MaxRedactedProperties = 50;

    /// <summary>Longer than any property name a sink actually writes, and the entries are
    /// fragments of names rather than whole ones.</summary>
    public const int MaxRedactedNameLength = 64;

    /// <summary>Below this a cap would fight the ingestion limits rather than protect the disk:
    /// one MaxBatchBytes batch has to fit with room to spare.</summary>
    public const long MinimumSizeCapBytes = 64 * 1024 * 1024;

    public static void MapSettings(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/settings");

        group.MapGet("/archive", async (ISettingsStore store, CancellationToken cancellationToken) =>
            Results.Ok(await store.GetArchiveSettingsAsync(cancellationToken)));

        group.MapPut("/archive", async (
            ArchiveSettingsRequest request, ISettingsStore store, CancellationToken cancellationToken) =>
        {
            var errors = new Dictionary<string, string[]>();
            if (request.CompressAfterDays is not >= 0)
            {
                errors["compressAfterDays"] = ["Must be 0 (disabled) or a positive number of days."];
            }
            if (request.HydrationKeepDays is not >= 1)
            {
                errors["hydrationKeepDays"] = ["Must be at least 1 day."];
            }
            if (request.RetentionDays is not >= 1)
            {
                errors["retentionDays"] = ["Must be at least 1 day."];
            }
            // retention shorter than the compression delay means every day is archived to a file
            // and deleted again on the same pass — the compression work is pure waste, and the
            // setting reads as if it keeps data longer than it does
            if (errors.Count == 0 && request.CompressAfterDays > 0
                && request.RetentionDays < request.CompressAfterDays)
            {
                errors["retentionDays"] = [
                    $"Must be at least the compression delay ({request.CompressAfterDays} days), " +
                    "otherwise days would be compressed and deleted on the same pass."];
            }
            // Omitted means "leave it alone", not "disable it": the field arrived after the
            // other three, and a client that does not know about it must not silently switch
            // off a ceiling someone set deliberately.
            if (request.MaxDatabaseBytes is < 0)
            {
                errors["maxDatabaseBytes"] = ["Must be 0 (disabled) or a positive size in bytes."];
            }
            // a tiny but non-zero cap would delete history on every pass and still never fit,
            // so refuse it rather than let it quietly shred the data
            else if (request.MaxDatabaseBytes is > 0 and < MinimumSizeCapBytes)
            {
                errors["maxDatabaseBytes"] = [
                    $"Must be 0 (disabled) or at least {MinimumSizeCapBytes / (1024 * 1024)} MB."];
            }
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var current = await store.GetArchiveSettingsAsync(cancellationToken);
            var settings = new ArchiveSettings
            {
                CompressAfterDays = request.CompressAfterDays!.Value,
                HydrationKeepDays = request.HydrationKeepDays!.Value,
                RetentionDays = request.RetentionDays!.Value,
                MaxDatabaseBytes = request.MaxDatabaseBytes ?? current.MaxDatabaseBytes,
            };
            await store.SaveArchiveSettingsAsync(settings, cancellationToken);
            return Results.Ok(settings);
        });

        group.MapGet("/redaction", async (ISettingsStore store, CancellationToken cancellationToken) =>
            Results.Ok(await store.GetRedactionSettingsAsync(cancellationToken)));

        group.MapPut("/redaction", async (
            RedactionSettingsRequest request, ISettingsStore store, CancellationToken cancellationToken) =>
        {
            // trimmed, lowercased and deduplicated here rather than at match time: the list is
            // read by a person and matched case-insensitively, so two entries differing only in
            // case are one rule wearing two hats
            var names = (request.Properties ?? [])
                .Select(name => name.Trim().ToLowerInvariant())
                .Where(name => name.Length > 0)
                .Distinct()
                .ToArray();

            var errors = new Dictionary<string, string[]>();
            if (names.Length > MaxRedactedProperties)
            {
                errors["properties"] = [$"At most {MaxRedactedProperties} names."];
            }
            else if (Array.Find(names, name => name.Length > MaxRedactedNameLength) is { } tooLong)
            {
                errors["properties"] = [
                    $"'{tooLong[..MaxRedactedNameLength]}…' is longer than {MaxRedactedNameLength} characters."];
            }
            // a control character cannot appear in a JSON property name that any sink writes, so
            // one in the list is a paste accident that would silently match nothing
            else if (Array.Find(names, name => name.Any(char.IsControl)) is not null)
            {
                errors["properties"] = ["Names cannot contain control characters."];
            }
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var settings = new RedactionSettings { Properties = names };
            await store.SaveRedactionSettingsAsync(settings, cancellationToken);
            return Results.Ok(settings);
        });

        group.MapGet("/ldap", async (ISettingsStore store, CancellationToken cancellationToken) =>
            Results.Ok(WithoutStamp(await store.GetLdapSettingsAsync(cancellationToken))));

        group.MapPut("/ldap", async (
            LdapSettingsRequest request, ISettingsStore store, IUserStore users,
            Auth.AuthService authService, CancellationToken cancellationToken) =>
        {
            var settings = request.ToSettings();
            var errors = Validate(settings);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }
            // with no local account LDAP is all that keeps authentication on, and switching it off
            // would open the whole server; the last local admin can never be deleted, so one is enough
            var current = await store.GetLdapSettingsAsync(cancellationToken);
            var switchedOff = current.Enabled && !settings.Enabled;
            if (switchedOff && await users.CountAdminsAsync(cancellationToken) == 0)
            {
                return Problems.BadRequest("LDAP is the only way to sign in",
                    "Create a local admin account first; without one, turning LDAP off would leave " +
                    "the server open to anyone.");
            }
            await store.SaveLdapSettingsAsync(
                settings with { SessionStamp = switchedOff ? Guid.NewGuid().ToString("N") : current.SessionStamp },
                cancellationToken);
            // enabling LDAP turns authentication on even with no local users, and the gate
            // caches that answer
            authService.Invalidate();
            return Results.Ok(settings);
        });

        // The point of the card: a wrong baseDn, a group spelled differently in this domain or
        // an untrusted certificate are all invisible until someone tries to sign in, and then
        // they are a 401 with no reason. Creates no session.
        group.MapPost("/ldap/test", async (
            LdapTestRequest request,
            ISettingsStore store,
            ILdapAuthenticator ldap,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrEmpty(request.Username) || string.IsNullOrEmpty(request.Password))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid request", detail: "username and password are required.");
            }

            // what is on screen, so the button works before saving; stored settings otherwise
            var settings = request.Settings?.ToSettings() ?? await store.GetLdapSettingsAsync(cancellationToken);
            // Enabled decides whether the login page offers LDAP, not whether a test may run
            var result = await ldap.AuthenticateAsync(
                settings with { Enabled = true }, request.Username, request.Password, cancellationToken);

            return Results.Ok(new
            {
                bound = result.Bound,
                succeeded = result.Succeeded,
                role = result.Role,
                // groups name a person's departments and projects, and detail says exactly why
                // a sign-in failed: both are for an admin diagnosing the card, never for the
                // login response or the log
                groups = result.Groups,
                detail = result.Failure,
            });
        });
    }

    private static LdapSettings WithoutStamp(LdapSettings settings) => settings with { SessionStamp = null };

    public sealed record LdapTestRequest(string? Username, string? Password, LdapSettingsRequest? Settings);

    public sealed record LdapSettingsRequest(
        bool? Enabled,
        string? Host,
        int? Port,
        string? Security,
        string? BaseDn,
        string? UpnSuffix,
        string? UserDnPattern,
        string? AdminGroup,
        string? ViewerGroup,
        bool? NestedGroups,
        bool? AllowInvalidCertificate)
    {
        public LdapSettings ToSettings() => new()
        {
            AllowInvalidCertificate = AllowInvalidCertificate ?? false,
            Enabled = Enabled ?? false,
            Host = (Host ?? "").Trim(),
            Port = Port ?? 636,
            Security = (Security ?? LdapSecurity.Ldaps).Trim().ToLowerInvariant(),
            BaseDn = (BaseDn ?? "").Trim(),
            UpnSuffix = (UpnSuffix ?? "").Trim(),
            UserDnPattern = (UserDnPattern ?? "").Trim(),
            AdminGroup = (AdminGroup ?? "").Trim(),
            ViewerGroup = (ViewerGroup ?? "").Trim(),
            NestedGroups = NestedGroups ?? false,
        };
    }

    /// <summary>Catches what would otherwise surface only as a 401 with no reason. Enforced
    /// only when LDAP is switched on — a half-filled card saved disabled is someone still
    /// typing.</summary>
    private static Dictionary<string, string[]> Validate(LdapSettings settings)
    {
        var errors = new Dictionary<string, string[]>();
        if (!LdapSecurity.IsValid(settings.Security))
        {
            errors["security"] = [$"Must be one of {LdapSecurity.Ldaps}, {LdapSecurity.StartTls}, {LdapSecurity.None}."];
        }
        if (settings.Port is < 1 or > 65535)
        {
            errors["port"] = ["Must be between 1 and 65535."];
        }
        if (!settings.Enabled)
        {
            return errors;
        }

        if (settings.Host.Length == 0)
        {
            errors["host"] = ["Required when LDAP sign-in is enabled."];
        }
        if (settings.BaseDn.Length == 0)
        {
            errors["baseDn"] = ["Required when LDAP sign-in is enabled."];
        }
        // without one of these there is no way to turn a username into something to bind as,
        // and every sign-in fails identically no matter what the user types
        if (settings.UserDnPattern.Length == 0 && settings.UpnSuffix.Length == 0)
        {
            var message = "Set a UPN suffix (Active Directory) or a user DN pattern (anything else); " +
                          "without one there is nothing to bind as.";
            errors["upnSuffix"] = [message];
            errors["userDnPattern"] = [message];
        }
        if (settings.UserDnPattern.Length > 0 && !settings.UserDnPattern.Contains("{0}", StringComparison.Ordinal))
        {
            errors["userDnPattern"] = ["Must contain {0}, which is replaced with the username."];
        }
        // both empty means nobody can ever be granted a role, so every correct password is
        // still a 401 — the single most confusing way for this feature to be misconfigured
        if (settings.AdminGroup.Length == 0 && settings.ViewerGroup.Length == 0)
        {
            var message = "Set at least one group, otherwise no directory user can be granted a role.";
            errors["adminGroup"] = [message];
            errors["viewerGroup"] = [message];
        }
        return errors;
    }
}
