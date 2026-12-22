using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Pipette.Keyto.Models;

namespace LabController.Infrastructure;

/// <summary>
/// SP13 Z 와 모터 축의 충돌 방지. 축 1 은 위에서 SP13 을 옮기고 축 3 은 바닥에서 움직이므로, 팁이 내려가 있을 때 둘 중 하나라도 움직이면 부딪친다.
/// <list type="bullet">
/// <item>모든 채널의 Z 가 안전 높이 이하(Z 는 0 이 맨 위, 클수록 아래)이고 서 있을 때만 축 이동을 시작한다.</item>
/// <item>축이 움직이는 동안에는 Z 를 안전 높이보다 아래로 보내는 스크립트를 보내지 않는다.</item>
/// <item>축이 움직이는 중에 Z 를 믿을 수 없게 되면(통신 끊김 · 오류 · 안전 높이 아래) 축을 세운다.</item>
/// </list>
/// Z 를 모르면 안전하지 않은 것으로 본다. 여러 스레드에서 부른다.
/// </summary>
public sealed class HeadInterlock : IKeytoSp13ScriptGuard
{
    /// <summary>SP13 의 Z 가 안전 높이에 있어야 움직일 수 있는 축.</summary>
    public static readonly IReadOnlyList<int> GuardedAxes = [MotorStage.XAxisId, MotorStage.YAxisId];

    public const int MaxSafeZUm = 180_000;

    /// <summary>정지 위치의 오차. 안전 높이로 보낸 Z 가 몇 µm 지나쳐 서도 막히지 않게 한다.</summary>
    private const int ToleranceUm = 100;

    /// <summary>상태 읽기 주기(400 ms)의 몇 배까지 최근 값으로 볼지.</summary>
    private const int StaleMs = 2000;

    /// <summary>보낸 명령이 상태(Z 동작 중 · 축 이동 중)에 나타날 때까지의 여유.</summary>
    public const int SettleMs = 300;

    private readonly object _lock = new();
    private readonly Func<bool> _axesMoving;
    private KeytoSp13Snapshot? _snapshot;
    private long _snapshotMs;
    private int _scriptsInFlight;
    private long _lastDownMs = long.MinValue / 2;
    private long _lastAxisStartMs = long.MinValue / 2;

    /// <summary>연결한 뒤 모든 채널의 Z 초기화가 끝났다. 초기화 전에는 내려가 있어도 '대기, Z 0' 으로 읽힐 수 있어 위치를 믿지 않는다.</summary>
    private bool _homed;
    private bool _homing;
    private volatile int _safeZUm;
    private volatile bool _enabled = true;

    /// <param name="axesMoving">지금 GuardedAxes 중 하나라도 움직이는가(감속 중 포함)</param>
    public HeadInterlock(int safeZUm, Func<bool> axesMoving)
    {
        SafeZUm = safeZUm;
        _axesMoving = axesMoving;
    }

    /// <summary>축을 움직여도 되는 가장 낮은 높이(µm). 0 이 맨 위다.</summary>
    public int SafeZUm { get => _safeZUm; set => _safeZUm = Math.Clamp(value, 0, MaxSafeZUm); }

    /// <summary>저장하지 않는다. 끈 채로 잊지 않도록 앱을 켤 때마다 다시 켜진다.</summary>
    public bool Enabled { get => _enabled; set => _enabled = value; }

    private static long NowMs => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

    /// <summary>가장 낮은 채널의 Z(µm). 최근 값이 없거나 읽지 못한 채널이 있으면 null.</summary>
    public int? LowestZUm
    {
        get { lock (_lock) return FreshSnapshot() is { } s && s.Channels.All(c => c.ZPositionUm is not null) ? s.Channels.Max(c => c.ZPositionUm) : null; }
    }

    // ── 모터 쪽 ──

    /// <summary>막는 이유. null 이면 지금 축을 움직여도 된다. 끈 상태는 따지지 않는다.</summary>
    public string? GetBlockReason() { lock (_lock) return PositionProblem() ?? MotionProblem(); }

    /// <summary>조건이 맞으면 축 이동 명령을 보내고 null, 아니면 보내지 않고 이유를 돌려준다.</summary>
    public string? TryStartAxis(Action submit)
    {
        // 검사와 전송 사이에 Z 하강이 끼어들지 못하게 같은 잠금 안에서 한다.
        lock (_lock)
        {
            if (Enabled && (PositionProblem() ?? MotionProblem()) is { } reason) return reason;
            submit();
            _lastAxisStartMs = NowMs;
            return null;
        }
    }

    /// <summary>움직이고 있는 축을 세워야 하는 이유. 없으면 null.</summary>
    public string? GetHaltReason()
    {
        lock (_lock) return Enabled && AxesMoving() ? PositionProblem() : null;
    }

    private bool AxesMoving() => NowMs - _lastAxisStartMs < SettleMs || _axesMoving();

    private KeytoSp13Snapshot? FreshSnapshot() => _snapshot is { } s && NowMs - _snapshotMs <= StaleMs ? s : null;

    private string? PositionProblem()
    {
        if (FreshSnapshot() is not { } snapshot) return "SP13 의 Z 위치를 모릅니다(연결 안 됨 또는 응답 없음)";
        if (!_homed) return "연결한 뒤 SP13 의 Z 를 초기화하지 않았습니다";
        foreach (var c in snapshot.Channels)
        {
            if (c.ZStatus is not { } status || c.ZPositionUm is not { } z) return $"SP13 채널 {c.Channel} 의 Z 를 읽지 못했습니다";
            if (status > 1) return $"SP13 채널 {c.Channel} 의 Z 상태가 {status} 입니다(초기화 안 됨 또는 오류)";
            if (z > SafeZUm + ToleranceUm) return $"SP13 채널 {c.Channel} 이 안전 높이보다 아래에 있습니다(Z {z} > {SafeZUm} µm)";
        }
        return null;
    }

    /// <summary>위치는 괜찮아도 Z 가 움직이는 중이면 새로 출발하지 않는다.</summary>
    private string? MotionProblem()
    {
        // 하강 명령 직후에 읽은 상태는 아직 '대기' 로 보일 수 있으므로, 명령이 나가고 여유가 지난 뒤에 읽은 것만 믿는다.
        if (_scriptsInFlight > 0 || _snapshotMs - _lastDownMs < SettleMs) return "SP13 의 Z 가 움직이는 중입니다";
        return _snapshot!.Channels.Any(c => c.ZStatus != 0) ? "SP13 의 Z 가 움직이는 중입니다" : null;
    }

    // ── SP13 쪽 (드라이버의 통신 스레드) ──

    public void OnSnapshot(KeytoSp13Snapshot? snapshot, TimeSpan readTime)
    {
        lock (_lock)
        {
            long startedMs = NowMs - (long)readTime.TotalMilliseconds; // 읽기 시작한 때. 그 사이에 바뀐 것은 모른다
            if (startedMs < _snapshotMs) return; // 화면과 시퀀스가 함께 읽으므로, 늦게 끝난 옛 값이 새 값을 덮지 않게 한다
            _snapshot = snapshot;
            _snapshotMs = startedMs;

            if (snapshot is null) _homed = _homing = false; // 전원이 나갔다 들어온 것과 구별할 수 없다
            else if (_homing && _scriptsInFlight == 0 && startedMs - _lastDownMs >= SettleMs)
            {
                if (snapshot.Channels.Any(c => c.ZStatus is null or > 1)) _homing = false;
                else if (snapshot.Channels.All(c => c.ZStatus == 0))
                {
                    _homing = false;
                    _homed = true;
                }
            }
        }
    }

    public string? BeginScript(string script)
    {
        lock (_lock)
        {
            if (MayLowerZ(script))
            {
                if (Enabled && AxesMoving())
                    return $"축 {string.Join("·", GuardedAxes)} 이 움직이는 중에는 Z 를 안전 높이({SafeZUm} µm) 아래로 내리지 않습니다";
                _lastDownMs = NowMs;
            }
            if (HomeScript.Match(script) is { Success: true } home)
            {
                // 일부 채널만 초기화하는 스크립트로는 믿지 않는다.
                _homed = false;
                _homing = _snapshot is { } s && home.Groups[1].Value == (s.Channels.Count == 1 ? "41" : $"41-{40 + s.Channels.Count}");
            }
            _scriptsInFlight++;
            return null;
        }
    }

    public void EndScript(string script)
    {
        lock (_lock)
        {
            _scriptsInFlight--;
            if (MayLowerZ(script)) _lastDownMs = NowMs;
        }
    }

    public void OnHeadReset()
    {
        lock (_lock)
        {
            _snapshot = null;
            _homed = _homing = false;
        }
    }

    private static readonly Regex HomeScript = new(@"^([\d,-]+)Zz\d+$", RegexOptions.Compiled);
    private static readonly Regex AbsoluteMove = new(@"Zp(\d+)", RegexOptions.Compiled);
    private static readonly Regex UpOrStop = new(@"Z[ut]", RegexOptions.Compiled);

    /// <summary>HSZ 축 노드(41~48)의 오브젝트에 직접 쓰는 명령. 무엇을 쓰는지 가리지 않고 하강일 수 있다고 본다.</summary>
    private static readonly Regex AxisObjectWrite = new(@"4[1-8][^|]*D", RegexOptions.Compiled);

    /// <summary>
    /// 이 스크립트가 Z 를 안전 높이보다 아래로 보낼 수 있는가. 안전 높이 이하로 가는 절대 이동 · 상승 · 정지만 아니라고 보고,
    /// 초기화와 팁 장착을 포함한 나머지 Z 명령은 모두 그렇다고 본다.
    /// </summary>
    private bool MayLowerZ(string script)
    {
        string rest = AbsoluteMove.Replace(script, m =>
            int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int z) && z <= SafeZUm ? "" : m.Value);
        return UpOrStop.Replace(rest, "").Contains('Z') || AxisObjectWrite.IsMatch(script);
    }
}
