using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EcatMaster.Core.EtherCat;
using EcatMaster.Infrastructure;
using EcatMaster.ViewModels;
using LabController.Infrastructure;
using Microsoft.Extensions.Options;

namespace LabController.ViewModels;

/// <summary>
/// 모터(EtherCAT) 탭: 연결, 축 상태, 서보 · 이동 · 조그 · 원점 복귀 · 알람 리셋, IO · 인터록 표시.
/// 내구 시험 · SDO · 드라이브 설정 · 인터록 편집은 EcatMaster GUI 에서 한다.
/// </summary>
public sealed partial class MotorViewModel : ObservableObject
{
    private const string Source = "모터";

    /// <summary>같은 NIC 를 잡을 수 있는 다른 마스터 프로그램.</summary>
    private static readonly string[] OtherMasters = ["EcatMaster", "IncubatorShaker", "EcatMaster.Api", "EcatMaster.Samples"];

    private readonly MotorSettings _settings;
    private readonly Action _saveSettings;
    private readonly AppLog _log;
    private readonly HeadInterlock _headInterlock;
    private readonly DispatcherTimer _timer;
    private readonly IRelayCommand[] _commands;
    private IEtherCatMaster? _master;

    public ObservableCollection<NetworkAdapter> Adapters { get; } = new();
    public ObservableCollection<AxisRowViewModel> Axes { get; } = new();
    public ObservableCollection<IoModuleViewModel> IoModules { get; } = new();
    public ObservableCollection<InterlockRowViewModel> Interlocks { get; } = new();
    public HomingViewModel Homing { get; }
    public string[] UnitModes { get; } = ["um", "step"];

    /// <summary>soemshim.dll 과 Npcap 을 쓸 수 있는가. 아니면 시뮬레이션만 된다.</summary>
    public bool NativeAvailable { get; }

    [ObservableProperty] private NetworkAdapter? _selectedAdapter;
    [ObservableProperty] private bool _useSimulation;
    [ObservableProperty] private int _axisCount;
    [ObservableProperty] private int _cycleTimeUs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditConnection))]
    [NotifyPropertyChangedFor(nameof(CanControlAxis))]
    private bool _isConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditConnection))]
    private bool _isBusy;

    [ObservableProperty] private string _connectionText = "연결 안 됨";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _interlockText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanControlAxis))]
    private AxisRowViewModel? _selectedAxis;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PosUnitLabel))]
    [NotifyPropertyChangedFor(nameof(VelUnitLabel))]
    [NotifyPropertyChangedFor(nameof(AccUnitLabel))]
    private string _selectedUnit;

    [ObservableProperty] private double _leadUm;
    [ObservableProperty] private double _targetPosition;
    [ObservableProperty] private double _velocity;
    [ObservableProperty] private double _acceleration;
    [ObservableProperty] private double _deceleration;
    [ObservableProperty] private double _jogVelocity;

    public bool CanEditConnection => !IsConnected && !IsBusy;
    public bool CanControlAxis => IsConnected && SelectedAxis is not null;
    public string PosUnitLabel => SelectedUnit == "um" ? "µm" : "step";
    public string VelUnitLabel => SelectedUnit == "um" ? "µm/s" : "Hz";
    public string AccUnitLabel => SelectedUnit == "um" ? "µm/s²" : "step/s²";
    public bool IsAnyMoving => _master?.Axes.Any(a => a.IsMotionActive) == true;

    /// <summary>연결된 마스터. 없으면 null.</summary>
    public IEtherCatMaster? Master => _master;

    /// <summary>이 축들 중 하나라도 움직이는가. 정지 명령 뒤 감속하는 동안도 움직이는 것으로 본다.</summary>
    public bool IsAnyMovingOf(IReadOnlyList<int> axisIds) =>
        _master?.Axes.Any(a => axisIds.Contains(a.Id) && MotorStage.IsMoving(a)) == true;

    public IAsyncRelayCommand ConnectCommand { get; }
    public IAsyncRelayCommand DisconnectCommand { get; }
    public IRelayCommand RefreshAdaptersCommand { get; }
    public IRelayCommand EnableAllCommand { get; }
    public IRelayCommand DisableAllCommand { get; }
    public IRelayCommand FaultResetAllCommand { get; }
    public IRelayCommand HaltAllCommand { get; }
    public IRelayCommand QuickStopAllCommand { get; }
    public IRelayCommand EnableCommand { get; }
    public IRelayCommand DisableCommand { get; }
    public IRelayCommand FaultResetCommand { get; }
    public IRelayCommand MoveAbsoluteCommand { get; }
    public IRelayCommand MoveRelativeCommand { get; }
    public IRelayCommand JogPlusCommand { get; }
    public IRelayCommand JogMinusCommand { get; }
    public IRelayCommand HaltCommand { get; }
    public IRelayCommand QuickStopCommand { get; }
    public IRelayCommand HomeCommand { get; }

    public MotorViewModel(MotorSettings settings, Action saveSettings, AppLog log, HeadInterlock headInterlock)
    {
        _settings = settings;
        _saveSettings = saveSettings;
        _log = log;
        _headInterlock = headInterlock;

        _axisCount = settings.AxisCount;
        _cycleTimeUs = settings.CycleTimeUs;
        _selectedUnit = UnitModes.Contains(settings.Unit) ? settings.Unit : "um";
        _leadUm = settings.LeadUm > 0 ? settings.LeadUm : 10_000;
        _targetPosition = settings.TargetPosition;
        _velocity = settings.Velocity;
        _acceleration = settings.Acceleration;
        _deceleration = settings.Deceleration;
        _jogVelocity = settings.JogVelocity;

        Homing = new HomingViewModel(log.WriteMotor, GetSavedHoming, SaveHoming);

        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => CanEditConnection);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, () => IsConnected && !IsBusy);
        RefreshAdaptersCommand = new RelayCommand(RefreshAdapters, () => CanEditConnection && NativeAvailable);

        EnableAllCommand = AllCmd("전체 서보 온", m => m.EnableAll());
        DisableAllCommand = AllCmd("전체 서보 오프", m => m.DisableAll());
        FaultResetAllCommand = AllCmd("전체 알람 리셋", m => m.FaultResetAll());
        HaltAllCommand = AllCmd("전체 축 정지", m => m.StopAll(false));
        QuickStopAllCommand = AllCmd("전체 축 급정지", m => m.StopAll(true));

        EnableCommand = AxisCmd(_ => new AxisCommand(AxisCommandKind.Enable));
        DisableCommand = AxisCmd(_ => new AxisCommand(AxisCommandKind.Disable));
        FaultResetCommand = AxisCmd(_ => new AxisCommand(AxisCommandKind.FaultReset));
        MoveAbsoluteCommand = AxisCmd(a => a.MakeMove(false, TargetPosition, Velocity, Acceleration, Deceleration));
        MoveRelativeCommand = AxisCmd(a => a.MakeMove(true, TargetPosition, Velocity, Acceleration, Deceleration));
        JogPlusCommand = AxisCmd(a => a.MakeJog(Math.Abs(JogVelocity), Acceleration, Deceleration));
        JogMinusCommand = AxisCmd(a => a.MakeJog(-Math.Abs(JogVelocity), Acceleration, Deceleration));
        HaltCommand = AxisCmd(_ => new AxisCommand(AxisCommandKind.Halt));
        QuickStopCommand = AxisCmd(_ => new AxisCommand(AxisCommandKind.QuickStop));
        HomeCommand = AxisCmd(_ => new AxisCommand(AxisCommandKind.Home));

        _commands =
        [
            ConnectCommand, DisconnectCommand, RefreshAdaptersCommand, EnableAllCommand, DisableAllCommand, FaultResetAllCommand,
            HaltAllCommand, QuickStopAllCommand, EnableCommand, DisableCommand, FaultResetCommand, MoveAbsoluteCommand,
            MoveRelativeCommand, JogPlusCommand, JogMinusCommand, HaltCommand, QuickStopCommand, HomeCommand,
        ];

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => Refresh();

        NativeAvailable = SoemAdapters.IsNativeAvailable(out var error);
        _useSimulation = settings.UseSimulation || !NativeAvailable;
        if (NativeAvailable) RefreshAdapters();
        else _log.LogWarning($"SOEM 을 쓸 수 없어 모터는 시뮬레이션만 됩니다. {SoemAdapters.NpcapStatus} ({error})", Source);
    }

    // ── 명령 ──

    private RelayCommand AllCmd(string name, Action<IEtherCatMaster> action) => new(() =>
    {
        if (_master is not { } master) return;
        action(master);
        _log.LogInfo(name, Source);
    }, () => IsConnected);

    private RelayCommand AxisCmd(Func<Axis, AxisCommand> factory) => new(() =>
    {
        if (SelectedAxis?.Axis is not { } axis) return;
        var cmd = factory(axis);
        bool guarded = HeadInterlock.GuardedAxes.Contains(axis.Id) && cmd.Kind is AxisCommandKind.MoveAbsolute
            or AxisCommandKind.MoveRelative or AxisCommandKind.Jog or AxisCommandKind.Home;
        if (!guarded) axis.Submit(cmd);
        else if (_headInterlock.TryStartAxis(() => axis.Submit(cmd)) is { } reason)
        {
            _log.LogError($"[{axis.Name}] {cmd.Kind} 을 막았습니다: {reason}", Source);
            return;
        }
        string unit = axis.Mechanics.UnitName;
        _log.LogInfo($"[{axis.Name}] {cmd.Kind}" + cmd.Kind switch
        {
            AxisCommandKind.MoveAbsolute or AxisCommandKind.MoveRelative => $" {TargetPosition} {unit} → {cmd.Position} step, 속도 {(cmd.Velocity > 0 ? cmd.Velocity : axis.Defaults.Velocity)} Hz",
            AxisCommandKind.Jog => $" {cmd.TargetVelocity} Hz",
            _ => "",
        }, Source);
    }, () => CanControlAxis);

    /// <summary>모든 축 감속 정지(서보 유지). 연결 중이 아니면 할 일이 없다.</summary>
    public void HaltAll() => _master?.StopAll(false);

    private void NotifyCommands()
    {
        foreach (var command in _commands) command.NotifyCanExecuteChanged();
    }

    partial void OnIsConnectedChanged(bool value) => NotifyCommands();
    partial void OnIsBusyChanged(bool value) => NotifyCommands();

    partial void OnSelectedAxisChanged(AxisRowViewModel? value)
    {
        Homing.SetAxis(_master, value?.Axis);
        NotifyCommands();
    }

    partial void OnSelectedUnitChanged(string value)
    {
        // 입력 칸의 숫자는 그대로 두므로 같은 숫자가 다른 거리가 된다. 로그로 알린다.
        ApplyUnit();
        Homing.OnUnitChanged();
        _log.LogWarning($"모터 단위를 {value} 로 바꿨습니다. 목표 · 속도 칸의 숫자를 확인하세요.", Source);
    }

    private void ApplyUnit()
    {
        if (_master is null) return;
        var unit = SelectedUnit == "um" ? UserUnit.Um : UserUnit.Step;
        foreach (var axis in _master.Axes) axis.Mechanics.Unit = unit;
    }

    // ── 연결 ──

    private void RefreshAdapters()
    {
        string? wanted = SelectedAdapter?.Name ?? _settings.AdapterName;
        Adapters.Clear();
        try
        {
            foreach (var adapter in SoemAdapters.List()) Adapters.Add(adapter);
        }
        catch (Exception ex)
        {
            _log.LogError($"NIC 목록을 읽지 못했습니다: {ex.Message}", Source);
        }

        // 저장된 NIC 가 없으면 고르지 않은 채로 둔다. 아무 NIC 나 잡으면 엉뚱한 망에 프레임을 보낸다.
        SelectedAdapter = Adapters.FirstOrDefault(a => a.Name == wanted);
    }

    private async Task ConnectAsync()
    {
        if (!UseSimulation && SelectedAdapter is null)
        {
            _log.LogError("EtherCAT NIC 를 먼저 고르세요.", Source);
            return;
        }
        if (!UseSimulation && FindOtherMaster() is { } other &&
            MessageBox.Show($"{other} 가 실행 중입니다. 같은 NIC 에 마스터가 둘이면 드라이브가 오동작할 수 있습니다.\n{other} 의 연결을 끊었으면 '예'를 누르세요.",
                "모터 연결", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        IsBusy = true;
        ConnectionText = "연결 중…";
        StoreSettings();
        IEtherCatMaster? master = null;
        try
        {
            // 인터록이 이 파일에 있으므로, 읽지 못하면 다른 규칙으로 움직이지 않고 연결을 그만둔다.
            var devices = DeviceConfigFile.LoadOrCreateDefault(out var configError);
            if (configError is not null) throw new InvalidOperationException(configError.Replace(" (기본 구성 사용)", ""));

            var masterOptions = new MasterOptions
            {
                Mode = UseSimulation ? "Simulated" : "Soem",
                Interface = SelectedAdapter?.Name ?? "",
                CycleTimeUs = CycleTimeUs,
                AxisCount = AxisCount,
                RemapPdo = _settings.RemapPdo,
                WriteOptionCodes = false,
                CpuCore = _settings.CpuCore,
                DcSyncOffsetNs = Math.Max(0, _settings.DcSyncOffsetUs) * 1000,
                SyncErrorCounterLimit = _settings.SyncErrorCounterLimit > 0 ? _settings.SyncErrorCounterLimit : null,
                RealtimePriority = 80,
                Defaults = new MotionDefaults { UseDriveValues = true },
                Units = new UnitOptions { Mode = SelectedUnit, DefaultLeadUm = LeadUm },
            };
            devices.ApplyTo(masterOptions);

            var options = Options.Create(masterOptions);
            master = UseSimulation
                ? new SimulatedMaster(options, new UiLogger<SimulatedMaster>(_log.WriteMotor))
                : new SoemMaster(options, new UiLogger<SoemMaster>(_log.WriteMotor));

            if (await master.TryStartAsync(CancellationToken.None) is { } startError)
                throw new InvalidOperationException(startError);

            _master = master;
            foreach (var axis in master.Axes) Axes.Add(new AxisRowViewModel(axis));
            foreach (var io in master.IoModules) IoModules.Add(new IoModuleViewModel(io, master, (_, _) => { }));
            IsConnected = true;
            SelectedAxis = Axes.FirstOrDefault();
            ConnectionText = UseSimulation ? "시뮬레이션 연결됨" : "연결됨";
            KeepAwake.Set(true);
            _log.LogInfo($"{ConnectionText}: 축 {Axes.Count}개, IO 모듈 {IoModules.Count}개, 인터록 {master.GetInterlocks().Count}개 ({DeviceConfigFile.PathOnDisk})", Source);
            _timer.Start();
            Refresh();
        }
        catch (Exception ex)
        {
            _log.LogError($"연결 실패: {ex.Message}", Source);
            (master as IDisposable)?.Dispose();
            ClearConnection();
            ConnectionText = "연결 실패";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string? FindOtherMaster()
    {
        foreach (string name in OtherMasters)
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var process in processes) process.Dispose();
            if (processes.Length > 0) return name;
        }
        return null;
    }

    private async Task DisconnectAsync()
    {
        if (_master is not { } master) return;
        IsBusy = true;
        try
        {
            _timer.Stop();
            master.StopAll(false);
            await Task.Delay(50); // 정지 명령이 드라이브까지 나갈 몇 사이클
            await master.StopAsync(CancellationToken.None);
            (master as IDisposable)?.Dispose();
            _log.LogInfo("연결 해제", Source);
        }
        catch (Exception ex)
        {
            _log.LogError($"연결 해제 중 오류: {ex.Message}", Source);
        }
        finally
        {
            ClearConnection();
            ConnectionText = "연결 안 됨";
            IsBusy = false;
        }
    }

    private void ClearConnection()
    {
        _timer.Stop();
        _master = null;
        SelectedAxis = null;
        Axes.Clear();
        IoModules.Clear();
        Interlocks.Clear();
        StatusText = "";
        InterlockText = "";
        IsConnected = false;
        KeepAwake.Set(false);
    }

    public async Task ShutdownAsync()
    {
        StoreSettings();
        await DisconnectAsync();
    }

    private void StoreSettings()
    {
        _settings.UseSimulation = UseSimulation;
        _settings.AdapterName = SelectedAdapter?.Name ?? _settings.AdapterName;
        _settings.AxisCount = AxisCount;
        _settings.CycleTimeUs = CycleTimeUs;
        _settings.Unit = SelectedUnit;
        _settings.LeadUm = LeadUm;
        _settings.TargetPosition = TargetPosition;
        _settings.Velocity = Velocity;
        _settings.Acceleration = Acceleration;
        _settings.Deceleration = Deceleration;
        _settings.JogVelocity = JogVelocity;
        _saveSettings();
    }

    // ── 100 ms 갱신 ──

    private void Refresh()
    {
        if (_master is not { } master) return;

        if (_headInterlock.GetHaltReason() is { } reason)
        {
            bool halted = false;
            foreach (var axis in master.Axes.Where(a => HeadInterlock.GuardedAxes.Contains(a.Id) && a.IsMotionActive))
            {
                axis.Submit(new AxisCommand(AxisCommandKind.Halt));
                halted = true;
            }
            if (halted) _log.LogError($"축 {string.Join("·", HeadInterlock.GuardedAxes)} 을 세웠습니다: {reason}", Source);
        }

        foreach (var row in Axes) row.Update();
        foreach (var io in IoModules) io.Update();
        Homing.Refresh();

        var status = master.GetStatus();
        StatusText = $"{(status.CycleAlive ? "사이클 정상" : "사이클 정지")} · {status.CyclesPerSecond:F0}/s · WKC {status.LastWkc}/{status.ExpectedWkc} · 최대 지터 {status.MaxJitterUs / 1000:F2} ms"
                     + (status.LastError is null ? "" : $" · {status.LastError}");

        var interlocks = master.GetInterlocks();
        if (interlocks.Count != Interlocks.Count)
        {
            Interlocks.Clear();
            foreach (var interlock in interlocks) Interlocks.Add(new InterlockRowViewModel(interlock, (_, _) => { }));
        }
        else
        {
            for (int i = 0; i < interlocks.Count; i++) Interlocks[i].Update(interlocks[i]);
        }

        var active = interlocks.Where(i => i.Active).Select(i => i.Message ?? i.Name).ToList();
        int disabled = interlocks.Count(i => !i.Enabled);
        InterlockText = string.Join("  ·  ", new[]
        {
            active.Count > 0 ? $"인터록 활성: {string.Join(", ", active)}" : "",
            disabled > 0 ? $"인터록 {disabled}개 해제 중" : "",
        }.Where(text => text.Length > 0));

        NotifyCommands();
    }

    // ── 원점 설정 (devices.json 은 EcatMaster 와 함께 쓰므로 그때그때 다시 읽는다) ──

    private HomingOptions? _savedHoming;
    private int _savedHomingAxis = -1;

    private HomingOptions? GetSavedHoming(int axisId)
    {
        // 화면 갱신마다 불리므로 축이 바뀔 때만 파일을 읽는다.
        if (_savedHomingAxis == axisId) return _savedHoming;
        var devices = DeviceConfigFile.LoadOrCreateDefault(out var error);
        _savedHoming = error is null ? devices.GetAxisHoming(axisId) : null;
        _savedHomingAxis = axisId;
        return _savedHoming;
    }

    private bool SaveHoming(int axisId, HomingOptions? homing)
    {
        var devices = DeviceConfigFile.LoadOrCreateDefault(out var error);
        if (error is not null)
        {
            // 이대로 저장하면 기본 구성이 사용자의 별칭 · 인터록을 덮어쓴다.
            _log.LogError($"원점 설정을 저장하지 않았습니다: {error}", Source);
            return false;
        }

        devices.SetAxisHoming(axisId, homing);
        if (!devices.Save()) return false;
        _savedHomingAxis = axisId;
        _savedHoming = homing;
        return true;
    }
}
