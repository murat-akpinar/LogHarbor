using LogHarbor.Core.Analysis;
using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Analysis;

public sealed class TrafficSummarizerTests
{
    private static readonly DateTimeOffset From = new(2026, 7, 18, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = From.AddMinutes(10);

    private static string At(double seconds) =>
        From.AddSeconds(seconds).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'");

    private static TrafficSpan Call(
        string trace, string id, string? parent, string? service, double at = 1, double ms = 10,
        bool failed = false, string? peer = null, string name = "op", string? project = null) =>
        new(trace, id, parent, name, service, peer, At(at), ms, failed, project);

    private static TrafficSummary Summarize(string? stop, params TrafficSpan[] spans) => InProject(null, stop, spans);

    private static TrafficSummary InProject(string? project, string? stop, params TrafficSpan[] spans) =>
        TrafficSummarizer.Summarize(new TrafficSpans(spans, From, false, []), To, project, stop, buckets: 10);

    /// <summary>gateway -> payments -> stripe, and gateway -> auth.</summary>
    private static TrafficSpan[] Checkout(string trace, double at, bool declined = false) =>
    [
        Call(trace, "1", null, "gateway", at, 300, declined, name: "POST /checkout"),
        Call(trace, "2", "1", "auth", at + 0.01),
        Call(trace, "3", "1", "payments", at + 0.02, failed: declined),
        Call(trace, "4", "3", "payments", at + 0.03, failed: declined, peer: "stripe"),
    ];

    [Fact]
    public void MergesEveryRequestIntoOneMap()
    {
        var summary = Summarize(null, [.. Checkout("a", 1), .. Checkout("b", 2, declined: true)]);

        Assert.Equal(
            [
                new TrafficStop("auth", false, 1, 2, 0),
                new TrafficStop("gateway", false, 0, 2, 1),
                new TrafficStop("payments", false, 1, 2, 1),
                new TrafficStop("stripe", true, 2, 2, 1),
            ],
            summary.Stops.OrderBy(s => s.Name, StringComparer.Ordinal));
        Assert.Equal(
            [
                new TrafficLink("gateway", "auth", 2, 0),
                new TrafficLink("gateway", "payments", 2, 1),
                new TrafficLink("payments", "stripe", 2, 1),
            ],
            summary.Links.OrderBy(l => l.To, StringComparer.Ordinal));
        Assert.Equal(["auth", "gateway", "payments"], summary.Applications);
        Assert.False(summary.MapTooLarge);
    }

    [Fact]
    public void AnOutgoingCallAnotherServiceAnswered_IsNotAStopOfItsOwn()
    {
        var summary = Summarize(null,
            Call("a", "1", null, "gateway", peer: "auth-host"),
            Call("a", "2", "1", "auth"));

        Assert.Equal(["auth", "gateway"], summary.Stops.Select(s => s.Name).Order());
    }

    [Fact]
    public void ARecoveredFailure_IsRedOnTheMapButNotAFailedRequest()
    {
        var summary = Summarize(null,
            Call("a", "1", null, "gateway"),
            Call("a", "2", "1", "gateway", failed: true, peer: "stripe"),
            Call("a", "3", "1", "gateway", peer: "stripe"));

        Assert.Equal(0, summary.Requests.Failed);
        Assert.Equal(new TrafficLink("gateway", "stripe", 2, 1), Assert.Single(summary.Links));
    }

    /// <summary>One call to the directory per given second of the ten minutes; a minus sign fails it.</summary>
    private static TrafficSummary DirectoryCalls(params int[] seconds) => Summarize(null,
        [.. seconds.SelectMany((at, i) => new[]
        {
            Call($"t{i}", "1", null, "api", Math.Abs(at)),
            Call($"t{i}", "2", "1", "directory", Math.Abs(at), failed: at < 0),
        })]);

    [Theory]
    // the window ends at 600 s, so a failure is old once it started before 300 s
    [InlineData(true, -60, 120, 590)]
    [InlineData(true, -299, 301)]
    [InlineData(false, -300, 301, 590)]
    [InlineData(false, 10, -500, 590)]
    // nothing has worked since, however long ago that was
    [InlineData(false, 10, -60)]
    [InlineData(false, -60, 120, -130)]
    // never failed, so there is nothing to recover from
    [InlineData(false, 10, 590)]
    public void AStopAndItsLink_HaveRecovered_OnceCallsWorkAndTheLastFailureIsOld(bool recovered, params int[] seconds)
    {
        var summary = DirectoryCalls(seconds);

        Assert.Equal(recovered, Assert.Single(summary.Links).Recovered);
        Assert.Equal(recovered, summary.Stops.Single(stop => stop.Name == "directory").Recovered);
        Assert.False(summary.Stops.Single(stop => stop.Name == "api").Recovered);
    }

    [Fact]
    public void ALinkStillFailing_IsNotHiddenByAnotherCallersSuccess()
    {
        var summary = Summarize(null,
            Call("a", "1", null, "web", at: 60), Call("a", "2", "1", "directory", at: 60, failed: true),
            Call("b", "1", null, "api", at: 60), Call("b", "2", "1", "directory", at: 60, failed: true),
            Call("c", "1", null, "api", at: 400), Call("c", "2", "1", "directory", at: 400));

        Assert.False(summary.Links.Single(link => link.From == "web").Recovered);
        Assert.True(summary.Links.Single(link => link.From == "api").Recovered);
        Assert.True(summary.Stops.Single(stop => stop.Name == "directory").Recovered);
    }

    [Fact]
    public void AWindowShorterThanTheWait_KeepsEveryFailureRed_EvenAtTheStartOfTime()
    {
        var from = DateTimeOffset.MinValue;
        static string At(int second) => $"0001-01-01T00:00:{second:00}.0000000Z";
        TrafficSpan[] spans =
        [
            new("a", "1", null, "op", "api", null, At(1), 1, true, null),
            new("b", "1", null, "op", "api", null, At(2), 1, false, null),
        ];

        var summary = TrafficSummarizer.Summarize(new TrafficSpans(spans, from, false, []), from.AddMinutes(1), null, null, 10);

        Assert.False(Assert.Single(summary.Stops).Recovered);
    }

    [Fact]
    public void CountsRequestsPerBucket_AndRanksTheirDurations()
    {
        // 20 requests of 1..20 ms in the first minute: the p95 is the 19th. One more in the third.
        var spans = Enumerable.Range(1, 20)
            .Select(i => Call($"t{i}", "1", null, "api", at: i, ms: i))
            .Append(Call("last", "1", null, "api", at: 150, ms: 500, failed: true))
            .ToArray();

        var summary = Summarize(null, spans);

        Assert.Equal(10, summary.Buckets.Count);
        Assert.Equal(new TrafficBucket(At(0), 20, 0, 19), summary.Buckets[0]);
        Assert.Equal(new TrafficBucket(At(60), 0, 0, null), summary.Buckets[1]);
        Assert.Equal(new TrafficBucket(At(120), 1, 1, 500), summary.Buckets[2]);
        // rank 20 of 21
        Assert.Equal(new TrafficTotals(21, 1, 20), summary.Requests);
    }

    [Fact]
    public void ARequestBelongsToTheWindowItsEntryStartedIn()
    {
        var summary = Summarize(null,
            Call("before", "1", null, "api", at: -1),
            Call("before", "2", "1", "db-proxy", at: 1),
            Call("after", "1", null, "api", at: 600),
            Call("inside", "1", null, "api", at: 0));

        Assert.Equal(["inside"], summary.Recent.Select(r => r.TraceId));
        Assert.Equal(1, summary.Requests.Total);
        Assert.Equal(["api"], summary.Applications);
    }

    [Fact]
    public void ChoosingAStop_KeepsWholeRequestsThatPassedThroughIt()
    {
        TrafficSpan[] spans = [.. Checkout("a", 1), Call("b", "1", null, "worker", at: 2)];

        var byService = Summarize("payments", spans);
        Assert.Equal(["a"], byService.Recent.Select(r => r.TraceId));
        Assert.Equal(4, byService.Stops.Count);
        // the picker still offers the others
        Assert.Equal(["auth", "gateway", "payments", "worker"], byService.Applications);

        Assert.Equal(1, Summarize("stripe", spans).Requests.Total);
        Assert.Equal(0, Summarize("nobody", spans).Requests.Total);
    }

    [Fact]
    public void ListsTheNewestRequests_WithThePathEachTook()
    {
        var summary = Summarize(null, [.. Checkout("old", 1), .. Checkout("new", 5, declined: true)]);

        Assert.Equal(["new", "old"], summary.Recent.Select(r => r.TraceId));
        var newest = summary.Recent[0];
        Assert.Equal(("POST /checkout", "gateway", 300.0, true, At(5)),
            (newest.Name, newest.Service, newest.DurationMs, newest.Failed, newest.Start));
        Assert.Equal(
            [
                new TrafficHop("gateway", "auth", false), new TrafficHop("gateway", "payments", true),
                new TrafficHop("payments", "stripe", true),
            ],
            newest.Hops);
    }

    [Fact]
    public void ListsNoMoreThanTwentyRequests()
    {
        var spans = Enumerable.Range(0, 25).Select(i => Call($"t{i}", "1", null, "api", at: i)).ToArray();

        var summary = Summarize(null, spans);

        Assert.Equal(20, summary.Recent.Count);
        Assert.Equal("t24", summary.Recent[0].TraceId);
        Assert.Equal(25, summary.Requests.Total);
    }

    [Fact]
    public void ACallerThatReportsNothing_DoesNotHideTheRequest()
    {
        var summary = Summarize(null, Call("a", "2", "unknown-parent", "api"));

        Assert.Equal(1, summary.Requests.Total);
        Assert.Equal("api", summary.Recent[0].Service);
    }

    [Fact]
    public void SpansThatAreEachOthersParent_AreLeftOut()
    {
        var summary = Summarize(null, Call("a", "1", "2", "api"), Call("a", "2", "1", "api"));

        Assert.Equal(0, summary.Requests.Total);
    }

    [Fact]
    public void CallsThatGoBothWays_KeepBothLinks()
    {
        var summary = Summarize(null,
            Call("a", "1", null, "x"), Call("a", "2", "1", "y"), Call("a", "3", "2", "x"));

        Assert.Equal([new TrafficHop("x", "y", false), new TrafficHop("y", "x", false)],
            summary.Links.Select(l => new TrafficHop(l.From, l.To, false)));
    }

    [Fact]
    public void NamesAreCleanedBeforeTheyAreCompared()
    {
        var summary = Summarize("api",
            Call("a", "1", null, "a\u202Epi\n", name: "GET\u0007 /"),
            Call("b", "1", null, new string('n', 500), at: 2),
            Call("c", "1", null, null, at: 3));

        Assert.Equal(["a"], summary.Recent.Select(r => r.TraceId));
        Assert.Equal("GET /", summary.Recent[0].Name);
        // a span with no service name has no application to choose
        Assert.Equal(["api", new string('n', 100)], summary.Applications);
    }

    [Fact]
    public void TooManyStops_DropsTheMapButKeepsTheFigures()
    {
        var spans = Enumerable.Range(0, 41).Select(i => Call($"t{i}", "1", null, $"svc{i}", at: i)).ToArray();

        var summary = Summarize(null, spans);

        Assert.True(summary.MapTooLarge);
        Assert.Empty(summary.Stops);
        Assert.Empty(summary.Links);
        Assert.Equal(41, summary.Requests.Total);
        Assert.False(Summarize("svc3", spans).MapTooLarge);
    }

    [Fact]
    public void AVeryDeepTrace_DoesNotOverflowTheStack()
    {
        var spans = Enumerable.Range(0, 20_000)
            .Select(i => Call("a", $"{i}", i == 0 ? null : $"{i - 1}", $"svc{i}")).ToArray();

        var summary = Summarize(null, spans);

        Assert.Equal(1, summary.Requests.Total);
        Assert.True(summary.MapTooLarge);
        Assert.True(summary.Applications.Count <= 100);
    }

    [Fact]
    public void AWindowNarrowerThanItsBuckets_AtTheEndOfTime_StillHasThem()
    {
        var end = DateTimeOffset.MaxValue;

        var summary = TrafficSummarizer.Summarize(new TrafficSpans([], end.AddTicks(-2), false, []), end, project: null, stop: null, 10);

        Assert.Equal(10, summary.Buckets.Count);
    }

    [Fact]
    public void NothingInTheWindow_IsAllEmptyBuckets()
    {
        var summary = Summarize(null);

        Assert.Equal(new TrafficTotals(0, 0, null), summary.Requests);
        Assert.Equal(10, summary.Buckets.Count);
        Assert.Empty(summary.Recent);
        Assert.Equal((At(0), At(600)), (summary.From, summary.To));
    }

    /// <summary>shop and hr each have a gateway of their own, shop's calls hr's directory once, and
    /// one job names no project.</summary>
    private static readonly TrafficSpan[] TwoProjects =
    [
        Call("shop", "1", null, "gateway", project: "shop"),
        Call("shop", "2", "1", "cart", project: "shop"),
        Call("both", "1", null, "gateway", project: "shop"),
        Call("both", "2", "1", "directory", project: "hr"),
        Call("hr", "1", null, "gateway", project: "hr", peer: "postgresql"),
        Call("none", "1", null, "cron"),
    ];

    private static IEnumerable<string> Traces(TrafficSummary summary) =>
        summary.Recent.Select(request => request.TraceId).Order(StringComparer.Ordinal);

    [Fact]
    public void AProject_KeepsTheRequestsThatTouchedIt_AndListsOnlyItsOwnApplications()
    {
        var shop = InProject("shop", null, TwoProjects);
        Assert.Equal(["both", "shop"], Traces(shop));
        Assert.Equal(["cart", "gateway"], shop.Applications);

        var hr = InProject("hr", null, TwoProjects);
        Assert.Equal(["both", "hr"], Traces(hr));
        Assert.Equal(["directory", "gateway"], hr.Applications);
    }

    [Fact]
    public void AnEmptyProject_MeansTheApplicationsThatNameNone()
    {
        var none = InProject("", null, TwoProjects);

        Assert.Equal(["none"], Traces(none));
        Assert.Equal(["cron"], none.Applications);
    }

    [Fact]
    public void ProjectsAreListed_WhateverIsChosen()
    {
        Assert.Equal(["", "hr", "shop"], InProject(null, null, TwoProjects).Projects);
        Assert.Equal(["", "hr", "shop"], InProject("hr", "gateway", TwoProjects).Projects);
        Assert.Equal([""], Summarize(null, Checkout("a", 1)).Projects);
    }

    [Fact]
    public void AnApplicationIsLookedForInsideTheChosenProject()
    {
        Assert.Equal(["hr"], Traces(InProject("hr", "postgresql", TwoProjects)));
        Assert.Equal(["shop"], Traces(InProject("shop", "cart", TwoProjects)));
        Assert.Empty(Traces(InProject("hr", "cart", TwoProjects)));
        Assert.Equal(["both", "hr", "shop"], Traces(InProject(null, "gateway", TwoProjects)));
    }

    [Fact]
    public void ProjectNames_AreCleanedBeforeTheyAreComparedOrShown()
    {
        TrafficSpan[] spans = [Call("a", "1", null, "web", project: "sh\u202Eop"), Call("b", "1", null, "web", project: "\u0007")];

        Assert.Equal(["", "shop"], Summarize(null, spans).Projects);
        Assert.Equal(["a"], Traces(InProject("shop", null, spans)));
    }

    [Fact]
    public void ProjectsWithoutARequestInTheRead_AreListedAfterTheBusiest()
    {
        TrafficSpan[] spans = [Call("a", "1", null, "web", project: "shop")];
        var many = Enumerable.Range(0, 150).Select(i => $"a{i:000}").Append("shop").ToList();

        var few = TrafficSummarizer.Summarize(new TrafficSpans(spans, From, true, ["", "hr", "shop"]), To, null, null, 10);
        Assert.Equal(["", "hr", "shop"], few.Projects);
        // the one with requests keeps its place when the list is full
        var full = TrafficSummarizer.Summarize(new TrafficSpans(spans, From, true, many), To, null, null, 10);
        Assert.Equal(100, full.Projects.Count);
        Assert.Contains("shop", full.Projects);
    }

    [Fact]
    public void AtMostAHundredProjectsAreListed()
    {
        var spans = Enumerable.Range(0, 150).Select(i => Call($"t{i}", "1", null, "web", project: $"p{i}")).ToArray();

        Assert.Equal(100, Summarize(null, spans).Projects.Count);
    }
}
