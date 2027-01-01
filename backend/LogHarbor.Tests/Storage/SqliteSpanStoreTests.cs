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

        var spans = (await _store.GetTraceAsync("aaaa")).Spans;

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
            "ix_spans_project(project,start_timestamp),ix_spans_start(start_timestamp),ux_spans_identity(trace_id,span_id)",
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
        Assert.Equal(["new"], (await _store.GetTraceAsync("aaaa")).Spans.Select(s => s.SpanId));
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

        var span = Assert.Single((await _store.GetTraceAsync("aaaa")).Spans);
        Assert.Equal(new string('n', 999), span.Name);
        Assert.Equal(1000, span.Service!.Length);
        Assert.Equal(2000, span.StatusMessage!.Length);
    }

    [Fact]
    public async Task WriteBatch_DropsCharactersThatCanReorderOrHideText()
    {
        await _store.WriteBatchAsync(
        [
            MakeSpan("s", "2026-07-18T10:00:00.0000000Z") with
            {
                Name = "SELECT\r\n\tid \u202Emorf\u0007", Service = "check\u200Bout", Project = "sh\u202Eop",
                StatusMessage = "first line\nsecond\u2066 line\u0000",
            },
            MakeSpan("t", "2026-07-18T10:00:01.0000000Z") with
            {
                Name = "\u202E", Service = "\u200B", Project = "\u0007", StatusMessage = "\u2066",
            },
        ]);

        var spans = (await _store.GetTraceAsync("aaaa")).Spans;
        // a line break or tab parted two words, so it leaves a space
        Assert.Equal(("SELECT  id morf", "checkout", "shop", "first line second line"),
            (spans[0].Name, spans[0].Service, spans[0].Project, spans[0].StatusMessage));
        // nothing left to show is the same as not sent
        Assert.Equal(("", null, null, null),
            (spans[1].Name, spans[1].Service, spans[1].Project, spans[1].StatusMessage));
        // this read returns the columns as they are stored
        var stored = (await _store.GetTrafficAsync(Ten, Ten.AddMinutes(1), maxSpans: 10)).Spans.Single(s => s.SpanId == "s");
        Assert.Equal(("SELECT  id morf", "checkout", "shop"), (stored.Name, stored.Service, stored.Project));
    }

    [Fact]
    public async Task WriteBatch_DoesNotSearchAllOfALongTextForSomethingToKeep()
    {
        // a resource's names are cleaned once per span, with the only write lock held
        var padded = new string('\u200B', 5000) + "late";
        await _store.WriteBatchAsync(
        [
            MakeSpan("s", "2026-07-18T10:00:00.0000000Z") with { Name = padded, Service = padded, StatusMessage = padded },
        ]);

        var span = Assert.Single((await _store.GetTraceAsync("aaaa")).Spans);
        Assert.Equal(("", null, null), (span.Name, span.Service, span.StatusMessage));
    }

    [Fact]
    public async Task GetTrace_CleansSpansStoredBeforeNamesWereCleaned()
    {
        await _store.WriteBatchAsync([MakeSpan("s", "2026-07-18T10:00:00.0000000Z")]);
        using (var connection = _db.OpenConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                "UPDATE spans SET name = @text, service = @text, status_message = @text, project = @text;";
            command.Parameters.AddWithValue("@text", "sh\u202Eop\u0007");
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var span = Assert.Single((await _store.GetTraceAsync("aaaa")).Spans);
        Assert.Equal(("shop", "shop", "shop", "shop"), (span.Name, span.Service, span.StatusMessage, span.Project));
    }

    /// <summary>Rows written before names were cleaned on the way in are still read.</summary>
    private void StoreProjectUncleaned(IEnumerable<(string TraceId, string Project)> rows)
    {
        using var connection = _db.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE spans SET project = @project WHERE trace_id = @traceId;";
        foreach (var (traceId, project) in rows)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("@project", project);
            command.Parameters.AddWithValue("@traceId", traceId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        transaction.Commit();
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
    public async Task GetTraffic_OfOneProject_BringsItsTracesWhole_AndCountsOnlyItsOwnSpans()
    {
        await _store.WriteBatchAsync(
        [
            MakeSpan("shop", "2026-07-18T10:00:01.0000000Z", traceId: "both") with { Project = "shop" },
            MakeSpan("hr", "2026-07-18T10:00:02.0000000Z", traceId: "both", parent: "shop") with { Project = "hr" },
            MakeSpan("x", "2026-07-18T10:00:03.0000000Z", traceId: "xxxx") with { Project = "hr" },
            // the same name to a reader, stored with a character nobody sees
            MakeSpan("y", "2026-07-18T10:00:04.0000000Z", traceId: "yyyy"),
            MakeSpan("z", "2026-07-18T10:00:05.0000000Z", traceId: "zzzz"),
            MakeSpan("w", "2026-07-18T11:00:00.0000000Z", traceId: "wwww") with { Project = "elsewhen" },
        ]);
        StoreProjectUncleaned([("yyyy", "sh\u202Eop")]);

        async Task<TrafficSpans> Read(string? project) =>
            await _store.GetTrafficAsync(Ten, Ten.AddMinutes(1), maxSpans: 2, project);

        var shop = await Read("shop");
        Assert.Equal(["hr", "shop", "y"], shop.Spans.Select(s => s.SpanId).Order());
        Assert.False(shop.Truncated);
        Assert.Equal(["", "hr", "shop"], shop.Projects.Order(StringComparer.Ordinal));
        Assert.Equal(["z"], (await Read("")).Spans.Select(s => s.SpanId));
        Assert.Empty((await Read("elsewhen")).Spans);
        Assert.Empty((await Read("nobody' OR 1=1 --")).Spans);
        Assert.True((await Read(null)).Truncated);
    }

    [Theory]
    [InlineData("shop", "shop", 1_200, false)]
    [InlineData("shop", "shop", 150, true)]
    [InlineData("", null, 150, true)]
    public async Task GetTraffic_OtherNames_CannotHideAProject(string chosen, string? stored, int others, bool lookAlike)
    {
        // all of them sort before the real one; the look-alikes also read the same on screen
        string Other(int i) => lookAlike ? new string('\u0001', i + 1) + chosen : $"!{i:0000}";
        await _store.WriteBatchAsync(Enumerable.Range(0, others)
            .Select(i => MakeSpan("s", "2026-07-18T10:00:02.0000000Z", traceId: $"t{i}") with { Project = Other(i) })
            .Append(MakeSpan("real", "2026-07-18T10:00:01.0000000Z") with { Project = stored })
            .ToList());
        StoreProjectUncleaned(Enumerable.Range(0, others).Select(i => ($"t{i}", Other(i))));

        var read = await _store.GetTrafficAsync(Ten, Ten.AddMinutes(1), maxSpans: 5_000, chosen);

        Assert.Contains("real", read.Spans.Select(s => s.SpanId));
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

        Assert.Equal(["shop", new string('p', 1000), null], (await _store.GetTraceAsync("aaaa")).Spans.Select(s => s.Project));
        var read = await _store.GetTrafficAsync(Ten, Ten.AddMinutes(1), maxSpans: 10);
        Assert.Equal(["shop", new string('p', 200), null], read.Spans.OrderBy(s => s.SpanId).Select(s => s.Project));
    }
}
