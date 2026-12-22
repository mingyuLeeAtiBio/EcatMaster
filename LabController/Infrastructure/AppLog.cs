using System.Collections.Concurrent;
using System.IO;
using BioCore.Services;
using BioCore.Services.Logging;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace LabController.Infrastructure;

/// <summary>
/// 모든 장비가 함께 쓰는 로그. 줄은 부른 스레드에서 <see cref="Added"/> 로 알리고, 파일 쓰기는 전용 스레드가 한다
/// (통신 · EtherCAT 감시 스레드가 디스크를 기다리지 않게).
/// </summary>
public sealed class AppLog : ILoggerService, IDisposable
{
    private readonly string _directory;
    private readonly BlockingCollection<LogEntry> _queue = new();
    private readonly Thread _writer;

    public event Action<LogEntry>? Added;

    /// <summary>통신 줄(디버그)도 남긴다. SP13 상태 읽기만으로 초당 수십 줄이라 필요할 때만 켠다.</summary>
    public volatile bool IncludeDebug;

    public AppLog(string directory)
    {
        _directory = directory;
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "app-log" };
        _writer.Start();
    }

    public string Directory => _directory;

    public void LogInfo(string message, string publisher = "") => Write(LogLevel.Info, publisher, message);
    public void LogWarning(string message, string publisher = "") => Write(LogLevel.Warning, publisher, message);
    public void LogError(string message, string publisher = "") => Write(LogLevel.Error, publisher, message);
    public void LogDebug(string message, string publisher = "") => Write(LogLevel.Debug, publisher, message);

    /// <summary>EcatMaster.Core 의 ILogger 출력용.</summary>
    public void WriteMotor(MsLogLevel level, string message) => Write(level switch
    {
        MsLogLevel.Trace or MsLogLevel.Debug => LogLevel.Debug,
        MsLogLevel.Information => LogLevel.Info,
        MsLogLevel.Warning => LogLevel.Warning,
        _ => LogLevel.Error,
    }, "모터", message);

    private void Write(LogLevel level, string source, string message)
    {
        if (level == LogLevel.Debug && !IncludeDebug) return;
        var entry = new LogEntry { Time = DateTime.Now, Level = level, Source = source, Message = message };
        try { _queue.Add(entry); }
        catch (InvalidOperationException) { return; } // 종료 중
        Added?.Invoke(entry);
    }

    private void WriteLoop()
    {
        foreach (LogEntry entry in _queue.GetConsumingEnumerable())
        {
            try
            {
                System.IO.Directory.CreateDirectory(_directory);
                File.AppendAllText(Path.Combine(_directory, $"lab-{entry.Time:yyyyMMdd}.log"),
                    $"[{entry.Time:yyyy-MM-dd HH:mm:ss.fff}] [{entry.LevelText}] [{entry.SourceText}] {entry.Message}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 디스크 문제로 제어가 멈추면 안 된다. 화면 로그에는 이미 남았다.
            }
        }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _writer.Join(TimeSpan.FromSeconds(2));
    }
}
