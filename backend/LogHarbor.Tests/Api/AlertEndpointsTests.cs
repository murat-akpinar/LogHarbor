using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LogHarbor.Tests.Api;

public sealed class AlertEndpointsTests : IDisposable
{
    private readonly LogHarborApiFactory _factory = new();
    private readonly HttpClient _client;

    public AlertEndpointsTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    private async Task<long> CreateSignalAsync()
    {
        var signal = await _client.PostAsJsonAsync(
            "/api/signals", new { title = $"sig-{Guid.NewGuid():N}", filter = "@Level = 'Error'" });
        Assert.Equal(HttpStatusCode.Created, signal.StatusCode);
        return (await signal.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> CreateAlertAsync(long signalId, object extra)
    {
        var body = new Dictionary<string, object?>
        {
            ["title"] = $"rule-{Guid.NewGuid():N}",
            ["signalId"] = signalId,
            ["thresholdCount"] = 1,
            ["windowMinutes"] = 5,
            ["webhookUrl"] = "https://example.com/hook",
            ["isEnabled"] = true,
        };
        foreach (var pair in JsonSerializer.SerializeToElement(extra).EnumerateObject())
        {
            body[pair.Name] = pair.Value;
        }
        return await _client.PostAsJsonAsync("/api/alerts", body);
    }

    [Fact]
    public async Task DuplicateTitle_IsNamedWithoutDirectionCharacters()
    {
        var signalId = await CreateSignalAsync();
        await CreateAlertAsync(signalId, new { title = "ru\u202Ele" });

        var response = await CreateAlertAsync(signalId, new { title = "ru\u202Ele" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("An alert rule titled 'rule' already exists.", problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task OmittedPayloadFormat_DefaultsToGeneric()
    {
        var response = await CreateAlertAsync(await CreateSignalAsync(), new { });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("generic", created.GetProperty("payloadFormat").GetString());
    }

    [Fact]
    public async Task ExplicitPayloadFormat_IsPersisted_AndListed()
    {
        var response = await CreateAlertAsync(await CreateSignalAsync(), new { payloadFormat = "discord" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("discord",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("payloadFormat").GetString());

        var listed = await _client.GetFromJsonAsync<JsonElement>("/api/alerts");
        Assert.Equal("discord", listed.EnumerateArray().Single().GetProperty("payloadFormat").GetString());
    }

    [Fact]
    public async Task UnknownPayloadFormat_IsRejected()
    {
        var response = await CreateAlertAsync(await CreateSignalAsync(), new { payloadFormat = "smoke-signals" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("payloadFormat", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OmittedCondition_DefaultsToAtLeast()
    {
        var response = await CreateAlertAsync(await CreateSignalAsync(), new { });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("at-least", created.GetProperty("condition").GetString());
    }

    [Fact]
    public async Task SilenceCondition_WithZeroThreshold_RoundTrips()
    {
        var response = await CreateAlertAsync(
            await CreateSignalAsync(), new { condition = "silence", thresholdCount = 0 });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("silence",
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("condition").GetString());

        var listed = await _client.GetFromJsonAsync<JsonElement>("/api/alerts");
        Assert.Equal("silence", listed.EnumerateArray().Single().GetProperty("condition").GetString());
    }

    [Fact]
    public async Task UnknownCondition_IsRejected()
    {
        var response = await CreateAlertAsync(await CreateSignalAsync(), new { condition = "whenever" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("condition", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AtLeastCondition_WithZeroThreshold_IsRejected()
    {
        var response = await CreateAlertAsync(await CreateSignalAsync(), new { thresholdCount = 0 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("thresholdCount", await response.Content.ReadAsStringAsync());
    }

    private const string HookPrefix = "https://example.com/"; // 20 characters

    private static async Task AssertWebhookTooLong(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Must be at most 2048 characters.",
            problem.GetProperty("errors").GetProperty("webhookUrl")[0].GetString());
    }

    [Fact]
    public async Task Create_WebhookUrlOver2048Characters_IsRefusedAndNotStored()
    {
        var response = await CreateAlertAsync(
            await CreateSignalAsync(), new { webhookUrl = HookPrefix + new string('a', 2029) });

        await AssertWebhookTooLong(response);
        Assert.Empty((await _client.GetFromJsonAsync<JsonElement>("/api/alerts")).EnumerateArray());
    }

    [Fact]
    public async Task Create_WebhookUrlOf2048Characters_IsKeptWhole()
    {
        var url = HookPrefix + new string('a', 2028);

        var response = await CreateAlertAsync(await CreateSignalAsync(), new { webhookUrl = url });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(url,
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("webhookUrl").GetString());
    }

    [Fact]
    public async Task Update_WebhookUrlOver2048Characters_IsRefusedAndTheOldOneKept()
    {
        var signalId = await CreateSignalAsync();
        var created = await (await CreateAlertAsync(signalId, new { })).Content.ReadFromJsonAsync<JsonElement>();

        var response = await _client.PutAsJsonAsync($"/api/alerts/{created.GetProperty("id").GetInt64()}", new
        {
            title = "renamed",
            signalId,
            thresholdCount = 1,
            windowMinutes = 5,
            webhookUrl = HookPrefix + new string('a', 2029),
        });

        await AssertWebhookTooLong(response);
        var listed = await _client.GetFromJsonAsync<JsonElement>("/api/alerts");
        Assert.Equal("https://example.com/hook", listed.EnumerateArray().Single().GetProperty("webhookUrl").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("file:///etc/passwd")]
    public async Task Create_WebhookUrlThatIsNotHttp_IsRefused(string? webhookUrl)
    {
        var response = await CreateAlertAsync(await CreateSignalAsync(), new { webhookUrl });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Must be an absolute http(s) URL.",
            problem.GetProperty("errors").GetProperty("webhookUrl")[0].GetString());
    }
}
