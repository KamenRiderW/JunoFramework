using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using JunoFramework.Server.Logic;

namespace JunoFramework.Server.Hosting;

/// <summary>
/// 日志写文件（每天一个 server-yyyyMMdd.log，在 GameServer:LogFolder 下，不进 git），和控制台的一样多。每行开关一次文件、在写日志的线程上同步写
/// （开发够用；正式部署时换成带缓冲、后台写的）。找卡顿：写一行（含等别的线程写完）用了 slowWarnMs 毫秒以上时，
/// 只在文件里接着补一行 [Log] 警告（哪个线程、用了多久、其中等了多久）；≤ 0 时不查。
/// </summary>
public sealed class FileLoggerProvider(string folder, int slowWarnMs = 0) : ILoggerProvider
{
    readonly object _lock = new();
    readonly ConcurrentDictionary<string, FileLogger> _loggers = new();

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, name => new FileLogger(this, name));

    public void Dispose()
    {
    }

    void Write(string category, LogLevel level, string message, Exception? exception)
    {
        var now = DateTime.Now;
        var line = new StringBuilder();
        line.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(' ').Append(Short(level)).Append(' ');
        line.Append(category[(category.LastIndexOf('.') + 1)..]).Append(": ").Append(message);
        if (exception != null) line.Append('\n').Append(exception);
        line.Append('\n');
        string path = Path.Combine(folder, $"server-{now:yyyyMMdd}.log");
        long requested = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            long locked = Stopwatch.GetTimestamp();
            try
            {
                Directory.CreateDirectory(folder);
                File.AppendAllText(path, line.ToString());
                if (slowWarnMs > 0) CheckSlow(path, requested, locked);
            }
            catch (Exception)
            {
                // 写不了日志（磁盘满、没有权限、文件被占用……）不影响服务器
            }
        }
    }

    void CheckSlow(string path, long requested, long locked)
    {
        double total = Stopwatch.GetElapsedTime(requested).TotalMilliseconds;
        if (total < slowWarnMs) return;
        double waited = Stopwatch.GetElapsedTime(requested, locked).TotalMilliseconds;
        string thread = Thread.CurrentThread.Name ?? Environment.CurrentManagedThreadId.ToString();
        File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} WARN  FileLogger: [Log] writing the line above took {Math.Round(total)} ms " +
                                 $"({Math.Round(waited)} ms of it waiting for another thread's line) on thread {thread}\n");
    }

    static string Short(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO ",
        LogLevel.Warning => "WARN ",
        LogLevel.Error => "ERROR",
        _ => "FATAL",
    };

    sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) provider.Write(category, logLevel, formatter(state, exception), exception);
        }
    }
}

/// <summary>业务核心的日志接到 ILogger。</summary>
public sealed class LogicLog(ILogger<LogicLog> logger) : ILogicLog
{
    public void Info(string message) => logger.LogInformation("{Message}", message);

    public void Warn(string message) => logger.LogWarning("{Message}", message);

    public void Error(string message) => logger.LogError("{Message}", message);
}

public sealed class SystemClock : IClock
{
    public long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
