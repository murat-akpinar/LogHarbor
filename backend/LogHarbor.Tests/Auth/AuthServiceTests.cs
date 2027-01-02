using LogHarbor.Api.Auth;
using LogHarbor.Core.Auth;
using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Auth;

/// <summary>The gate asks "is authentication on?" on every request and remembers the answer.</summary>
public sealed class AuthServiceTests : IDisposable
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"logharbor-test-{Guid.NewGuid():N}.db");

    private readonly LogHarborDb _db;
    private readonly SqliteUserStore _users;

    public AuthServiceTests()
    {
        _db = new LogHarborDb(_dbPath);
        MigrationRunner.Apply(_db, Path.Combine(AppContext.BaseDirectory, "Migrations"));
        _users = new SqliteUserStore(_db);
    }

    public void Dispose()
    {
        _db.ClearPool();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            File.Delete(_dbPath + suffix);
        }
    }

    /// <summary>
    /// A request that counted no accounts just before the first one was created used to store its
    /// "off" after the change had cleared the answer, and the server stayed open until a restart.
    /// </summary>
    [Fact]
    public async Task AnAnswerReadBeforeTheFirstAccount_DoesNotOutliveIt()
    {
        var settings = new PausedSettings(new SqliteSettingsStore(_db, new ArchiveSettings()));
        var auth = new AuthService(_users, settings);

        var early = auth.IsEnabledAsync().AsTask(); // counted no accounts, now waits on the LDAP half
        await settings.Asked.Task;
        await _users.CreateAsync("alice", "password123", UserRole.Admin);
        auth.Invalidate();
        settings.Release.SetResult();
        await early;

        Assert.True(await auth.IsEnabledAsync());
    }

    /// <summary>The real store, holding the LDAP read until the test lets it go.</summary>
    private sealed class PausedSettings(ISettingsStore inner) : ISettingsStore
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<LdapSettings> GetLdapSettingsAsync(CancellationToken cancellationToken = default)
        {
            Asked.TrySetResult();
            await Release.Task;
            return await inner.GetLdapSettingsAsync(cancellationToken);
        }

        public Task SaveLdapSettingsAsync(LdapSettings settings, CancellationToken cancellationToken = default) =>
            inner.SaveLdapSettingsAsync(settings, cancellationToken);

        public Task SaveLdapCertificateAsync(string? pem, CancellationToken cancellationToken = default) =>
            inner.SaveLdapCertificateAsync(pem, cancellationToken);

        public Task<ArchiveSettings> GetArchiveSettingsAsync(CancellationToken cancellationToken = default) =>
            inner.GetArchiveSettingsAsync(cancellationToken);

        public Task<ArchiveSettings> GetMaintenanceSettingsAsync(CancellationToken cancellationToken = default) =>
            inner.GetMaintenanceSettingsAsync(cancellationToken);

        public Task SaveArchiveSettingsAsync(ArchiveSettings settings, CancellationToken cancellationToken = default) =>
            inner.SaveArchiveSettingsAsync(settings, cancellationToken);

        public Task<RedactionSettings> GetRedactionSettingsAsync(CancellationToken cancellationToken = default) =>
            inner.GetRedactionSettingsAsync(cancellationToken);

        public Task SaveRedactionSettingsAsync(RedactionSettings settings, CancellationToken cancellationToken = default) =>
            inner.SaveRedactionSettingsAsync(settings, cancellationToken);
    }
}
