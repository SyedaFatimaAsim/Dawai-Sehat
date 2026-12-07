using Microsoft.Extensions.Logging;

namespace DawaiSehat.Reminder.Tests.Messaging;

// Keeps every formatted log line so tests can check that private data is not logged.
public sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> Lines { get; } = [];

    // Several scheduler runs can log at the same moment, so writes and reads of Lines take this lock.
    private readonly object _lock = new();

    public int Count
    {
        get { lock (_lock) return Lines.Count; }
    }

    public string TextSince(int count)
    {
        lock (_lock) return string.Join("\n", Lines.Skip(count));
    }

    public string AllText
    {
        get { lock (_lock) return string.Join("\n", Lines); }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var line = formatter(state, exception);
        lock (_lock) Lines.Add(line);
    }
}
