using System.IO;
using Microsoft.Extensions.Logging;

namespace IncubatorShaker;

/// <summary>
/// 가벼운 파일 로그 (%LOCALAPPDATA%\IncubatorShaker\logs\yyyyMMdd.log). Information 이상만 남긴다.
/// 마지막 메시지는 화면 하단 한 줄 표시에 쓴다.
/// </summary>
public static class FileLog
{
    private static readonly object Gate = new();
    private static readonly string Dir = Path.Combine(PanelSettings.Folder, "logs");

    public static event Action<LogLevel, string>? Written;

    public static void Write(LogLevel level, string message)
    {
        if (level < LogLevel.Information) return;
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                File.AppendAllText(Path.Combine(Dir, $"{DateTime.Now:yyyyMMdd}.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // 로그 실패는 무시
        }
        Written?.Invoke(level, message);
    }
}

/// <summary>Core 의 ILogger 출력을 <see cref="FileLog"/> 로 보낸다.</summary>
public sealed class FileLogger<T> : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        var msg = formatter(state, exception);
        if (exception is not null) msg += $" ({exception.GetType().Name}: {exception.Message})";
        FileLog.Write(logLevel, msg);
    }
}
