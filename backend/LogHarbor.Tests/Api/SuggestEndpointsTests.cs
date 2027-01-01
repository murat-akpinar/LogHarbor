using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Api;

public sealed class SuggestEndpointsTests : IAsyncLifetime
{
    private readonly LogHarborApiFactory _factory = new();
    private readonly HttpClient _client;

    public SuggestEndpointsTests() => _client = _factory.CreateClient();

    public async Task InitializeAsync()
    {
        string[] ids = ["42", "\"42\"", "42", "true", "1.5", "\"007\"", "\"O'Brien\"", "1e20", "null"];
        var store = _factory.Services.GetRequiredService<IEventStore>();
        await store.WriteBatchAsync([.. ids.Select(id => new Event(
            0, "2026-08-30T10:00:00.0000000Z", "Information", "in", null,
            $$"""{"UserId":{{id}}}""", null, "2026-08-30T10:00:00.0000000Z"))]);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private async Task<string[]> SuggestAsync(string query)
    {
        var body = await _client.GetFromJsonAsync<JsonElement>($"/api/search/suggest?{query}");
        return [.. body.GetProperty("suggestions").EnumerateArray().Select(s => s.GetString()!)];
    }

    [Fact]
    public async Task Names_AreGivenAsTheyAre() =>
        Assert.Equal(["UserId"], await SuggestAsync("prefix=user"));

    // 1e20 has no number in the query language, which knows no exponent
    [Fact]
    public async Task Values_AreWrittenAsTheQueryLanguageReadsThem() =>
        Assert.Equal(
            ["'007'", "1", "'1.0e+20'", "1.5", "42", "'42'", "'O''Brien'"],
            await SuggestAsync("property=UserId"));

    [Fact]
    public async Task Values_MatchThePrefixWithoutTheQuotes() =>
        Assert.Equal(["42", "'42'"], await SuggestAsync("property=UserId&prefix=4"));

    [Theory]
    [InlineData("4", 0, 2)]
    [InlineData("4", 1, 1)]
    [InlineData("007", 0, 1)]
    [InlineData("1", 0, 1)]
    [InlineData("O", 0, 1)]
    public async Task Value_FindsTheEventsThatSentIt(string prefix, int index, int expected)
    {
        var suggestion = (await SuggestAsync($"property=UserId&prefix={prefix}"))[index];

        var page = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/events?filter={Uri.EscapeDataString($"UserId = {suggestion}")}");

        Assert.Equal(expected, page.GetProperty("events").GetArrayLength());
    }
}
