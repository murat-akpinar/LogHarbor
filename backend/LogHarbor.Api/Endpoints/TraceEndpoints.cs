using LogHarbor.Core.Storage;

namespace LogHarbor.Api.Endpoints;

/// <summary>Trace-scoped span and log reads for the waterfall (docs/api.md TRACES). Session-gated,
/// read-only; unknown ids return an empty list rather than 404.</summary>
public static class TraceEndpoints
{
    public static void MapTraces(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/traces/{traceId}", async (
            string traceId, ISpanStore spanStore, CancellationToken cancellationToken) =>
        {
            var spans = await spanStore.GetTraceAsync(traceId, cancellationToken);
            return Results.Ok(new { spans });
        });

        app.MapGet("/api/traces/{traceId}/events", async (
            string traceId, IEventStore eventStore, CancellationToken cancellationToken) =>
            Results.Ok(await eventStore.GetTraceEventsAsync(traceId, cancellationToken)));
    }
}
