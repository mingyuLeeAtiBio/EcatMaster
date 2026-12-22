using System.Windows.Threading;
using BioCore.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LabController.Infrastructure;

namespace LabController.ViewModels;

/// <summary>SP13 안전 높이 설정과 인터록 상태 표시. 두 탭 어디서나 보이는 위쪽 줄에 있다.</summary>
public sealed partial class HeadInterlockViewModel : ObservableObject
{
    private const string Source = "Z 인터록";

    private readonly HeadInterlock _interlock;
    private readonly Action<int> _save;
    private readonly ILoggerService _log;
    private readonly DispatcherTimer _timer;

    public string AxesText { get; } = string.Join("·", HeadInterlock.GuardedAxes);

    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private int _safeZUm;
    [ObservableProperty] private string _currentZText = "-";
    [ObservableProperty] private string _stateText = "";
    [ObservableProperty] private bool _isBlocked = true;

    public HeadInterlockViewModel(HeadInterlock interlock, Action<int> save, ILoggerService log)
    {
        _interlock = interlock;
        _save = save;
        _log = log;
        _safeZUm = interlock.SafeZUm;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();
    }

    partial void OnEnabledChanged(bool value)
    {
        _interlock.Enabled = value;
        if (value) _log.LogInfo("SP13 Z 인터록을 켰습니다", Source);
        else _log.LogWarning($"SP13 Z 인터록을 껐습니다. Z 가 내려가 있어도 축 {AxesText} 이 움직입니다", Source);
        Refresh();
    }

    partial void OnSafeZUmChanged(int value)
    {
        int accepted = Math.Clamp(value, 0, HeadInterlock.MaxSafeZUm);
        if (accepted != value)
        {
            _log.LogWarning($"안전 높이는 0~{HeadInterlock.MaxSafeZUm} µm 입니다. {accepted} 로 바꿉니다", Source);
            SafeZUm = accepted;
            return;
        }
        _interlock.SafeZUm = value;
        _save(value);
        _log.LogInfo($"안전 높이를 Z {value} µm 로 저장했습니다", Source);
        Refresh();
    }

    /// <summary>지금 가장 낮은 채널의 Z 를 안전 높이로 삼는다.</summary>
    [RelayCommand(CanExecute = nameof(CanUseCurrentZ))]
    private void UseCurrentZ()
    {
        if (_interlock.LowestZUm is { } z) SafeZUm = z;
    }

    private bool CanUseCurrentZ() => _interlock.LowestZUm is not null;

    private void Refresh()
    {
        CurrentZText = _interlock.LowestZUm is { } z ? $"{z} µm" : "-";
        string? reason = _interlock.GetBlockReason();
        IsBlocked = !Enabled || reason is not null;
        StateText = !Enabled ? "인터록 꺼짐 — 충돌을 막지 않습니다" : reason is null ? $"축 {AxesText} 이동 가능" : $"축 {AxesText} 이동 막음: {reason}";
        UseCurrentZCommand.NotifyCanExecuteChanged();
    }
}
