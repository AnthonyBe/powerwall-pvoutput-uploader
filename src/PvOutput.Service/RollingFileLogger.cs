using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace PvOutput.Service;

/// <summary>Daily log files (pvoutput-yyyy-MM-dd.log), keeping the last N days. Replaces log4j's pvoutput.log.N.</summary>
public sealed class RollingFileLoggerProvider(string directory, int keepDays) : ILoggerProvider
{
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, Logger> _loggers = new();
    private DateOnly _cleaned;

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new Logger(this, c));

    private void Write(LogLevel level, string category, string message, Exception? ex)
    {
        var now = DateTime.Now;
        var line = new StringBuilder()
            .Append(now.ToString("yyyy-MM-dd HH:mm:ss,fff", CultureInfo.InvariantCulture)).Append(' ')
            .Append(level switch { LogLevel.Information => " INFO", LogLevel.Warning => " WARN", LogLevel.Error => "ERROR", LogLevel.Critical => "FATAL", LogLevel.Debug => "DEBUG", _ => "TRACE" })
            .Append(" [").Append(category[(category.LastIndexOf('.') + 1)..]).Append("] ")
            .Append(message);
        if (ex is not null) line.AppendLine().Append(ex);

        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, "pvoutput-" + now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log"), line.AppendLine().ToString());
                var today = DateOnly.FromDateTime(now);
                if (_cleaned != today) { _cleaned = today; Cleanup(today); }
            }
            catch (IOException) { /* never let logging take the service down */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void Cleanup(DateOnly today)
    {
        foreach (var f in Directory.EnumerateFiles(directory, "pvoutput-*.log"))
            if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(f)["pvoutput-".Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                && d < today.AddDays(-keepDays))
                File.Delete(f);
    }

    public void Dispose() { }

    private sealed class Logger(RollingFileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        // Level filtering is left to the logging framework, so the "Logging:LogLevel" settings in
        // pvoutput.json apply to this file sink exactly as they do to the console (default: Information).
        public bool IsEnabled(LogLevel level) => level != LogLevel.None;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level)) owner.Write(level, category, formatter(state, ex), ex);
        }
    }
}
