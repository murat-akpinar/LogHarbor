using System.Net;
using LogHarbor.Core.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LogHarbor.Tests.Api;

/// <summary>Archive values from appsettings or the environment never pass the Settings endpoint, and
/// the first maintenance pass acts on them as soon as the server is up.</summary>
public sealed class ArchiveStartupSettingsTests
{
    [Theory]
    // 0 deletes every day before today, -1 ("unlimited" elsewhere) today as well
    [InlineData("LogHarbor:RetentionDays", "0", "LogHarbor__RetentionDays")]
    [InlineData("LogHarbor:RetentionDays", "-1", "LogHarbor__RetentionDays")]
    [InlineData("LogHarbor:Archive:HydrationKeepDays", "0", "LogHarbor__Archive__HydrationKeepDays")]
    [InlineData("LogHarbor:Archive:HydrationKeepDays", "-1", "LogHarbor__Archive__HydrationKeepDays")]
    // megabytes written where bytes are meant: no database ever fits, so every day is dropped
    [InlineData("LogHarbor:Archive:MaxDatabaseBytes", "1", "LogHarbor__Archive__MaxDatabaseBytes")]
    [InlineData("LogHarbor:Archive:MaxDatabaseBytes", "10240", "LogHarbor__Archive__MaxDatabaseBytes")]
    [InlineData("LogHarbor:Archive:MaxDatabaseBytes", "67108863", "LogHarbor__Archive__MaxDatabaseBytes")]
    public void ValueTheSettingsPageRefuses_RefusesToStart_AndNamesIt(string key, string value, string variable)
    {
        using var factory = new LogHarborApiFactory();

        var refusal = Record.Exception(() =>
            factory.WithWebHostBuilder(builder => builder.UseSetting(key, value)).CreateClient());

        Assert.NotNull(refusal);
        Assert.Contains($"{variable} is {value}", refusal.Message);
        // refused before the database is opened, so nothing was migrated or deleted
        Assert.False(File.Exists(factory.DatabasePath));
    }

    [Theory]
    [InlineData("LogHarbor:RetentionDays", "1")]
    [InlineData("LogHarbor:Archive:HydrationKeepDays", "1")]
    [InlineData("LogHarbor:Archive:MaxDatabaseBytes", "0")]
    [InlineData("LogHarbor:Archive:MaxDatabaseBytes", "67108864")]
    public async Task SmallestAllowedValue_Starts(string key, string value)
    {
        using var factory = new LogHarborApiFactory();
        using var client = factory
            .WithWebHostBuilder(builder => builder.UseSetting(key, value)).CreateClient();

        using var response = await client.GetAsync("/healthz");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    // null leaves the default: 90 days to compression, 365 to deletion
    [InlineData("730", null, 730, 365)]
    [InlineData(null, "30", 90, 30)]
    [InlineData("366", "365", 366, 365)]
    public void CompressionLaterThanRetention_WarnsThatNothingIsArchived(
        string? compress, string? retention, int compressInEffect, int retentionInEffect)
    {
        using var factory = new LogHarborApiFactory();

        var warning = Assert.Single(WarningsAtStart(factory, compress, retention));

        Assert.Contains($"RetentionDays is {retentionInEffect} ", warning);
        Assert.Contains($"CompressAfterDays is {compressInEffect}:", warning);
        Assert.Contains($"deleted at {retentionInEffect} days, so they are never archived", warning);
        Assert.Contains("LogHarbor__RetentionDays", warning);
        Assert.Contains("LogHarbor__Archive__CompressAfterDays", warning);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("0", null)]
    [InlineData("0", "30")]
    // the Settings page accepts equal values
    [InlineData("365", "365")]
    public void CompressionOffOrWithinRetention_DoesNotWarn(string? compress, string? retention)
    {
        using var factory = new LogHarborApiFactory();

        Assert.Empty(WarningsAtStart(factory, compress, retention));
    }

    [Fact]
    public void NegativeCompression_WarnsThatArchivingIsOff()
    {
        using var factory = new LogHarborApiFactory();

        var warning = Assert.Single(WarningsAtStart(factory, compress: "-1", retention: null));

        Assert.Contains("LogHarbor__Archive__CompressAfterDays is -1", warning);
        Assert.Contains("archiving is off", warning);
        Assert.Contains("set it to 0", warning);
    }

    [Fact]
    public async Task SavedSettings_DecideTheWarning_NotTheEnvironment()
    {
        using var factory = new LogHarborApiFactory();
        var store = factory.Services.GetRequiredService<ISettingsStore>();

        await store.SaveArchiveSettingsAsync(new ArchiveSettings { CompressAfterDays = 90, RetentionDays = 365 });
        Assert.Empty(WarningsAtStart(factory, compress: "730", retention: null));
        Assert.Empty(WarningsAtStart(factory, compress: "-1", retention: null));

        await store.SaveArchiveSettingsAsync(new ArchiveSettings { CompressAfterDays = 500, RetentionDays = 400 });
        var warning = Assert.Single(WarningsAtStart(factory, compress: "90", retention: "365"));
        Assert.Contains("RetentionDays is 400 ", warning);
        Assert.Contains("CompressAfterDays is 500:", warning);
    }

    [Theory]
    [InlineData("not json")]
    // invalid, so maintenance deletes nothing: "deleted at 0 days" would be untrue
    [InlineData("""{"compressAfterDays":90,"retentionDays":0}""")]
    public void UnusableSavedSettings_StillStart_AndSayTheyWereNotChecked(string stored)
    {
        using var factory = new LogHarborApiFactory();
        using (var connection = factory.Services.GetRequiredService<LogHarborDb>().OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO settings (key, value) VALUES ('archive', @value);";
            command.Parameters.AddWithValue("@value", stored);
            command.ExecuteNonQuery();
        }

        var warning = Assert.Single(WarningsAtStart(factory, compress: null, retention: null));

        Assert.Contains("could not be checked", warning);
    }

    /// <summary>Starts a server on the factory's database; only Warning and above is captured.</summary>
    private static List<string> WarningsAtStart(LogHarborApiFactory factory, string? compress, string? retention)
    {
        using var logs = new CapturingLoggerProvider();
        using var server = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Logging:LogLevel:LogHarbor", "Warning");
            if (compress is not null)
            {
                builder.UseSetting("LogHarbor:Archive:CompressAfterDays", compress);
            }
            if (retention is not null)
            {
                builder.UseSetting("LogHarbor:RetentionDays", retention);
            }
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(logs));
        });
        using var client = server.CreateClient();
        return logs.Messages.FindAll(message => message.Contains("RetentionDays")
            || message.Contains("CompressAfterDays") || message.Contains("archive settings"));
    }
}
