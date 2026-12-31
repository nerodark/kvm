using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kvm.Infrastructure;

/// <summary>
/// Process-wide logger factory, mirroring Crystal's <c>Log.for("...")</c> named sources.
/// </summary>
public static class KvmLog
{
    private static ILoggerFactory _factory = NullLoggerFactory.Instance;

    public static ILoggerFactory Factory
    {
        get => _factory;
        set => _factory = value ?? NullLoggerFactory.Instance;
    }

    public static ILogger For(string category) => new DeferredLogger(category);

    /// <summary>Maps the LOG_LEVEL environment variable values used by the Crystal version.</summary>
    public static LogLevel ParseLevel(string? value) => (value ?? "info").Trim().ToLowerInvariant() switch
    {
        "debug" => LogLevel.Debug,
        "info" => LogLevel.Information,
        "warn" => LogLevel.Warning,
        "error" => LogLevel.Error,
        "fatal" => LogLevel.Critical,
        _ => LogLevel.Information,
    };

    public static ILoggerFactory CreateConsoleFactory(LogLevel level) => LoggerFactory.Create(builder => Configure(builder, level));

    public static void Configure(ILoggingBuilder builder, LogLevel level)
    {
        builder.ClearProviders();
        builder.SetMinimumLevel(level);
        builder.AddFilter("Microsoft", LogLevel.Warning);
        builder.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
        builder.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.ffffffZ ";
            options.UseUtcTimestamp = true;
        });
    }

    /// <summary>Resolves the real logger lazily so static loggers pick up the factory configured at startup.</summary>
    private sealed class DeferredLogger(string category) : ILogger
    {
        private ILoggerFactory? _source;
        private ILogger _inner = NullLogger.Instance;

        private ILogger Inner
        {
            get
            {
                var factory = _factory;
                if (!ReferenceEquals(factory, _source))
                {
                    _inner = factory.CreateLogger(category);
                    _source = factory;
                }

                return _inner;
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => Inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => Inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
