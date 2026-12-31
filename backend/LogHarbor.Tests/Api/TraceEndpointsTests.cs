using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Api;

public sealed class TraceEndpointsTests : IDisposable
{
    private readonly LogHarborApiFactory _factory = new();
    private readonly HttpClient _client;

    public TraceEndpointsTests() => _client = _factory.CreateClient();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task GetTrace_ReturnsSpans()
    {
        var store = _factory.Services.GetRequiredService<ISpanStore>();
        await store.WriteBatchAsync(
        [
            new Span(0, "aaaa", "s1", null, "root", "server", "checkout",
                "2026-07-18T10:00:00.0000000Z", 20, "ok", null, null, "2026-07-18T10:00:00.0000000Z"),
        ]);

        var page = await _client.GetFromJsonAsync<JsonElement>("/api/traces/aaaa");

        var span = page.GetProperty("spans").EnumerateArray().Single();
        Assert.Equal("s1", span.GetProperty("spanId").GetString());
        Assert.Equal("root", span.GetProperty("name").GetString());
        Assert.Equal(20, span.GetProperty("durationMs").GetDouble());
    }

    [Fact]
    public async Task GetTrace_UnknownId_ReturnsEmpty()
    {
        var page = await _client.GetFromJsonAsync<JsonElement>("/api/traces/nope");
        Assert.Empty(page.GetProperty("spans").EnumerateArray());
    }

    private const string Window = "from=2026-07-18T10:00:00Z&to=2026-07-18T10:10:00Z";

    [Fact]
    public async Task Traffic_SummarisesTheWindow_AndKeepsTheChosenApplication()
    {
        var store = _factory.Services.GetRequiredService<ISpanStore>();
        await store.WriteBatchAsync(
        [
            new Span(0, "aaaa", "s1", null, "GET /", "server", "web",
                "2026-07-18T10:00:00.0000000Z", 20, "error", null, null, "2026-07-18T10:00:00.0000000Z"),
            new Span(0, "aaaa", "s2", "s1", "SELECT", "client", "web",
                "2026-07-18T10:00:00.0010000Z", 5, "ok", null, """{"db.system":"postgresql"}""",
                "2026-07-18T10:00:00.0000000Z"),
            new Span(0, "bbbb", "s1", null, "tick", "internal", "worker",
                "2026-07-18T10:00:01.0000000Z", 1, "ok", null, null, "2026-07-18T10:00:00.0000000Z"),
        ]);

        var all = await _client.GetFromJsonAsync<JsonElement>($"/api/stats/traffic?{Window}");
        Assert.Equal(2, all.GetProperty("requests").GetProperty("total").GetInt64());
        Assert.Equal(1, all.GetProperty("requests").GetProperty("failed").GetInt64());
        Assert.False(all.GetProperty("truncated").GetBoolean());

        var web = await _client.GetFromJsonAsync<JsonElement>($"/api/stats/traffic?{Window}&stop=web&buckets=5");
        Assert.Equal("aaaa", web.GetProperty("recent").EnumerateArray().Single().GetProperty("traceId").GetString());
        Assert.Equal("postgresql", web.GetProperty("links").EnumerateArray().Single().GetProperty("to").GetString());
        Assert.Equal(5, web.GetProperty("buckets").GetArrayLength());
    }

    [Fact]
    public async Task Traffic_KeepsTheChosenProject_AndTellsNoneFromAll()
    {
        const string window = "from=2026-07-19T10:00:00Z&to=2026-07-19T10:10:00Z";
        const string at = "2026-07-19T10:00:00.0000000Z";
        await _factory.Services.GetRequiredService<ISpanStore>().WriteBatchAsync(
        [
            new Span(0, "cccc", "s1", null, "GET /", "server", "web", at, 20, "ok", null, null, at, "shop"),
            new Span(0, "dddd", "s1", null, "tick", "internal", "worker", at, 1, "ok", null, null, at),
        ]);

        async Task<string> Ask(string choice)
        {
            var answer = await _client.GetFromJsonAsync<JsonElement>($"/api/stats/traffic?{window}{choice}");
            Assert.Equal(["", "shop"], answer.GetProperty("projects").EnumerateArray().Select(p => p.GetString()));
            return string.Join(",", answer.GetProperty("applications").EnumerateArray().Select(a => a.GetString()));
        }

        Assert.Equal("web,worker", await Ask(""));
        Assert.Equal("web", await Ask("&project=shop"));
        Assert.Equal("worker", await Ask("&project="));
    }

    [Fact]
    public async Task Traffic_ABusyProject_NeitherShortensNorHidesAQuietOne()
    {
        const string window = "from=2026-07-21T10:00:00Z&to=2026-07-21T10:10:00Z";
        static Span Tick(string trace, string start, string? project) =>
            new(0, trace, "s1", null, "tick", "server", "web", start, 5, "ok", null, null, start, project);
        await _factory.Services.GetRequiredService<ISpanStore>().WriteBatchAsync(
        [
            Tick("quiet", "2026-07-21T10:00:01.0000000Z", "quiet"),
            Tick("nameless", "2026-07-21T10:00:02.0000000Z", null),
            // one more than a single answer reads, all of it newer than the quiet project's request
            .. Enumerable.Range(0, 20_001).Select(i =>
                Tick($"busy{i}", $"2026-07-21T10:05:00.{i:0000000}Z", "busy")),
        ]);

        async Task<JsonElement> Ask(string choice) =>
            await _client.GetFromJsonAsync<JsonElement>($"/api/stats/traffic?{window}{choice}");
        static (long, bool) Read(JsonElement answer) =>
            (answer.GetProperty("requests").GetProperty("total").GetInt64(), answer.GetProperty("truncated").GetBoolean());

        Assert.Equal((1, false), Read(await Ask("&project=quiet")));
        Assert.Equal((1, false), Read(await Ask("&project=")));
        Assert.Equal((20_000, true), Read(await Ask("&project=busy")));
        var all = await Ask("");
        Assert.Equal((20_000, true), Read(all));
        // still offered: otherwise nobody could choose it
        Assert.Equal(["", "busy", "quiet"], all.GetProperty("projects").EnumerateArray().Select(p => p.GetString()));
    }

    [Fact]
    public async Task Traffic_SaysWhichHopFailed_NotOnlyWhichRequest()
    {
        const string at = "2026-07-20T10:00:00.0000000Z";
        static string Later(int ms) => $"2026-07-20T10:00:00.{ms:000}0000Z";
        await _factory.Services.GetRequiredService<ISpanStore>().WriteBatchAsync(
        [
            // the shop goes on without its cache: the call failed, the request did not
            new Span(0, "eeee", "s1", null, "GET /products", "server", "shop", at, 20, "ok", null, null, at),
            new Span(0, "eeee", "s2", "s1", "INCR", "client", "shop", Later(1), 5, "error", null,
                """{"peer.service":"shop-redis"}""", at),
            // tried again and answered: one line on the map, and it is red there too
            new Span(0, "eeee", "s3", "s1", "INCR", "client", "shop", Later(2), 5, "ok", null,
                """{"peer.service":"shop-redis"}""", at),
            new Span(0, "eeee", "s4", "s1", "SELECT", "client", "shop", Later(3), 5, "ok", null,
                """{"peer.service":"shop-db"}""", at),
        ]);

        var answer = await _client.GetFromJsonAsync<JsonElement>(
            "/api/stats/traffic?from=2026-07-20T10:00:00Z&to=2026-07-20T10:10:00Z");

        var request = answer.GetProperty("recent").EnumerateArray().Single();
        Assert.False(request.GetProperty("failed").GetBoolean());
        Assert.Equal(
            """[{"from":"shop","to":"shop-redis","failed":true},{"from":"shop","to":"shop-db","failed":false}]""",
            request.GetProperty("hops").GetRawText());
    }

    [Theory]
    [InlineData("from=nope&to=2026-07-18T10:10:00Z")]
    [InlineData("from=2026-07-18T10:10:00Z&to=2026-07-18T10:00:00Z")]
    [InlineData(Window + "&buckets=0")]
    [InlineData(Window + "&buckets=501")]
    [InlineData(Window + "&stop=0123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789x")]
    [InlineData(Window + "&project=0123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789x")]
    public async Task Traffic_RejectsAWindowItCannotDraw(string query)
    {
        var response = await _client.GetAsync($"/api/stats/traffic?{query}");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }
}
