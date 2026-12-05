namespace OpenScanner.AIServer.Services;

public sealed record LogEntry(long Id, DateTimeOffset Time, string Level, string Category, string Message);

/// <summary>
/// Keeps the most recent log entries in memory for the admin UI's log view, so showing
/// logs needs no access to the systemd journal. Child-process output the pool logs
/// (whisper-server/parakeet-server failures) is included.
/// </summary>
public sealed class LogBuffer
{
    public const int Capacity = 2000;
    private readonly LinkedList<LogEntry> _entries = new();
    private readonly object _lock = new();
    private long _nextId = 1;

    public void Add(LogLevel level, string category, string message)
    {
        lock (_lock)
        {
            _entries.AddLast(new LogEntry(_nextId++, DateTimeOffset.Now, level.ToString(), category, message));
            if (_entries.Count > Capacity) _entries.RemoveFirst();
        }
    }

    /// <summary>Entries newer than <paramref name="afterId"/> at or above <paramref name="minLevel"/>, oldest first.</summary>
    public IReadOnlyList<LogEntry> Get(long afterId, LogLevel minLevel, int limit)
    {
        lock (_lock)
        {
            return _entries
                .Where(e => e.Id > afterId && Enum.Parse<LogLevel>(e.Level) >= minLevel)
                .TakeLast(limit)
                .ToList();
        }
    }
}

public sealed class LogBufferProvider(LogBuffer buffer) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new BufferLogger(buffer, categoryName);
    public void Dispose() { }

    private sealed class BufferLogger(LogBuffer buffer, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var message = formatter(state, exception);
            if (exception is not null) message += Environment.NewLine + exception;
            // Shorten "OpenScanner.AIServer.Services.WhisperServerPool" to "WhisperServerPool".
            var shortCategory = category[(category.LastIndexOf('.') + 1)..];
            buffer.Add(logLevel, shortCategory, message);
        }
    }
}
