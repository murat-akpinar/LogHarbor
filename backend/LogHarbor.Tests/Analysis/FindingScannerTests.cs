using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using LogHarbor.Core.Analysis;
using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;
using LogHarbor.Tests.Api;

namespace LogHarbor.Tests.Analysis;

/// <summary>
/// The four detectors, each against the shape it is supposed to catch and against the shape it is
/// supposed to stay quiet about. The gates matter as much as the detections: a findings layer that
/// cries wolf costs more than one that misses something, because the reader stops looking.
/// </summary>
public sealed class FindingScannerTests : IDisposable
{
    private readonly LogHarborApiFactory _factory = new();
    private readonly IEventStore _events;
    private readonly FindingScanner _scanner;

    /// <summary>A one-hour window with four hours of baseline behind it, the scanner's own ratio.</summary>
    private static readonly DateTimeOffset To = new(2026, 8, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset From = To.AddHours(-1);
    private static readonly DateTimeOffset BaselineStart = From.AddHours(-4);

    public FindingScannerTests()
    {
        _events = _factory.Services.GetRequiredService<IEventStore>();
        _scanner = new FindingScanner(_events);
    }

    public void Dispose() => _factory.Dispose();

    private Task<IReadOnlyList<Finding>> ScanAsync() =>
        _scanner.ScanAsync(From, To, "Path", "Method");

    private async Task WriteAsync(params Event[] events) => await _events.WriteBatchAsync(events);

    /// <summary>One event at <paramref name="when"/>; properties is raw JSON as stored.</summary>
    private static Event At(
        DateTimeOffset when, string level = "Information", string? properties = null,
        string? template = null, string? exception = null)
    {
        var ts = ClefParser.FormatTimestamp(when);
        return new Event(0, ts, level, template ?? "msg", template, properties, exception, ts);
    }

    /// <summary><paramref name="count"/> events spread evenly across [start, end).</summary>
    private static IEnumerable<Event> Spread(
        DateTimeOffset start, DateTimeOffset end, int count, string level = "Information",
        string? properties = null, string? template = null, string? exception = null)
    {
        var step = (end - start) / count;
        for (var i = 0; i < count; i++)
        {
            yield return At(start + step * i, level, properties, template, exception);
        }
    }

    private static string Service(string name) => $$"""{"Service":"{{name}}"}""";

    // --- went quiet ----------------------------------------------------------------------

    [Fact]
    public async Task AServiceThatStopsLogging_IsFound()
    {
        await WriteAsync([.. Spread(BaselineStart, From, 40, properties: Service("billing"))]);
        // something else keeps logging, so the window is not simply empty
        await WriteAsync([.. Spread(BaselineStart, To, 40, properties: Service("api"))]);

        var quiet = Assert.Single(await ScanAsync(), f => f.Kind == FindingKinds.WentQuiet);

        Assert.Equal("billing", quiet.Subject);
        Assert.Equal(0, quiet.Now);
        Assert.Equal(10, quiet.Baseline);   // 40 across four windows
        Assert.Contains("billing", quiet.Filter);
    }

    // MaxBaseline cuts a wide range's baseline short of four windows, so the per-window rate has
    // to divide by what the baseline actually covers. Dividing by four regardless would quarter
    // the reported "usually N" and, worse, gate real silences out.
    [Fact]
    public async Task AWideRangeReportsTheRateItsShortenedBaselineActuallyHolds()
    {
        // a 12-hour window: four windows would be two days, so the cap makes the baseline one day
        var to = new DateTimeOffset(2026, 8, 8, 12, 0, 0, TimeSpan.Zero);
        var from = to.AddHours(-12);
        var baselineStart = from - Baseline.Max;
        await WriteAsync([.. Spread(baselineStart, from, 40, properties: Service("billing"))]);
        await WriteAsync([.. Spread(baselineStart, to, 40, properties: Service("api"))]);

        var findings = await _scanner.ScanAsync(from, to, "Path", "Method");
        var quiet = Assert.Single(findings, f => f.Kind == FindingKinds.WentQuiet);

        Assert.Equal("billing", quiet.Subject);
        // one day of baseline is two 12-hour windows, so 40 events is 20 a window — not 10
        Assert.Equal(20, quiet.Baseline);
    }

    [Fact]
    public async Task AServiceThatBarelyLogged_IsNotCalledQuiet()
    {
        // 8 across four windows is 2 a window: an empty window is within its own normal
        await WriteAsync([.. Spread(BaselineStart, From, 8, properties: Service("cron"))]);
        await WriteAsync([.. Spread(BaselineStart, To, 40, properties: Service("api"))]);

        Assert.DoesNotContain(await ScanAsync(), f => f.Kind == FindingKinds.WentQuiet);
    }

    [Fact]
    public async Task AServiceStillLogging_IsNotCalledQuiet()
    {
        await WriteAsync([.. Spread(BaselineStart, To, 60, properties: Service("billing"))]);

        Assert.DoesNotContain(await ScanAsync(), f => f.Kind == FindingKinds.WentQuiet);
    }

    // --- new exception -------------------------------------------------------------------

    [Fact]
    public async Task AnExceptionTypeNeverSeenBefore_IsFound()
    {
        await WriteAsync([.. Spread(BaselineStart, From, 5, "Error",
            exception: "System.TimeoutException: took too long\n  at Old.Code()")]);
        await WriteAsync([.. Spread(From, To, 3, "Error",
            exception: "Acme.Checkout.CartEmptyException: no items\n  at Cart.Check()")]);

        var found = Assert.Single(await ScanAsync(), f => f.Kind == FindingKinds.NewException);

        Assert.Equal("Acme.Checkout.CartEmptyException", found.Subject);
        Assert.Equal(3, found.Count);
        Assert.Contains("Acme.Checkout.CartEmptyException", found.Filter);
    }

    [Fact]
    public async Task AnExceptionTypeSeenBefore_IsNotNew()
    {
        await WriteAsync([.. Spread(BaselineStart, From, 5, "Error",
            exception: "System.TimeoutException: took too long")]);
        await WriteAsync([.. Spread(From, To, 3, "Error",
            exception: "System.TimeoutException: took too long")]);

        Assert.DoesNotContain(await ScanAsync(), f => f.Kind == FindingKinds.NewException);
    }

    // day one: the whole history is inside the window, so nothing has a "before" to be new against
    [Fact]
    public async Task OnAnInstallWithNoHistory_NothingIsNew()
    {
        await WriteAsync([.. Spread(From, To, 4, "Error", exception: "System.Exception: first ever")]);

        Assert.DoesNotContain(await ScanAsync(), f => f.Kind == FindingKinds.NewException);
    }

    // the store's range is inclusive at both ends, so a baseline ending at `from` and a window
    // starting at `from` share that instant. An exception whose only earlier occurrence IS the
    // window's first event was therefore already "known" and never reported — and a round range
    // start (every preset the reader can pick) is exactly where events land.
    [Fact]
    public async Task AnExceptionStampedExactlyOnTheRangeStart_IsStillNew()
    {
        await WriteAsync(At(BaselineStart.AddMinutes(30), "Error", exception: "System.TimeoutException: old news"));
        await WriteAsync(At(From, "Error", exception: "Acme.Checkout.CartEmptyException: right on the boundary"));

        var found = Assert.Single(await ScanAsync(), f => f.Kind == FindingKinds.NewException);

        Assert.Equal("Acme.Checkout.CartEmptyException", found.Subject);
    }

    // the baseline used to come from the top-100 exception groups, so a type that had occurred
    // once, long ago, sat past the cut and came back as a discovery. Names only and unlimited now.
    [Fact]
    public async Task ARareOldTypeBuriedUnderAHundredCommonOnes_IsNotNew()
    {
        var noise = Enumerable.Range(0, 120).SelectMany(i =>
            Spread(BaselineStart, From, 3, "Error", exception: $"Noise.Type{i:D3}Exception: chatter"));
        await WriteAsync([.. noise]);
        // one occurrence, older than the window, drowned by everything above it
        await WriteAsync(At(BaselineStart.AddMinutes(5), "Error", exception: "Rare.OldException: seen once"));
        await WriteAsync([.. Spread(From, To, 4, "Error", exception: "Rare.OldException: seen once")]);

        Assert.DoesNotContain(
            await ScanAsync(),
            f => f.Kind == FindingKinds.NewException && f.Subject == "Rare.OldException");
    }

    // --- failing route -------------------------------------------------------------------

    private static string Request(string path, int status) =>
        $$"""{"Path":"{{path}}","Method":"GET","StatusCode":{{status}}}""";

    /// <summary>A route with <paramref name="failed"/> of <paramref name="total"/> requests failing.</summary>
    private IEnumerable<Event> Route(
        DateTimeOffset start, DateTimeOffset end, string path, int total, int failed)
    {
        var step = (end - start) / total;
        for (var i = 0; i < total; i++)
        {
            var ok = i >= failed;
            yield return At(start + step * i, ok ? "Information" : "Error",
                Request(path, ok ? 200 : 500), "HTTP {Method} {Path} responded {StatusCode}");
        }
    }

    [Fact]
    public async Task ARouteThatStartsFailing_IsFound()
    {
        await WriteAsync([.. Route(BaselineStart, From, "/api/checkout", 100, 0)]);
        await WriteAsync([.. Route(From, To, "/api/checkout", 40, 12)]);

        var found = Assert.Single(await ScanAsync(), f => f.Kind == FindingKinds.FailingRoute);

        Assert.Equal(30, found.Now);        // 12 of 40
        Assert.Equal(0, found.Baseline);
        Assert.Equal(12, found.Count);
        Assert.Contains("/api/checkout", found.Filter);
    }

    [Fact]
    public async Task ARouteThatAlwaysFailedAtTheSameRate_IsNotFound()
    {
        await WriteAsync([.. Route(BaselineStart, From, "/api/flaky", 100, 30)]);
        await WriteAsync([.. Route(From, To, "/api/flaky", 40, 13)]);   // 32.5% vs 30%

        Assert.DoesNotContain(await ScanAsync(), f => f.Kind == FindingKinds.FailingRoute);
    }

    // a route that doubles its traffic doubles its errors with nothing wrong; a share does not move
    [Fact]
    public async Task ARouteWhoseTrafficGrew_IsNotCalledFailing()
    {
        await WriteAsync([.. Route(BaselineStart, From, "/api/orders", 100, 10)]);
        await WriteAsync([.. Route(From, To, "/api/orders", 80, 8)]);

        Assert.DoesNotContain(await ScanAsync(), f => f.Kind == FindingKinds.FailingRoute);
    }

    [Fact]
    public async Task ARouteWithTooFewRequests_IsNotFound()
    {
        await WriteAsync([.. Route(BaselineStart, From, "/api/rare", 100, 0)]);
        await WriteAsync([.. Route(From, To, "/api/rare", 6, 6)]);   // all failed, but only six

        Assert.DoesNotContain(await ScanAsync(), f => f.Kind == FindingKinds.FailingRoute);
    }

    // --- slower than usual ---------------------------------------------------------------

    private static string Elapsed(int ms) => $$"""{"Elapsed":{{ms}}}""";

    [Fact]
    public async Task AnOperationSlowerThanItsOwnBaseline_IsFound()
    {
        const string template = "DB query {Query} took {Elapsed} ms";
        await WriteAsync([.. Spread(BaselineStart, From, 40, properties: Elapsed(2000), template: template)]);
        await WriteAsync([.. Spread(From, To, 40, properties: Elapsed(6000), template: template)]);

        var found = Assert.Single(await ScanAsync(), f => f.Kind == FindingKinds.SlowerThanUsual);

        Assert.Equal(template, found.Subject);
        Assert.Equal(2000, found.Baseline);
        Assert.Equal(6000, found.Now);
        Assert.Contains(template, found.Filter);
    }

    // the whole reason this repeats slow-operations instead of linking to it: with the Analysis
    // page's "everything older than the range" baseline, an operation younger than the range has
    // an empty one and can never be flagged at any threshold
    [Fact]
    public async Task AnOperationYoungerThanTheAnalysisBaseline_IsStillFound()
    {
        const string template = "New service {Query} took {Elapsed} ms";
        // nothing at all before the trailing baseline — the operation was deployed two hours ago
        await WriteAsync([.. Spread(From.AddHours(-2), From, 40, properties: Elapsed(100), template: template)]);
        await WriteAsync([.. Spread(From, To, 40, properties: Elapsed(400), template: template)]);

        Assert.Contains(await ScanAsync(), f => f.Kind == FindingKinds.SlowerThanUsual && f.Subject == template);
    }

    // the case the default range actually hits: the whole episode is inside the window, so there
    // is no "before" outside it to compare with. Without the half-versus-half fallback the layer
    // says nothing at "last hour", which is the only range most readers ever look at.
    [Fact]
    public async Task AnOperationThatDegradedInsideTheWindow_IsStillFound()
    {
        const string template = "DB query {Query} took {Elapsed} ms";
        var midpoint = From + (To - From) / 2;
        // nothing at all before the window: the operation started when the window did
        await WriteAsync([.. Spread(From, midpoint, 40, properties: Elapsed(2000), template: template)]);
        await WriteAsync([.. Spread(midpoint, To, 40, properties: Elapsed(9000), template: template)]);

        var found = Assert.Single(await ScanAsync(), f => f.Kind == FindingKinds.SlowerThanUsual);

        Assert.Equal(2000, found.Baseline);
        Assert.Equal(9000, found.Now);
    }

    // the fallback must not invent a finding where the window is simply flat throughout
    [Fact]
    public async Task AFlatOperationWithNoBaselineAtAll_IsNotFound()
    {
        const string template = "DB query {Query} took {Elapsed} ms";
        await WriteAsync([.. Spread(From, To, 80, properties: Elapsed(2000), template: template)]);

        Assert.DoesNotContain(await ScanAsync(), f => f.Kind == FindingKinds.SlowerThanUsual);
    }

    [Fact]
    public async Task AnOperationHoldingItsBaseline_IsNotFound()
    {
        const string template = "DB query {Query} took {Elapsed} ms";
        await WriteAsync([.. Spread(BaselineStart, From, 40, properties: Elapsed(2000), template: template)]);
        await WriteAsync([.. Spread(From, To, 40, properties: Elapsed(2100), template: template)]);

        Assert.DoesNotContain(await ScanAsync(), f => f.Kind == FindingKinds.SlowerThanUsual);
    }

    // --- the layer as a whole -------------------------------------------------------------

    /// <summary>The SQLite provider does its work before it hands back a task, so awaiting the four
    /// together still ran them one after another, and a 24 h range took the sum of all four.</summary>
    [Fact]
    public async Task TheDetectorsRunAtTheSameTime()
    {
        var events = DispatchProxy.Create<IEventStore, MeetingStore>();
        using var firstReads = new Barrier(4);
        ((MeetingStore)(object)events).Setup(_events, firstReads);

        await new FindingScanner(events).ScanAsync(From, To, "Path", "Method");

        Assert.Equal(1, firstReads.CurrentPhaseNumber);
    }

    /// <summary>A scan keeps four threads busy for seconds on a wide range, and taking in events needs the
    /// same CPU. Those over the limit wait, and one that gives up waiting takes no place.</summary>
    [Fact]
    public async Task OnlyTwoScansRunAtOnce_TheOthersWait_AndCancellingAWaitingOneTakesNoPlace()
    {
        var (scanner, store) = HeldScanner();
        using var givingUp = new CancellationTokenSource();

        var running = Enumerable.Range(0, 2).Select(_ => ScanWith(scanner)).ToList();
        await WaitUntilAsync(() => store.Started == 2);
        var cancelled = ScanWith(scanner, givingUp.Token);
        var waiting = Enumerable.Range(0, 3).Select(_ => ScanWith(scanner)).ToList();
        await Task.Delay(300);
        Assert.Equal(2, store.Started);

        givingUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(10)));
        await Task.Delay(300);
        Assert.Equal(2, store.Started); // giving up freed no place that was never held

        store.Open.SetResult();
        await Task.WhenAll([.. running, .. waiting]).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal("started 5, at once 2", $"started {store.Started}, at once {store.MostAtOnce}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AScanThatFailsOrIsCancelledWhileRunning_GivesItsPlaceBack(bool cancel)
    {
        var (scanner, store) = HeldScanner();
        using var stopping = new CancellationTokenSource();
        var running = Enumerable.Range(0, 2).Select(_ => ScanWith(scanner, stopping.Token)).ToList();
        await WaitUntilAsync(() => store.Started == 2);

        if (cancel)
        {
            stopping.Cancel();
        }
        else
        {
            store.Open.SetException(new InvalidOperationException("the read failed"));
        }
        foreach (var scan in running)
        {
            var error = await Record.ExceptionAsync(() => scan.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(cancel ? error is OperationCanceledException : error is InvalidOperationException, $"{error}");
        }

        store.Open = new TaskCompletionSource();
        store.Open.SetResult();
        await Task.WhenAll(ScanWith(scanner), ScanWith(scanner)).WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static Task<IReadOnlyList<Finding>> ScanWith(
        FindingScanner scanner, CancellationToken cancellationToken = default) =>
        scanner.ScanAsync(From, To, "Path", "Method", cancellationToken);

    private (FindingScanner Scanner, HeldStore Store) HeldScanner()
    {
        var events = DispatchProxy.Create<IEventStore, HeldStore>();
        var store = (HeldStore)(object)events;
        store.Inner = _events;
        return (new FindingScanner(events), store);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(20);
        }
        Assert.True(condition(), "waited 10 s");
    }

    /// <summary>The real store, except that the one exceptions read each scan starts with waits for Open.</summary>
    public class HeldStore : DispatchProxy
    {
        private int _started;
        private int _running;
        private int _mostAtOnce;

        public IEventStore Inner { get; set; } = null!;
        public TaskCompletionSource Open { get; set; } = new();
        public int Started => Volatile.Read(ref _started);
        public int MostAtOnce => Volatile.Read(ref _mostAtOnce);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IEventStore.GetTopExceptionsAsync)
                ? HoldAsync((Func<Task<IReadOnlyList<TopException>>>)(
                    () => (Task<IReadOnlyList<TopException>>)targetMethod.Invoke(Inner, args)!), (CancellationToken)args![^1]!)
                : targetMethod.Invoke(Inner, args);

        private async Task<IReadOnlyList<TopException>> HoldAsync(
            Func<Task<IReadOnlyList<TopException>>> read, CancellationToken cancellationToken)
        {
            lock (this)
            {
                _started++;
                _mostAtOnce = Math.Max(_mostAtOnce, ++_running);
            }
            try
            {
                await Open.Task.WaitAsync(cancellationToken);
                return await read();
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }
    }

    /// <summary>The real store, except that the first read of each detector waits for the other three.</summary>
    public class MeetingStore : DispatchProxy
    {
        private IEventStore _inner = null!;
        private Barrier _firstReads = null!;
        private int _reads;

        public void Setup(IEventStore inner, Barrier firstReads) => (_inner, _firstReads) = (inner, firstReads);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (Interlocked.Increment(ref _reads) <= _firstReads.ParticipantCount
                && !_firstReads.SignalAndWait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("the other detectors did not start");
            }
            return targetMethod!.Invoke(_inner, args);
        }
    }

    [Fact]
    public async Task AnEmptyServer_FindsNothing()
    {
        Assert.Empty(await ScanAsync());
    }

    [Fact]
    public async Task SilenceOutranksEverythingElse()
    {
        const string template = "DB query {Query} took {Elapsed} ms";
        await WriteAsync([.. Spread(BaselineStart, From, 40, properties: Elapsed(2000), template: template)]);
        await WriteAsync([.. Spread(From, To, 40, properties: Elapsed(9000), template: template)]);
        await WriteAsync([.. Spread(BaselineStart, From, 40, properties: Service("billing"))]);
        await WriteAsync([.. Spread(BaselineStart, To, 40, properties: Service("api"))]);

        var findings = await ScanAsync();

        Assert.Equal(FindingKinds.WentQuiet, findings[0].Kind);
        Assert.Contains(findings, f => f.Kind == FindingKinds.SlowerThanUsual);
    }
}
