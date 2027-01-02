using System.Net;
using Microsoft.AspNetCore.Hosting;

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
}
