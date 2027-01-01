using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;

namespace LogHarbor.Core.Analysis;

public sealed record TrafficTotals(long Total, long Failed, double? P95Ms);

public sealed record TrafficBucket(string Start, long Total, long Failed, double? P95Ms);

/// <summary>External: seen only from the caller's side. Column: steps from the entry. Recovered: some
/// of the calls failed, but not lately, and they have worked since.</summary>
public sealed record TrafficStop(
    string Name, bool External, int Column, long Calls, long Failed, bool Recovered = false);

public sealed record TrafficLink(string From, string To, long Calls, long Failed, bool Recovered = false);

/// <summary>Failed when any call of the request over this link did, as on the map.</summary>
public sealed record TrafficHop(string From, string To, bool Failed);

public sealed record TrafficRequest(
    string TraceId, string Start, string Name, string Service, double DurationMs, bool Failed,
    IReadOnlyList<TrafficHop> Hops);

/// <summary>From is where the figures really begin: later than asked for when Truncated. An empty
/// name in Projects stands for the services that name none.</summary>
public sealed record TrafficSummary(
    string From,
    string To,
    bool Truncated,
    IReadOnlyList<string> Projects,
    IReadOnlyList<string> Applications,
    TrafficTotals Requests,
    IReadOnlyList<TrafficBucket> Buckets,
    IReadOnlyList<TrafficStop> Stops,
    IReadOnlyList<TrafficLink> Links,
    bool MapTooLarge,
    IReadOnlyList<TrafficRequest> Recent);

/// <summary>
/// Merges the traces of a window into one picture (docs/api.md, /api/stats/traffic).
/// What counts as a stop follows the map of a single trace, frontend/src/lib/serviceMap.ts.
/// </summary>
public static class TrafficSummarizer
{
    /// <summary>What the trace map calls a span whose sender named no service.</summary>
    private const string NoService = "—";

    // the same limits as the trace map: past them the picture cannot be read
    private const int MaxStops = 40;
    private const int MaxLinks = 120;

    // names come from whoever holds an ingestion key, so every list that grows with them is capped
    private const int MaxProjects = 100;
    private const int MaxApplications = 100;
    private const int MaxRecent = 20;
    private const int MaxHops = 20;

    /// <summary>How long calls have to go without a failure before they count as recovered: one
    /// success between two failures is not the end of an outage. As long as the service board waits.</summary>
    private static readonly TimeSpan RecoveredAfter = TimeSpan.FromMinutes(5);

    /// <summary>One arrival at a stop. From is null where the request entered.</summary>
    private sealed record Call(string? From, string To, bool External, int Column, string Start, bool Failed);

    /// <summary>Project is empty when the service names none.</summary>
    private sealed record Application(string Project, string Service);

    private sealed record Request(
        TrafficSpan Entry, DateTimeOffset Start, List<Call> Calls, HashSet<Application> Applications)
    {
        public bool Touched(string project) => Applications.Any(application => application.Project == project);

        public bool PassedThrough(string stop) => Calls.Any(call => call.To == stop);
    }

    /// <summary>A null project or stop means all of them, an empty project the services without one.</summary>
    public static TrafficSummary Summarize(TrafficSpans read, DateTimeOffset to, string? project, string? stop, int buckets)
    {
        var requests = read.Spans.GroupBy(span => span.TraceId)
            .Select(ReadRequest)
            .OfType<Request>()
            .Where(request => request.Start >= read.From && request.Start < to)
            .ToList();
        var inProject = project is null ? requests : requests.Where(request => request.Touched(project)).ToList();
        var shown = stop is null ? inProject : inProject.Where(request => request.PassedThrough(stop)).ToList();
        // judged against the end of the window, like the service board, so an old window reads as
        // things stood then; in one shorter than the wait no failure is old
        var lately = to - read.From > RecoveredAfter ? to - RecoveredAfter : read.From;
        var map = BuildMap(shown, ClefParser.FormatTimestamp(lately));

        return new TrafficSummary(
            ClefParser.FormatTimestamp(read.From),
            ClefParser.FormatTimestamp(to),
            read.Truncated,
            Busiest(requests, MaxProjects, request => request.Applications.Select(application => application.Project))
                // a project can be in the window and not among the spans read
                .Union(read.Projects)
                .Take(MaxProjects)
                .Order(StringComparer.Ordinal)
                .ToList(),
            Busiest(inProject, MaxApplications, request => request.Applications
                .Where(application => application.Service != NoService
                    && (project is null || application.Project == project))
                .Select(application => application.Service)),
            Total(shown),
            FillBuckets(shown, read.From, to, buckets),
            map?.Stops ?? [],
            map?.Links ?? [],
            MapTooLarge: map is null,
            shown.OrderByDescending(request => request.Start).Take(MaxRecent).Select(Describe).ToList());
    }

    /// <summary>Null when no span is an entry, which takes spans that are each other's parent.</summary>
    private static Request? ReadRequest(IEnumerable<TrafficSpan> trace)
    {
        var spans = trace.ToDictionary(span => span.SpanId);
        var children = spans.Values
            .Where(span => span.ParentSpanId is not null)
            .ToLookup(span => span.ParentSpanId!);
        // a parent that is not here belongs to a caller that sends no spans
        var entries = spans.Values
            .Where(span => span.ParentSpanId is null || !spans.ContainsKey(span.ParentSpanId))
            .OrderBy(span => span.StartTimestamp, StringComparer.Ordinal)
            .ToList();
        if (entries.Count == 0 || !TimestampParsing.TryParseUtc(entries[0].StartTimestamp, out var start))
        {
            return null;
        }

        var request = new Request(entries[0], start, [], []);
        // a stack of our own: how deep a trace nests is up to its sender
        var pending = new Stack<(TrafficSpan Span, string? Caller, IReadOnlyList<string> Path)>(
            entries.Select(entry => (entry, (string?)null, (IReadOnlyList<string>)[])));
        while (pending.TryPop(out var next))
        {
            var (span, caller, callerPath) = next;
            var service = ServiceOf(span);
            var path = Extend(callerPath, service);
            request.Applications.Add(new Application(ProjectOf(span), service));
            if (caller != service)
            {
                request.Calls.Add(Arrive(caller, service, path, span, external: false));
            }

            var answered = false;
            foreach (var child in children[span.SpanId])
            {
                answered |= ServiceOf(child) != service;
                pending.Push((child, service, path));
            }
            var peer = span.Peer is null ? "" : DisplayName.Clean(span.Peer);
            if (!answered && peer.Length > 0 && peer != service)
            {
                request.Calls.Add(Arrive(service, peer, Extend(path, peer), span, external: true));
            }
        }
        return request;
    }

    private static Call Arrive(
        string? from, string to, IReadOnlyList<string> path, TrafficSpan span, bool external) =>
        new(from, to, external, path.TakeWhile(name => name != to).Count(), span.StartTimestamp, span.Failed);

    /// <summary>A call back into an earlier stop does not move it further along. Past MaxStops
    /// there is no map to place anything on, so the path stops growing.</summary>
    private static IReadOnlyList<string> Extend(IReadOnlyList<string> path, string stop) =>
        path.Count > MaxStops || path.Contains(stop) ? path : [.. path, stop];

    private static string ServiceOf(TrafficSpan span)
    {
        var name = span.Service is null ? "" : DisplayName.Clean(span.Service);
        return name.Length > 0 ? name : NoService;
    }

    private static string ProjectOf(TrafficSpan span) =>
        span.Project is null ? "" : DisplayName.Clean(span.Project);

    /// <summary>The names most requests have, in the order a list shows them.</summary>
    private static List<string> Busiest(
        List<Request> requests, int limit, Func<Request, IEnumerable<string>> namesOf) =>
        requests.SelectMany(request => namesOf(request).Distinct())
            .CountBy(name => name)
            .OrderByDescending(entry => entry.Value)
            .Take(limit)
            .Select(entry => entry.Key)
            .Order(StringComparer.Ordinal)
            .ToList();

    private static (List<TrafficStop> Stops, List<TrafficLink> Links)? BuildMap(List<Request> requests, string lately)
    {
        var stops = new Dictionary<string, TrafficStop>();
        var links = new Dictionary<(string From, string To), TrafficLink>();
        var calls = requests.SelectMany(request => request.Calls).ToList();
        foreach (var call in calls)
        {
            var failed = call.Failed ? 1 : 0;
            var stop = stops.GetValueOrDefault(call.To) ?? new TrafficStop(call.To, true, 0, 0, 0);
            stops[call.To] = stop with
            {
                External = stop.External && call.External,
                Column = Math.Max(stop.Column, call.Column),
                Calls = stop.Calls + 1,
                Failed = stop.Failed + failed,
            };
            if (call.From is not null)
            {
                var link = links.GetValueOrDefault((call.From, call.To)) ?? new TrafficLink(call.From, call.To, 0, 0);
                links[(call.From, call.To)] = link with { Calls = link.Calls + 1, Failed = link.Failed + failed };
            }
            if (stops.Count > MaxStops || links.Count > MaxLinks)
            {
                return null;
            }
        }

        var arrivals = calls.ToLookup(call => call.To);
        var crossings = calls.ToLookup(call => (call.From, call.To));
        return (
            stops.Values.Select(stop => stop with { Recovered = HasRecovered(arrivals[stop.Name], lately) }).ToList(),
            links.Values.Select(link => link with { Recovered = HasRecovered(crossings[(link.From, link.To)], lately) })
                .ToList());
    }

    private static bool HasRecovered(IEnumerable<Call> calls, string lately)
    {
        var lastFailure = calls.Where(call => call.Failed).Select(call => call.Start).Max(StringComparer.Ordinal);
        return lastFailure is not null
            && string.CompareOrdinal(lastFailure, lately) < 0
            && calls.Any(call => !call.Failed && string.CompareOrdinal(call.Start, lastFailure) > 0);
    }

    private static TrafficTotals Total(List<Request> requests) =>
        new(requests.Count, requests.Count(request => request.Entry.Failed), P95(requests));

    private static List<TrafficBucket> FillBuckets(
        List<Request> requests, DateTimeOffset from, DateTimeOffset to, int buckets)
    {
        // a window shortened by the span limit can be a single tick wide
        var width = Math.Max(1, (to - from).Ticks / buckets);
        var filled = requests.ToLookup(request =>
            (int)Math.Min((request.Start - from).Ticks / width, buckets - 1));
        return Enumerable.Range(0, buckets).Select(index =>
        {
            var total = Total(filled[index].ToList());
            var start = from.AddTicks(Math.Min(width * index, (to - from).Ticks));
            return new TrafficBucket(
                ClefParser.FormatTimestamp(start), total.Total, total.Failed, total.P95Ms);
        }).ToList();
    }

    /// <summary>Ranked like every other p95 here: the smallest value 95% of them do not pass.</summary>
    private static double? P95(List<Request> requests)
    {
        if (requests.Count == 0)
        {
            return null;
        }
        var ranked = requests.Select(request => request.Entry.DurationMs).Order().ToList();
        return ranked[(int)Math.Ceiling(0.95 * ranked.Count) - 1];
    }

    private static TrafficRequest Describe(Request request) => new(
        request.Entry.TraceId,
        request.Entry.StartTimestamp,
        DisplayName.Clean(request.Entry.Name),
        ServiceOf(request.Entry),
        request.Entry.DurationMs,
        request.Entry.Failed,
        request.Calls
            .Where(call => call.From is not null)
            .OrderBy(call => call.Start, StringComparer.Ordinal)
            .GroupBy(call => (From: call.From!, call.To))
            .Select(link => new TrafficHop(link.Key.From, link.Key.To, link.Any(call => call.Failed)))
            .Take(MaxHops)
            .ToList());
}
