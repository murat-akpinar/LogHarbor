using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using LogHarbor.Core.Events;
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

    [Fact]
    public async Task GetTrace_LeavesOutTheLargestAttributes_PastWhatOneAnswerMayHold()
    {
        const string at = "2026-07-22T10:00:00.0000000Z";
        static Span Step(string id, string start, string? attributes) =>
            new(0, "ffff", id, null, "op", "client", "web", start, 5, "ok", null, attributes, start);
        // 250,000 bytes each: 67 of them fit in 16 MB (16,777,216), 68 do not
        var large = $$"""{"a":"{{new string('x', 249_992)}}"}""";
        Assert.Equal(250_000, large.Length);
        const string small = """{"db.system":"postgresql"}""";
        await _factory.Services.GetRequiredService<ISpanStore>().WriteBatchAsync(
        [
            .. Enumerable.Range(0, 70).Select(i => Step($"large{i:00}", at, large)),
            // last in the trace, and still not pushed out by what came before
            Step("small", "2026-07-22T10:00:01.0000000Z", small),
            Step("none", "2026-07-22T10:00:02.0000000Z", null),
        ]);

        var page = await _client.GetFromJsonAsync<JsonElement>("/api/traces/ffff");

        var spans = page.GetProperty("spans").EnumerateArray().ToList();
        static string? Attributes(JsonElement span) => span.GetProperty("attributes").GetString();
        static bool Omitted(JsonElement span) =>
            span.TryGetProperty("attributesOmitted", out var omitted) && omitted.GetBoolean();
        Assert.Equal(72, spans.Count);
        Assert.Equal(["small", "none"], spans.TakeLast(2).Select(span => span.GetProperty("spanId").GetString()));
        Assert.Equal(67, spans.Count(span => Attributes(span) == large));
        Assert.Equal(["large67", "large68", "large69"],
            spans.Where(Omitted).Select(span => span.GetProperty("spanId").GetString()));
        Assert.All(spans.Where(Omitted), span => Assert.Null(Attributes(span)));
        Assert.Equal(small, Attributes(spans[70]));
        Assert.Null(Attributes(spans[71]));
    }

    [Theory]
    [InlineData(5000, false)]
    [InlineData(5001, true)]
    public async Task GetTrace_ReturnsTheFirstFiveThousand_AndSaysWhetherThereAreMore(int stored, bool more)
    {
        // written newest first, so that the order of arrival cannot pass for the order in time
        await _factory.Services.GetRequiredService<ISpanStore>().WriteBatchAsync(
            [.. Enumerable.Range(0, stored).Reverse().Select(i => new Span(0, "abcd", $"s{i}", null, "op", "server",
                "web", $"2026-07-24T10:00:00.{i:0000000}Z", 5, "ok", null, null, "2026-07-24T10:00:01.0000000Z"))]);

        var page = await _client.GetFromJsonAsync<JsonElement>("/api/traces/abcd");

        var ids = page.GetProperty("spans").EnumerateArray()
            .Select(span => span.GetProperty("spanId").GetString()).ToList();
        Assert.Equal(5000, ids.Count);
        Assert.Equal("s0", ids[0]);
        Assert.Equal("s4999", ids[^1]);
        Assert.Equal(more, page.TryGetProperty("hasMore", out var hasMore) && hasMore.GetBoolean());
    }

    private static Event Log(string trace, string message, string? properties = null, string? spanId = null) =>
        new(0, "2026-07-23T10:00:00.0000000Z", "Error", message, null, properties, null,
            "2026-07-23T10:00:01.0000000Z", trace, spanId);

    [Fact]
    public async Task GetTraceEvents_CarriesWhatTheTimelineDraws_AndNothingLarge()
    {
        var large = new string('x', 200_000);
        await _factory.Services.GetRequiredService<IEventStore>().WriteBatchAsync(
        [
            Log("abab", large, $$"""{"Service":"worker","blob":"{{large}}"}""", "s1") with
            {
                MessageTemplate = large, Exception = large,
            },
            Log("abab", "both", """{"Service":"worker","service.name":"checkout"}"""),
            Log("abab", "not text", """{"Service":5}"""),
            Log("abab", "broken", "{oops"),
            Log("abab", "none"),
            Log("cdcd", "another trace"),
        ]);

        var body = await _client.GetStringAsync("/api/traces/abab/events");

        // 1000 characters each of message and template, and the rest is small
        Assert.InRange(body.Length, 2_000, 4_000);
        var page = JsonDocument.Parse(body).RootElement;
        Assert.False(page.GetProperty("hasMore").GetBoolean());
        var events = page.GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(["none", "broken", "not text", "both", new string('x', 1000)],
            events.Select(e => e.GetProperty("message").GetString()));
        Assert.Equal([null, null, null, "checkout", "worker"],
            events.Select(e => e.GetProperty("service").GetString()));
        var first = events[4];
        Assert.Equal(new string('x', 1000), first.GetProperty("messageTemplate").GetString());
        Assert.Equal("s1", first.GetProperty("spanId").GetString());
        Assert.Equal("Error", first.GetProperty("level").GetString());
        Assert.Equal("2026-07-23T10:00:00.0000000Z", first.GetProperty("timestamp").GetString());

        // what a click on the timeline asks for
        var full = await _client.GetFromJsonAsync<JsonElement>($"/api/events/{first.GetProperty("id").GetInt64()}");
        Assert.Equal(large, full.GetProperty("exception").GetString());
    }

    [Fact]
    public async Task GetTraceEvents_ReturnsTheNewestThousand_AndSaysThereAreMore()
    {
        await _factory.Services.GetRequiredService<IEventStore>().WriteBatchAsync(
            [.. Enumerable.Range(0, 1001).Select(i => Log("efef", $"m{i}"))]);

        var page = await _client.GetFromJsonAsync<JsonElement>("/api/traces/efef/events");

        var messages = page.GetProperty("events").EnumerateArray()
            .Select(e => e.GetProperty("message").GetString()).ToList();
        Assert.True(page.GetProperty("hasMore").GetBoolean());
        Assert.Equal(1000, messages.Count);
        Assert.Equal("m1000", messages[0]);
        Assert.Equal("m1", messages[^1]);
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
