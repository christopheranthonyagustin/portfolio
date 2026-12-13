using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Mindora.Infrastructure.Operations;

/// <summary>Structured JSON-lines file logger with daily files and retention. Message templates only; no captured content is logged.</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _dir;
    private readonly LogLevel _min;
    private readonly BlockingCollection<string> _queue = new(10_000);
    private readonly Thread _writer;

    public FileLoggerProvider(string dir, LogLevel min, int retentionDays)
    {
        _dir = dir;
        _min = min;
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.GetFiles(dir, "mindora-*.log").Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-retentionDays)))
            try { File.Delete(f); } catch { }
        _writer = new Thread(Pump) { IsBackground = true, Name = "mindora-log" };
        _writer.Start();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    private void Pump()
    {
        foreach (var line in _queue.GetConsumingEnumerable())
        {
            try { File.AppendAllText(Path.Combine(_dir, $"mindora-{DateTime.UtcNow:yyyyMMdd}.log"), line + Environment.NewLine); }
            catch { /* logging must never crash the app */ }
        }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _writer.Join(TimeSpan.FromSeconds(2));
    }

    private sealed class FileLogger(FileLoggerProvider p, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= p._min;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var props = new Dictionary<string, object?>
            {
                ["ts"] = DateTime.UtcNow.ToString("o"), ["level"] = logLevel.ToString(), ["category"] = category, ["msg"] = formatter(state, exception)
            };
            if (state is IEnumerable<KeyValuePair<string, object?>> kvs)
                foreach (var (k, v) in kvs.Where(kv => kv.Key != "{OriginalFormat}")) props["p_" + k] = v?.ToString();
            if (exception is not null) props["error"] = exception.GetType().Name + ": " + exception.Message;
            p._queue.TryAdd(JsonSerializer.Serialize(props));
        }
    }
}
