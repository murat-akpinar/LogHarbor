using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LogHarbor.Core.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace LogHarbor.Tests.Api;

/// <summary>Signals, alert rules and API keys are all named by a person, and share one rule for it.</summary>
public sealed class TitleValidationTests : IDisposable
{
    private readonly LogHarborApiFactory _factory = new();
    private readonly HttpClient _client;

    public TitleValidationTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    // one body for all three: each endpoint ignores the fields it does not know
    private static object Body(string title) => new
    {
        title,
        filter = "@Level = 'Error'",
        thresholdCount = 1,
        windowMinutes = 5,
        webhookUrl = "https://example.com/hook",
    };

    private static async Task<string?> TitleOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString();

    private static async Task AssertTitleError(string expected, HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(expected, problem.GetProperty("errors").GetProperty("title")[0].GetString());
    }

    [Theory]
    [InlineData("/api/signals")]
    [InlineData("/api/alerts")]
    [InlineData("/api/apikeys")]
    public async Task Create_TitleOver200Characters_IsRefusedAndNotStored(string path)
    {
        var response = await _client.PostAsJsonAsync(path, Body(new string('a', 201)));

        await AssertTitleError("Title must be at most 200 characters.", response);
        Assert.Empty((await _client.GetFromJsonAsync<JsonElement>(path)).EnumerateArray());
    }

    [Theory]
    [InlineData("/api/signals")]
    [InlineData("/api/alerts")]
    [InlineData("/api/apikeys")]
    public async Task Create_TitleOf200Characters_IsKeptWhole(string path)
    {
        // what is trimmed or removed does not count towards the limit
        var response = await _client.PostAsJsonAsync(path, Body($"  {new string('a', 200)}\u200B  "));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(new string('a', 200), await TitleOf(response));
    }

    [Theory]
    [InlineData("/api/signals")]
    [InlineData("/api/alerts")]
    [InlineData("/api/apikeys")]
    public async Task Create_ControlAndDirectionCharacters_AreNotStored(string path)
    {
        var response = await _client.PostAsJsonAsync(path, Body("\u202E Şube\u0007 1\r\n"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var listed = await _client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("Şube 1", listed.EnumerateArray().Single().GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("/api/signals")]
    [InlineData("/api/alerts")]
    [InlineData("/api/apikeys")]
    public async Task Create_TitleOfOnlyInvisibleCharacters_IsRequired(string path)
    {
        var response = await _client.PostAsJsonAsync(path, Body("\u200B\u202E"));

        await AssertTitleError("Title is required.", response);
    }

    [Theory]
    [InlineData("/api/signals")]
    [InlineData("/api/alerts")]
    public async Task Update_FollowsTheSameRule(string path)
    {
        var created = await (await _client.PostAsJsonAsync(path, Body("before"))).Content.ReadFromJsonAsync<JsonElement>();
        var item = $"{path}/{created.GetProperty("id").GetInt64()}";

        await AssertTitleError(
            "Title must be at most 200 characters.", await _client.PutAsJsonAsync(item, Body(new string('a', 201))));
        Assert.Equal("after", await TitleOf(await _client.PutAsJsonAsync(item, Body("af\u202Eter"))));
    }

    [Fact]
    public async Task Update_RuleStoredBeforeTheRule_IsSavedWithItsNameCleaned()
    {
        const string oldTitle = "ru\u202Ele";
        var stored = await _factory.Services.GetRequiredService<IAlertStore>().CreateAsync(
            oldTitle, null, "A = 1", 1, 5, "https://example.com/hook", true, "generic", "at-least");

        var response = await _client.PutAsJsonAsync($"/api/alerts/{stored.Id}", Body(oldTitle));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("rule", await TitleOf(response));
    }
}
