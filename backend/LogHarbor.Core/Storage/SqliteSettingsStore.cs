using System.Text.Json;
using LogHarbor.Core.Auth;

namespace LogHarbor.Core.Storage;

public sealed class SqliteSettingsStore : ISettingsStore
{
    private const string ArchiveKey = "archive";
    private const string LdapKey = "ldap";
    private const string LdapCertificateKey = "ldap-certificate";
    private const string RedactionKey = "redaction";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly LogHarborDb _db;
    private readonly ArchiveSettings _defaults;

    /// <param name="defaults">Used until settings are saved once; comes from appsettings.json.</param>
    public SqliteSettingsStore(LogHarborDb db, ArchiveSettings defaults)
    {
        _db = db;
        _defaults = defaults;
    }

    public async Task<ArchiveSettings> GetArchiveSettingsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return Capped(await LoadArchiveAsync(cancellationToken) ?? _defaults);
        }
        catch (JsonException)
        {
            // every maintenance pass logs the cause; failing here too would leave no page to repair it on
            return ArchiveSettings.Unreadable;
        }
    }

    public async Task<ArchiveSettings> GetMaintenanceSettingsAsync(CancellationToken cancellationToken = default)
    {
        ArchiveSettings? stored;
        try
        {
            stored = await LoadArchiveAsync(cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"The stored archive settings cannot be read: {ex.Message} Nothing is deleted " +
                "until valid values are saved on the Settings page.", ex);
        }
        // only the stored row: what the environment may hold is decided at startup
        if (stored?.FindInvalid() is { Count: > 0 } invalid)
        {
            throw new InvalidOperationException(
                $"The stored archive settings are invalid: {string.Join(", ", invalid)}. Nothing is deleted " +
                "until valid values are saved on the Settings page.");
        }
        return Capped(stored ?? _defaults);
    }

    private async Task<ArchiveSettings?> LoadArchiveAsync(CancellationToken cancellationToken)
        => await LoadAsync(ArchiveKey, cancellationToken) is { } json
            // a stored "null" is damage too, not "never saved"
            ? JsonSerializer.Deserialize<ArchiveSettings>(json, JsonOptions) ?? throw new JsonException("The value is null.")
            : null;

    private static ArchiveSettings Capped(ArchiveSettings settings)
    {
        // the endpoint refuses more, but appsettings, the environment and values saved before
        // that check arrive only here
        return settings with
        {
            CompressAfterDays = Math.Min(settings.CompressAfterDays, ArchiveSettings.MaxDays),
            HydrationKeepDays = Math.Min(settings.HydrationKeepDays, ArchiveSettings.MaxDays),
            RetentionDays = Math.Min(settings.RetentionDays, ArchiveSettings.MaxDays),
        };
    }

    public Task SaveArchiveSettingsAsync(ArchiveSettings settings, CancellationToken cancellationToken = default)
        => SaveAsync(ArchiveKey, JsonSerializer.Serialize(settings, JsonOptions), cancellationToken);

    /// <summary>Unconfigured reads back as the disabled default, so an install that never opened
    /// the card behaves exactly like one that opened it and left LDAP off.</summary>
    public async Task<LdapSettings> GetLdapSettingsAsync(CancellationToken cancellationToken = default)
    {
        var settings = await LoadAsync(LdapKey, cancellationToken) is { } json
            ? JsonSerializer.Deserialize<LdapSettings>(json, JsonOptions) ?? new LdapSettings()
            : new LdapSettings();
        return settings with { CaCertificatePem = await LoadAsync(LdapCertificateKey, cancellationToken) };
    }

    public Task SaveLdapSettingsAsync(LdapSettings settings, CancellationToken cancellationToken = default)
        => SaveAsync(LdapKey, JsonSerializer.Serialize(settings, JsonOptions), cancellationToken);

    public Task SaveLdapCertificateAsync(string? pem, CancellationToken cancellationToken = default)
        => pem is null
            ? DeleteAsync(LdapCertificateKey, cancellationToken)
            : SaveAsync(LdapCertificateKey, pem, cancellationToken);

    /// <summary>Unconfigured reads back as the empty list, which is the same as configured and
    /// left empty: nothing is redacted either way.</summary>
    public async Task<RedactionSettings> GetRedactionSettingsAsync(CancellationToken cancellationToken = default)
        => await LoadAsync(RedactionKey, cancellationToken) is { } json
            ? JsonSerializer.Deserialize<RedactionSettings>(json, JsonOptions) ?? new RedactionSettings()
            : new RedactionSettings();

    public Task SaveRedactionSettingsAsync(RedactionSettings settings, CancellationToken cancellationToken = default)
        => SaveAsync(RedactionKey, JsonSerializer.Serialize(settings, JsonOptions), cancellationToken);

    private async Task<string?> LoadAsync(string key, CancellationToken cancellationToken)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = @key;";
        command.Parameters.AddWithValue("@key", key);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM settings WHERE key = @key;";
        command.Parameters.AddWithValue("@key", key);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task SaveAsync(string key, string value, CancellationToken cancellationToken)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO settings (key, value) VALUES (@key, @value) " +
            "ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@value", value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
