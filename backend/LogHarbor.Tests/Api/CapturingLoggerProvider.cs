using Microsoft.Extensions.Logging;

namespace LogHarbor.Tests.Api;

/// <summary>Keeps every formatted log line, so a test can check what the server wrote about a request.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public List<string> Messages { get; } = [];

    /// <summary>The same messages with their level; written under the lock on <see cref="Messages"/>.</summary>
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public ILogger CreateLogger(string categoryName) => new Capturing(Messages, Entries);

    public void Dispose() { }

    private sealed class Capturing(
        List<string> messages, List<(LogLevel Level, string Message)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (messages)
            {
                messages.Add(formatter(state, exception));
                entries.Add((logLevel, messages[^1]));
            }
        }
    }
}
