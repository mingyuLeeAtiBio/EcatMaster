using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Pipette.Keyto.Models;
using System.Collections.ObjectModel;

namespace Pipette.Keyto.ViewModels;

/// <summary>보정 포인트 표의 한 줄.</summary>
public sealed partial class KeytoSp13CalibrationPointViewModel : ObservableObject
{
    /// <summary>명령한 용량(µL).</summary>
    [ObservableProperty] private double _nominalUl;

    /// <summary>측정한 실제 용량(µL).</summary>
    [ObservableProperty] private double _actualUl;
}

// 팁 프로파일 편집과 흡인 · 토출 EX.
// 프로파일은 설정에 팁 종류마다 하나씩 있고, 화면은 지금 고른 팁의 것을 보이고 고친다. [프로파일 저장] 을 눌러야 설정에 들어간다.
public sealed partial class KeytoSp13ControlViewModel
{
    public ObservableCollection<KeytoSp13CalibrationPointViewModel> CalibrationPoints { get; } = new();

    [ObservableProperty] private KeytoSp13CalibrationPointViewModel? _selectedCalibrationPoint;

    [ObservableProperty] private string _profileTitle = string.Empty;
    [ObservableProperty] private double _profileMaxPistonUl;
    [ObservableProperty] private double _profileLeadingAirUl;
    [ObservableProperty] private double _profileTrailingAirUl;

    /// <summary>EX 에서 용량 보정을 적용한다.</summary>
    [ObservableProperty] private bool _exUseCalibration = true;

    /// <summary>EX 에서 선흡인 공기를 쓴다.</summary>
    [ObservableProperty] private bool _exUseLeadingAir = true;

    /// <summary>EX 에서 후행 공기를 쓴다.</summary>
    [ObservableProperty] private bool _exUseTrailingAir = true;

    /// <summary>EX 가 Z 를 움직인다. 꺼져 있으면 지금 높이에서 흡인 · 토출한다.</summary>
    [ObservableProperty] private bool _exUseZ;

    /// <summary>EX 가 액체를 흡인 · 토출할 Z 위치(µm). <see cref="ExUseZ"/> 가 켜져 있을 때만 쓴다.</summary>
    [ObservableProperty] private int _exZUm;

    [ObservableProperty] private int _exZVelocityUmS = 50000;

    /// <summary>EX 흡인에서 액체를 뽑은 뒤 기다리는 시간(ms).</summary>
    [ObservableProperty] private int _exSettleMs = 500;

    /// <summary>지금 용량 · 옵션으로 EX 흡인이 피스톤에 더할 양.</summary>
    [ObservableProperty] private string _exPlanText = string.Empty;

    [ObservableProperty] private string _exResultText = string.Empty;

    private KeytoSp13LiquidOptions ExOptions => new(ExUseCalibration, ExUseLeadingAir, ExUseTrailingAir);

    partial void OnExUseCalibrationChanged(bool value) => UpdateExPlan();
    partial void OnExUseLeadingAirChanged(bool value) => UpdateExPlan();
    partial void OnExUseTrailingAirChanged(bool value) => UpdateExPlan();

    /// <summary>지금 팁의 프로파일을 편집 칸에 올린다. 저장하지 않은 편집은 버린다.</summary>
    [RelayCommand]
    private void LoadProfile()
    {
        KeytoSp13TipProfile profile = _pipette.TipProfile;
        ProfileTitle = $"{SelectedTip.Name} 팁 프로파일";
        LoadLldProfile();
        ProfileMaxPistonUl = profile.MaxPistonUl;
        ProfileLeadingAirUl = profile.LeadingAirUl;
        ProfileTrailingAirUl = profile.TrailingAirUl;
        CalibrationPoints.Clear();
        foreach (var point in profile.Calibration.OrderBy(p => p.NominalUl))
            CalibrationPoints.Add(new KeytoSp13CalibrationPointViewModel { NominalUl = point.NominalUl, ActualUl = point.ActualUl });
        UpdateExPlan();
    }

    [RelayCommand]
    private void AddCalibrationPoint()
    {
        var point = new KeytoSp13CalibrationPointViewModel { NominalUl = VolumeUl, ActualUl = VolumeUl };
        CalibrationPoints.Add(point);
        SelectedCalibrationPoint = point;
    }

    [RelayCommand]
    private void RemoveCalibrationPoint()
    {
        if (SelectedCalibrationPoint != null)
            CalibrationPoints.Remove(SelectedCalibrationPoint);
    }

    /// <summary>편집한 값을 지금 팁의 프로파일에 넣고 설정을 저장하게 알린다.</summary>
    [RelayCommand]
    private void SaveProfile()
    {
        if (ProfileMaxPistonUl <= 0 || ProfileMaxPistonUl > KeytoSp13TipProfile.PistonStrokeUl)
        {
            LastResult = $"프로파일 저장 거부: 피스톤 한도는 0 초과 ~ {KeytoSp13TipProfile.PistonStrokeUl:0} µL 입니다.";
            return;
        }
        if (ProfileLeadingAirUl < 0 || ProfileTrailingAirUl < 0)
        {
            LastResult = "프로파일 저장 거부: 공기량은 0 이상이어야 합니다.";
            return;
        }
        if (CalibrationPoints.Any(p => p.NominalUl <= 0 || p.ActualUl <= 0))
        {
            LastResult = "프로파일 저장 거부: 보정 포인트의 명령 · 실제 용량은 0 보다 커야 합니다.";
            return;
        }

        // 실제 용량이 명령 용량을 따라 늘지 않으면 역산할 수 없다.
        var ordered = CalibrationPoints.OrderBy(p => p.NominalUl).ToList();
        for (int i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].NominalUl <= ordered[i - 1].NominalUl || ordered[i].ActualUl <= ordered[i - 1].ActualUl)
            {
                LastResult = $"프로파일 저장 거부: 보정 포인트 {ordered[i - 1].NominalUl:0.##} µL 와 {ordered[i].NominalUl:0.##} µL 의 명령 · 실제 용량이 함께 커지지 않습니다.";
                return;
            }
        }

        KeytoSp13TipProfile profile = _pipette.TipProfile;
        profile.MaxPistonUl = ProfileMaxPistonUl;
        profile.LeadingAirUl = ProfileLeadingAirUl;
        profile.TrailingAirUl = ProfileTrailingAirUl;
        profile.Calibration = ordered.Select(p => new KeytoSp13CalibrationPoint { NominalUl = p.NominalUl, ActualUl = p.ActualUl }).ToList();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
        LoadProfile();
        LastResult = $"{ProfileTitle} 저장 — 보정 포인트 {ordered.Count}개";
    }

    private void UpdateExPlan()
    {
        KeytoSp13TipProfile profile = _pipette.TipProfile;
        var (lag, liquid, tag) = profile.Plan(VolumeUl, ExOptions);
        double total = lag + liquid + tag;
        ExPlanText = $"선흡인 공기 {lag:0.##} + 액체 {liquid:0.##} + 후행 공기 {tag:0.##} = {total:0.##} µL / 피스톤 한도 {profile.MaxPistonUl:0.##} µL" +
                     (total > profile.MaxPistonUl ? $" — {total - profile.MaxPistonUl:0.##} µL 초과" : string.Empty);
    }

    /// <summary>프로파일을 쓰는 흡인: 선흡인 공기 → (Z 하강) → 액체(보정) → 대기 → (Z 복귀) → 후행 공기.</summary>
    [RelayCommand]
    private Task AspirateExAsync()
    {
        bool[] tips = SelectedTips();
        int volume = VolumeUl, velocity = AspirateVelocity, settle = ExSettleMs;
        int z = ExZUm, zVelocity = ExZVelocityUmS;
        bool useZ = ExUseZ;
        KeytoSp13LiquidOptions options = ExOptions;
        return RunAsync($"흡인 EX {volume} µL", () =>
        {
            bool ok = KeytoSp13SequenceRunner.AspirateEx(_pipette, tips, volume, velocity, options, useZ, z, zVelocity, settle, out string result);
            ExResultText = result;
            return ok;
        });
    }

    /// <summary>프로파일을 쓰는 토출: 같은 옵션의 EX 흡인이 뽑은 양(공기 포함)을 한 번에 내보낸다.</summary>
    [RelayCommand]
    private Task DispenseExAsync()
    {
        bool[] tips = SelectedTips();
        int volume = VolumeUl, velocity = DispenseVelocity;
        int z = ExZUm, zVelocity = ExZVelocityUmS;
        bool useZ = ExUseZ;
        KeytoSp13LiquidOptions options = ExOptions;
        return RunAsync($"토출 EX {volume} µL", () =>
        {
            bool ok = KeytoSp13SequenceRunner.DispenseEx(_pipette, tips, volume, velocity, options, useZ, z, zVelocity, out string result);
            ExResultText = result;
            return ok;
        });
    }
}
