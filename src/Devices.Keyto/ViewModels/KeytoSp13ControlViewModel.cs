using BioCore.Services;
using BioCore.ViewModels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pipette.Keyto.Models;
using Pipette.Keyto.Transport;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO.Ports;
using System.Windows.Threading;

namespace Pipette.Keyto.ViewModels;

/// <summary>채널 하나의 선택 · 상태 · 그림 좌표.</summary>
public sealed partial class KeytoSp13ChannelViewModel : ObservableObject
{
    public KeytoSp13ChannelViewModel(int channel) => Channel = channel;

    /// <summary>채널 번호(1부터)</summary>
    public int Channel { get; }

    /// <summary>동작 · 레지스터 명령의 대상인가.</summary>
    [ObservableProperty] private bool _isSelected = true;

    [ObservableProperty] private string _adpStatusText = "-";
    [ObservableProperty] private string _zStatusText = "-";
    [ObservableProperty] private bool _tipPresent;
    [ObservableProperty] private bool _liquidDetected;
    [ObservableProperty] private string _pressureText = "-";
    [ObservableProperty] private int _zUm;
    [ObservableProperty] private double _volumeUl;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isError;

    // 헤드 그림 좌표(모듈 좌표, 1 px = 1 mm). KeytoSp13ControlViewModel 이 간격 · Z 위치 · 용량에서 계산해 넣는다.
    // X 는 채널 칸(폭 9)의 왼쪽, BodyTop 은 SP13 몸체의 위 끝, LiquidHeight 는 팁 안 채움 높이다.
    [ObservableProperty] private double _x;
    [ObservableProperty] private double _bodyTop;
    [ObservableProperty] private double _liquidHeight;
}

/// <summary>헤드 그림 Z 눈금자의 눈금 하나(모듈 좌표의 높이와 글자).</summary>
public sealed record KeytoSp13ZTick(double Y, string Label);

/// <summary>팁 종류 선택지 하나.</summary>
public sealed record KeytoSp13TipOption(KeytoSp13TipType Type, string Name)
{
    /// <summary>콤보박스에 고른 항목을 표시할 때 쓴다(앱 테마가 DisplayMemberPath 를 반영하지 않는다).</summary>
    public override string ToString() => Name;
}

/// <summary>레지스터 표의 한 줄.</summary>
public sealed partial class KeytoSp13RegisterRowViewModel : ObservableObject
{
    public KeytoSp13RegisterRowViewModel(KeytoSp13RegisterDefinition definition)
    {
        Definition = definition;
        AddressText = definition.Target == KeytoSp13RegisterTarget.System
            ? $"R{definition.SubIndex}"
            : $"0x{definition.Index:X4}.{definition.SubIndex}";
        AccessText = (definition.CanRead ? "R" : "") + (definition.CanWrite ? "W" : "") + (definition.Retained ? " · 저장" : "");
        RangeText = definition.Min is long min && definition.Max is long max ? $"{min}~{max}" : "";
    }

    public KeytoSp13RegisterDefinition Definition { get; }
    public string AddressText { get; }
    public string AccessText { get; }
    public string RangeText { get; }
    public string Name => Definition.Name;
    public string Unit => Definition.Unit;
    public string Description => Definition.Description;
    public bool CanWrite => Definition.CanWrite;

    /// <summary>마지막으로 읽은 값. 노드 레지스터는 "채널:값" 을 이어 적는다.</summary>
    [ObservableProperty] private string _valueText = string.Empty;

    /// <summary>쓸 값(10진수, 0x 로 시작하면 16진수).</summary>
    [ObservableProperty] private string _writeText = string.Empty;

    /// <summary>불러온 백업 파일의 값. 노드 레지스터는 "채널:값" 을 이어 적는다.</summary>
    [ObservableProperty] private string _backupText = string.Empty;

    /// <summary>[기기와 비교] 결과: 같음, 또는 값이 다른 채널.</summary>
    [ObservableProperty] private string _diffText = string.Empty;
}

/// <summary>
/// Keyto SP13 다채널 헤드 제어 화면. 연결 · 초기화 · Z · 간격 · 팁 · 흡인/토출 · 액면 감지를 컴포넌트에 직접 명령하고,
/// 주기적으로 상태를 읽어 채널 표와 헤드 그림에 보이며, 레지스터를 읽고 쓴다.
/// 화면 단위는 µm · µm/s · µL · µL/s 로 컴포넌트와 같다. 헤드 그림만 mm 좌표로 그린다.
/// 모듈 Task 를 거치지 않는 수동 조작이므로 갠트리 위치 · 덱 간섭은 조작하는 사람이 확인한다.
/// </summary>
public sealed partial class KeytoSp13ControlViewModel : ViewModelBase // 레지스터 백업은 KeytoSp13ControlViewModel.Backup.cs
{
    // ── 헤드 그림 치수 ──
    // Keyto 도면 116.212063-00(XD8-12-HSZ-SP13-C2)의 정면도를 1 px = 1 mm 로 그린다.
    // 좌표 원점은 모듈 외곽(342 × 330.5 mm)의 왼쪽 위이고, 고정 부품의 좌표는 뷰(XAML)에 같은 기준으로 적혀 있다.
    private const double ModuleWidthMm = 342;
    private const double ModuleHeightMm = 330.5;
    /// <summary>채널 묶음의 가로 중심. 9 mm 간격에서 1번 162.5 · 8번 225.5(오른쪽 끝에서 116.5)의 가운데다. 간격은 이 중심에서 양쪽으로 벌어지게 그린다.</summary>
    private const double ChannelGroupCenterMm = 194;
    private const double ChannelCellWidthMm = 9;
    /// <summary>Z 0 에서 노즐 끝의 높이. 도면의 Zero Position 은 모듈 바닥에서 52.5 mm 위다.</summary>
    private const double NozzleZeroYMm = ModuleHeightMm - 52.5;
    /// <summary>뷰의 SP13 그림에서 몸체 위 끝부터 노즐 끝까지(몸체 118 + 목 14 + 노즐 14).</summary>
    private const double CarriageHeightMm = 146;
    /// <summary>뷰의 팁 그림 길이(60)와, 그중 노즐 끝 아래로 나오는 길이.</summary>
    private const double TipHeightPx = 60;
    private const double TipBelowNozzleMm = 52;
    private const double ZStrokeMm = 180;
    private const double DefaultSpacingMm = 9;
    private const double DrawingMarginLeft = 45;
    private const double DrawingMarginTop = 24;
    private const double DrawingMarginRight = 8;
    private const double DrawingMarginBottom = 20;

    private const int PollIntervalMs = 400;
    private const int PollBackoffTicks = 5;
    private const int MotionTimeoutMs = 30000;

    /// <summary>화면에서 실행한 동작의 시작 · 결과를 남길 때 쓰는 로그 출처.</summary>
    private const string LogPublisher = "SP13 화면";

    private readonly IKeytoSp13MultiChannelPipette _pipette;
    private readonly KeytoSp13MultiChannelSettings? _settings;
    private readonly DispatcherTimer _pollTimer;
    private bool _pollRunning;
    private int _pollSkip;

    public ObservableCollection<KeytoSp13ChannelViewModel> Channels { get; } = new();
    public ObservableCollection<KeytoSp13RegisterRowViewModel> RegisterRows { get; } = new();

    /// <summary>시퀀스 탭.</summary>
    public KeytoSp13SequenceViewModel Sequence { get; }

    public IReadOnlyList<KeytoSp13RegisterTarget> RegisterTargets { get; } = Enum.GetValues<KeytoSp13RegisterTarget>();
    public IReadOnlyList<KeytoSp13LldMode> LldModes { get; } = Enum.GetValues<KeytoSp13LldMode>();

    public IReadOnlyList<KeytoSp13TipOption> TipOptions { get; } = new KeytoSp13TipOption[]
    {
        new(KeytoSp13TipType.Tip1000, "1000 µL (1 mL)"),
        new(KeytoSp13TipType.Tip200, "200 µL"),
        new(KeytoSp13TipType.Tip50, "50 µL"),
    };

    /// <summary>헤드 그림 영역 크기(px). 간격 최대 · Z 행정 최대에서도 그림이 들어가는 크기다.</summary>
    public double DrawingWidth { get; } = DrawingMarginLeft + ModuleWidthMm + DrawingMarginRight;
    public double DrawingHeight { get; } = DrawingMarginTop + NozzleZeroYMm + ZStrokeMm + TipBelowNozzleMm + DrawingMarginBottom;

    /// <summary>헤드 그림 안에서 모듈 좌표 원점(외곽의 왼쪽 위)이 놓이는 자리(px).</summary>
    public double DrawingOriginX => DrawingMarginLeft;
    public double DrawingOriginY => DrawingMarginTop;

    /// <summary>모듈 좌표에서 Z 0 과 행정 끝일 때 노즐 끝의 높이, 그 사이 길이. Z 눈금자에 쓴다.</summary>
    public double DrawingZTop => NozzleZeroYMm;
    public double DrawingZBottom => NozzleZeroYMm + ZStrokeMm;
    public double DrawingZLength => ZStrokeMm;

    /// <summary>Z 눈금자의 눈금(30 mm 마다).</summary>
    public IReadOnlyList<KeytoSp13ZTick> ZTicks { get; } = Enumerable.Range(0, (int)(ZStrokeMm / 30) + 1)
        .Select(i => new KeytoSp13ZTick(NozzleZeroYMm + i * 30, i == 0 ? "Z 0" : (i * 30000).ToString(CultureInfo.InvariantCulture)))
        .ToArray();

    /// <summary>간격 치수선(1번 ~ 마지막 채널 중심)의 왼쪽 끝 · 길이 · 글자.</summary>
    [ObservableProperty] private double _pitchDimLeft;
    [ObservableProperty] private double _pitchDimWidth;
    [ObservableProperty] private string _pitchDimText = string.Empty;

    /// <summary>화면에서 설정(포트 · 팁 종류 · 액면 감지 방식 · PLLD 속도)을 바꿨다. 저장은 이 화면을 띄운 쪽이 한다.</summary>
    public event EventHandler? SettingsChanged;

    /// <summary>시퀀스 실행기가 액면 감지 결과를 남길 로거.</summary>
    internal ILoggerService? Logger => _loggerService;

    /// <summary>이 PC 의 직렬 포트 이름. [포트 새로 고침] 으로 다시 읽는다.</summary>
    public ObservableCollection<string> PortNames { get; } = new();

    // ── 연결 · 상태 ──
    /// <summary>스프레더가 물린 직렬 포트. 연결돼 있지 않을 때만 바꾼다.</summary>
    [ObservableProperty] private string _portName = string.Empty;
    [ObservableProperty] private string _portText = string.Empty;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isStopped;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _canOperate;
    [ObservableProperty] private string _systemStatusText = "-";
    [ObservableProperty] private string _spreaderStatusText = "-";
    [ObservableProperty] private int _spacingUm = (int)(DefaultSpacingMm * 1000);
    [ObservableProperty] private string _lastResult = "연결되지 않음";

    // ── Z 축 ──
    [ObservableProperty] private int _zTargetUm = 0;
    [ObservableProperty] private int _zVelocityUmS = 50000;
    [ObservableProperty] private int _zStepUm = 5000;

    // ── 간격 ──
    [ObservableProperty] private int _spacingTargetUm = (int)(DefaultSpacingMm * 1000);
    [ObservableProperty] private int _spacingVelocityUmS = 10000;

    // ── 팁 ──
    [ObservableProperty] private int _pickupVelocityUmS = 40000;
    [ObservableProperty] private int _pickupPercent = 60;
    [ObservableProperty] private int _ejectVelocity = 500;

    // ── 팁 종류 · 용량 상한 ──
    [ObservableProperty] private KeytoSp13TipOption _selectedTip;

    /// <summary>고른 팁으로 한 채널이 담을 수 있는 최대 용량(µL). 흡인 명령은 이 값을 넘기지 않는다.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumeRangeText))]
    private int _maxVolumeUl;

    /// <summary>용량 칸의 툴팁.</summary>
    public string VolumeRangeText => $"범위: 1 ~ {MaxVolumeUl} µL ({SelectedTip.Name} 팁)";

    /// <summary>간격 칸의 툴팁. 설정의 최소 ~ 최대 간격이다.</summary>
    public string SpacingRangeText => _settings == null
        ? KeytoSp13ParameterRanges.Spacing
        : $"범위: {_settings.MinSpacingUm} ~ {_settings.MaxSpacingUm} µm";

    // ── 흡인 · 토출 ──
    [ObservableProperty] private int _volumeUl = 100;
    [ObservableProperty] private int _aspirateVelocity = 100;
    [ObservableProperty] private int _dispenseVelocity = 100;
    [ObservableProperty] private int _cutoffVelocity = 10;
    [ObservableProperty] private int _reAspirateRaw = 0;
    [ObservableProperty] private int _mixCycles = 3;
    [ObservableProperty] private int _antiDropletVelocity = 200;
    [ObservableProperty] private int _antiDropletMaxAdjust = 50;

    // ── 액면 감지 ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPressureLld))]
    private KeytoSp13LldMode _lldMode;

    /// <summary>압력식 액면 감지인가. PLLD 속도와 공기 선흡인은 압력식에서만 쓰이므로 정전용량식이면 그 칸을 막는다.</summary>
    public bool IsPressureLld => LldMode == KeytoSp13LldMode.Pressure;
    [ObservableProperty] private int _plldVelocity = -10;
    [ObservableProperty] private int _lldTargetZUm = 100000;
    [ObservableProperty] private int _lldApproachVelocityUmS = 50000;
    [ObservableProperty] private int _lldDetectVelocityUmS = 5000;
    [ObservableProperty] private int _lldDepthUm = 20000;
    [ObservableProperty] private bool _lldPreAspirateAir = true;
    [ObservableProperty] private int _lldFollowUm = 2000;
    [ObservableProperty] private string _lldResultText = string.Empty;

    // ── 스크립트 · 레지스터 ──
    [ObservableProperty] private string _scriptText = string.Empty;
    [ObservableProperty] private string _nodesText = string.Empty;
    [ObservableProperty] private KeytoSp13RegisterTarget _selectedRegisterTarget = KeytoSp13RegisterTarget.Adp;
    [ObservableProperty] private KeytoSp13RegisterRowViewModel? _selectedRegisterRow;
    [ObservableProperty] private string _customIndexHex = "2000";
    [ObservableProperty] private int _customSubIndex = 1;
    [ObservableProperty] private string _customValueText = string.Empty;
    [ObservableProperty] private string _customResultText = string.Empty;

    public KeytoSp13ControlViewModel(IKeytoSp13MultiChannelPipette pipette, ILoggerService loggerService) : base(loggerService)
    {
        _pipette = pipette ?? throw new ArgumentNullException(nameof(pipette));
        _settings = pipette.Settings as KeytoSp13MultiChannelSettings;

        for (int i = 0; i < pipette.TipCount; i++)
            Channels.Add(new KeytoSp13ChannelViewModel(i + 1));

        _selectedTip = TipOptions.FirstOrDefault(o => o.Type == pipette.TipType) ?? TipOptions[0];
        _maxVolumeUl = pipette.MaxVolume;
        _volumeUl = Math.Min(_volumeUl, _maxVolumeUl);
        UpdateDrawing();

        if (_settings != null)
        {
            _portName = _settings.PortName;
            PortText = $"{_settings.BaudRate} bps";
            SpacingTargetUm = _settings.MinSpacingUm;
            ZSoftMove = _settings.ZSoftMove;
            ZSoftDistanceUm = _settings.ZSoftDistanceUm;
            ZSoftVelocityUmS = _settings.ZSoftVelocityUm;
        }

        LoadProfile();
        Sequence = new KeytoSp13SequenceViewModel(this);
        RefreshPorts();
        LoadRegisterRows();
        RefreshConnection();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PollIntervalMs) };
        _pollTimer.Tick += OnPollTick;
        _pollTimer.Start();
    }


    // ── 액면 감지 프로파일 ──────────────────────────────────────────────────
    // 액면 감지 값은 지금 고른 팁의 프로파일에 둔다. 칸을 고치면 그 팁의 프로파일에 바로 쓰고, 팁을 바꾸면 그 팁의 값을 불러온다.

    private bool _loadingLldProfile;

    /// <summary>액면 감지 그룹에 보이는 안내: 어느 팁의 값인가.</summary>
    [ObservableProperty] private string _lldProfileTitle = string.Empty;

    private void LoadLldProfile()
    {
        KeytoSp13LldProfile lld = _pipette.TipProfile.Lld;
        _loadingLldProfile = true;
        try
        {
            LldMode = lld.Mode;
            PlldVelocity = lld.PlldVelocity;
            LldTargetZUm = lld.TargetZUm;
            LldDepthUm = lld.DepthUm;
            LldApproachVelocityUmS = lld.ApproachUmS;
            LldDetectVelocityUmS = lld.DetectUmS;
            LldPreAspirateAir = lld.PreAspirateAir;
            LldFollowUm = lld.FollowUm;
        }
        finally
        {
            _loadingLldProfile = false;
        }
        LldProfileTitle = $"{SelectedTip.Name} 팁의 액면 감지 값 — 고치면 이 팁의 프로파일에 바로 저장된다";
    }

    private void SaveLldProfile()
    {
        if (_loadingLldProfile) return;

        KeytoSp13LldProfile lld = _pipette.TipProfile.Lld;
        lld.Mode = LldMode;
        lld.PlldVelocity = PlldVelocity;
        lld.TargetZUm = LldTargetZUm;
        lld.DepthUm = LldDepthUm;
        lld.ApproachUmS = LldApproachVelocityUmS;
        lld.DetectUmS = LldDetectVelocityUmS;
        lld.PreAspirateAir = LldPreAspirateAir;
        lld.FollowUm = LldFollowUm;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnLldModeChanged(KeytoSp13LldMode value) => SaveLldProfile();
    partial void OnPlldVelocityChanged(int value) => SaveLldProfile();
    partial void OnLldTargetZUmChanged(int value) => SaveLldProfile();
    partial void OnLldDepthUmChanged(int value) => SaveLldProfile();
    partial void OnLldApproachVelocityUmSChanged(int value) => SaveLldProfile();
    partial void OnLldDetectVelocityUmSChanged(int value) => SaveLldProfile();
    partial void OnLldPreAspirateAirChanged(bool value) => SaveLldProfile();
    partial void OnLldFollowUmChanged(int value) => SaveLldProfile();

    // Z 저속 출발 · 도착은 컴포넌트 설정 객체에 바로 반영한다. 컴포넌트가 Z 를 움직일 때 이 값을 읽는다.
    /// <summary>Z 이동을 저속 — 요청 속도 — 저속 세 구간으로 나눈다.</summary>
    [ObservableProperty] private bool _zSoftMove;

    /// <summary>저속으로 가는 출발 · 도착 구간의 길이(µm).</summary>
    [ObservableProperty] private int _zSoftDistanceUm = 3000;

    /// <summary>출발 · 도착 구간의 속도(µm/s).</summary>
    [ObservableProperty] private int _zSoftVelocityUmS = 10000;

    partial void OnZSoftMoveChanged(bool value)
    {
        if (_settings == null || _settings.ZSoftMove == value) return;
        _settings.ZSoftMove = value;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnZSoftDistanceUmChanged(int value)
    {
        if (_settings == null || _settings.ZSoftDistanceUm == value) return;
        _settings.ZSoftDistanceUm = value;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnZSoftVelocityUmSChanged(int value)
    {
        if (_settings == null || _settings.ZSoftVelocityUm == value) return;
        _settings.ZSoftVelocityUm = value;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Z 축 가동범위(화면 표시).</summary>
    public string ZRangeText => $"Z 가동범위 0 ~ {(int)(ZStrokeMm * 1000)} µm";

    /// <summary>스프레더 간격 가동범위(화면 표시). 설정의 최소 ~ 최대 간격이다.</summary>
    public string SpacingTravelText => _settings == null
        ? "간격 가동범위 설정 없음"
        : $"간격 가동범위 {_settings.MinSpacingUm} ~ {_settings.MaxSpacingUm} µm";

    // 포트 이름은 다음 [연결] 에서 쓰인다.
    partial void OnPortNameChanged(string value)
    {
        if (_settings == null || string.IsNullOrWhiteSpace(value) || _settings.PortName == value) return;
        _settings.PortName = value.Trim();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RefreshPorts()
    {
        string current = PortName;
        PortNames.Clear();
        foreach (string name in SerialPort.GetPortNames().Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            PortNames.Add(name);
        PortNames.Add(SimulatedSpreaderPort.PortName);
        if (!string.IsNullOrEmpty(current) && !PortNames.Contains(current))
            PortNames.Add(current);
        PortName = current;
    }

    // 팁 종류는 컴포넌트에 바로 반영한다. 컴포넌트의 용량 검사와 화면의 상한이 같은 값을 쓴다.
    partial void OnSelectedTipChanged(KeytoSp13TipOption value)
    {
        if (value == null) return;
        bool changed = _pipette.TipType != value.Type;
        _pipette.TipType = value.Type;
        if (changed) SettingsChanged?.Invoke(this, EventArgs.Empty);
        MaxVolumeUl = _pipette.MaxVolume;
        if (VolumeUl > MaxVolumeUl) VolumeUl = MaxVolumeUl;
        LoadProfile();
        UpdateDrawing();
        LastResult = $"팁 {value.Name} — 채널당 최대 {MaxVolumeUl} µL";
    }

    partial void OnVolumeUlChanged(int value)
    {
        if (value > MaxVolumeUl) VolumeUl = MaxVolumeUl;
        UpdateExPlan();
    }

    /// <summary>
    /// 흡인해도 되는 용량인지 본다. 명령 용량이 팁 상한을 넘거나, 고른 채널에 이미 든 용량(피스톤 위치)에 더하면 넘을 때 막는다.
    /// </summary>
    private bool CheckAspirateVolume(bool[] tips, int volumeUl, string name)
    {
        if (volumeUl < 1 || volumeUl > MaxVolumeUl)
        {
            LastResult = $"{name} 거부: {volumeUl} µL 은(는) {SelectedTip.Name} 팁의 범위 1~{MaxVolumeUl} µL 밖입니다.";
            return false;
        }

        for (int i = 0; i < tips.Length && i < Channels.Count; i++)
        {
            double held = Math.Max(Channels[i].VolumeUl, 0);
            if (tips[i] && held + volumeUl > MaxVolumeUl)
            {
                LastResult = $"{name} 거부: 채널 {i + 1} 에 이미 {held:0.##} µL 이 있어 {volumeUl} µL 을 더하면 {SelectedTip.Name} 팁의 최대 {MaxVolumeUl} µL 을 넘습니다.";
                return false;
            }
        }

        return true;
    }

    partial void OnSelectedRegisterTargetChanged(KeytoSp13RegisterTarget value) => LoadRegisterRows();

    partial void OnIsBusyChanged(bool value) => CanOperate = IsConnected && !value;

    partial void OnIsConnectedChanged(bool value) => CanOperate = value && !IsBusy;

    private void LoadRegisterRows()
    {
        RegisterRows.Clear();
        foreach (var definition in KeytoSp13RegisterCatalog.For(SelectedRegisterTarget))
            RegisterRows.Add(new KeytoSp13RegisterRowViewModel(definition));
        ShowBackupInRows();
        SelectedRegisterRow = RegisterRows.FirstOrDefault();
    }

    private void RefreshConnection()
    {
        IsConnected = _pipette.IsConnected;
        IsStopped = _pipette.IsStopped;
    }

    // ───────────────────────────── 상태 읽기 ─────────────────────────────

    private async void OnPollTick(object? sender, EventArgs e)
    {
        RefreshConnection();
        if (!IsConnected || _pollRunning)
            return;
        if (_pollSkip > 0)
        {
            _pollSkip--;
            return;
        }

        _pollRunning = true;
        try
        {
            KeytoSp13Snapshot? snapshot = await Task.Run(_pipette.ReadSnapshot);
            if (IsDisposed)
                return;

            if (snapshot == null)
            {
                // 응답이 없으면 로그가 쌓이지 않게 몇 주기 쉰다.
                _pollSkip = PollBackoffTicks;
                SystemStatusText = "응답 없음";
                return;
            }

            Apply(snapshot);
        }
        catch (Exception ex)
        {
            _pollSkip = PollBackoffTicks;
            _loggerService?.LogError($"SP13 상태 읽기 오류: {ex.Message}");
        }
        finally
        {
            _pollRunning = false;
        }
    }

    private void Apply(KeytoSp13Snapshot snapshot)
    {
        SystemStatusText = snapshot.SystemStatus is int system
            ? $"{system} {_pipette.DescribeSystemStatus(system)}"
            : "-";
        SpreaderStatusText = snapshot.SpreaderStatus is int spreader
            ? $"{spreader} {_pipette.DescribeStatus(KeytoSp13Node.Spreader, spreader)}"
            : "-";
        if (snapshot.SpacingUm is int spacing && spacing > 0)
            SpacingUm = spacing;

        foreach (var data in snapshot.Channels)
        {
            if (data.Channel < 1 || data.Channel > Channels.Count)
                continue;

            var channel = Channels[data.Channel - 1];
            channel.AdpStatusText = data.AdpStatus is int adp ? $"{adp} {_pipette.DescribeStatus(KeytoSp13Node.Adp, adp)}" : "-";
            channel.ZStatusText = data.ZStatus is int axis ? $"{axis} {_pipette.DescribeStatus(KeytoSp13Node.ZAxis, axis)}" : "-";
            channel.IsBusy = data.AdpStatus == 1 || data.ZStatus == 1;
            channel.IsError = data.AdpStatus >= 10 || data.ZStatus >= 10;
            channel.TipPresent = data.TipPresent == true;
            channel.LiquidDetected = data.LiquidDetected == true;
            channel.PressureText = data.Pressure?.ToString(CultureInfo.InvariantCulture) ?? "-";
            if (data.ZPositionUm is int z) channel.ZUm = z;
            if (data.PistonRaw is int piston) channel.VolumeUl = piston / 100.0;
        }

        UpdateDrawing();
    }

    /// <summary>간격 · Z 위치 · 용량을 헤드 그림 좌표로 바꾼다.</summary>
    private void UpdateDrawing()
    {
        double maxVolume = Math.Max(_pipette.MaxVolume, 1);
        double firstCenter = ChannelGroupCenterMm - (Channels.Count - 1) / 2.0 * (SpacingUm / 1000.0);
        for (int i = 0; i < Channels.Count; i++)
        {
            var channel = Channels[i];
            channel.X = firstCenter + i * (SpacingUm / 1000.0) - ChannelCellWidthMm / 2;
            channel.BodyTop = NozzleZeroYMm - CarriageHeightMm + Math.Clamp(channel.ZUm / 1000.0, 0, ZStrokeMm);
            channel.LiquidHeight = TipHeightPx * Math.Clamp(channel.VolumeUl / maxVolume, 0, 1);
        }

        PitchDimLeft = firstCenter;
        PitchDimWidth = Math.Max((Channels.Count - 1) * (SpacingUm / 1000.0), 0);
        PitchDimText = string.Create(CultureInfo.InvariantCulture, $"{Math.Max(Channels.Count - 1, 0)} × {SpacingUm} µm");
    }

    // ───────────────────────────── 공통 ─────────────────────────────

    private bool[] SelectedTips() => Channels.Select(c => c.IsSelected).ToArray();

    private bool[] AllTips() => Channels.Select(_ => true).ToArray();

    internal IKeytoSp13MultiChannelPipette Pipette => _pipette;

    private static int ToUm(double mm) => (int)Math.Round(mm * 1000);

    /// <summary>명령 하나를 작업 스레드에서 돌린다. 도는 동안 다른 동작 버튼은 막힌다(정지는 항상 된다).</summary>
    internal async Task RunAsync(string name, Func<bool> action)
    {
        if (IsBusy)
            return;

        IsBusy = true;
        LastResult = $"{name} 실행 중…";
        _loggerService?.LogInfo($"{name} 시작", LogPublisher);
        try
        {
            bool ok = await Task.Run(action);
            LastResult = ok ? $"{name} 완료" : $"{name} 실패 — 아래 로그의 오류 줄을 확인하세요";
            if (ok) _loggerService?.LogInfo($"{name} 완료", LogPublisher);
            else _loggerService?.LogError($"{name} 실패", LogPublisher);
        }
        catch (Exception ex)
        {
            LastResult = $"{name} 오류: {ex.Message}";
            _loggerService?.LogError($"{name} 오류: {ex.Message}", LogPublisher);
        }
        finally
        {
            IsBusy = false;
            RefreshConnection();
        }
    }

    [RelayCommand]
    private void SelectAllChannels()
    {
        foreach (var channel in Channels) channel.IsSelected = true;
    }

    [RelayCommand]
    private void SelectNoChannels()
    {
        foreach (var channel in Channels) channel.IsSelected = false;
    }

    // ───────────────────────────── 연결 · 정지 ─────────────────────────────

    [RelayCommand]
    private Task ConnectAsync() => RunAsync("연결", _pipette.Start);

    [RelayCommand]
    private Task DisconnectAsync() => RunAsync("연결 해제", _pipette.End);

    /// <summary>정지는 진행 중인 명령과 상관없이 바로 보낸다.</summary>
    [RelayCommand]
    private async Task StopAsync()
    {
        bool sent = await Task.Run(_pipette.TryStop);
        RefreshConnection();
        if (!sent)
        {
            _loggerService?.LogError("정지 명령이 장치에 모두 전달되지 않았다 — 장치가 아직 움직일 수 있다", LogPublisher);
            LastResult = "정지 실패 — 장치가 아직 움직일 수 있습니다. 비상정지나 전원으로 세우세요";
            return;
        }
        _loggerService?.LogWarning("정지함 — [정지 해제] 를 누르기 전에는 동작 명령을 보내지 않는다", LogPublisher);
        LastResult = "정지함 — 다시 움직이려면 [정지 해제] 뒤 세 장치를 초기화하세요";
    }

    [RelayCommand]
    private void ResetStop()
    {
        _pipette.Reset();
        RefreshConnection();
        _loggerService?.LogInfo("정지 해제", LogPublisher);
        LastResult = "정지 해제 — 세 장치를 초기화한 뒤 동작시키세요";
    }

    [RelayCommand]
    private Task RestartAsync() => RunAsync("소프트웨어 재시작", _pipette.Restart);

    [RelayCommand]
    private Task ClearStatusAsync()
    {
        bool[] tips = SelectedTips();
        return RunAsync("오류 표시 지우기", () => _pipette.ClearNodeStatus(tips));
    }

    [RelayCommand]
    private Task QueryNodesAsync() => RunAsync("노드 조회", () =>
    {
        string? nodes = _pipette.QueryNodes();
        NodesText = nodes ?? "응답 없음";
        return nodes != null;
    });

    // ───────────────────────────── 초기화 ─────────────────────────────

    /// <summary>Z 축을 먼저 올린 뒤 스프레더, 피스톤 순으로 초기화한다.</summary>
    [RelayCommand]
    private Task InitializeAllAsync()
    {
        bool[] all = AllTips();
        return RunAsync("전체 초기화", () =>
            _pipette.InitializeZAxis() && _pipette.WaitZAxisDone(all, MotionTimeoutMs) &&
            _pipette.InitializeSpace() && _pipette.WaitSpaceDone(MotionTimeoutMs) &&
            _pipette.InitializeADP() && _pipette.WaitADPDone(all, MotionTimeoutMs));
    }

    [RelayCommand]
    private Task InitializeZAsync()
    {
        bool[] all = AllTips();
        return RunAsync("Z 축 초기화", () => _pipette.InitializeZAxis() && _pipette.WaitZAxisDone(all, MotionTimeoutMs));
    }

    [RelayCommand]
    private Task InitializeSpreaderAsync()
        => RunAsync("스프레더 초기화", () => _pipette.InitializeSpace() && _pipette.WaitSpaceDone(MotionTimeoutMs));

    [RelayCommand]
    private Task InitializeAdpAsync()
    {
        bool[] all = AllTips();
        return RunAsync("피스톤 초기화", () => _pipette.InitializeADP() && _pipette.WaitADPDone(all, MotionTimeoutMs));
    }

    // ───────────────────────────── Z 축 · 간격 ─────────────────────────────

    [RelayCommand]
    private Task MoveZAsync()
    {
        bool[] tips = SelectedTips();
        int position = ZTargetUm, velocity = ZVelocityUmS;
        return RunAsync($"Z 이동 {ZTargetUm} µm", () =>
            _pipette.MoveZPosition(tips, position, velocity) && _pipette.WaitZAxisDone(tips, MotionTimeoutMs));
    }

    [RelayCommand]
    private Task MoveZUpAsync()
    {
        bool[] tips = SelectedTips();
        int distance = ZStepUm, velocity = ZVelocityUmS;
        return RunAsync($"Z 위로 {ZStepUm} µm", () =>
            _pipette.MoveZUp(tips, distance, velocity, 0) && _pipette.WaitZAxisDone(tips, MotionTimeoutMs));
    }

    [RelayCommand]
    private Task MoveZDownAsync()
    {
        bool[] tips = SelectedTips();
        int distance = ZStepUm, velocity = ZVelocityUmS;
        return RunAsync($"Z 아래로 {ZStepUm} µm", () =>
            _pipette.MoveZDown(tips, distance, velocity, ToUm(ZStrokeMm)) && _pipette.WaitZAxisDone(tips, MotionTimeoutMs));
    }

    /// <summary>Z 축만 세운다. 진행 중인 명령과 상관없이 바로 보낸다.</summary>
    [RelayCommand]
    private async Task StopZAsync()
    {
        bool[] all = AllTips();
        bool ok = await Task.Run(() => _pipette.StopMoveZ(all));
        LastResult = ok ? "Z 축 정지" : "Z 축 정지 실패 — 로그를 확인하세요";
    }

    [RelayCommand]
    private Task SetSpacingAsync()
    {
        int interval = SpacingTargetUm, velocity = SpacingVelocityUmS;
        return RunAsync($"간격 {SpacingTargetUm} µm", () =>
            _pipette.SetPipetteSpacing(interval, velocity) && _pipette.WaitSpaceDone(MotionTimeoutMs));
    }

    // ───────────────────────────── 팁 ─────────────────────────────

    [RelayCommand]
    private Task PickupTipAsync()
    {
        bool[] tips = SelectedTips();
        int velocity = PickupVelocityUmS, percent = PickupPercent;
        return RunAsync("팁 장착", () =>
            _pipette.PickupTip(tips, velocity, ToUm(ZStrokeMm), percent) && _pipette.WaitZAxisDone(tips, MotionTimeoutMs));
    }

    [RelayCommand]
    private Task EjectTipAsync()
    {
        bool[] tips = SelectedTips();
        int velocity = EjectVelocity;
        return RunAsync("팁 배출", () => _pipette.EjectTip(tips, velocity) && _pipette.WaitADPDone(tips, MotionTimeoutMs));
    }

    // ───────────────────────────── 흡인 · 토출 ─────────────────────────────

    [RelayCommand]
    private Task AspirateAsync()
    {
        bool[] tips = SelectedTips();
        int volume = VolumeUl, velocity = AspirateVelocity, cutoff = CutoffVelocity;
        if (!CheckAspirateVolume(tips, volume, "흡인"))
            return Task.CompletedTask;
        return RunAsync($"흡인 {volume} µL", () =>
            _pipette.Aspirate(tips, volume, velocity, cutoff) && _pipette.WaitADPDone(tips, MotionTimeoutMs));
    }

    [RelayCommand]
    private Task DispenseAsync()
    {
        bool[] tips = SelectedTips();
        int volume = VolumeUl, velocity = DispenseVelocity, cutoff = CutoffVelocity, reAspirate = ReAspirateRaw;
        return RunAsync($"토출 {volume} µL", () =>
            _pipette.Dispense(tips, volume, velocity, cutoff, reAspirate) && _pipette.WaitADPDone(tips, MotionTimeoutMs));
    }

    [RelayCommand]
    private Task WasteLiquidAsync()
    {
        bool[] tips = SelectedTips();
        int velocity = DispenseVelocity, cutoff = CutoffVelocity;
        return RunAsync("전량 토출", () =>
            _pipette.WasteLiquid(tips, velocity, cutoff) && _pipette.WaitADPDone(tips, MotionTimeoutMs));
    }

    /// <summary>같은 자리에서 흡인 · 토출을 되풀이한다.</summary>
    [RelayCommand]
    private Task MixAsync()
    {
        bool[] tips = SelectedTips();
        int volume = VolumeUl, aspirate = AspirateVelocity, dispense = DispenseVelocity, cutoff = CutoffVelocity, cycles = MixCycles;
        if (!CheckAspirateVolume(tips, volume, "혼합"))
            return Task.CompletedTask;
        return RunAsync($"혼합 {volume} µL × {cycles}", () =>
        {
            for (int i = 0; i < cycles; i++)
            {
                if (!_pipette.Aspirate(tips, volume, aspirate, cutoff) || !_pipette.WaitADPDone(tips, MotionTimeoutMs) ||
                    !_pipette.Dispense(tips, volume, dispense, cutoff) || !_pipette.WaitADPDone(tips, MotionTimeoutMs))
                    return false;
            }
            return cycles > 0;
        });
    }

    [RelayCommand]
    private Task AntiDropletOnAsync() => SetAntiDropletAsync(true);

    [RelayCommand]
    private Task AntiDropletOffAsync() => SetAntiDropletAsync(false);

    private Task SetAntiDropletAsync(bool enable)
    {
        bool[] tips = SelectedTips();
        int velocity = AntiDropletVelocity, adjust = AntiDropletMaxAdjust;
        return RunAsync(enable ? "드롭 방지 켜기" : "드롭 방지 끄기", () => _pipette.SetAntiDroplet(tips, enable, velocity, adjust));
    }

    // ───────────────────────────── 액면 감지 ─────────────────────────────

    [RelayCommand]
    private Task DetectLiquidLevelAsync()
    {
        bool[] tips = SelectedTips();
        int target = LldTargetZUm, approach = LldApproachVelocityUmS, detect = LldDetectVelocityUmS, depth = LldDepthUm;
        bool preAir = LldPreAspirateAir;
        return RunAsync("액면 감지", () =>
        {
            bool ok = KeytoSp13SequenceRunner.DetectLiquidLevel(_pipette, tips, target, approach, detect, depth, preAir, out string result, _loggerService);
            LldResultText = result;
            return ok;
        });
    }

    /// <summary>액면을 찾은 뒤 그 자리에서 <see cref="LldFollowUm"/> 만큼 더 내려가며 흡인한다.</summary>
    [RelayCommand]
    private Task DetectAndAspirateAsync()
    {
        bool[] tips = SelectedTips();
        int volume = VolumeUl, velocity = AspirateVelocity;
        int target = LldTargetZUm, approach = LldApproachVelocityUmS, detect = LldDetectVelocityUmS, depth = LldDepthUm, follow = LldFollowUm;
        bool preAir = LldPreAspirateAir;
        if (!CheckAspirateVolume(tips, volume, "액면 감지 후 흡인"))
            return Task.CompletedTask;
        return RunAsync($"액면 감지 후 흡인 {volume} µL", () =>
        {
            bool ok = KeytoSp13SequenceRunner.DetectAndAspirate(_pipette, tips, target, approach, detect, depth, preAir, follow, volume, velocity, out string result, _loggerService);
            LldResultText = result;
            return ok;
        });
    }

    // ───────────────────────────── 스크립트 ─────────────────────────────

    [RelayCommand]
    private Task RunScriptAsync()
    {
        string script = ScriptText;
        return RunAsync($"스크립트 '{script}'", () => _pipette.RunRawScript(script));
    }

    // ───────────────────────────── 레지스터 ─────────────────────────────

    [RelayCommand]
    private Task ReadSelectedRegisterAsync()
    {
        var row = SelectedRegisterRow;
        if (row == null) return Task.CompletedTask;
        bool[] tips = SelectedTips();
        return RunAsync($"레지스터 {row.AddressText} 읽기", () => ReadRow(row, tips));
    }

    [RelayCommand]
    private Task ReadAllRegistersAsync()
    {
        var rows = RegisterRows.Where(r => r.Definition.CanRead).ToList();
        bool[] tips = SelectedTips();
        return RunAsync("레지스터 전체 읽기", () =>
        {
            bool ok = true;
            foreach (var row in rows)
                ok &= ReadRow(row, tips);
            return ok;
        });
    }

    [RelayCommand]
    private Task WriteSelectedRegisterAsync()
    {
        var row = SelectedRegisterRow;
        if (row == null) return Task.CompletedTask;

        var definition = row.Definition;
        if (!definition.CanWrite)
        {
            LastResult = $"{row.AddressText} {row.Name} 은(는) 읽기 전용입니다.";
            return Task.CompletedTask;
        }
        if (!TryParseValue(row.WriteText, out long value))
        {
            LastResult = $"쓸 값 '{row.WriteText}' 을(를) 숫자로 읽을 수 없습니다.";
            return Task.CompletedTask;
        }
        if ((definition.Min is long min && value < min) || (definition.Max is long max && value > max))
        {
            LastResult = $"값 {value} 은(는) {row.AddressText} {row.Name} 의 범위 {row.RangeText} 밖입니다.";
            return Task.CompletedTask;
        }

        // 전원이 꺼져도 남는 값, 공용 레지스터(정지 · 재시작 · 통신), 시스템 레지스터는 쓰기 전에 확인한다.
        bool needsConfirm = definition.Retained || definition.Target == KeytoSp13RegisterTarget.System ||
                            definition.Index == KeytoSp13RegisterCatalog.CommonIndex;
        if (needsConfirm && !Confirm($"{TargetName(definition.Target)} {row.AddressText} {row.Name} 에 {value} 을(를) 씁니다.\n장치 설정이 바뀝니다. 계속할까요?", "레지스터 쓰기"))
            return Task.CompletedTask;

        bool[] tips = SelectedTips();
        return RunAsync($"레지스터 {row.AddressText} ← {value}", () =>
        {
            if (!Write(definition.Target, tips, definition.Index, definition.SubIndex, value))
                return false;

            // 노드가 값을 받아들였는지 다시 읽어 보인다.
            return !definition.CanRead || ReadRow(row, tips);
        });
    }

    [RelayCommand]
    private Task SaveSystemRegistersAsync()
    {
        if (!Confirm("스프레더 시스템 레지스터를 전원이 꺼져도 남게 저장합니다. 계속할까요?", "시스템 레지스터 저장"))
            return Task.CompletedTask;
        return RunAsync("시스템 레지스터 저장", _pipette.SaveSystemRegisters);
    }

    [RelayCommand]
    private Task ReadCustomRegisterAsync()
    {
        if (!TryParseCustom(out int index, out int subIndex))
            return Task.CompletedTask;

        var target = SelectedRegisterTarget;
        bool[] tips = SelectedTips();
        return RunAsync($"{TargetName(target)} {CustomAddress(target, index, subIndex)} 읽기", () =>
        {
            string? text = Read(target, tips, index, subIndex);
            CustomResultText = text ?? "읽기 실패";
            return text != null;
        });
    }

    [RelayCommand]
    private Task WriteCustomRegisterAsync()
    {
        if (!TryParseCustom(out int index, out int subIndex))
            return Task.CompletedTask;
        if (!TryParseValue(CustomValueText, out long value))
        {
            LastResult = $"쓸 값 '{CustomValueText}' 을(를) 숫자로 읽을 수 없습니다.";
            return Task.CompletedTask;
        }

        var target = SelectedRegisterTarget;
        string address = CustomAddress(target, index, subIndex);
        if (!Confirm($"{TargetName(target)} {address} 에 {value} 을(를) 씁니다.\n목록에 없는 레지스터는 장치 오동작을 부를 수 있고, 제어 인덱스(0x40xx)는 동작을 시작합니다. 계속할까요?", "레지스터 쓰기"))
            return Task.CompletedTask;

        bool[] tips = SelectedTips();
        return RunAsync($"{TargetName(target)} {address} ← {value}", () =>
        {
            if (!Write(target, tips, index, subIndex, value))
                return false;

            CustomResultText = Read(target, tips, index, subIndex) ?? "쓰기 보냄 · 다시 읽기 실패";
            return true;
        });
    }

    private bool ReadRow(KeytoSp13RegisterRowViewModel row, bool[] tips)
    {
        string? text = Read(row.Definition.Target, tips, row.Definition.Index, row.Definition.SubIndex);
        row.ValueText = text ?? "읽기 실패";
        return text != null;
    }

    /// <summary>읽은 값을 글로 돌려준다. 노드 레지스터는 고른 채널마다 "채널:값". 실패하면 null.</summary>
    private string? Read(KeytoSp13RegisterTarget target, bool[] tips, int index, int subIndex)
    {
        if (target == KeytoSp13RegisterTarget.System)
            return _pipette.ReadSystemRegister(subIndex)?.ToString(CultureInfo.InvariantCulture);

        long?[]? values = _pipette.ReadNodeObject(ToNode(target), tips, index, subIndex);
        if (values == null)
            return null;
        if (target == KeytoSp13RegisterTarget.Spreader)
            return values[0]?.ToString(CultureInfo.InvariantCulture) ?? "?";

        var parts = new List<string>();
        for (int i = 0; i < values.Length && i < tips.Length; i++)
        {
            if (tips[i])
                parts.Add($"{i + 1}:{values[i]?.ToString(CultureInfo.InvariantCulture) ?? "?"}");
        }
        return string.Join("  ", parts);
    }

    private bool Write(KeytoSp13RegisterTarget target, bool[] tips, int index, int subIndex, long value)
    {
        bool ok = target == KeytoSp13RegisterTarget.System
            ? _pipette.WriteSystemRegister(subIndex, value)
            : _pipette.WriteNodeObject(ToNode(target), tips, index, subIndex, value);

        // 스크립트로 내려간 쓰기가 노드에 닿을 시간을 준 뒤 다시 읽는다.
        if (ok) Thread.Sleep(100);
        return ok;
    }

    private bool TryParseCustom(out int index, out int subIndex)
    {
        subIndex = CustomSubIndex;
        index = 0;
        if (SelectedRegisterTarget == KeytoSp13RegisterTarget.System)
            return true;

        string text = CustomIndexHex.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out index))
            return true;

        LastResult = $"인덱스 '{CustomIndexHex}' 을(를) 16진수로 읽을 수 없습니다.";
        return false;
    }

    private static bool TryParseValue(string text, out long value)
    {
        text = (text ?? string.Empty).Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static string CustomAddress(KeytoSp13RegisterTarget target, int index, int subIndex)
        => target == KeytoSp13RegisterTarget.System ? $"R{subIndex}" : $"0x{index:X4}.{subIndex}";

    private static KeytoSp13Node ToNode(KeytoSp13RegisterTarget target) => target switch
    {
        KeytoSp13RegisterTarget.Adp => KeytoSp13Node.Adp,
        KeytoSp13RegisterTarget.ZAxis => KeytoSp13Node.ZAxis,
        _ => KeytoSp13Node.Spreader,
    };

    private static string TargetName(KeytoSp13RegisterTarget target) => target switch
    {
        KeytoSp13RegisterTarget.Adp => "SP13",
        KeytoSp13RegisterTarget.ZAxis => "HSZ 축",
        KeytoSp13RegisterTarget.Spreader => "스프레더 노드",
        _ => "시스템",
    };

    public override void Dispose()
    {
        if (!MarkDisposed()) return;
        _pollTimer.Stop();
        _pollTimer.Tick -= OnPollTick;
        Sequence.Dispose();
        base.Dispose();
    }
}
