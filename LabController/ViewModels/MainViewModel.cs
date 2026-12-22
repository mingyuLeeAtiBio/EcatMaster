using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LabController.Infrastructure;
using Pipette.Keyto.Models;
using Pipette.Keyto.ViewModels;

namespace LabController.ViewModels;

/// <summary>모터와 SP13 화면을 묶는다: 장비별 연결 표시, 전체 정지, 종료 순서, 설정 저장.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    /// <summary>종료할 때 응답 없는 SP13 을 기다리는 한도.</summary>
    private static readonly TimeSpan Sp13ShutdownTimeout = TimeSpan.FromSeconds(5);

    private readonly LabSettings _settings;
    private readonly AppLog _log;
    private readonly KeytoSp13MultiChannelPipette _pipette;

    public MotorViewModel Motor { get; }
    public KeytoSp13ControlViewModel Sp13 { get; }
    public LogViewModel Log { get; }
    public HeadInterlockViewModel HeadInterlock { get; }

    [ObservableProperty] private string _sp13StatusText = "연결 안 됨";

    public MainViewModel(LabSettings settings, AppLog log)
    {
        _settings = settings;
        _log = log;
        Log = new LogViewModel(log);
        // 서로의 상태를 봐야 하므로 축 이동 여부는 나중에 만들어질 Motor 에 묻는다.
        MotorViewModel? motor = null;
        var interlock = new Infrastructure.HeadInterlock(settings.Sp13SafeZUm, () => motor?.IsAnyMovingOf(Infrastructure.HeadInterlock.GuardedAxes) == true);
        Motor = motor = new MotorViewModel(settings.Motor, settings.Save, log, interlock);
        _pipette = new KeytoSp13MultiChannelPipette("SP13", log, settings.Sp13) { ScriptGuard = interlock };
        HeadInterlock = new HeadInterlockViewModel(interlock, z => { settings.Sp13SafeZUm = z; settings.Save(); }, log);
        Sp13 = new KeytoSp13ControlViewModel(_pipette, log);
        Sp13.Sequence.Stage = new MotorStage(() => Motor.Master, interlock, () => _pipette.ReadSnapshot());
        Sp13.SettingsChanged += (_, _) => _settings.Save();
        Sp13.PropertyChanged += OnSp13Changed;
    }

    private void OnSp13Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Sp13.IsConnected) or nameof(Sp13.IsStopped) or nameof(Sp13.IsBusy))
            Sp13StatusText = !Sp13.IsConnected ? "연결 안 됨"
                : (_pipette.IsSimulationMode ? "시뮬레이션 " : "")
                  + (Sp13.IsStopped ? "정지됨 — 정지 해제 필요" : Sp13.IsBusy ? "동작 중" : "연결됨");
    }

    /// <summary>
    /// 전체 정지. 모터는 다음 사이클에 바로 감속 정지하고, SP13 정지는 직렬 응답을 기다릴 수 있어 따로 보낸다.
    /// 모터 서보는 켜 둔다(수직축이 떨어지지 않게).
    /// </summary>
    [RelayCommand]
    public void StopAll()
    {
        Motor.HaltAll();
        _log.LogWarning("전체 정지", "앱");

        // 시퀀스 취소 + 헤드 정지. 결과(전달 실패 포함)는 SP13 화면이 로그에 남긴다.
        if (Sp13.IsConnected) Sp13.Sequence.StopSequenceCommand.Execute(null);
    }

    /// <summary>움직이는 장비가 있는가. 창을 닫기 전에 확인을 받는다.</summary>
    public bool IsAnyMoving => Sp13.IsBusy || Motor.IsAnyMoving;

    public async Task ShutdownAsync()
    {
        Motor.HaltAll();
        bool sp13Busy = Sp13.IsConnected && Sp13.IsBusy;
        Task sp13 = Task.Run(() =>
        {
            if (sp13Busy && !_pipette.TryStop())
                _log.LogError("종료 중 SP13 정지 명령이 모두 전달되지 않았습니다", "앱");
            _pipette.End();
        });

        await Motor.ShutdownAsync();
        await Task.WhenAny(sp13, Task.Delay(Sp13ShutdownTimeout));
        Sp13.Dispose();
        _settings.Save();
    }
}
