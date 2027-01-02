namespace LogHarbor.Core.Storage;

/// <summary>
/// Runtime-changeable archiving configuration (docs/archiving.md CONFIGURATION).
/// Values saved from the Settings page override the appsettings.json defaults.
/// </summary>
public sealed record ArchiveSettings
{
    /// <summary>A hundred years. Counting back past year 1 throws, and one such value stops every
    /// maintenance step: no size ceiling, no retention, and the disk fills.</summary>
    public const int MaxDays = 36_500;

    /// <summary>Below this a cap would fight the ingestion limits rather than protect the disk:
    /// one MaxBatchBytes batch has to fit with room to spare.</summary>
    public const long MinimumSizeCapBytes = 64 * 1024 * 1024;

    /// <summary>Stands in for a stored row that cannot be read. Invalid on purpose: the defaults would look
    /// like a working server, and the Settings page asks before it saves over invalid values. Recognised
    /// by reference, since a readable row can hold the same numbers.</summary>
    public static readonly ArchiveSettings Unreadable =
        new() { CompressAfterDays = 0, HydrationKeepDays = 0, RetentionDays = 0 };

    public int CompressAfterDays { get; init; } = 90;
    public int HydrationKeepDays { get; init; } = 1;
    public int RetentionDays { get; init; } = 365;

    /// <summary>
    /// Hard ceiling on the database file; 0 disables it. The other three settings are time
    /// policies, and time is the wrong unit for a disk: doubling the ingest rate fills the
    /// volume long before RetentionDays elapses, and the correct configuration for today
    /// becomes wrong when traffic changes. This is the brake that does not depend on
    /// predicting volume — over the ceiling, the oldest days go regardless of their age.
    /// </summary>
    public long MaxDatabaseBytes { get; init; }

    /// <summary>CompressAfterDays = 0 disables archiving; retention then deletes hot rows directly.</summary>
    public bool ArchivingEnabled => CompressAfterDays > 0;

    public bool SizeCapEnabled => MaxDatabaseBytes > 0;

    /// <summary>The settings maintenance must not delete by, each with its value and the allowed range.</summary>
    public IReadOnlyList<string> FindInvalid()
    {
        var invalid = new List<string>();
        if (CompressAfterDays < 0)
        {
            invalid.Add($"compressAfterDays is {CompressAfterDays} (must be 0 or more)");
        }
        if (HydrationKeepDays < 1)
        {
            invalid.Add($"hydrationKeepDays is {HydrationKeepDays} (must be at least 1)");
        }
        if (RetentionDays < 1)
        {
            invalid.Add($"retentionDays is {RetentionDays} (must be at least 1)");
        }
        // a negative one is off like 0 and deletes nothing; older versions could store it
        if (MaxDatabaseBytes is > 0 and < MinimumSizeCapBytes)
        {
            invalid.Add($"maxDatabaseBytes is {MaxDatabaseBytes} (must be 0 or at least {MinimumSizeCapBytes})");
        }
        return invalid;
    }
}

public interface ISettingsStore
{
    /// <summary>As stored, invalid values included, so the Settings page can show and repair them.
    /// A stored row that cannot be read at all comes back as <see cref="ArchiveSettings.Unreadable"/>.
    /// Anything that deletes reads <see cref="GetMaintenanceSettingsAsync"/>.</summary>
    Task<ArchiveSettings> GetArchiveSettingsAsync(CancellationToken cancellationToken = default);

    /// <summary>The same settings, but throws when the stored ones are invalid or cannot be read.</summary>
    Task<ArchiveSettings> GetMaintenanceSettingsAsync(CancellationToken cancellationToken = default);

    Task SaveArchiveSettingsAsync(ArchiveSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Directory sign-in configuration, CA certificate included. Holds no password — see
    /// LdapSettings.</summary>
    Task<Auth.LdapSettings> GetLdapSettingsAsync(CancellationToken cancellationToken = default);

    /// <summary>Leaves the CA certificate alone; SaveLdapCertificateAsync is the only way to change it.</summary>
    Task SaveLdapSettingsAsync(Auth.LdapSettings settings, CancellationToken cancellationToken = default);

    /// <param name="pem">Null removes the certificate.</param>
    Task SaveLdapCertificateAsync(string? pem, CancellationToken cancellationToken = default);

    /// <summary>Property names dropped on the way in. Empty (the shipped state) means none.</summary>
    Task<RedactionSettings> GetRedactionSettingsAsync(CancellationToken cancellationToken = default);

    Task SaveRedactionSettingsAsync(RedactionSettings settings, CancellationToken cancellationToken = default);
}
