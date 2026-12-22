using System.Globalization;
using System.Text.RegularExpressions;

using BioCore.Services;

namespace BioCore.Services.Logging
{
    /// <summary>
    /// 로그 한 줄을 쪼갠 것.
    ///
    /// FileLoggerService 가 이렇게 쓴다:
    /// <code>[2026-09-17 10:06:01.482] [ERROR] [CameraMgr] 메시지</code>
    /// <b>소스는 없을 수도 있다</b> — publisher 가 빈 문자열이면 그 대괄호가 통째로 빠진다.
    /// 공용 컴포넌트(BaslerCamera 등)가 스스로 내는 로그가 그렇다.
    /// </summary>
    public sealed class LogEntry
    {
        /// <summary>파일에 적힌 시각. 못 읽었으면 null 이고 화면에는 원문만 뜬다.</summary>
        public DateTime? Time { get; init; }

        public LogLevel Level { get; init; } = LogLevel.Info;

        /// <summary>로그를 낸 곳. 빈 문자열이면 공용 컴포넌트에서 온 것이다.</summary>
        public string Source { get; init; } = string.Empty;

        public string Message { get; init; } = string.Empty;

        /// <summary>
        /// 앞 줄과의 시간차. 첫 줄이거나 시각을 못 읽으면 null 이다.
        ///
        /// <b>파일 순서 기준으로 한 번만 계산한다</b> — 필터된 목록에서 다시 세면
        /// "앞 줄"이 필터에 따라 달라져 같은 행이 화면마다 다른 값을 갖는다.
        /// </summary>
        public TimeSpan? Gap { get; init; }

        /// <summary>파싱에 실패해 원문을 그대로 담은 줄인지. 버리지 않는다는 뜻이다.</summary>
        public bool IsRaw { get; init; }

        // ── 화면 표시용 ──

        public string TimeText => Time?.ToString("HH:mm:ss.fff") ?? "—";

        /// <summary>파일에는 WARNING 이라 적히지만 표 폭을 생각해 WARN 으로 줄여 보여준다.</summary>
        public string LevelText => Level switch
        {
            LogLevel.Warning => "WARN",
            LogLevel.Error => "ERROR",
            LogLevel.Debug => "DEBUG",
            _ => "INFO",
        };

        /// <summary>소스가 없으면 공용에서 온 줄이다 — 비워 두지 않고 그렇게 말한다.</summary>
        public string SourceText => string.IsNullOrWhiteSpace(Source) ? "—" : Source;

        /// <summary>앞 줄과의 간격. 1초 미만은 ms, 그 이상은 s 로 읽기 쉽게 쓴다.</summary>
        public string GapText => Gap is not { } g ? "—"
            : g.TotalMilliseconds < 1000 ? $"{g.TotalMilliseconds:F0} ms"
            : $"{g.TotalSeconds:F1} s";

        /// <summary>
        /// 한 줄을 쪼갠다. 형식이 안 맞으면 <b>버리지 않고</b> 원문을 메시지에 담는다 —
        /// 로그 형식이 바뀌었을 때 줄이 조용히 사라지면 무엇이 일어났는지 알 수 없다.
        /// </summary>
        public static LogEntry Parse(string line, DateTime? previousTime)
        {
            var m = LineFormat.Match(line ?? string.Empty);
            if (!m.Success)
                return new LogEntry { Message = line ?? string.Empty, IsRaw = true };

            DateTime? time = DateTime.TryParseExact(
                m.Groups["t"].Value, "yyyy-MM-dd HH:mm:ss.fff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed
                : null;

            return new LogEntry
            {
                Time = time,
                Level = ToLevel(m.Groups["lv"].Value),
                Source = m.Groups["src"].Success ? m.Groups["src"].Value : string.Empty,
                Message = m.Groups["msg"].Value,
                Gap = time is { } now && previousTime is { } before && now >= before
                    ? now - before
                    : null,
            };
        }

        private static LogLevel ToLevel(string text) => text.ToUpperInvariant() switch
        {
            "ERROR" => LogLevel.Error,
            "WARNING" or "WARN" => LogLevel.Warning,
            "DEBUG" => LogLevel.Debug,
            _ => LogLevel.Info,
        };

        /// <summary>소스 대괄호는 선택이다 — 없는 줄이 훨씬 많다.</summary>
        private static readonly Regex LineFormat = new(
            @"^\[(?<t>[^\]]+)\]\s*\[(?<lv>\w+)\](?:\s*\[(?<src>[^\]]+)\])?\s*(?<msg>.*)$",
            RegexOptions.Compiled);
    }
}
