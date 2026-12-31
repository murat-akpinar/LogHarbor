using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using LogHarbor.Core.Query;

namespace LogHarbor.Api.LiveTail;

/// <summary>A connection and its compiled filter (null means "everything"). The connection is kept,
/// not only its id: whoever sends to it has to ask whether its session still stands, and end it.</summary>
public sealed record TailSubscription(HubCallerContext Connection, QuerySql? Filter);

public sealed class TailSubscriptions
{
    private readonly ConcurrentDictionary<string, TailSubscription> _byConnection = new();

    public bool IsEmpty => _byConnection.IsEmpty;

    public void Set(HubCallerContext connection, QuerySql? filter) =>
        _byConnection[connection.ConnectionId] = new TailSubscription(connection, filter);

    public void Remove(string connectionId) => _byConnection.TryRemove(connectionId, out _);

    public IReadOnlyCollection<TailSubscription> Snapshot() => _byConnection.Values.ToArray();
}
