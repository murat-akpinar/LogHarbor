using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR;
using LogHarbor.Api.Auth;
using LogHarbor.Core.Storage;

namespace LogHarbor.Api.LiveTail;

/// <summary>
/// Pushes newly stored events to the live-tail subscribers, behind ingestion rather than inside it:
/// a subscriber picks its own filter, and one that takes seconds per batch used to hold up every
/// sender for that long.
/// </summary>
/// <remarks>
/// ponytail: one worker for all subscribers, so a costly filter still delays the other tails, and a
/// tail that falls too far behind skips batches. Give each connection its own queue if that is felt.
/// </remarks>
public sealed class TailBroadcaster : BackgroundService
{
    /// <summary>Batches, held as ids only. Past it the oldest go: a tail is about now.</summary>
    private const int MaxWaitingBatches = 1000;

    private readonly Channel<IReadOnlyList<long>> _waiting;
    private int _skipped;

    private readonly IHubContext<TailHub> _hub;
    private readonly IEventStore _eventStore;
    private readonly TailSubscriptions _subscriptions;
    private readonly AuthService _authService;
    private readonly ILogger<TailBroadcaster> _logger;

    public TailBroadcaster(
        IHubContext<TailHub> hub,
        IEventStore eventStore,
        TailSubscriptions subscriptions,
        AuthService authService,
        ILogger<TailBroadcaster> logger)
    {
        _hub = hub;
        _eventStore = eventStore;
        _subscriptions = subscriptions;
        _authService = authService;
        _logger = logger;
        _waiting = Channel.CreateBounded<IReadOnlyList<long>>(
            new BoundedChannelOptions(MaxWaitingBatches) { FullMode = BoundedChannelFullMode.DropOldest },
            _ => Interlocked.Increment(ref _skipped));
    }

    /// <summary>Hands over the just-inserted events. Never waits and never throws: they are already
    /// committed, so nothing about the live tail may slow down or fail ingestion.</summary>
    public void Enqueue(IReadOnlyList<long> ids)
    {
        if (ids.Count > 0 && !_subscriptions.IsEmpty)
        {
            _waiting.Writer.TryWrite(ids);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var ids in _waiting.Reader.ReadAllAsync(stoppingToken))
        {
            await BroadcastAsync(ids);
            var skipped = Interlocked.Exchange(ref _skipped, 0);
            if (skipped > 0)
            {
                _logger.LogWarning("Live tail fell behind and skipped {Count} batch(es); they are stored.", skipped);
            }
        }
    }

    /// <summary>Pushes the events to every subscriber whose filter matches them.</summary>
    /// <remarks>
    /// The session is asked about before every send, because the gate only sees the request that
    /// opened the connection and one connection stays open for days.
    /// </remarks>
    private async Task BroadcastAsync(IReadOnlyList<long> ids)
    {
        // one subscriber per iteration, each isolated: a connection that died between the
        // snapshot and the send used to abort the loop and drop the batch for everyone after it
        foreach (var (connection, filter) in _subscriptions.Snapshot())
        {
            var connectionId = connection.ConnectionId;
            try
            {
                if (!await _authService.MayStayConnectedAsync(connection.User, CancellationToken.None))
                {
                    _subscriptions.Remove(connectionId);
                    connection.Abort();
                    continue;
                }
                var matched = await _eventStore.MatchAsync(filter, ids, CancellationToken.None);
                if (matched.Count > 0)
                {
                    await _hub.Clients.Client(connectionId)
                        .SendAsync("EventsArrived", matched, CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Live tail broadcast to {ConnectionId} failed for {EventCount} events.",
                    connectionId, ids.Count);
            }
        }
    }
}
