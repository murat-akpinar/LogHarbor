using System.Text.Json.Serialization;
using LogHarbor.Core.Auth;
using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;

namespace LogHarbor.Api.Endpoints;

public static class SettingsEndpoints
{
    public sealed record ArchiveSettingsRequest(
        int? CompressAfterDays, int? HydrationKeepDays, int? RetentionDays, long? MaxDatabaseBytes);

    public sealed record RedactionSettingsRequest(string?[]? Properties);

    /// <summary>A deny-list is read by a person; past a screenful nobody can say what it does.</summary>
    public const int MaxRedactedProperties = 50;

    /// <summary>Longer than any property name a sink actually writes, and the entries are
    /// fragments of names rather than whole ones.</summary>
    public const int MaxRedactedNameLength = 64;

    public static void MapSettings(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/settings");

        group.MapGet("/archive", async (ISettingsStore store, CancellationToken cancellationToken) =>
            Results.Ok(await store.GetArchiveSettingsAsync(cancellationToken)));

        group.MapPut("/archive", async (
            ArchiveSettingsRequest request, ISettingsStore store, CancellationToken cancellationToken) =>
        {
            var errors = new Dictionary<string, string[]>();
            if (request.CompressAfterDays is not (>= 0 and <= ArchiveSettings.MaxDays))
            {
                errors["compressAfterDays"] = [$"Must be 0 (disabled) or 1 to {ArchiveSettings.MaxDays} days."];
            }
            if (request.HydrationKeepDays is not (>= 1 and <= ArchiveSettings.MaxDays))
            {
                errors["hydrationKeepDays"] = [$"Must be 1 to {ArchiveSettings.MaxDays} days."];
            }
            if (request.RetentionDays is not (>= 1 and <= ArchiveSettings.MaxDays))
            {
                errors["retentionDays"] = [$"Must be 1 to {ArchiveSettings.MaxDays} days."];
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
            // Checked after that, or a stored ceiling that is too small would be saved again with a 200.
            // A negative one already means off, so it is kept as 0.
            var stored = await store.GetArchiveSettingsAsync(cancellationToken);
            if (request.MaxDatabaseBytes is null && ReferenceEquals(stored, ArchiveSettings.Unreadable))
            {
                return Problems.BadRequest(
                    "The stored archive settings cannot be read, so the size ceiling they held is unknown. " +
                    "Send maxDatabaseBytes as well: 0 for no ceiling, or its size in bytes.");
            }
            var maxDatabaseBytes = request.MaxDatabaseBytes ?? Math.Max(0, stored.MaxDatabaseBytes);
            if (maxDatabaseBytes < 0)
            {
                errors["maxDatabaseBytes"] = ["Must be 0 (disabled) or a positive size in bytes."];
            }
            // a tiny but non-zero cap would delete history on every pass and still never fit,
            // so refuse it rather than let it quietly shred the data
            else if (maxDatabaseBytes is > 0 and < ArchiveSettings.MinimumSizeCapBytes)
            {
                errors["maxDatabaseBytes"] = [
                    $"Must be 0 (disabled) or at least {ArchiveSettings.MinimumSizeCapBytes / (1024 * 1024)} MB."];
            }
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            var settings = new ArchiveSettings
            {
                CompressAfterDays = request.CompressAfterDays!.Value,
                HydrationKeepDays = request.HydrationKeepDays!.Value,
                RetentionDays = request.RetentionDays!.Value,
                MaxDatabaseBytes = maxDatabaseBytes,
            };
            await store.SaveArchiveSettingsAsync(settings, cancellationToken);
            return Results.Ok(settings);
        });

        group.MapGet("/redaction", async (ISettingsStore store, CancellationToken cancellationToken) =>
            Results.Ok(await store.GetRedactionSettingsAsync(cancellationToken)));

        group.MapPut("/redaction", async (
            RedactionSettingsRequest request, ISettingsStore store, CancellationToken cancellationToken) =>
        {
            // not taken for an empty list: that would stop all masking without anybody asking for it
            if (request.Properties is not { } sent || sent.Contains(null))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["properties"] = ["Must be a list of names. Send an empty list to redact nothing."],
                });
            }

            // trimmed, lowercased and deduplicated here rather than at match time: the list is
            // read by a person and matched case-insensitively, so two entries differing only in
            // case, or in the form of an i, are one rule wearing two hats
            var names = sent
                .Select(name => name!.Trim().ToLowerInvariant())
                .Where(name => name.Length > 0)
                .DistinctBy(DeniedNames.FoldI)
                .ToArray();

            var errors = new Dictionary<string, string[]>();
            if (names.Length > MaxRedactedProperties)
            {
                errors["properties"] = [$"At most {MaxRedactedProperties} names."];
            }
            else if (Array.Find(names, name => name.Length > MaxRedactedNameLength) is { } tooLong)
            {
                // half of a surrogate pair is no character
                var end = MaxRedactedNameLength - (char.IsHighSurrogate(tooLong[MaxRedactedNameLength - 1]) ? 1 : 0);
                errors["properties"] = [
                    $"'{DisplayName.SpellOutUnseen(tooLong[..end])}…' is longer than {MaxRedactedNameLength} characters."];
            }
            // a paste accident: the list would show the plain name while the property of that name
            // is stored in clear
            else if (Array.Find(names, name => DisplayName.SpellOutUnseen(name) != name) is { } unseen)
            {
                errors["properties"] = [
                    $"'{DisplayName.SpellOutUnseen(unseen)}' contains an invisible character or an unusual space, written here as \\u and its code. "
                    + "If it was pasted by accident, remove it; if the property's name really has it, list the part before or after it."];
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
            var current = await store.GetLdapSettingsAsync(cancellationToken);
            var settings = request.ToSettings(current);
            var errors = Validate(settings);
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }
            settings = WithoutGaps(settings);
            // with no local account LDAP is all that keeps authentication on, and switching it off
            // would open the whole server; the last local admin can never be deleted, so one is enough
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

            // an unknown security value would connect without TLS and send the password in the clear.
            // Disabled on purpose: a half-filled card may be tested, and the directory's answer says more
            var stored = await store.GetLdapSettingsAsync(cancellationToken);
            var settings = request.Settings?.ToSettings(stored) ?? stored;
            if (request.Settings is not null && Validate(settings with { Enabled = false }) is { Count: > 0 } errors)
            {
                return Results.ValidationProblem(errors);
            }

            string? unsavedCertificate = null;
            if (request.Certificate is not null)
            {
                try
                {
                    unsavedCertificate = LdapCertificates.Import(request.Certificate);
                }
                catch (LdapCertificateException exception)
                {
                    return CertificateProblem(exception);
                }
            }

            // what is on screen, so the button works before saving; stored settings otherwise.
            // The certificate is not among the fields on screen, so it is added to either
            settings = settings with { CaCertificatePem = unsavedCertificate ?? stored.CaCertificatePem };
            // stored ones too: they may be older than the check, or saved half-filled
            var hostErrors = new Dictionary<string, string[]>();
            AddHostErrors(hostErrors, settings, "Required to test a sign-in.");
            if (hostErrors.Count > 0)
            {
                return Results.ValidationProblem(hostErrors);
            }
            // Enabled decides whether the login page offers LDAP, not whether a test may run
            settings = WithoutGaps(settings) with { Enabled = true };
            var results = await ldap.TestAsync(settings, request.Username, request.Password, cancellationToken);
            var servers = new List<LdapServerTest>();
            foreach (var (host, result) in settings.Hosts.Zip(results))
            {
                servers.Add(await DescribeTestAsync(settings with { Host = host }, result, cancellationToken));
            }
            // the one a sign-in would stop at
            var decisive = results.TakeWhile(result => result.Contact == LdapContact.Unreachable).Count();
            var answer = servers[Math.Min(decisive, servers.Count - 1)];
            return Results.Ok(new LdapTestResponse(answer) { Servers = servers.Count > 1 ? servers : null });
        });

        MapLdapCertificate(group);
    }

    private static void MapLdapCertificate(RouteGroupBuilder group)
    {
        group.MapGet("/ldap/certificate", async (ISettingsStore store, CancellationToken cancellationToken) =>
        {
            var pem = (await store.GetLdapSettingsAsync(cancellationToken)).CaCertificatePem;
            try
            {
                return Results.Ok(new LdapCertificateResponse(pem is null ? [] : LdapCertificates.Describe(pem)));
            }
            catch (LdapCertificateException)
            {
                return Results.Problem(statusCode: StatusCodes.Status500InternalServerError,
                    title: "The stored CA certificate cannot be read",
                    detail: "Directory sign-in is refused until it is uploaded again or deleted.");
            }
        });

        // the file's bytes and nothing else: a form would bring a file name along, and there is no use for one
        group.MapPut("/ldap/certificate", async (
            HttpRequest request, ISettingsStore store, CancellationToken cancellationToken) =>
        {
            var content = await RequestBody.ReadCappedAsync(request, LdapCertificates.MaxBytes, cancellationToken);
            try
            {
                var pem = LdapCertificates.Import(content ?? throw LdapCertificates.TooLarge());
                // described first: what cannot be shown must not be stored, sign-in reads it the same way
                var response = new LdapCertificateResponse(LdapCertificates.Describe(pem));
                await store.SaveLdapCertificateAsync(pem, cancellationToken);
                return Results.Ok(response);
            }
            catch (LdapCertificateException exception)
            {
                return CertificateProblem(exception);
            }
        });

        group.MapDelete("/ldap/certificate", async (ISettingsStore store, CancellationToken cancellationToken) =>
        {
            await store.SaveLdapCertificateAsync(null, cancellationToken);
            return Results.NoContent();
        });
    }

    private static async Task<LdapServerTest> DescribeTestAsync(
        LdapSettings settings, LdapAuthResult result, CancellationToken cancellationToken) => new()
    {
        Bound = result.Bound,
        Succeeded = result.Succeeded,
        Role = result.Role,
        Groups = result.Groups,
        GroupsOmitted = result.GroupsOmitted,
        NestedGroupsProblem = result.NestedGroupsProblem,
        // here and not in the authenticator: a login must not open a second connection
        Detail = result.CertificateSuspected
            ? $"{result.Failure}. {await LdapCertificateProbe.ExplainAsync(settings, cancellationToken)}"
            : result.Failure,
        CertificateVerified = result.CertificateVerified,
        Host = result.Server,
        PasswordWithheld = result.Contact == LdapContact.Withheld,
    };

    /// <remarks>
    /// Groups name a person's departments and projects, and Detail says exactly why a sign-in failed:
    /// both are for an admin diagnosing the card, never for the login response or the log.
    /// </remarks>
    public record LdapTestOutcome
    {
        public bool Bound { get; init; }
        public bool Succeeded { get; init; }
        public string? Role { get; init; }
        public IReadOnlyList<string> Groups { get; init; } = [];
        public int GroupsOmitted { get; init; }
        public string? NestedGroupsProblem { get; init; }
        public string? Detail { get; init; }
        public bool CertificateVerified { get; init; }
    }

    public sealed record LdapServerTest : LdapTestOutcome
    {
        public string? Host { get; init; }

        /// <summary>The server is ready, but one before it had not accepted the password.</summary>
        public bool PasswordWithheld { get; init; }
    }

    /// <summary>What a sign-in would get, and each server by itself when there are several.</summary>
    public sealed record LdapTestResponse : LdapTestOutcome
    {
        public LdapTestResponse(LdapTestOutcome answer) : base(answer)
        {
        }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<LdapServerTest>? Servers { get; init; }
    }

    private static IResult CertificateProblem(LdapCertificateException exception) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { ["certificate"] = [exception.Message] });

    /// <summary>Empty when none is stored.</summary>
    public sealed record LdapCertificateResponse(IReadOnlyList<LdapCertificateInfo> Certificates);

    private static LdapSettings WithoutStamp(LdapSettings settings) => settings with { SessionStamp = null };

    /// <param name="Certificate">A CA certificate file that is not saved yet, base64 in JSON.</param>
    public sealed record LdapTestRequest(
        string? Username, string? Password, LdapSettingsRequest? Settings, byte[]? Certificate);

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
        bool? AllowInvalidCertificate,
        string?[]? SpareHosts)
    {
        /// <summary>Spare hosts left out stay as they are stored: a client from before the field existed must
        /// not drop them without a word. Empty ones are still in place here, so that an error names the
        /// right field; see <see cref="WithoutGaps"/>.</summary>
        public LdapSettings ToSettings(LdapSettings stored) => new()
        {
            SpareHosts = SpareHosts is null ? stored.SpareHosts : [.. SpareHosts.Select(host => (host ?? "").Trim())],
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

    private static LdapSettings WithoutGaps(LdapSettings settings) =>
        settings with { SpareHosts = [.. settings.SpareHosts.Where(host => host.Length > 0)] };

    private const int MaxSpareHosts = 2;

    private static void AddHostErrors(Dictionary<string, string[]> errors, LdapSettings settings, string whenEmpty)
    {
        if (HostProblem(settings.Host, whenEmpty) is { } problem)
        {
            errors["host"] = [problem];
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { settings.Host };
        for (var i = 0; i < settings.SpareHosts.Count; i++)
        {
            var host = settings.SpareHosts[i];
            if (host.Length == 0)
            {
                continue;
            }
            if (HostProblem(host, whenEmpty) is { } spareProblem)
            {
                errors[$"spareHosts[{i}]"] = [spareProblem];
            }
            else if (!seen.Add(host))
            {
                errors[$"spareHosts[{i}]"] = ["This server is already in a field above."];
            }
        }
    }

    /// <summary>Refused rather than tidied up: dropping a pasted "ldaps://" or ":636" could silently
    /// contradict the Connection and Port fields.</summary>
    private static string? HostProblem(string host, string whenEmpty) =>
        host.Length == 0 ? whenEmpty
        : LdapHost.IsValid(host) ? null
        : "Type one DNS name or IP address and nothing else, such as dc01.corp.example, 10.0.0.5 or 2001:db8::5 "
          + "(no brackets, %zone or final dot). The port goes in the Port field, and LDAPS or StartTLS is chosen under Connection.";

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
        if (settings.SpareHosts.Count > MaxSpareHosts)
        {
            errors["spareHosts"] = ["At most two further servers."];
        }
        if (!settings.Enabled)
        {
            return errors;
        }

        AddHostErrors(errors, settings, "Required when LDAP sign-in is enabled.");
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
