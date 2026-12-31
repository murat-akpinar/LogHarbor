using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Storage;

public sealed class SqliteSpanStoreTests : IDisposable
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"logharbor-spans-{Guid.NewGuid():N}.db");
    private readonly LogHarborDb _db;
    private readonly SqliteSpanStore _store;

    public SqliteSpanStoreTests()
    {
        _db = new LogHarborDb(_dbPath);
        MigrationRunner.Apply(_db, Path.Combine(AppContext.BaseDirectory, "Migrations"));
        _store = new SqliteSpanStore(_db);
    }

    public void Dispose()
    {
        _db.ClearPool();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            File.Delete(_dbPath + suffix);
        }
    }

    private static Span MakeSpan(string spanId, string start, string traceId = "aaaa", string? parent = null) => new(
        Id: 0, TraceId: traceId, SpanId: spanId, ParentSpanId: parent, Name: "op", Kind: "server",
        Service: "checkout", StartTimestamp: start, DurationMs: 12.5, StatusCode: "ok",
        StatusMessage: null, Attributes: null, IngestedAt: "2026-07-18T10:00:00.0000000Z");

    [Fact]
    public async Task GetTrace_ReturnsOnlyTheTrace_OrderedByStart()
    {
        await _store.WriteBatchAsync(
        [
            MakeSpan("s2", "2026-07-18T10:00:00.2000000Z"),
            MakeSpan("s1", "2026-07-18T10:00:00.1000000Z"),
            MakeSpan("other", "2026-07-18T10:00:00.1500000Z", traceId: "bbbb"),
        ]);

        var spans = await _store.GetTraceAsync("aaaa");

        Assert.Equal(2, spans.Count);
        Assert.Equal(["s1", "s2"], spans.Select(s => s.SpanId));
        Assert.Equal("checkout", spans[0].Service);
        Assert.Equal(12.5, spans[0].DurationMs);
    }

    [Fact]
    public void Spans_HaveNoIndexThatIsThePrefixOfAnother()
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT group_concat(name, ',') FROM (SELECT i.name || '(' || " +
            "(SELECT group_concat(name) FROM pragma_index_info(i.name)) || ')' AS name " +
            "FROM pragma_index_list('spans') i ORDER BY 1);";

        Assert.Equal(
            "ix_spans_start(start_timestamp),ux_spans_identity(trace_id,span_id)",
            command.ExecuteScalar());
    }

    [Fact]
    public async Task DeleteSpansOlderThan_RemovesOnlyOldRows()
    {
        await _store.WriteBatchAsync(
        [
            MakeSpan("old", "2026-07-10T10:00:00.0000000Z"),
            MakeSpan("new", "2026-07-18T10:00:00.0000000Z"),
        ]);

        var removed = await _store.DeleteSpansOlderThanAsync("2026-07-15T00:00:00.0000000Z");

        Assert.Equal(1, removed);
        Assert.Equal(["new"], (await _store.GetTraceAsync("aaaa")).Select(s => s.SpanId));
    }

    private static readonly DateTimeOffset Ten = new(2026, 7, 18, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task GetTraffic_ReturnsWholeTraces_EvenTheirSpansOutsideTheWindow()
    {
        await _store.WriteBatchAsync(
        [
            MakeSpan("root", "2026-07-18T10:00:59.0000000Z"),
            MakeSpan("late", "2026-07-18T10:01:01.0000000Z", parent: "root"),
            MakeSpan("other", "2026-07-18T10:02:00.0000000Z", traceId: "bbbb"),
        ]);

        var read = await _store.GetTrafficAsync(Ten, Ten.AddMinutes(1), maxSpans: 10);

        Assert.Equal(["late", "root"], read.Spans.Select(s => s.SpanId).Order());
        Assert.Equal(Ten, read.From);
        Assert.False(read.Truncated);
    }

    [Fact]
    public async Task GetTraffic_PastTheLimit_ShortensTheWindowInsteadOfCuttingTraces()
    {
        await _store.WriteBatchAsync(
        [
            MakeSpan("a", "2026-07-18T10:00:01.0000000Z", traceId: "aaaa"),
            MakeSpan("b", "2026-07-18T10:00:02.0000000Z", traceId: "bbbb"),
            MakeSpan("c", "2026-07-18T10:00:03.0000000Z", traceId: "cccc"),
        ]);

        var read = await _store.GetTrafficAsync(Ten, Ten.AddMinutes(1), maxSpans: 2);

        Assert.Equal(["b", "c"], read.Spans.Select(s => s.SpanId).Order());
        Assert.True(read.Truncated);
        // just past the newest span that was left out
        Assert.Equal(Ten.AddSeconds(1).AddTicks(1), read.From);
    }

    [Fact]
    public async Task GetTraffic_OneTraceIdReusedForever_NeitherGrowsTheReadNorHidesTheOthers()
    {
        await _store.WriteBatchAsync(Enumerable.Range(0, 50)
            .Select(i => MakeSpan($"s{i}", $"2026-07-18T09:{i:00}:00.0000000Z"))
            .Append(MakeSpan("now", "2026-07-18T10:00:01.0000000Z"))
            .Append(MakeSpan("normal", "2026-07-18T10:00:02.0000000Z", traceId: "bbbb"))
            .ToList());

        var read = await _store.GetTrafficAsync(Ten, Ten.AddMinutes(1), maxSpans: 5);

        Assert.Contains(read.Spans, s => s.SpanId == "now");
        Assert.Contains(read.Spans, s => s.SpanId == "normal");
        // both spans of the window, and no more than maxSpans from outside it
        Assert.Equal(7, read.Spans.Count);
        Assert.False(read.Truncated);
    }

    [Fact]
    public async Task GetTraffic_KeepsOnlyTheStartOfLongNames()
    {
        await _store.WriteBatchAsync(
        [
            MakeSpan("s", "2026-07-18T10:00:01.0000000Z") with
            {
                Kind = "client", Name = new string('n', 900), Service = new string('s', 900),
                Attributes = $$"""{"peer.service":"{{new string('p', 8000)}}"}""",
            },
        ]);

        var span = Assert.Single((await _store.GetTrafficAsync(Ten, Ten.AddMinutes(1), maxSpans: 10)).Spans);

        Assert.Equal((200, 200, 200), (span.Name.Length, span.Service!.Length, span.Peer!.Length));
    }

    [Fact]
    public async Task WriteBatch_CutsTextNobodyReadsToTheEnd()
    {
        // the emoji straddles the cut, which must not leave half of it behind
        var name = new string('n', 999) + "😀" + new string('n', 5000);
        await _store.WriteBatchAsync(
        [
            MakeSpan("s", "2026-07-18T10:00:00.0000000Z") with
            {
                Name = name, Service = new string('s', 5000), StatusMessage = new string('m', 5000),
            },
        ]);

        var span = Assert.Single(await _store.GetTraceAsync("aaaa"));
        Assert.Equal(new string('n', 999), span.Name);
        Assert.Equal(1000, span.Service!.Length);
        Assert.Equal(2000, span.StatusMessage!.Length);
    }

    [Theory]
    [InlineData("client", """{"db.system":"postgresql"}""", "postgresql")]
    [InlineData("producer", """{"messaging.system":"kafka"}""", "kafka")]
    [InlineData("client", """{"db.system":"redis","peer.service":"cache"}""", "cache")]
    [InlineData("client", """{"peer.service":"","db.system.name":"redis"}""", "redis")]
    [InlineData("client", """{"peer.service":7}""", null)]
    [InlineData("server", """{"peer.service":"caller"}""", null)]
    [InlineData("client", "not json", null)]
    [InlineData("client", null, null)]
    public async Task GetTraffic_NamesTheFarEndOfAnOutgoingCall(string kind, string? attributes, string? peer)
    {
        await _store.WriteBatchAsync(
            [MakeSpan("s", "2026-07-18T10:00:01.0000000Z") with { Kind = kind, Attributes = attributes }]);

        var read = await _store.GetTrafficAsync(Ten, Ten.AddMinutes(1), maxSpans: 10);

        Assert.Equal(peer, read.Spans.Single().Peer);
    }

    [Fact]
    public async Task Project_IsKept_AndCutLikeTheOtherNames()
    {
        await _store.WriteBatchAsync(
        [
            MakeSpan("a", "2026-07-18T10:00:01.0000000Z") with { Project = "shop" },
            MakeSpan("b", "2026-07-18T10:00:02.0000000Z") with { Project = new string('p', 5000) },
            MakeSpan("c", "2026-07-18T10:00:03.0000000Z"),
        ]);

        Assert.Equal(["shop", new string('p', 1000), null], (await _store.GetTraceAsync("aaaa")).Select(s => s.Project));
        var read = await _store.GetTrafficAsync(Ten, Ten.AddMinutes(1), maxSpans: 10);
        Assert.Equal(["shop", new string('p', 200), null], read.Spans.OrderBy(s => s.SpanId).Select(s => s.Project));
    }
}
