using Microsoft.Extensions.Logging;

namespace PerformanceTracker.Infrastructure.Logging;

/// <summary>Copies informational and higher app messages to the local agent log.</summary>
public sealed class AgentLoggerProvider(AgentLogWriter writer) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new AgentLogger(writer, categoryName);

    public void Dispose()
    {
        // The hosted service drains the shared writer after monitoring stops.
    }

    private sealed class AgentLogger(AgentLogWriter writer, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => writer.Enabled && logLevel is >= LogLevel.Information and <= LogLevel.Critical;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                writer.Write(new AppLogRecord(category, logLevel.ToString(), eventId.Id, formatter(state, exception),
                    exception is null ? null : new LoggedExceptionDetails(exception.GetType().FullName ?? exception.GetType().Name,
                        exception.Message, exception.StackTrace)));
            }
        }
    }
}
