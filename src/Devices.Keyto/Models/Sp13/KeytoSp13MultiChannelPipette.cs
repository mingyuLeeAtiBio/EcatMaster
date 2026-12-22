using BioCore.Models;
using BioCore.Services;
using Pipette.Core.Models;
using Pipette.Keyto.Protocols;
using Pipette.Keyto.Transport;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using static Pipette.Core.Models.IPipette;
using Status = Pipette.Keyto.Models.KeytoSp13MultiChannelStatus;

namespace Pipette.Keyto.Models;

/// <summary>
/// Keyto SP13 다채널 헤드. SP13 피펫(주소 1~8) · HSZ 축(주소 41~48) · 스프레더(주소 0)를
/// 스프레더의 직렬 포트 하나로 제어한다(스프레더 매뉴얼 G-SADP-008 1.5, SP13 매뉴얼 G-SADP-017, HSZ 매뉴얼 G-SPHZ-001).
///
/// 단위는 <see cref="KeytoSp16MultiChannelPipette"/>(SP16)와 같다: 용량 µL, 액체 속도 µL/s, Z · 간격 µm, Z · 간격 속도 µm/s.
/// 동작 명령은 스크립트를 보내고 바로 돌아오며, 끝났는지는 Wait*Done 이 묻는다.
///
/// 스크립트는 명령 하나씩 보낸다. 스프레더는 SP13 · HSZ 축이 "동작 중"이라고 답하면 스크립트를 오류(시스템 상태 23)로 끝내고
/// 'w' 프레임을 올리며, 그 뒤 r 명령의 노드 상태를 갱신하지 않는다. 그래서 '|' 로 이은 다음 명령은 실행되지 않고,
/// 완료는 시스템 상태나 r 이 아니라 노드의 상태 레지스터를 c 명령으로 직접 읽어 판정한다.
/// 한 노드가 움직이는 동안에도 다른 노드의 스크립트는 받아들여지므로 동시 동작은 스크립트를 잇달아 보내 만든다.
///
/// SP16 구현과 다른 점
/// - 스프레더 1.5 판의 명령만 쓴다: E(스크립트 실행) · r(노드 데이터) · c(오브젝트 딕셔너리 읽기) · R(시스템 레지스터) · T(정지).
///   1.0 판의 e · Q 명령과 c 명령의 쉼표 구분은 쓰지 않는다.
/// - 액면 감지는 스크립트 명령 Al 이 SP13 을 지원하지 않아 오브젝트 딕셔너리 쓰기(D)로 PLLD(0x4032) · CLLD(0x4033)를 건다.
/// - 팁 배출 전용 명령이 없어 초기화 명령(Az)의 배출 옵션으로 배출한다.
/// - HSZ 축은 9 mm 간격에서도 채널마다 전 행정을 따로 움직이므로 이웃 채널을 먼저 옮기는 대기 이동을 하지 않는다.
///
/// 직렬 포트는 요청 하나에 응답 하나를 잠금 안에서 주고받는다. 읽기 스레드는 두지 않는다.
/// </summary>
public sealed class KeytoSp13MultiChannelPipette : IKeytoSp13MultiChannelPipette, IDisposable
{
    private const int MaxChannelCount = 8;
    private const int AdpStartAddress = 1;
    private const int ZAxisStartAddress = 41;
    private const int SpreaderAddress = 0;

    // r 명령의 데이터 주소(스프레더 매뉴얼 표 9-4). 채널 순서대로 8칸씩이다.
    private const int NodeDataSpreaderStatus = 17;
    private const int NodeDataLiquidDetected = 40;
    private const int NodeDataTipExist = 48;
    private const int NodeDataPressure = 56;
    private const int NodeDataZAxisPosition = 64;
    private const int NodeDataSpreaderPosition = 72;

    /// <summary>사용자 레지스터가 놓인 오브젝트 딕셔너리 인덱스. 레지스터 주소가 서브 인덱스다.</summary>
    private const int UserRegisterIndex = 0x2000;

    // SP13 사용자 레지스터(오브젝트 딕셔너리 0x2000 의 서브 인덱스, SP13 매뉴얼 표 13-1).
    private const int AdpRegisterStatus = 1;
    private const int AdpRegisterPistonPosition = 19;

    // HSZ 축 사용자 레지스터(HSZ 매뉴얼 표 13-1).
    private const int ZAxisRegisterStatus = 100;

    /// <summary>액면 감지 시작 높이까지 내려가는 이동의 대기 한도.</summary>
    private const int LldApproachTimeoutMs = 20000;

    // 명령 파라미터 범위(SP13 매뉴얼 11.1, 스프레더 매뉴얼 9.2.2).
    private const int MaxAdpVolumeRaw = 110000;   // 0.01 µL
    private const int MinAdpInitVelocity = 3;      // µL/s
    private const int MaxAdpVelocity = 1500;       // µL/s
    private const int MaxAdpCutoffVelocity = 200;  // µL/s
    private const int MaxZPositionUm = 180000;
    private const int MinZVelocityUm = 100;        // HSZ 매뉴얼 11.1
    private const int MaxZVelocityUm = 400000;
    private const int ZSoftSegmentTimeoutMs = 30000;
    private const int MinSpacingVelocity = 200;
    private const int MaxSpacingVelocity = 100000;
    private const int MaxLldTimeoutMs = 20000;
    private const int SerialReadTimeoutMs = 50;

    /// <summary>응답을 기다리는 동안 수신 버퍼를 다시 보는 간격.</summary>
    private const int ReceivePollMs = 2;

    /// <summary>읽기 명령(R · r · c · n)을 응답이 없을 때 다시 보내는 것까지 합친 시도 횟수.</summary>
    private const int ReadAttempts = 3;

    /// <summary>스크립트(E)를 받은 스프레더가 다음 요청을 받을 수 있을 때까지 포트를 비워 두는 시간.</summary>
    private const int ScriptStartSettleMs = 150;
    private const int RestartSettleMs = 500;       // SP13 매뉴얼 10.5: 재시작 뒤 500 ms 대기

    private readonly string _id;
    private readonly ILoggerService _logger;
    private readonly KeytoSp13MultiChannelSettings _settings;
    private readonly int _channelCount;
    private readonly bool[] _allChannels;

    private readonly object _ioLock = new();
    private readonly List<byte> _rxBuffer = new();
    private ISpreaderPort? _port;

    /// <summary>Stop 이 세우고 Reset 이 내린다. 서 있는 동안 동작 명령과 대기는 false 로 끝난다.</summary>
    private volatile bool _stopped;

    /// <summary>정지 명령이 포트를 기다리는 중이다. 응답 없는 읽기가 다시 시도하며 포트를 붙들지 않게 한다.</summary>
    private volatile bool _stopPending;

    /// <summary>초기화 스크립트를 보낸 뒤 그 완료 대기가 끝날 때까지 true 이고, 그동안 온 노드 알람의 설명이 _initializeAlarm 에 남는다.</summary>
    private volatile bool _watchInitializeAlarm;
    private volatile string? _initializeAlarm;

    private bool[] _currentTipExist;
    private int[] _currentPositionZ;
    private int[] _currentVolume;
    private int _currentSpacing;

    public IModule? ParentModule { get; set; }
    public ISettings Settings => _settings;

    public int TipCount => _channelCount;
    public bool[] CurrentTipExist => _currentTipExist;
    public int[] CurrentPositionZ => _currentPositionZ;
    public int[] CurrentVolume => _currentVolume;
    public int CurrentSpacing => _currentSpacing;
    public int MaxVelocityZ => MaxZVelocityUm;
    public int MaxVolume => Math.Min(_settings.MaxVolumeUl, (int)_settings.TipType);

    /// <summary>꽂아 쓰는 팁 종류. 바꾸면 <see cref="MaxVolume"/> 과 용량 검사가 바로 따라간다.</summary>
    public KeytoSp13TipType TipType
    {
        get => _settings.TipType;
        set => _settings.TipType = value;
    }
    public int MaxSpacing => _settings.MaxSpacingUm;
    public int MaxVelocityLiquid => MaxAdpVelocity;

    public KeytoSp13MultiChannelPipette(string id, ILoggerService loggerService, KeytoSp13MultiChannelSettings settings)
    {
        _id = id;
        _logger = loggerService ?? throw new ArgumentNullException(nameof(loggerService));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        _channelCount = Math.Clamp(settings.ChannelCount, 1, MaxChannelCount);
        if (_channelCount != settings.ChannelCount)
            _logger.LogWarning($"ChannelCount {settings.ChannelCount} 은(는) 1~{MaxChannelCount} 밖이라 {_channelCount} 로 쓴다.", _id);

        _allChannels = Enumerable.Repeat(true, _channelCount).ToArray();
        _currentTipExist = new bool[_channelCount];
        _currentPositionZ = new int[_channelCount];
        _currentVolume = new int[_channelCount];
    }

    // ── 연결 ────────────────────────────────────────────────────────────────

    public bool Start()
    {
        lock (_ioLock)
        {
            if (_port is { IsOpen: true })
                return true;

            try
            {
                _port = _settings.PortName == SimulatedSpreaderPort.PortName
                    ? new SimulatedSpreaderPort()
                    : new SerialSpreaderPort(_settings.PortName, _settings.BaudRate, SerialReadTimeoutMs, _settings.ResponseTimeoutMs);
                _port.Open();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                _logger.LogError($"직렬 포트 {_settings.PortName} 열기 실패: {ex.Message}", _id);
                ClosePort();
                return false;
            }

            // 포트가 열려도 스프레더가 답하지 않으면 연결된 것이 아니다.
            if (ReadSystemStatus() == null)
            {
                _logger.LogError($"스프레더가 응답하지 않는다({_settings.PortName}, {_settings.BaudRate} bps). 장치 전원, 직렬 케이블, 포트 번호, 통신 속도(스프레더 기본 38400)를 확인한다.", _id);
                ClosePort();
                return false;
            }

            ScriptGuard?.OnHeadReset();
            _logger.LogInfo($"SP13 다채널 헤드 연결: {_settings.PortName}, 채널 {_channelCount}", _id);
            return true;
        }
    }

    public bool End()
    {
        lock (_ioLock)
        {
            ClosePort();
            return true;
        }
    }

    public void Dispose() => End();

    /// <summary>잠금 안에서만 부른다.</summary>
    private void ClosePort()
    {
        ISpreaderPort? port = _port;
        _port = null;
        _rxBuffer.Clear();
        if (port == null)
            return;

        try
        {
            if (port.IsOpen)
                port.Close();
        }
        catch (IOException ex)
        {
            _logger.LogWarning($"직렬 포트 닫기 오류: {ex.Message}", _id);
        }
        finally
        {
            port.Dispose();
        }
    }

    /// <summary>
    /// 스크립트를 세우고 SP13 · HSZ 축을 소프트웨어 재시작한다(공용 레지스터 0x9F00.3 = 123456).
    /// 재시작 뒤에는 세 장치를 다시 초기화해야 한다.
    /// </summary>
    public bool Restart()
    {
        if (Transact('T', string.Empty) == null)
            return false;

        ScriptGuard?.OnHeadReset();
        // 정지 상태에서 벗어나는 수단이므로 정지 상태에서도 보낸다.
        if (!SendScript($"{FormatAddresses(_allChannels, AdpStartAddress)}D9F00,3,123456") ||
            !SendScript($"{FormatAddresses(_allChannels, ZAxisStartAddress)}D9F00,3,123456"))
            return false;

        Thread.Sleep(RestartSettleMs);
        return true;
    }

    // ── 정지 · 리셋 ─────────────────────────────────────────────────────────

    /// <summary>
    /// 실행 중인 스크립트와 Z 축 · 피스톤을 세운다. 세운 뒤에는 위치 정확도를 위해 세 장치를 다시 초기화한다(스프레더 매뉴얼 9.1.2.6).
    /// <see cref="Reset"/> 을 부를 때까지 동작 명령과 대기는 false 로 끝난다.
    /// </summary>
    public void Stop() => TryStop();

    public bool TryStop()
    {
        _stopped = true;
        if (!IsConnected)
            return false;

        _stopPending = true;
        try
        {
            // T 는 스크립트 진행을 끊는다. 이미 노드에 내려간 동작은 Zt 와 SP13 정지(0x9F00.1)로 따로 세운다.
            // 앞의 정지가 실패해도 나머지는 보낸다.
            bool script = Transact('T', string.Empty) != null;
            bool axis = SendScript($"{FormatAddresses(_allChannels, ZAxisStartAddress)}Zt");
            bool adp = SendScript($"{FormatAddresses(_allChannels, AdpStartAddress)}D9F00,1,0");
            return script && axis && adp;
        }
        finally
        {
            _stopPending = false;
        }
    }

    public void Reset() => _stopped = false;

    // ── 초기화 ──────────────────────────────────────────────────────────────

    public bool InitializeSpace()
    {
        int velocity = Math.Clamp(_settings.InitializeSpacingVelocity, MinSpacingVelocity, MaxSpacingVelocity);
        return RunInitializeScript($"{SpreaderAddress}Sz{velocity}");
    }

    public bool InitializeZAxis()
    {
        int velocity = ClampZVelocity(_settings.InitializeZVelocity);
        return RunInitializeScript($"{FormatAddresses(_allChannels, ZAxisStartAddress)}Zz{velocity}");
    }

    /// <summary>피스톤을 0 위치로 보낸다. 팁은 배출하지 않는다.</summary>
    public bool InitializeADP()
    {
        return RunInitializeScript(BuildAdpInitialize(_allChannels, _settings.InitializeAdpVelocity, TipEjectMode.Keep));
    }

    /// <summary>
    /// 초기화 스크립트를 보내고, 뒤따르는 완료 대기(Wait*Done)가 끝날 때까지 노드 알람을 지켜보게 한다.
    /// 초기화 중에는 어느 노드의 알람이든 그 초기화의 실패로 본다 — 알람을 낸 노드의 상태는 곧 0 으로 돌아가 상태 읽기만으로는 놓친다.
    /// </summary>
    private bool RunInitializeScript(string script)
    {
        _initializeAlarm = null;
        _watchInitializeAlarm = true;
        if (RunScript(script))
            return true;

        _watchInitializeAlarm = false;
        return false;
    }

    // ── 상태 읽기 ───────────────────────────────────────────────────────────

    public bool UpdateProperty(PipetteProperty property = PipetteProperty.ALL)
    {
        return property switch
        {
            PipetteProperty.TipExist => UpdateTipExist(),
            PipetteProperty.PositionZ => UpdatePositionZ(),
            PipetteProperty.Volume => UpdateVolume(),
            PipetteProperty.Spacing => UpdateSpacing(),
            // 하나가 실패해도 나머지는 읽는다.
            _ => UpdateTipExist() & UpdatePositionZ() & UpdateVolume() & UpdateSpacing(),
        };
    }

    private bool UpdateTipExist()
    {
        int[]? values = ReadNodeData(NodeDataRange(NodeDataTipExist), _channelCount);
        if (values == null)
            return false;

        _currentTipExist = values.Select(v => v == 1).ToArray();
        return true;
    }

    private bool UpdatePositionZ()
    {
        int[]? values = ReadNodeData(NodeDataRange(NodeDataZAxisPosition), _channelCount);
        if (values == null)
            return false;

        _currentPositionZ = values;
        return true;
    }

    private bool UpdateSpacing()
    {
        int[]? values = ReadNodeData(NodeDataSpreaderPosition.ToString(CultureInfo.InvariantCulture), 1);
        if (values == null)
            return false;

        _currentSpacing = values[0];
        return true;
    }

    /// <summary>피스톤 위치(레지스터 19, 0.01 µL)를 읽어 µL 로 둔다.</summary>
    private bool UpdateVolume()
    {
        int[]? raw = ReadNodeRegister(_allChannels, AdpStartAddress, AdpRegisterPistonPosition);
        if (raw == null)
            return false;

        _currentVolume = raw.Select(v => v / 100).ToArray();
        return true;
    }

    // ── 간격 ────────────────────────────────────────────────────────────────

    public bool SetPipetteSpacing(int interval, int velocity)
    {
        if (interval < _settings.MinSpacingUm || interval > _settings.MaxSpacingUm)
        {
            _logger.LogError($"간격 {interval} µm 은(는) 허용 범위 {_settings.MinSpacingUm}~{_settings.MaxSpacingUm} µm 밖이다.", _id);
            return false;
        }

        velocity = Math.Clamp(velocity, MinSpacingVelocity, MaxSpacingVelocity);
        return RunScript($"{SpreaderAddress}Sp{interval},{velocity}");
    }

    // ── 흡인 · 토출 ─────────────────────────────────────────────────────────

    /// <param name="volume">µL</param>
    /// <param name="velocity">µL/s</param>
    /// <param name="cutoffVelocity">µL/s. SP13 은 예약 파라미터라 범위(1~200)로만 맞춘다.</param>
    public bool Aspirate(bool[] tips, int volume, int velocity, int cutoffVelocity = 10)
    {
        string address = FormatAddresses(tips, AdpStartAddress);
        if (address.Length == 0 || !TryBuildAspirate(volume, velocity, cutoffVelocity, out string command))
            return false;

        return RunScript($"{address}{command}");
    }

    /// <param name="volume">µL</param>
    /// <param name="velocity">µL/s</param>
    /// <param name="cutoffVelocity">µL/s. 토출 속도보다 클 수 없다.</param>
    /// <param name="reAspirateVolume">토출 뒤 되흡인량(0.01 µL, SP16 구현과 같은 단위). 분할 토출에서만 쓴다.</param>
    public bool Dispense(bool[] tips, int volume, int velocity, int cutoffVelocity = 10, int reAspirateVolume = 0)
    {
        string address = FormatAddresses(tips, AdpStartAddress);
        if (address.Length == 0 || !TryBuildDispense(volume, velocity, cutoffVelocity, reAspirateVolume, out string command))
            return false;

        return RunScript($"{address}{command}");
    }

    public KeytoSp13TipProfile TipProfile => _settings.GetTipProfile(_settings.TipType);

    public int[]? ReadPistonRaw(bool[] tips) => ReadNodeRegister(tips, AdpStartAddress, AdpRegisterPistonPosition);

    public bool AspirateRaw(bool[] tips, int rawVolume, int velocity, int cutoffVelocity = 10)
    {
        string address = FormatAddresses(tips, AdpStartAddress);
        if (address.Length == 0)
            return false;

        int limit = (int)Math.Round(Math.Min(TipProfile.MaxPistonUl, KeytoSp13TipProfile.PistonStrokeUl) * 100);
        if (rawVolume < 1 || rawVolume > limit)
        {
            _logger.LogError($"흡인량 {rawVolume / 100.0:0.##} µL 은(는) 피스톤 한도 0.01~{limit / 100.0:0.##} µL 밖이다({_settings.TipType} 팁).", _id);
            return false;
        }

        int[]? held = ReadPistonRaw(tips);
        if (held == null)
            return false;
        for (int i = 0; i < _channelCount; i++)
        {
            if (IsSelected(tips, i) && held[i] + rawVolume > limit)
            {
                _logger.LogError(
                    $"채널 {i + 1} 피스톤에 이미 {held[i] / 100.0:0.##} µL 이 있어 {rawVolume / 100.0:0.##} µL 을 더하면 " +
                    $"피스톤 한도 {limit / 100.0:0.##} µL 을 {(held[i] + rawVolume - limit) / 100.0:0.##} µL 넘는다({_settings.TipType} 팁).", _id);
                return false;
            }
        }

        velocity = Math.Clamp(velocity, 1, MaxAdpVelocity);
        cutoffVelocity = Math.Clamp(cutoffVelocity, 1, MaxAdpCutoffVelocity);
        return RunScript($"{address}Ai{rawVolume},{velocity},{cutoffVelocity}");
    }

    public bool DispenseRaw(bool[] tips, int rawVolume, int velocity, int cutoffVelocity = 10, int reAspirateVolume = 0)
    {
        string address = FormatAddresses(tips, AdpStartAddress);
        if (address.Length == 0)
            return false;

        int[]? held = ReadPistonRaw(tips);
        if (held == null)
            return false;
        for (int i = 0; i < _channelCount; i++)
        {
            if (IsSelected(tips, i) && (rawVolume < 1 || rawVolume > held[i]))
            {
                _logger.LogError($"채널 {i + 1} 피스톤에 {held[i] / 100.0:0.##} µL 이 있어 {rawVolume / 100.0:0.##} µL 을 토출할 수 없다.", _id);
                return false;
            }
        }

        velocity = Math.Clamp(velocity, 1, MaxAdpVelocity);
        cutoffVelocity = Math.Clamp(cutoffVelocity, 1, Math.Min(velocity, MaxAdpCutoffVelocity));
        reAspirateVolume = Math.Clamp(reAspirateVolume, 0, 10000);
        return RunScript($"{address}Ae{rawVolume},{reAspirateVolume},{velocity},{cutoffVelocity}");
    }

    /// <summary>피스톤을 0 위치로 보내 팁 안의 액체를 모두 내보낸다. 팁은 배출하지 않는다.</summary>
    public bool WasteLiquid(bool[] tips, int velocity, int cutoffVelocity = 10)
    {
        if (FormatAddresses(tips, AdpStartAddress).Length == 0)
            return false;

        return RunScript(BuildAdpInitialize(tips, velocity, TipEjectMode.Keep));
    }

    // ── 팁 ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// HSZ 축이 토크 방식으로 내려가 팁을 꽂는다. 노즐이 팁 위 10 mm 이상인 자리까지는 호출 쪽이 먼저 내려 둔다.
    /// 힘이 지나치면 팁 배출 실패나 SP13 손상이 난다(SP13 매뉴얼 6.1.1) — 기본값 100 을 그대로 쓰지 않는다.
    /// </summary>
    /// <param name="velocity">µm/s. HSZ 매뉴얼 권장 40000~50000.</param>
    /// <param name="maxZPosition">쓰지 않는다. 스프레더의 Zg 명령에 최대 위치 파라미터가 없다(못 꽂으면 HSZ 가 상태 21 을 낸다).</param>
    /// <param name="pickupPercent">힘(%). HSZ 매뉴얼 권장 60, 스프레더 매뉴얼의 Zg 기본값 80.</param>
    public bool PickupTip(bool[] tips, int velocity, int maxZPosition, int pickupPercent = 100)
    {
        string address = FormatAddresses(tips, ZAxisStartAddress);
        if (address.Length == 0)
            return false;

        velocity = ClampZVelocity(velocity);
        pickupPercent = Math.Clamp(pickupPercent, 0, 100);
        return RunScript($"{address}Zg{velocity},{pickupPercent}");
    }

    /// <summary>초기화 명령의 배출 옵션으로 팁을 뺀다. 피스톤도 0 위치로 간다.</summary>
    /// <param name="velocity">피스톤 속도(µL/s).</param>
    public bool EjectTip(bool[] tips, int velocity)
    {
        if (FormatAddresses(tips, AdpStartAddress).Length == 0)
            return false;

        return RunScript(BuildAdpInitialize(tips, velocity, TipEjectMode.Always));
    }

    // ── Z 축 ────────────────────────────────────────────────────────────────

    public bool StopMoveZ(bool[] tipsAll)
    {
        string address = FormatAddresses(tipsAll, ZAxisStartAddress);
        if (address.Length == 0)
            return false;

        // 스크립트가 도는 동안에는 E 가 거부되므로(시스템 상태 10) 스크립트부터 끊는다.
        if (Transact('T', string.Empty) == null)
            return false;

        return SendScript($"{address}Zt");
    }

    public bool MoveZPosition(bool[] tips, int position, int velocityZ)
    {
        string address = FormatAddresses(tips, ZAxisStartAddress);
        if (address.Length == 0 || !CheckZPosition(position))
            return false;

        velocityZ = ClampZVelocity(velocityZ);
        if (!UpdatePositionZ())
            return false;

        // 이미 목표에 있는 채널에는 명령을 보내지 않는다. 제자리 이동 스크립트는 끝났다는 보고가 오지 않아
        // 스프레더가 실행 중(시스템 상태 2)에 머물고, 뒤따르는 스크립트를 모두 거부(상태 10)한다.
        var moving = new bool[_channelCount];
        var travel = new int[_channelCount];
        for (int i = 0; i < Math.Min(tips.Length, _channelCount); i++)
        {
            if (!tips[i])
                continue;

            travel[i] = position - _currentPositionZ[i];
            moving[i] = travel[i] != 0;
        }
        if (!moving.Any(m => m))
            return true;

        if (!_settings.ZSoftMove)
            return RunScript($"{FormatAddresses(moving, ZAxisStartAddress)}Zp{position},{velocityZ}");

        return MoveZSoft(tips, travel, velocityZ, position);
    }

    public bool MoveZAndSpacing(bool[] tips, int position, int velocityZ, int interval, int spacingVelocity)
    {
        string address = FormatAddresses(tips, ZAxisStartAddress);
        if (address.Length == 0 || !CheckZPosition(position))
            return false;
        if (interval < _settings.MinSpacingUm || interval > _settings.MaxSpacingUm)
        {
            _logger.LogError($"간격 {interval} µm 은(는) 허용 범위 {_settings.MinSpacingUm}~{_settings.MaxSpacingUm} µm 밖이다.", _id);
            return false;
        }

        // 주소 뒤의 * 는 그 명령의 완료를 기다리지 않고 다음 명령으로 넘어가게 한다(스프레더 매뉴얼의 스크립트 예제).
        spacingVelocity = Math.Clamp(spacingVelocity, MinSpacingVelocity, MaxSpacingVelocity);
        return RunScript($"{address}*Zp{position},{ClampZVelocity(velocityZ)}|{SpreaderAddress}Sp{interval},{spacingVelocity}");
    }

    public bool MoveZDown(bool[] tips, int relativeDistance, int velocity, int maxZPosition)
    {
        return MoveZRelative(tips, relativeDistance, velocity, "Zd",
            current => Math.Min(maxZPosition, MaxZPositionUm) - current);
    }

    public bool MoveZUp(bool[] tips, int relativeDistance, int velocity, int minZPosition)
    {
        return MoveZRelative(tips, relativeDistance, velocity, "Zu",
            current => current - Math.Max(minZPosition, 0));
    }

    /// <summary>
    /// 채널마다 한계까지 남은 거리로 이동량을 줄여 상대 이동한다. 남은 거리가 없는 채널은 움직이지 않는다.
    /// </summary>
    private bool MoveZRelative(bool[] tips, int relativeDistance, int velocity, string command, Func<int, int> remaining)
    {
        if (FormatAddresses(tips, ZAxisStartAddress).Length == 0)
            return false;
        if (relativeDistance < 0)
        {
            _logger.LogError($"상대 이동 거리 {relativeDistance} µm 은(는) 음수일 수 없다.", _id);
            return false;
        }
        if (!UpdatePositionZ())
            return false;

        velocity = ClampZVelocity(velocity);
        var distances = new int[_channelCount];
        for (int i = 0; i < Math.Min(tips.Length, _channelCount); i++)
        {
            if (tips[i])
                distances[i] = Math.Min(relativeDistance, remaining(_currentPositionZ[i]));
        }

        if (_settings.ZSoftMove)
        {
            int sign = command == "Zd" ? 1 : -1;
            return MoveZSoft(tips, distances.Select(distance => sign * Math.Max(distance, 0)).ToArray(), velocity, null);
        }

        return RunPerValue(tips, distances, ZAxisStartAddress, distance => distance < 1 ? null : $"{command}{distance},{velocity}");
    }

    /// <summary>
    /// 저속 출발 · 저속 도착으로 Z 를 움직인다. HSZ 축은 가감속을 정할 수 없어, 이동을 저속 — 요청 속도 — 저속 세 구간으로 나눠
    /// 출발과 정지의 충격을 줄인다. 앞의 두 구간은 여기서 끝나기를 기다리고, 마지막 구간은 보내기만 하므로 부르는 쪽이 완료를 기다린다.
    /// 이동 거리가 저속 구간 둘보다 짧으면 전체를 저속으로, 요청 속도가 저속 이하이면 나누지 않고 그 속도로 간다.
    /// </summary>
    /// <param name="travel">채널별 이동량(µm). 양수는 아래, 음수는 위, 0 은 움직이지 않는다</param>
    /// <param name="finalPosition">절대 이동의 목표(µm). 주면 마지막 구간을 이 위치로 보내 구간 나눔의 오차를 남기지 않는다</param>
    private bool MoveZSoft(bool[] tips, int[] travel, int velocity, int? finalPosition)
    {
        int slow = ClampZVelocity(_settings.ZSoftVelocityUm);
        int edge = Math.Max(_settings.ZSoftDistanceUm, 1);
        bool split = velocity > slow;

        // 구간 0 · 1 은 저속 구간 둘보다 긴 이동에만 있다.
        for (int phase = 0; split && phase < 2; phase++)
        {
            var part = new int[_channelCount];
            bool any = false;
            for (int i = 0; i < _channelCount; i++)
            {
                int distance = Math.Abs(travel[i]);
                if (distance <= 2 * edge)
                    continue;

                part[i] = Math.Sign(travel[i]) * (phase == 0 ? edge : distance - 2 * edge);
                any = true;
            }
            if (!any)
                break;

            int phaseVelocity = phase == 0 ? slow : velocity;
            if (!RunPerValue(tips, part, ZAxisStartAddress, value => RelativeZCommand(value, phaseVelocity)) ||
                !WaitDone(null, tips, false, ZSoftSegmentTimeoutMs, "Z 저속 출발 · 도착 구간 이동"))
                return false;
        }

        var last = new int[_channelCount];
        for (int i = 0; i < _channelCount; i++)
        {
            int distance = Math.Abs(travel[i]);
            last[i] = split && distance > 2 * edge ? Math.Sign(travel[i]) * edge : travel[i];
        }

        int lastVelocity = split ? slow : velocity;
        return RunPerValue(tips, last, ZAxisStartAddress, value =>
            value == 0 ? null : finalPosition is int position ? $"Zp{position},{lastVelocity}" : RelativeZCommand(value, lastVelocity));
    }

    private static string? RelativeZCommand(int travel, int velocity) =>
        travel == 0 ? null : travel > 0 ? $"Zd{travel},{velocity}" : $"Zu{-travel},{velocity}";

    /// <summary>
    /// 채널마다 값이 다른 명령을 값이 같은 채널끼리 묶어 스크립트 하나씩 잇달아 보낸다.
    /// <paramref name="buildCommand"/> 가 null 을 주는 값의 채널은 건너뛴다.
    /// </summary>
    private bool RunPerValue(bool[] tips, int[] values, int startAddress, Func<int, string?> buildCommand)
    {
        int count = Math.Min(tips.Length, _channelCount);
        var sent = new bool[_channelCount];
        for (int i = 0; i < count; i++)
        {
            if (!tips[i] || sent[i])
                continue;

            var group = new bool[_channelCount];
            for (int j = i; j < count; j++)
            {
                if (tips[j] && values[j] == values[i])
                    group[j] = sent[j] = true;
            }

            string? command = buildCommand(values[i]);
            if (command != null && !RunScript($"{FormatAddresses(group, startAddress)}{command}"))
                return false;
        }

        return true;
    }

    // ── 조합 동작 ───────────────────────────────────────────────────────────

    /// <summary>Z 축이 채널별 목표 위치로 내려가는 동안 흡인한다(액면 추종).</summary>
    public bool MoveDownZAndAspirate(bool[] tips, int[] targetMaxZ, int targetVelocityZ, int volum, int velocityLiquid)
    {
        if (!TryBuildAspirate(volum, velocityLiquid, cutoffVelocity: 10, out string aspirate))
            return false;

        return RunZWithAdp(tips, targetMaxZ, targetVelocityZ, aspirate);
    }

    /// <summary>Z 축이 채널별 목표 위치로 올라가는 동안 토출한다(액면 추종).</summary>
    public bool MoveUpZAndDispense(bool[] tips, int[] surfaceZ, int surfaceVelocityZ, int volum, int velocityLiquid)
    {
        if (!TryBuildDispense(volum, velocityLiquid, cutoffVelocity: 10, reAspirateVolume: 0, out string dispense))
            return false;

        return RunZWithAdp(tips, surfaceZ, surfaceVelocityZ, dispense);
    }

    private bool RunZWithAdp(bool[] tips, int[] targetZ, int velocityZ, string adpCommand)
    {
        if (FormatAddresses(tips, ZAxisStartAddress).Length == 0)
            return false;
        if (targetZ == null || targetZ.Length < Math.Min(tips.Length, _channelCount))
        {
            _logger.LogError("채널별 Z 목표 위치 배열이 채널 수보다 짧다.", _id);
            return false;
        }

        velocityZ = ClampZVelocity(velocityZ);
        for (int i = 0; i < Math.Min(tips.Length, _channelCount); i++)
        {
            if (tips[i] && !CheckZPosition(targetZ[i]))
                return false;
        }

        // Z 축을 먼저 출발시키고 바로 이어 SP13 을 움직인다.
        return RunPerValue(tips, targetZ, ZAxisStartAddress, target => $"Zp{target},{velocityZ}") &&
               RunScript($"{FormatAddresses(tips, AdpStartAddress)}{adpCommand}");
    }

    /// <summary>
    /// 감지 시작 높이(<paramref name="targetMaxZ"/> - <paramref name="detectDepth"/>)까지 빠르게 내리고 도착을 기다린 뒤,
    /// <paramref name="detectVelocity"/> 로 <paramref name="targetMaxZ"/> 까지 내려가며 액면을 찾는다.
    /// 액면이 잡히면 HSZ 축이 스스로 선다. 못 찾으면 Z 축은 <paramref name="targetMaxZ"/> 에서 서고 SP13 은 상태 22 를 내며,
    /// <see cref="WaitADPDone"/> 은 이를 경고로 남기고 완료로 본다(SP16 구현과 같은 약속).
    /// 방식과 PLLD 속도는 지금 팁의 프로파일(<see cref="KeytoSp13LldProfile"/>)이 정한다.
    /// </summary>
    public bool LiquidLevelDetect(bool[] tips, int targetMaxZ, int targetVelocityZ, int detectVelocity, int detectDepth)
    {
        string adp = FormatAddresses(tips, AdpStartAddress);
        string axis = FormatAddresses(tips, ZAxisStartAddress);
        if (adp.Length == 0 || !CheckZPosition(targetMaxZ))
            return false;
        if (detectVelocity < 1 || detectDepth < 0)
        {
            _logger.LogError($"액면 감지 속도 {detectVelocity} µm/s · 구간 {detectDepth} µm 이 올바르지 않다.", _id);
            return false;
        }

        int startZ = Math.Max(targetMaxZ - detectDepth, 0);
        int travelMs = (int)Math.Ceiling((targetMaxZ - startZ) * 1000.0 / detectVelocity);
        int timeoutMs = Math.Clamp(travelMs + _settings.LldTimeoutMarginMs, 1, MaxLldTimeoutMs);

        // 서브 인덱스 0 이 아닌 파라미터를 먼저 쓰고 서브 인덱스 0 을 마지막에 써야 동작이 시작된다(SP13 매뉴얼 10.1).
        if (!RunScript($"{axis}Zp{startZ},{ClampZVelocity(targetVelocityZ)}") ||
            !WaitDone(null, tips, false, LldApproachTimeoutMs, "액면 감지 시작 높이 이동") ||
            !RunScript($"{axis}Zp{targetMaxZ},{ClampZVelocity(detectVelocity)}"))
            return false;

        KeytoSp13LldProfile lld = TipProfile.Lld;
        if (lld.Mode == KeytoSp13LldMode.Capacitive)
            return RunScript($"{adp}D4033,0,{timeoutMs}");

        return RunScript($"{adp}D4032,1,{Math.Clamp(lld.PlldVelocity, -200, 200)}") &&
               RunScript($"{adp}D4032,0,{timeoutMs}");
    }

    // ── 완료 대기 ───────────────────────────────────────────────────────────

    public bool WaitADPDone(bool[] tips, int timeoutMs = 10000) =>
        WaitDone(tips, null, false, timeoutMs, "ADP");

    public bool WaitZAxisDone(bool[] tips, int timeoutMs = 20000) =>
        WaitDone(null, tips, false, timeoutMs, "Z 축");

    public bool WaitSpaceDone(int timeoutMs = 10000) =>
        WaitDone(null, null, true, timeoutMs, "스프레더");

    /// <summary>
    /// 고른 노드가 모두 대기 상태가 될 때까지 기다린다.
    /// SP13 · HSZ 축은 상태 레지스터를 직접 읽고(동작 중 1, 끝나면 0), 스프레더는 r 명령의 스프레더 상태를 읽는다.
    /// </summary>
    private bool WaitDone(bool[]? adpChannels, bool[]? zChannels, bool spreader, int timeoutMs, string what)
    {
        bool done = WaitNodesIdle(adpChannels, zChannels, spreader, timeoutMs, what);
        if (!_watchInitializeAlarm)
            return done;

        // 초기화의 완료 대기다. 그동안 온 노드 알람은 실패로 돌리고, 성공이면 다음 모터를 움직이기 전에 쉰다.
        _watchInitializeAlarm = false;
        if (!done)
            return false;

        if (_initializeAlarm is string alarm)
        {
            _logger.LogError($"{what} 초기화 실패: 초기화 중에 노드 알람이 왔다 — {alarm} 알람을 낸 노드와 스프레더를 다시 초기화한다. 되풀이되면 설정의 InitializeStageSettleMs 를 늘리고 24 V 전원을 확인한다.", _id);
            return false;
        }

        Thread.Sleep(Math.Max(_settings.InitializeStageSettleMs, 0));
        return true;
    }

    private bool WaitNodesIdle(bool[]? adpChannels, bool[]? zChannels, bool spreader, int timeoutMs, string what)
    {
        if (adpChannels != null && FormatAddresses(adpChannels, AdpStartAddress).Length == 0)
            return false;
        if (zChannels != null && FormatAddresses(zChannels, ZAxisStartAddress).Length == 0)
            return false;

        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            if (_stopped)
                return false;

            bool busy = false;
            var lldAlarms = new bool[_channelCount];

            if (adpChannels != null)
            {
                int[]? statuses = ReadNodeRegister(adpChannels, AdpStartAddress, AdpRegisterStatus);
                if (statuses == null)
                    return false; // 통신 실패는 이미 로그에 남았다.

                for (int i = 0; i < _channelCount; i++)
                {
                    if (!IsSelected(adpChannels, i))
                        continue;

                    int status = statuses[i];
                    if (status == Status.AdpLldAlarm)
                        lldAlarms[i] = true;
                    else if (status >= Status.FirstError)
                        return FailNode(AdpStartAddress + i, status, what);
                    else if (status == Status.Busy)
                        busy = true;
                }
            }

            if (zChannels != null)
            {
                int[]? statuses = ReadNodeRegister(zChannels, ZAxisStartAddress, ZAxisRegisterStatus);
                if (statuses == null)
                    return false;

                for (int i = 0; i < _channelCount; i++)
                {
                    if (!IsSelected(zChannels, i))
                        continue;

                    int status = statuses[i];
                    if (status >= Status.FirstError)
                        return FailNode(ZAxisStartAddress + i, status, what);
                    if (status == Status.Busy)
                        busy = true;
                }
            }

            if (spreader)
            {
                int[]? statuses = ReadNodeData(NodeDataSpreaderStatus.ToString(CultureInfo.InvariantCulture), 1);
                if (statuses == null)
                    return false;

                int status = statuses[0];
                if (status >= Status.FirstError)
                    return FailNode(0, status, what);
                if (status == Status.Busy)
                    busy = true;
            }

            if (!busy)
            {
                ClearLldAlarms(lldAlarms);
                return true;
            }

            Thread.Sleep(Math.Max(_settings.StatusPollIntervalMs, 1));
        }

        _logger.LogError($"{what} 완료 대기 시간 초과({timeoutMs} ms): 노드가 계속 동작 중(상태 1)이다. 이동 거리 · 속도에 비해 대기 한도가 짧은지, 기구가 걸려 멈춰 있는지 확인한다.", _id);
        return false;
    }

    private static bool IsSelected(bool[]? channels, int index) =>
        channels != null && index < channels.Length && channels[index];

    /// <summary>대기 중에 노드가 오류 상태를 냈다. 어느 노드가 어떤 동작을 기다리다 무슨 상태를 냈는지와 조치를 남긴다.</summary>
    /// <param name="address">버스 주소(0 스프레더, 1~ SP13, 41~ HSZ 축)</param>
    private bool FailNode(int address, int status, string what)
    {
        _logger.LogError($"{what} 완료 대기 중 오류 — {Status.ExplainNode(address, status)}", _id);
        return false;
    }

    /// <summary>
    /// 액면 감지 실패(상태 22)는 상태 레지스터에 남아 다음 대기를 막으므로 0 을 써서 지운다.
    /// </summary>
    private void ClearLldAlarms(bool[] channels)
    {
        string address = FormatAddresses(channels, AdpStartAddress, logEmpty: false);
        if (address.Length == 0)
            return;

        _logger.LogWarning($"SP13 {address}: 액면을 찾지 못했다(상태 22). 상태를 지우고 계속한다.", _id);
        SendScript($"{address}Aw{AdpRegisterStatus},0");
    }

    // ── 제어 화면용: 상태 묶음 · 레지스터 · 스크립트 ───────────────────────

    public bool IsConnected => _port is { IsOpen: true };

    public bool IsStopped => _stopped;

    /// <summary>동작 스크립트를 보내기 전에 물어볼 상대. 정지 · 상태 지우기 · 재시작에는 묻지 않는다.</summary>
    public IKeytoSp13ScriptGuard? ScriptGuard { get; set; }

    public bool IsSimulationMode => _port is SimulatedSpreaderPort;

    public KeytoSp13Snapshot? ReadSnapshot()
    {
        var stopwatch = Stopwatch.StartNew();
        KeytoSp13Snapshot? snapshot = ReadSnapshotCore();
        ScriptGuard?.OnSnapshot(snapshot, stopwatch.Elapsed);
        return snapshot;
    }

    private KeytoSp13Snapshot? ReadSnapshotCore()
    {
        if (!IsConnected)
            return null;

        long? systemStatus = ReadSystemRegister(0);
        if (systemStatus == null)
            return null;

        // r: 스프레더 상태 1 · 액면 n · 팁 n · 압력 n · Z 위치 n · 간격 1. 연결되지 않은 노드는 'N' 으로 온다.
        int n = _channelCount;
        string request = string.Join(",",
            NodeDataSpreaderStatus, NodeDataRange(NodeDataLiquidDetected), NodeDataRange(NodeDataTipExist),
            NodeDataRange(NodeDataPressure), NodeDataRange(NodeDataZAxisPosition), NodeDataSpreaderPosition);
        var data = new int?[2 + 4 * n];
        KeytoSpreaderResponseFrame? response = Transact('r', request);
        if (response != null)
        {
            string[] fields = response.Data.Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == data.Length)
            {
                for (int i = 0; i < fields.Length; i++)
                {
                    if (int.TryParse(fields[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                        data[i] = value;
                }
            }
        }

        // 노드 상태는 r 이 아니라 상태 레지스터를 직접 읽는다(클래스 설명 참고).
        long?[][]? adp = ReadObjects(FormatAddresses(_allChannels, AdpStartAddress), AdpStartAddress, n,
            UserRegisterIndex, new[] { AdpRegisterStatus, AdpRegisterPistonPosition }, logFailure: false);
        long?[][]? axis = ReadObjects(FormatAddresses(_allChannels, ZAxisStartAddress), ZAxisStartAddress, n,
            UserRegisterIndex, new[] { ZAxisRegisterStatus }, logFailure: false);

        var channels = new KeytoSp13ChannelSnapshot[n];
        for (int i = 0; i < n; i++)
        {
            channels[i] = new KeytoSp13ChannelSnapshot(
                i + 1,
                (int?)adp?[i][0],
                (int?)axis?[i][0],
                data[1 + i] is int detected ? detected == 1 : null,
                data[1 + n + i] is int tip ? tip == 1 : null,
                data[1 + 2 * n + i],
                data[1 + 3 * n + i],
                (int?)adp?[i][1]);
        }

        return new KeytoSp13Snapshot((int)systemStatus.Value, data[0], data[^1], channels);
    }

    public long?[]? ReadNodeObject(KeytoSp13Node node, bool[] channels, int index, int subIndex)
    {
        (string addresses, int start, int slots) = ResolveNode(node, channels);
        if (addresses.Length == 0)
            return null;

        return ReadObjects(addresses, start, slots, index, new[] { subIndex }, logFailure: true)?.Select(v => v[0]).ToArray();
    }

    public bool WriteNodeObject(KeytoSp13Node node, bool[] channels, int index, int subIndex, long value)
    {
        (string addresses, _, _) = ResolveNode(node, channels);
        if (addresses.Length == 0)
            return false;

        return RunScript(string.Create(CultureInfo.InvariantCulture, $"{addresses}D{index:X},{subIndex},{value}"));
    }

    public long? ReadSystemRegister(int address)
    {
        KeytoSpreaderResponseFrame? response = Transact('R', address.ToString(CultureInfo.InvariantCulture));
        if (response == null)
            return null;

        if (response.Status < Status.FirstError &&
            long.TryParse(response.Data.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
            return value;

        _logger.LogError($"시스템 레지스터 {address} 읽기 실패: 상태 {response.Status}({Status.DescribeSystem(response.Status)}), 응답 '{response.Data}'. {Status.AdviseSystem(response.Status)}", _id);
        return null;
    }

    public bool WriteSystemRegister(int address, long value)
    {
        KeytoSpreaderResponseFrame? response = Transact('W', string.Create(CultureInfo.InvariantCulture, $"{address}:{value}"));
        return CheckSystemResponse(response, $"시스템 레지스터 {address} 쓰기");
    }

    public bool SaveSystemRegisters() => CheckSystemResponse(Transact('s', string.Empty), "시스템 레지스터 저장");

    public string? QueryNodes() => Transact('n', string.Empty)?.Data;

    public bool RunRawScript(string script)
    {
        if (string.IsNullOrWhiteSpace(script))
        {
            _logger.LogError("스크립트가 비어 있다.", _id);
            return false;
        }

        return RunScript(script.Trim());
    }

    public bool SetAntiDroplet(bool[] tips, bool enable, int velocity = 200, int maxAdjust = 50)
    {
        string address = FormatAddresses(tips, AdpStartAddress);
        if (address.Length == 0)
            return false;

        return RunScript($"{address}Ac{(enable ? 1 : 0)},{Math.Clamp(velocity, 0, 1000)},{Math.Clamp(maxAdjust, 0, 1000)}");
    }

    public bool ClearNodeStatus(bool[] channels)
    {
        string adp = FormatAddresses(channels, AdpStartAddress);
        string axis = FormatAddresses(channels, ZAxisStartAddress);
        if (adp.Length == 0)
            return false;

        // 정지 상태에서도 지울 수 있어야 하므로 RunScript 를 거치지 않는다.
        return SendScript($"{adp}Aw{AdpRegisterStatus},0") &
               SendScript($"{axis}D{UserRegisterIndex:X},{ZAxisRegisterStatus},0");
    }

    public string DescribeStatus(KeytoSp13Node node, int status) => node switch
    {
        KeytoSp13Node.Adp => Status.DescribeAdp(status),
        KeytoSp13Node.ZAxis => Status.DescribeZAxis(status),
        _ => Status.DescribeSpreader(status),
    };

    public string DescribeSystemStatus(int status) => Status.DescribeSystem(status);

    private (string Addresses, int Start, int Slots) ResolveNode(KeytoSp13Node node, bool[] channels) => node switch
    {
        KeytoSp13Node.Adp => (FormatAddresses(channels, AdpStartAddress), AdpStartAddress, _channelCount),
        KeytoSp13Node.ZAxis => (FormatAddresses(channels, ZAxisStartAddress), ZAxisStartAddress, _channelCount),
        _ => (SpreaderAddress.ToString(CultureInfo.InvariantCulture), SpreaderAddress, 1),
    };

    private bool CheckSystemResponse(KeytoSpreaderResponseFrame? response, string what)
    {
        if (response == null)
            return false;
        if (response.Status < Status.FirstError)
            return true;

        _logger.LogError($"{what} 실패: 상태 {response.Status}({Status.DescribeSystem(response.Status)}), 응답 '{response.Data}'. {Status.AdviseSystem(response.Status)}", _id);
        return false;
    }

    /// <summary>
    /// c 명령으로 여러 노드의 오브젝트 딕셔너리 값을 읽는다. 인덱스는 16진수, 서브 인덱스는 10진수로 보낸다.
    /// 응답은 "주소,값,값|주소,값,값|..." 이고, 돌려주는 배열은 [노드 자리][서브 인덱스 순서]이며 답이 없는 자리는 null 이다.
    /// </summary>
    private long?[][]? ReadObjects(string addresses, int startAddress, int slots, int index, int[] subIndexes, bool logFailure)
    {
        if (addresses.Length == 0)
            return null;

        string request = $"{addresses}:{string.Join(",", subIndexes.Select(s => string.Create(CultureInfo.InvariantCulture, $"{index:X}.{s}")))}";
        KeytoSpreaderResponseFrame? response = Transact('c', request);
        if (response == null)
            return null;

        if (response.Status >= Status.FirstError)
        {
            if (logFailure)
                _logger.LogError($"오브젝트 {request} 읽기 실패: 상태 {response.Status}({Status.DescribeSystem(response.Status)}), 응답 '{response.Data}'. {Status.AdviseSystem(response.Status)}", _id);
            return null;
        }

        var result = new long?[slots][];
        for (int i = 0; i < slots; i++)
            result[i] = new long?[subIndexes.Length];

        foreach (string node in response.Data.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = node.Split(',');
            if (!int.TryParse(fields[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int address))
                continue;

            int slot = address - startAddress;
            if (slot < 0 || slot >= slots)
                continue;

            for (int k = 0; k < subIndexes.Length && k + 1 < fields.Length; k++)
            {
                if (long.TryParse(fields[k + 1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value))
                    result[slot][k] = value;
            }
        }

        return result;
    }
    // ── 명령 문자열 ─────────────────────────────────────────────────────────

    /// <summary>초기화 명령(Az)의 팁 배출 옵션.</summary>
    private enum TipEjectMode
    {
        Always = 0,
        IfDetected = 1,
        Keep = 2,
    }

    private string BuildAdpInitialize(bool[] tips, int velocity, TipEjectMode ejectMode)
    {
        velocity = Math.Clamp(velocity, MinAdpInitVelocity, MaxAdpVelocity);
        // 두 번째 파라미터(힘)는 예약이라 기본값 100 을 쓴다.
        return $"{FormatAddresses(tips, AdpStartAddress)}Az{velocity},100,{(int)ejectMode}";
    }

    private bool TryBuildAspirate(int volume, int velocity, int cutoffVelocity, out string command)
    {
        command = string.Empty;
        if (!TryToRawVolume(volume, out int raw))
            return false;

        velocity = Math.Clamp(velocity, 1, MaxAdpVelocity);
        cutoffVelocity = Math.Clamp(cutoffVelocity, 1, MaxAdpCutoffVelocity);
        command = $"Ai{raw},{velocity},{cutoffVelocity}";
        return true;
    }

    private bool TryBuildDispense(int volume, int velocity, int cutoffVelocity, int reAspirateVolume, out string command)
    {
        command = string.Empty;
        if (!TryToRawVolume(volume, out int raw))
            return false;

        velocity = Math.Clamp(velocity, 1, MaxAdpVelocity);
        cutoffVelocity = Math.Clamp(cutoffVelocity, 1, Math.Min(velocity, MaxAdpCutoffVelocity));
        reAspirateVolume = Math.Clamp(reAspirateVolume, 0, 10000);
        command = $"Ae{raw},{reAspirateVolume},{velocity},{cutoffVelocity}";
        return true;
    }

    /// <summary>µL 을 명령 단위(0.01 µL)로 바꾼다. 최대 용량을 넘으면 거절한다.</summary>
    private bool TryToRawVolume(int volumeUl, out int raw)
    {
        raw = 0;
        if (volumeUl < 1 || volumeUl > MaxVolume || volumeUl * 100 > MaxAdpVolumeRaw)
        {
            _logger.LogError($"용량 {volumeUl} µL 은(는) 허용 범위 1~{MaxVolume} µL 밖이다({_settings.TipType} 팁).", _id);
            return false;
        }

        raw = volumeUl * 100;
        return true;
    }

    private bool CheckZPosition(int position)
    {
        if (position is >= 0 and <= MaxZPositionUm)
            return true;

        _logger.LogError($"Z 위치 {position} µm 은(는) 0~{MaxZPositionUm} µm 밖이다.", _id);
        return false;
    }

    private static int ClampZVelocity(int velocity) => Math.Clamp(velocity, MinZVelocityUm, MaxZVelocityUm);

    /// <summary>r 명령에서 채널 수만큼의 연속 주소("48-55", 한 채널이면 "48").</summary>
    private string NodeDataRange(int start) =>
        _channelCount == 1
            ? start.ToString(CultureInfo.InvariantCulture)
            : $"{start}-{start + _channelCount - 1}";

    /// <summary>
    /// 고른 채널을 스크립트 주소 표기로 바꾼다. 이어진 채널은 구간으로 묶는다("1-4,7").
    /// 고른 채널이 없거나 채널 수를 넘으면 빈 문자열을 돌려준다.
    /// </summary>
    private string FormatAddresses(bool[] channels, int startAddress, bool logEmpty = true)
    {
        if (channels == null)
        {
            _logger.LogError("채널 배열이 null 이다.", _id);
            return string.Empty;
        }

        for (int i = _channelCount; i < channels.Length; i++)
        {
            if (channels[i])
            {
                _logger.LogError($"채널 {i + 1} 은(는) 채널 수 {_channelCount} 를 넘는다.", _id);
                return string.Empty;
            }
        }

        var builder = new StringBuilder();
        int count = Math.Min(channels.Length, _channelCount);
        for (int i = 0; i < count; i++)
        {
            if (!channels[i])
                continue;

            int last = i;
            while (last + 1 < count && channels[last + 1])
                last++;

            if (builder.Length > 0)
                builder.Append(',');
            builder.Append(startAddress + i);
            if (last > i)
                builder.Append('-').Append(startAddress + last);
            i = last;
        }

        if (builder.Length == 0 && logEmpty)
            _logger.LogError("고른 채널이 없다.", _id);
        return builder.ToString();
    }

    // ── 통신 ────────────────────────────────────────────────────────────────

    /// <summary>정지 상태가 아닐 때만 스크립트를 보낸다. 동작 명령은 모두 이 길로 나간다.</summary>
    private bool RunScript(string script)
    {
        if (_stopped)
        {
            _logger.LogWarning($"정지 상태라 명령을 보내지 않는다: {script}", _id);
            return false;
        }

        if (ScriptGuard is not { } guard)
            return SendScript(script);

        if (guard.BeginScript(script) is { } reason)
        {
            _logger.LogError($"명령을 보내지 않는다: {reason} (스크립트 '{script}')", _id);
            return false;
        }

        try
        {
            return SendScript(script);
        }
        finally
        {
            guard.EndScript(script);
        }
    }

    /// <summary>E 명령으로 스크립트를 보낸다. 스프레더가 받아들이면 true 이고 실행 완료는 Wait*Done 이 본다.</summary>
    private bool SendScript(string script)
    {
        KeytoSpreaderResponseFrame? response = Transact('E', script);
        if (response == null)
            return false;

        if (response.Status >= Status.FirstError)
        {
            _logger.LogError(
                $"스크립트 거부: 상태 {response.Status}({Status.DescribeSystem(response.Status)}), 스크립트 '{script}', 응답 '{response.Data}'. {Status.AdviseSystem(response.Status)}", _id);
            return false;
        }

        return true;
    }

    /// <summary>
    /// c 명령으로 고른 채널 노드의 사용자 레지스터(오브젝트 딕셔너리 0x2000 의 서브 인덱스)를 읽는다.
    /// 응답은 "주소,값|주소,값|..." 이고, 돌려주는 배열은 채널 순서이며 고르지 않은 채널은 0 이다.
    /// </summary>
    private int[]? ReadNodeRegister(bool[] channels, int startAddress, int register)
    {
        string addresses = FormatAddresses(channels, startAddress);
        if (addresses.Length == 0)
            return null;

        string request = $"{addresses}:2000.{register}";
        KeytoSpreaderResponseFrame? response = Transact('c', request);
        if (response == null)
            return null;

        int selected = channels.Take(_channelCount).Count(c => c);
        string[] nodes = response.Data.Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (nodes.Length != selected)
        {
            _logger.LogError($"레지스터 {request} 읽기 실패: 상태 {response.Status}, 응답 '{response.Data}'", _id);
            return null;
        }

        int[] values = new int[_channelCount];
        foreach (string node in nodes)
        {
            string[] fields = node.Split(',');
            if (fields.Length < 2 ||
                !int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int address) ||
                !int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            {
                _logger.LogError($"레지스터 {request} 응답 해석 실패: '{response.Data}'", _id);
                return null;
            }

            int channel = address - startAddress;
            if (channel >= 0 && channel < _channelCount)
                values[channel] = value;
        }

        return values;
    }

    /// <summary>
    /// 'w' 프레임("스크립트 위치,노드 주소,노드 상태")을 남긴다. 노드가 동작을 시작할 때마다 상태 1 로 오므로
    /// 오류 상태(10 이상)만 경고로 남긴다.
    /// </summary>
    private void LogNodeReport(KeytoSpreaderResponseFrame report)
    {
        // 첫 값은 스크립트 위치, 그 뒤로 (노드 주소, 노드 상태) 쌍이 이어진다(스프레더 매뉴얼 9.1.2.8).
        int[] fields = report.Data.Split(',', '.', ':')
            .Select(f => int.TryParse(f.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : -1).ToArray();
        if (fields.Length < 3 || fields.Length % 2 == 0 || fields.Contains(-1))
        {
            _logger.LogWarning($"노드 보고를 풀지 못했다: 시스템 상태 {report.Status}, '{report.Data}'", _id);
            return;
        }

        var alarms = new List<string>();
        for (int i = 1; i + 1 < fields.Length; i += 2)
        {
            if (fields[i + 1] >= Status.FirstError)
                alarms.Add(Status.ExplainNode(fields[i], fields[i + 1]));
        }
        if (alarms.Count > 0 && _watchInitializeAlarm)
            _initializeAlarm = string.Join(" / ", alarms);
        if (alarms.Count > 0)
            _logger.LogWarning($"노드 알람 보고(스크립트 위치 {fields[0]}, 원문 '{report.Data}'): {string.Join(" / ", alarms)}", _id);
    }

    /// <summary>시스템 레지스터 0(시스템 상태)을 읽는다.</summary>
    private int? ReadSystemStatus()
    {
        KeytoSpreaderResponseFrame? response = Transact('R', "0");
        if (response == null)
            return null;

        if (int.TryParse(response.Data.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int status))
            return status;

        _logger.LogError($"시스템 상태 응답 해석 실패: 상태 {response.Status}, 응답 '{response.Data}'", _id);
        return null;
    }

    /// <summary>
    /// r 명령으로 노드 데이터를 읽는다. 응답은 기능별로 '|', 값끼리 ',' 로 나뉘며 여기서는 순서대로 한 줄로 편다.
    /// 연결되지 않은 노드는 'N' 으로 오고 읽기 실패로 본다.
    /// </summary>
    private int[]? ReadNodeData(string addresses, int expectedCount)
    {
        KeytoSpreaderResponseFrame? response = Transact('r', addresses);
        if (response == null)
            return null;

        string[] fields = response.Data.Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != expectedCount)
        {
            _logger.LogError($"노드 데이터 {addresses} 읽기 실패: 상태 {response.Status}, 응답 '{response.Data}'", _id);
            return null;
        }

        int[] values = new int[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            if (!int.TryParse(fields[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]))
            {
                _logger.LogError($"노드 데이터 {addresses} 의 {i + 1} 번째 값 '{fields[i]}' 을(를) 읽지 못했다(노드 연결 확인). 응답 '{response.Data}'", _id);
                return null;
            }
        }

        return values;
    }

    /// <summary>
    /// 명령 하나를 보내고 같은 명령 문자의 응답을 기다린다. 장치가 스스로 올리는 보고('w')는 계속 기다리며 넘긴다.
    /// 포트가 닫혀 있거나 제한 시간 안에 응답이 없으면 null.
    /// </summary>
    private KeytoSpreaderResponseFrame? Transact(char command, string data)
    {
        lock (_ioLock)
        {
            ISpreaderPort? port = _port;
            if (port is not { IsOpen: true })
            {
                _logger.LogError($"직렬 포트가 열려 있지 않다. 명령 {command} '{data}'", _id);
                return null;
            }

            // 읽기 명령은 스프레더가 스크립트를 시작하거나 노드가 움직이는 동안 응답이 빠질 때가 있어 다시 묻는다.
            // 스크립트 실행 · 쓰기는 두 번 실행될 수 있어 다시 보내지 않는다.
            int attempts = IsReadCommand(command) ? ReadAttempts : 1;
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                KeytoSpreaderResponseFrame? response = TransactOnce(port, command, data, out bool timedOut);
                if (response != null)
                {
                    // 스크립트를 받은 직후의 스프레더는 노드에 명령을 푸느라 다음 요청을 놓친다. 그 시간만큼 포트를 비워 둔다.
                    if (command == 'E')
                        Thread.Sleep(ScriptStartSettleMs);
                    return response;
                }

                if (!timedOut)
                    return null;
                if (_stopPending && IsReadCommand(command))
                    return null;

                if (attempt < attempts)
                    _logger.LogDebug($"응답 없음({_settings.ResponseTimeoutMs} ms), 다시 보낸다({attempt}/{attempts}): 명령 {command} '{data}'", _id);
                else
                    _logger.LogError($"응답 시간 초과({_settings.ResponseTimeoutMs} ms × {attempts}회): 명령 {command} '{data}'. 스프레더가 답하지 않았다 — 전원 · 직렬 케이블이 빠졌는지, 다른 프로그램이 같은 포트를 쓰는지 확인한다.", _id);
            }

            return null;
        }
    }

    private static bool IsReadCommand(char command) => command is 'R' or 'r' or 'c' or 'n';

    /// <summary>
    /// 앞 명령이 시간 초과된 뒤 늦게 온 응답이 수신 버퍼에 남아 있으면 이번 명령의 응답으로 잘못 읽힌다.
    /// 보내기 전에 와 있는 프레임을 모두 꺼내, 장치가 스스로 올린 보고('w')만 처리하고 나머지는 버린다.
    /// </summary>
    private void DrainPendingFrames(ISpreaderPort port)
    {
        byte[] chunk = new byte[256];
        while (port.BytesToRead > 0)
        {
            int read = port.Read(chunk, 0, Math.Min(chunk.Length, port.BytesToRead));
            for (int i = 0; i < read; i++)
                _rxBuffer.Add(chunk[i]);
        }

        while (true)
        {
            KeytoFrameExtractStatus status = KeytoSpreaderProtocol.TryExtractOneFrame(_rxBuffer, out var stale);
            if (status == KeytoFrameExtractStatus.NeedMoreData)
                break;
            if (status != KeytoFrameExtractStatus.FrameExtracted || stale == null)
                continue;

            if (stale.Command == 'w')
                LogNodeReport(stale);
            else
                _logger.LogDebug($"늦게 온 응답을 버린다: {stale.Command} 상태 {stale.Status} '{stale.Data}'", _id);
        }

        // 프레임이 되다 만 조각도 다음 응답과 섞이지 않게 비운다.
        _rxBuffer.Clear();
    }

    /// <summary>명령을 한 번 보내고 응답을 기다린다. 잠금 안에서만 부른다. 제한 시간 안에 응답이 없으면 <paramref name="timedOut"/> 이 true.</summary>
    private KeytoSpreaderResponseFrame? TransactOnce(ISpreaderPort port, char command, string data, out bool timedOut)
    {
        timedOut = false;
        {
            try
            {
                DrainPendingFrames(port);

                byte[] frame = KeytoSpreaderProtocol.BuildCommand(command, data);
                port.Write(frame, 0, frame.Length);
                _logger.LogDebug($"TX {command} '{data}'", _id);

                byte[] chunk = new byte[256];
                var stopwatch = Stopwatch.StartNew();
                while (stopwatch.ElapsedMilliseconds < _settings.ResponseTimeoutMs)
                {
                    while (true)
                    {
                        KeytoFrameExtractStatus status = KeytoSpreaderProtocol.TryExtractOneFrame(_rxBuffer, out var response);
                        if (status == KeytoFrameExtractStatus.NeedMoreData)
                            break;
                        if (status != KeytoFrameExtractStatus.FrameExtracted || response == null)
                            continue;

                        _logger.LogDebug($"RX {response.Command} 상태 {response.Status} '{response.Data}'", _id);
                        if (response.Command == command)
                            return response;
                        if (response.Command == 'w')
                            LogNodeReport(response);
                    }

                    // 온 바이트가 있을 때만 읽는다. 빈 포트를 Read 하면 대기 한 번마다 TimeoutException 이 나고,
                    // 상태를 주기적으로 읽는 화면에서는 초당 수십 번이 되어 디버거가 붙은 실행이 크게 느려진다.
                    if (port.BytesToRead == 0)
                    {
                        Thread.Sleep(ReceivePollMs);
                        continue;
                    }

                    try
                    {
                        int read = port.Read(chunk, 0, chunk.Length);
                        for (int i = 0; i < read; i++)
                            _rxBuffer.Add(chunk[i]);
                    }
                    catch (TimeoutException)
                    {
                        // BytesToRead 를 본 뒤 드라이버가 바이트를 거둬 간 경우. 응답 제한 시간까지 다시 읽는다.
                    }
                }

                timedOut = true;
                return null;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
            {
                _logger.LogError($"통신 오류: 명령 {command} '{data}' — {ex.Message}", _id);
                return null;
            }
        }
    }
}
