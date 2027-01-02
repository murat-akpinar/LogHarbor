using System.IO.Compression;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.RateLimiting;
using LogHarbor.Api;
using LogHarbor.Api.Alerting;
using LogHarbor.Api.Archiving;
using LogHarbor.Api.Auth;
using LogHarbor.Api.Endpoints;
using LogHarbor.Api.LiveTail;
using LogHarbor.Core.Alerting;
using LogHarbor.Core.Analysis;
using LogHarbor.Core.Archiving;
using LogHarbor.Core.Auth;
using LogHarbor.Core.Query;
using LogHarbor.Core.Storage;
using LogHarbor.Core.Telemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

var builder = WebApplication.CreateBuilder(args);

// A filter travels in the address, of the API and of the page itself. At Kestrel's 8 KB a filter the
// parser accepts was cut off before any endpoint could answer: 414, or on HTTP/2 a dropped
// connection. One character takes at most nine bytes there: three in UTF-8, each written as %XX.
const int bytesPerCharacter = 9;
const int restOfAddress = 8 * 1024;
const int addressBytes = QueryParser.MaxLength * bytesPerCharacter + restOfAddress;

// "Server: Kestrel" on every response names the stack to anyone scanning and buys nothing back
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestLineSize = addressBytes;
    // HTTP/2 has no request line: there the address is one more header
    options.Limits.Http2.MaxRequestHeaderFieldSize = addressBytes;
    options.Limits.MaxRequestHeadersTotalSize += addressBytes;
});

builder.Services.AddSingleton(new LogHarborDb(
    builder.Configuration["LogHarbor:DatabasePath"] ?? "data/logharbor.db"));
builder.Services.AddSingleton<IEventStore, SqliteEventStore>();
builder.Services.AddSingleton<IApiKeyStore, SqliteApiKeyStore>();
builder.Services.AddSingleton<IIngestRejectionStore, SqliteIngestRejectionStore>();
builder.Services.AddSingleton<IngestRejectionRecorder>();
builder.Services.AddSingleton<ISignalStore, SqliteSignalStore>();
builder.Services.AddSingleton<IArchiveStore, SqliteArchiveStore>();
builder.Services.AddSingleton<IDatabaseSizeStore, SqliteDatabaseSizeStore>();
builder.Services.AddSingleton<ISpanStore, SqliteSpanStore>();

// appsettings values are only defaults: values saved from the Settings page win (docs/archiving.md)
var archiveDefaults = new ArchiveSettings
{
    CompressAfterDays = builder.Configuration.GetValue("LogHarbor:Archive:CompressAfterDays", 90),
    HydrationKeepDays = builder.Configuration.GetValue("LogHarbor:Archive:HydrationKeepDays", 1),
    RetentionDays = builder.Configuration.GetValue("LogHarbor:RetentionDays", 365),
    // off by default: a ceiling that deletes history is not something to spring on someone
    // who never asked for it. Opt in from the Settings page or appsettings.
    MaxDatabaseBytes = builder.Configuration.GetValue<long>("LogHarbor:Archive:MaxDatabaseBytes", 0),
};
builder.Services.AddSingleton<ISettingsStore>(provider =>
    new SqliteSettingsStore(provider.GetRequiredService<LogHarborDb>(), archiveDefaults));
builder.Services.AddSingleton(provider =>
{
    var db = provider.GetRequiredService<LogHarborDb>();
    var archiveDirectory = builder.Configuration["LogHarbor:ArchivePath"]
        ?? Path.Combine(Path.GetDirectoryName(db.DatabasePath)!, "archive");
    return new Archiver(
        provider.GetRequiredService<IArchiveStore>(),
        provider.GetRequiredService<ISpanStore>(),
        provider.GetRequiredService<ISettingsStore>(),
        archiveDirectory);
});
builder.Services.AddSingleton<HydrationQueue>();
builder.Services.AddHostedService<HydrationWorker>();

builder.Services.AddSingleton<IAlertStore, SqliteAlertStore>();
// the default client logging writes the whole address at Information, and for Slack or Discord the
// path of that address is the credential. A failed call is still visible as the rule's lastError.
// Redirects stay off: the receiver would choose where the alert goes, and a 302 loses its body.
builder.Services.AddHttpClient(nameof(HttpWebhookSender))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
    .RemoveAllLoggers();
builder.Services.AddSingleton<IWebhookSender, HttpWebhookSender>();
builder.Services.AddSingleton<AlertEvaluator>();
builder.Services.AddSingleton<FindingScanner>();

// tests disable the schedulers: their timed passes would race the events tests seed
if (builder.Configuration.GetValue("LogHarbor:RunBackgroundJobs", true))
{
    builder.Services.AddHostedService<ArchiveScheduler>();
    builder.Services.AddHostedService<AlertScheduler>();
}

builder.Services.AddSignalR();
builder.Services.AddSingleton<TailSubscriptions>();
builder.Services.AddSingleton<TailBroadcaster>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<TailBroadcaster>());

// The SPA bundle went out uncompressed: 555 KB of JavaScript on every cold load, which the
// settings below take to about 184 KB. Kestrel serves wwwroot itself here — there is no reverse
// proxy in the single-container deployment to have done this for us.
builder.Services.AddResponseCompression(options =>
{
    // On the API responses this also covers, the risk to weigh is BREACH: it needs a secret in a
    // compressed body alongside attacker-controlled input, and the browser able to make the
    // credentialed request cross-site. The session cookie is SameSite=Strict, which denies the
    // last of those outright, and the one body that ever carries a secret — the token POST
    // /api/apikeys returns once — cannot be provoked from another origin for the same reason.
    options.EnableForHttps = true;
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
    [
        "application/javascript",
        "text/javascript",
        "image/svg+xml",
        "application/json",
    ]);
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

builder.Services.AddSingleton<IUserStore, SqliteUserStore>();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<ILdapAuthenticator, LdapAuthenticator>();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "logharbor_session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        // production is reached over HTTPS (README); serving over plain HTTP needs an
        // explicit opt-out (LogHarbor__AllowInsecureCookie=true), otherwise browsers drop the
        // Secure cookie and nobody can log in
        options.Cookie.SecurePolicy =
            builder.Environment.IsDevelopment() ||
            builder.Configuration.GetValue("LogHarbor:AllowInsecureCookie", false)
                ? CookieSecurePolicy.SameAsRequest
                : CookieSecurePolicy.Always;
        options.SlidingExpiration = true;
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        // this is an API + SPA: never redirect to a login page, just answer 401
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        // the cookie carries the role, so a deleted account, or a session opened under an old
        // password, would otherwise keep its access for the life of the cookie (7 days, renewed by
        // any open tab). Checked here and not in the gate below: /healthz and /api/auth are outside
        // the gate and read the same principal.
        options.Events.OnValidatePrincipal = async context =>
        {
            var authService = context.HttpContext.RequestServices.GetRequiredService<AuthService>();
            if (!await authService.SessionIsCurrentAsync(context.Principal!, context.HttpContext.RequestAborted))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    });
builder.Services.AddAuthorization();

var ingestionOptions = builder.Configuration.GetSection("LogHarbor").Get<IngestionOptions>() ?? new IngestionOptions();
builder.Services.AddSingleton(ingestionOptions);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // a throttled client drops the events it could not send, so the 429 is worth a row too.
    // The ingestion key is already resolved here: ApiKeyMiddleware runs earlier in the pipeline
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.HttpContext.Request.Path.StartsWithSegments("/api/events/raw")
            || context.HttpContext.Request.Path.StartsWithSegments("/v1"))
        {
            var recorder = context.HttpContext.RequestServices.GetRequiredService<IngestRejectionRecorder>();
            await recorder.RecordAsync(
                context.HttpContext,
                RejectionReasons.RateLimited,
                $"over IngestRateLimitPerMinute ({ingestionOptions.IngestRateLimitPerMinute})",
                cancellationToken);
        }
    };
    // partitioned by API key token: one noisy client cannot starve the others. Reads the key
    // exactly as the middleware does, Seq alias included, or Seq sinks would all share one bucket
    options.AddPolicy(IngestionEndpoints.RateLimitPolicy, context =>
        RateLimitPartition.GetFixedWindowLimiter(
            ApiKeyMiddleware.ReadToken(context.Request),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = ingestionOptions.IngestRateLimitPerMinute,
                Window = TimeSpan.FromMinutes(1),
            }));
    // brute-force protection: partitioned by client, counts every attempt
    options.AddPolicy(AuthEndpoints.LoginRateLimitPolicy, context =>
        RateLimitPartition.GetFixedWindowLimiter(
            AuthEndpoints.ClientLimitKey(context.Connection.RemoteIpAddress),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = ingestionOptions.LoginRateLimitPerMinute,
                Window = TimeSpan.FromMinutes(1),
            }));
});

builder.Services.AddProblemDetails();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// self-telemetry: metrics only,
// and only when an OTLP endpoint is configured — off by default, zero overhead otherwise.
// The exporter still honors the other standard OTEL_EXPORTER_OTLP_* env vars.
var otlpMetricsEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
if (!string.IsNullOrEmpty(otlpMetricsEndpoint))
{
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService("logharbor"))
        .WithMetrics(metrics => metrics
            .AddMeter(LogHarborMetrics.Meter.Name)
            .AddAspNetCoreInstrumentation()
            .AddOtlpExporter(options => options.Endpoint = new Uri(otlpMetricsEndpoint)));
}

// Checked before anything touches the database: a start that is going to be refused must not migrate
// it first. With both of its lists empty the forwarded headers middleware believes every sender, so a
// blank entry (compose's ${PROXY:-}) counts as not set and any other that is no address stops the
// start, instead of being skipped.
var knownProxies = (builder.Configuration.GetSection("LogHarbor:KnownProxies").Get<string[]>() ?? [])
    .Where(proxy => !string.IsNullOrWhiteSpace(proxy))
    .Select(proxy =>
        // the parser also takes short forms: 172.18.2 would quietly name 172.18.0.2
        IPAddress.TryParse(proxy, out var address) && (proxy.Contains(':') || proxy.Count(c => c == '.') == 3)
            ? address
            : throw new InvalidOperationException(
                $"LogHarbor__KnownProxies has an entry that is not an IP address: \"{proxy}\". Each entry " +
                "takes the address of one reverse proxy, such as 172.18.0.2 or fd00::2; host names and " +
                "ranges (172.18.0.0/16) are not accepted. Correct or remove it, then start LogHarbor again."))
    .ToArray();
// the framework's own switch registers that middleware trusting everybody
if (string.Equals(builder.Configuration["FORWARDEDHEADERS_ENABLED"], "true", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException(
        "ASPNETCORE_FORWARDEDHEADERS_ENABLED makes every client's X-Forwarded-For trusted, so anyone could " +
        "get past the login limit. Remove it and name the reverse proxy in LogHarbor__KnownProxies__0, " +
        "then start LogHarbor again.");
}
// The Settings page refuses these, but values from here never pass it, and the first maintenance pass
// deletes by them. Raising them to the minimum would still delete nearly everything, so the start stops.
RefuseFewerThanOneDay("LogHarbor__RetentionDays", archiveDefaults.RetentionDays, unset: 365);
RefuseFewerThanOneDay("LogHarbor__Archive__HydrationKeepDays", archiveDefaults.HydrationKeepDays, unset: 1);
if (archiveDefaults.MaxDatabaseBytes is > 0 and < ArchiveSettings.MinimumSizeCapBytes)
{
    throw new InvalidOperationException(
        $"LogHarbor__Archive__MaxDatabaseBytes is {archiveDefaults.MaxDatabaseBytes}, but it takes bytes: 0 (no " +
        $"ceiling) or at least {ArchiveSettings.MinimumSizeCapBytes} (64 MB). A smaller ceiling would delete " +
        "most or all of the days in the database. Correct or remove it, then start LogHarbor again.");
}

static void RefuseFewerThanOneDay(string variable, int days, int unset)
{
    if (days < 1)
    {
        throw new InvalidOperationException(
            $"{variable} is {days}, but it must be at least 1 day; there is no value for \"unlimited\", and " +
            $"{ArchiveSettings.MaxDays} (a hundred years) is the longest. Correct it, or remove it to " +
            $"use the default of {unset}, then start LogHarbor again.");
    }
}

var app = builder.Build();

var migrationLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LogHarbor.Migrations");
var appliedMigrations = 0;
MigrationRunner.Apply(
    app.Services.GetRequiredService<LogHarborDb>(),
    Path.Combine(AppContext.BaseDirectory, "Migrations"),
    name =>
    {
        appliedMigrations++;
        migrationLogger.LogInformation("Applied migration {Migration}", name);
    });
if (appliedMigrations > 0)
{
    migrationLogger.LogInformation("Schema upgraded: {Count} migration(s) applied", appliedMigrations);
}

BackupEndpoints.DeleteLeftovers(
    app.Services.GetRequiredService<LogHarborDb>(),
    Path.GetTempPath(),
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LogHarbor.Backup"));

// The Settings page refuses this pair; the environment only gets a warning, because RetentionDays=30
// next to the default compression delay is a fair thing to set.
var archivingLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LogHarbor.Archiving");
try
{
    var archive = await app.Services.GetRequiredService<ISettingsStore>().GetMaintenanceSettingsAsync();
    if (archive.ArchivingEnabled && archive.RetentionDays < archive.CompressAfterDays)
    {
        archivingLogger.LogWarning(
            "RetentionDays is {RetentionDays} and CompressAfterDays is {CompressAfterDays}: events are deleted at " +
            "{DeletedAtDays} days, so they are never archived. To keep them longer, raise RetentionDays; otherwise " +
            "lower CompressAfterDays to at most RetentionDays, or set it to 0 (no archiving). Values saved on the " +
            "Settings page win; while none are saved there, set LogHarbor__RetentionDays and " +
            "LogHarbor__Archive__CompressAfterDays.",
            archive.RetentionDays, archive.CompressAfterDays, archive.RetentionDays);
    }
    else if (archive.CompressAfterDays < 0)
    {
        // never a saved value: a negative one in the stored row throws above
        archivingLogger.LogWarning(
            "LogHarbor__Archive__CompressAfterDays is {CompressAfterDays}, so archiving is off: days stay " +
            "uncompressed until retention deletes them. If that is intended, set it to 0; otherwise set the " +
            "number of days after which events are compressed.",
            archive.CompressAfterDays);
    }
}
catch (Exception ex)
{
    // a stored row that cannot be used stops maintenance, not the server: the Settings page repairs it
    archivingLogger.LogWarning(ex, "The archive settings could not be checked at startup");
}

// Has to happen here, before anything opens an LDAP connection: on Linux the underlying libldap
// reads this once, the first time it initialises, so a per-connection setting is ignored. The
// consequence is the one thing about this feature that needs a restart — see docs/ldap.md.
if ((await app.Services.GetRequiredService<ISettingsStore>().GetLdapSettingsAsync()).AllowInvalidCertificate)
{
    LdapAuthenticator.AllowUntrustedCertificates();
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LogHarbor.Ldap")
        .LogWarning("LDAP server certificates are not verified (AllowInvalidCertificate is on).");
}
else
{
    LdapAuthenticator.RequireTrustedCertificates();
}

// First start with an empty user table seeds the admin account, so LogHarbor is never reachable
// without a login. Its password comes from the environment and has no default: with a known one,
// whoever reached the new server first chose the admin password (docs/api.md AUTH).
var seedPassword = builder.Configuration["LOGHARBOR_ADMIN_PASSWORD"];
if (builder.Configuration.GetValue("LogHarbor:SeedDefaultAdmin", true) || !string.IsNullOrEmpty(seedPassword))
{
    var userStore = app.Services.GetRequiredService<IUserStore>();
    if (await userStore.CountAsync() == 0)
    {
        if (string.IsNullOrWhiteSpace(seedPassword) || seedPassword.Length < AuthEndpoints.MinPasswordLength)
        {
            throw new InvalidOperationException(
                "This database has no accounts yet. Set LOGHARBOR_ADMIN_PASSWORD to the password the " +
                $"first admin account should get (at least {AuthEndpoints.MinPasswordLength} characters), " +
                "then start LogHarbor again.");
        }
        await userStore.CreateAsync("admin", seedPassword, UserRole.Admin);
    }
}

// unhandled exceptions become ProblemDetails; stack traces never leave the process outside dev
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    await Results.Problem(
        statusCode: StatusCodes.Status500InternalServerError,
        title: "An unexpected error occurred",
        detail: app.Environment.IsDevelopment() ? exception?.ToString() : null)
        .ExecuteAsync(context);
}));
app.UseStatusCodePages();

// Registered here, inside the exception handler, so the headers survive a 500: UseExceptionHandler
// clears the response and re-runs the pipeline from this point, and anything set before it would
// be thrown away with the rest.
//
// Why a log server wants a real CSP more than most apps do: rendering strings somebody else wrote
// *is* the product. There is no known XSS today — React escapes, nothing uses
// dangerouslySetInnerHTML, and Highlighted.tsx builds its <mark> out of text nodes on purpose —
// but CSP is what keeps the next one from becoming an account takeover instead of a broken page.
//
// Two things the policy has to allow, both found by looking rather than guessing: index.css
// paints its grain with a url("data:image/svg+xml,...") background, hence data: in img-src; and
// Swagger UI ships inline script and style, so a strict policy blanks it. Swagger is admin-only
// and its own document, so it gets its own line rather than a hole in everyone else's.
//
// Not set here: HSTS. Behind a reverse proxy, that is where a header that pins every browser to
// https for a month belongs; without one (README), sending it from inside the container is how a
// sibling app on the same hostname stops answering.
const string StrictCsp =
    "default-src 'self'; base-uri 'self'; object-src 'none'; frame-ancestors 'none'; " +
    "form-action 'self'; img-src 'self' data:";
const string SwaggerCsp =
    "default-src 'self'; base-uri 'self'; object-src 'none'; frame-ancestors 'none'; " +
    "form-action 'self'; img-src 'self' data:; script-src 'self' 'unsafe-inline'; " +
    "style-src 'self' 'unsafe-inline'";
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.ContentSecurityPolicy =
        context.Request.Path.StartsWithSegments("/swagger") ? SwaggerCsp : StrictCsp;
    headers.XContentTypeOptions = "nosniff";
    // a URL here carries the filter somebody typed, which can name a customer or an id; there is
    // nowhere it needs to travel to
    headers["Referrer-Policy"] = "no-referrer";
    // frame-ancestors above is the modern form; this is for the browsers that only read the old one
    headers.XFrameOptions = "DENY";
    await next();
});

// production runs behind a reverse proxy (see the cookie policy above), where every request
// carries the proxy's address — so the login limiter's per-client partition would put every user in
// one 10/min bucket and a few typo'd passwords would lock the whole organisation out. Only
// trusted proxies may rewrite the client address, hence KnownProxies; with none configured this
// is inert, which is right for a directly published port.
if (knownProxies.Length > 0)
{
    var forwardedOptions = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
    };
    forwardedOptions.KnownProxies.Clear();
    forwardedOptions.KnownIPNetworks.Clear();
    foreach (var proxy in knownProxies)
    {
        forwardedOptions.KnownProxies.Add(proxy);
    }
    app.UseForwardedHeaders(forwardedOptions);
}

// the room made above is for a filter, which the parser limits. Nothing else in an address has needed
// a limit of its own so far, and a name or a list of 98 KB costs far more than one of 8
app.UseWhen(
    context => LengthWithoutFilter(context.Request) > restOfAddress,
    branch => branch.Run(context =>
        Results.Problem(statusCode: StatusCodes.Status414UriTooLong, title: "Address too long",
            detail: $"Only the filter may be longer than {restOfAddress} characters.")
            .ExecuteAsync(context)));

app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/api/events/raw")
        || context.Request.Path.StartsWithSegments("/v1"),
    branch => branch.UseMiddleware<ApiKeyMiddleware>());

// with or without accounts: an open server's logs are not for the pages of other sites either.
// Before the rate limiter, so such a page cannot use up the visitor's login attempts
app.UseWhen(
    context => RequestOrigin.IsGuarded(context.Request.Path) && RequestOrigin.IsForeign(context.Request),
    branch => branch.Run(context =>
        Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Cross-origin request refused",
            detail: "LogHarbor answers only its own page. Behind a reverse proxy, pass the Host header on.")
            .ExecuteAsync(context)));
app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();
// once any user exists, the management API and the live-tail hub need the session cookie;
// viewers additionally get read-only access (AuthPolicy.RequiresAdmin)
app.UseWhen(
    context => AuthPolicy.RequiresAuthentication(context.Request.Path),
    branch => branch.Use(async (context, next) =>
    {
        var authService = context.RequestServices.GetRequiredService<AuthService>();
        if (await authService.IsEnabledAsync(context.RequestAborted))
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                await Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Authentication required")
                    .ExecuteAsync(context);
                return;
            }
            if (AuthPolicy.MustChangePassword(context))
            {
                await Results.Problem(statusCode: StatusCodes.Status403Forbidden,
                    title: "Password change required",
                    detail: "This account still has its seeded password; POST /api/auth/password first.")
                    .ExecuteAsync(context);
                return;
            }
            if (!AuthPolicy.IsAdmin(context)
                && AuthPolicy.RequiresAdmin(context.Request.Path, context.Request.Method))
            {
                await Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Admin role required")
                    .ExecuteAsync(context);
                return;
            }
        }
        await next();
    }));

// registered AFTER the session gate on purpose: middleware order is what puts /swagger behind
// the admin session (AuthPolicy) in every environment — the Grafana pattern, so a deployed
// instance's admin can explore the API while anonymous visitors get 401 before a single byte
app.UseSwagger();
app.UseSwaggerUI();

app.MapHealth();
app.MapAuth();
app.MapUsers();
app.MapApiKeys();
app.MapIngestion();
app.MapOtlp();
app.MapOtlpTraces();
app.MapEvents();
app.MapTraces();
app.MapExport();
app.MapSuggest();
app.MapSignals();
app.MapAlerts();
app.MapStats();
app.MapArchive();
app.MapSettings();
app.MapBackup();
// a WebSocket outlives the cookie that opened it; the client reconnects, and the gate answers then
app.MapHub<TailHub>("/hubs/tail", options => options.CloseOnAuthenticationExpiration = true);

// single deployable: the SPA build is served from wwwroot, unknown paths fall back to index.html
// compression sits in front of the static files it shrinks; the woff2 fonts are already
// compressed and are left alone by the MIME list above
app.UseResponseCompression();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // Vite writes the build hash into every asset filename, so /assets/index-BtHkyxCk.js can only
    // ever hold that one build: it is safe to keep for a year and never revalidate. Without this
    // the browser asked about all 2.9 MB of bundle and fonts on every single load, and paid a
    // round trip per file to be told "not modified".
    //
    // index.html is the one file that must NOT be cached — it is what names the current hashes,
    // so a stale copy pins the reader to the previous deploy forever.
    OnPrepareResponse = context =>
    {
        var headers = context.Context.Response.Headers;
        headers.CacheControl = context.Context.Request.Path.StartsWithSegments("/assets")
            ? "public, max-age=31536000, immutable"
            : "no-cache";
    },
});
app.MapFallback(async context =>
{
    // an unknown /api or /hubs path is a client error, not a deep link: answering with the SPA's
    // HTML and a 200 would hide typos and broken integrations behind a page that never loads data
    if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/hubs")
        || context.Request.Path.StartsWithSegments("/v1"))
    {
        await Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found").ExecuteAsync(context);
        return;
    }

    var indexPath = Path.Combine(app.Environment.WebRootPath ?? "wwwroot", "index.html");
    if (!File.Exists(indexPath))
    {
        await Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found").ExecuteAsync(context);
        return;
    }
    context.Response.ContentType = "text/html";
    // deep links land here rather than on UseStaticFiles, so they need the same "always ask"
    // that index.html gets there — this is the file that names the current bundle hashes
    context.Response.Headers.CacheControl = "no-cache";
    await context.Response.SendFileAsync(indexPath);
});

app.Run();

static long LengthWithoutFilter(HttpRequest request) =>
    (request.Path.Value?.Length ?? 0) + request.Query
        .Where(parameter => !parameter.Key.Equals("filter", StringComparison.OrdinalIgnoreCase))
        // the two are the = and the & around each value
        .Sum(parameter => parameter.Value.Sum(value => (long)parameter.Key.Length + (value?.Length ?? 0) + 2));

public partial class Program;
