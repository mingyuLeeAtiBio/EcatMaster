using EcatMaster.Core.EtherCat;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IncubatorShaker;

/// <summary>화면 갱신용 상태 스냅샷.</summary>
public sealed record MotorSnapshot(
    bool Connected,
    bool CommOk,
    bool Running,
    bool Enabled,
    bool Fault,
    ushort ErrorCode,
    double ActualRpm,
    string? Error);

/// <summary>
/// 축 하나를 RPM 으로 돌리는 컨트롤러. UI 와 무관하며 Core 의 <see cref="IEtherCatMaster"/> / <see cref="Axis"/> 만 쓴다.
/// 운전 = PV 모드 조그(속도 유지), 정지 = Halt(감속 정지, 서보 유지), 재연결 = 마스터 해제 후 NIC 재탐색·재시작.
/// </summary>
public sealed class MotorController
{
    private readonly PanelSettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IEtherCatMaster? _master;
    private Axis? _axis;

    /// <summary>정지가 눌릴 때마다 증가. 서보 온 대기 중에 정지되면 조그를 내보내지 않기 위해.</summary>
    private int _runGeneration;

    public MotorController(PanelSettings settings) => _settings = settings;

    public bool IsBusy => _gate.CurrentCount == 0;

    public string AdapterDescription { get; private set; } = "";

    /// <summary>NIC 탐색 후 마스터 시작. 실패 사유 문자열, 성공이면 null.</summary>
    public async Task<string?> ConnectAsync(Action<string>? progress = null)
    {
        await _gate.WaitAsync();
        try
        {
            return await ConnectCoreAsync(progress);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>정지 → 서보 오프 → 마스터 해제 → 다시 연결.</summary>
    public async Task<string?> ReconnectAsync(Action<string>? progress = null)
    {
        await _gate.WaitAsync();
        try
        {
            progress?.Invoke("연결 해제 중…");
            await DisconnectCoreAsync();
            return await ConnectCoreAsync(progress);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>지정 RPM 으로 회전 시작. 이미 회전 중이면 속도만 바꾼다. 실패 사유 문자열, 성공이면 null.</summary>
    public async Task<string?> RunAsync(double rpm)
    {
        rpm = Math.Clamp(rpm, 0, _settings.EffectiveMaxRpm);
        var axis = _axis;
        if (_master is null || axis is null) return "모터가 연결되지 않았습니다.";
        if (!axis.Online) return "통신이 끊겼습니다. 재연결하세요.";
        if (axis.MotionBlocked) return $"인터록: {axis.BlockReason}";
        if (rpm <= 0) { Stop(); return null; }

        int generation = Volatile.Read(ref _runGeneration);
        await _gate.WaitAsync();
        try
        {
            if (axis.State is Cia402State.Fault or Cia402State.FaultReactionActive)
            {
                FileLog.Write(LogLevel.Warning, $"알람 0x{axis.Tx.ErrorCode:X4} → 알람 리셋");
                axis.Submit(new AxisCommand(AxisCommandKind.FaultReset));
                await WaitAsync(() => axis.State is not (Cia402State.Fault or Cia402State.FaultReactionActive), 2000);
                if (axis.State is Cia402State.Fault or Cia402State.FaultReactionActive)
                    return $"알람 리셋 실패 (0x{axis.Tx.ErrorCode:X4}). 드라이브를 확인하세요.";
            }

            if (axis.State != Cia402State.OperationEnabled)
            {
                axis.ClearLastError();
                axis.Submit(new AxisCommand(AxisCommandKind.Enable));
                bool ok = await WaitAsync(() => axis.State == Cia402State.OperationEnabled || axis.LastError is not null, 3000);
                if (axis.LastError is not null) return $"서보 온 거부: {axis.LastError}";
                if (!ok) return $"서보 온 시간 초과 ({axis.State})";
            }

            if (generation != Volatile.Read(ref _runGeneration)) return null;   // 대기 중에 정지가 눌림

            // r/min → step/s. 분해능·기어비는 연결 시 드라이브에서 읽은 값 (Mechanics)
            double stepsPerRev = axis.Mechanics.StepsPerOutputRev;
            double velocity = rpm * stepsPerRev / 60.0 * (_settings.Reverse ? -1 : 1);
            double? acc = _settings.AccelerationRpmPerSec > 0 ? _settings.AccelerationRpmPerSec * stepsPerRev / 60.0 : null;

            axis.ClearLastError();
            axis.Submit(axis.MakeJog(velocity, acc, acc, UserUnit.Step));
            await Task.Delay(50);
            if (axis.LastError is not null) return $"운전 거부: {axis.LastError}";

            FileLog.Write(LogLevel.Information, $"운전 {rpm:0} r/min ({velocity:0} step/s)");
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>감속 정지. 잠금 없이 즉시 명령을 넣는다 (운전 시작 대기 중에도 동작).</summary>
    public void Stop()
    {
        Interlocked.Increment(ref _runGeneration);
        var axis = _axis;
        if (axis is null) return;
        axis.Submit(new AxisCommand(AxisCommandKind.Halt));
        FileLog.Write(LogLevel.Information, "정지");
    }

    /// <summary>시뮬레이션 화면 시험용 고장 주입 (--sim 에서만 MainWindow 가 설정). null 이면 실제 상태 그대로.</summary>
    public Func<MotorSnapshot, MotorSnapshot>? TestFault { get; set; }

    public MotorSnapshot GetSnapshot()
    {
        var snap = GetSnapshotCore();
        return TestFault is { } f && snap.Connected ? f(snap) : snap;
    }

    private MotorSnapshot GetSnapshotCore()
    {
        var master = _master;
        var axis = _axis;
        if (master is null || axis is null)
            return new MotorSnapshot(false, false, false, false, false, 0, 0, null);

        var s = axis.GetStatus();
        bool commOk = s.Online && master.GetStatus().CycleAlive;
        return new MotorSnapshot(
            Connected: true,
            CommOk: commOk,
            Running: s.Activity is "Jogging" or "Moving",
            Enabled: s.Enabled,
            Fault: s.Fault,
            ErrorCode: s.ErrorCode,
            ActualRpm: Math.Abs(s.VelocityRpm),
            Error: s.LastError);
    }

    /// <summary>앱 종료: 감속 정지 → 서보 오프 → 해제.</summary>
    public async Task ShutdownAsync()
    {
        Stop();
        // 연결(NIC 탐색) 중이면 끝날 때까지 최대 5 초만 기다린다. 그래도 바쁘면 정지 명령만 남기고 종료
        // (프로세스가 끝나면 NIC 도 풀린다)
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            FileLog.Write(LogLevel.Warning, "연결 작업이 끝나지 않아 해제 없이 종료");
            return;
        }
        try
        {
            await DisconnectCoreAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ 내부

    private async Task<string?> ConnectCoreAsync(Action<string>? progress)
    {
        var options = new MasterOptions
        {
            Mode = _settings.UseSimulation ? "Simulated" : "Soem",
            CycleTimeUs = _settings.CycleTimeUs,
            CpuCore = _settings.CpuCore,
            AxisCount = Math.Max(1, _settings.AxisId),
            RemapPdo = true,
            WriteOptionCodes = false,                                 // 드라이브에 설정된 옵션 코드 유지
            Defaults = new MotionDefaults { UseDriveValues = true },  // 가감속은 드라이브 값
            Units = new UnitOptions { Mode = "step" },
        };

        if (!_settings.UseSimulation)
        {
            progress?.Invoke("EtherCAT 드라이브 탐색 중…");
            var (adapter, error) = await Task.Run(FindAdapter);
            if (adapter is null) return error;
            options.Interface = adapter.Name;
            AdapterDescription = adapter.Description;
            if (_settings.AdapterName != adapter.Name)
            {
                _settings.AdapterName = adapter.Name;
                _settings.Save();
            }
        }
        else
        {
            AdapterDescription = "시뮬레이션";
        }

        progress?.Invoke("연결 중…");
        var wrapped = Options.Create(options);
        IEtherCatMaster master = _settings.UseSimulation
            ? new SimulatedMaster(wrapped, new FileLogger<SimulatedMaster>())
            : new SoemMaster(wrapped, new FileLogger<SoemMaster>());

        var startError = await master.TryStartAsync(CancellationToken.None);
        if (startError is not null)
        {
            (master as IDisposable)?.Dispose();
            FileLog.Write(LogLevel.Error, $"연결 실패: {startError}");
            return $"연결 실패: {startError}";
        }

        var axis = master.GetAxis(_settings.AxisId);
        if (axis is null)
        {
            await master.StopAsync(CancellationToken.None);
            (master as IDisposable)?.Dispose();
            return $"축 {_settings.AxisId} 을(를) 찾지 못했습니다 (드라이브 {master.Axes.Count}대 연결됨).";
        }

        _master = master;
        _axis = axis;
        FileLog.Write(LogLevel.Information, $"연결됨: {AdapterDescription}, 축 {axis.Id} ({axis.Profile.Name}), {axis.Mechanics.StepsPerOutputRev:0} step/rev");
        return null;
    }

    /// <summary>저장된 NIC 을 먼저, 없으면 모든 후보 NIC 을 탐색해 슬레이브가 있는 첫 NIC.</summary>
    private (NetworkAdapter? Adapter, string? Error) FindAdapter()
    {
        if (!SoemAdapters.IsNativeAvailable(out var nativeError))
            return (null, $"SOEM 을 불러오지 못했습니다. Npcap 설치를 확인하세요. ({nativeError})");

        IReadOnlyList<NetworkAdapter> adapters;
        try
        {
            adapters = SoemAdapters.List();
        }
        catch (Exception ex)
        {
            return (null, $"NIC 조회 실패: {ex.Message}");
        }
        if (adapters.Count == 0) return (null, "네트워크 어댑터가 없습니다. Npcap 설치를 확인하세요.");

        var saved = adapters.FirstOrDefault(a => a.Name == _settings.AdapterName);
        if (saved is not null && SoemAdapters.Probe(saved).HasSlaves) return (saved, null);

        foreach (var a in adapters.Where(a => a != saved && SoemAdapters.IsProbeCandidate(a)))
        {
            var r = SoemAdapters.Probe(a);
            FileLog.Write(LogLevel.Information, $"탐색 {r.Summary}");
            if (r.HasSlaves) return (a, null);
        }
        return (null, "드라이브를 찾지 못했습니다. 케이블과 드라이브 전원을 확인하세요.");
    }

    private async Task DisconnectCoreAsync()
    {
        var master = _master;
        var axis = _axis;
        _master = null;
        _axis = null;
        if (master is null) return;
        try
        {
            if (axis is not null && axis.Online)
            {
                axis.Submit(new AxisCommand(AxisCommandKind.Halt));
                await WaitAsync(() => axis.GetStatus().Velocity == 0, 3000);
                axis.Submit(new AxisCommand(AxisCommandKind.Disable));
                await Task.Delay(100);
            }
            await master.StopAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            FileLog.Write(LogLevel.Error, $"해제 중 오류: {ex.Message}");
        }
        finally
        {
            (master as IDisposable)?.Dispose();
        }
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, int timeoutMs)
    {
        long t0 = Environment.TickCount64;
        while (Environment.TickCount64 - t0 < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }
}
