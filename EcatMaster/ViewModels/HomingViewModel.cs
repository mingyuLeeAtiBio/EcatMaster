using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EcatMaster.Core.EtherCat;
using Microsoft.Extensions.Logging;

namespace EcatMaster.ViewModels;

/// <summary>
/// 원점 복귀 구역: 선택 축의 방식(6098h)·탐색 속도/저속(6099h)·가감속(609Ah)을 드라이브에서 읽고 쓴다.
/// 입력 단위는 축 제어와 같은 현재 단위(um/step)이고, 드라이브 원단위로 바꿔 전송한다.
/// </summary>
public sealed class HomingViewModel : ObservableObject
{
    private readonly Action<LogLevel, string> _log;
    private readonly Func<int, HomingOptions?> _getSaved;
    private readonly Func<int, HomingOptions?, bool> _setSaved;
    private IEtherCatMaster? _master;
    private Axis? _axis;
    private HomingParameters? _drive;   // 마지막으로 읽은 드라이브 값 (원단위)
    private bool _busy;

    /// <param name="getSaved">축 번호 → 저장된 설정 (없으면 null)</param>
    /// <param name="setSaved">축 번호의 설정 저장 (null 이면 삭제). 저장 성공 여부를 돌려준다</param>
    public HomingViewModel(Action<LogLevel, string> log, Func<int, HomingOptions?> getSaved, Func<int, HomingOptions?, bool> setSaved)
    {
        _log = log;
        _getSaved = getSaved;
        _setSaved = setSaved;
        SaveCommand = new RelayCommand(Save, () => _axis is { Mechanics.ReadFromDrive: true } && _drive?.Method is not null && !HasUnsavedChanges && !_busy);
        ApplySavedCommand = new AsyncRelayCommand(ApplySavedAsync, () => _axis is { IsMotionActive: false } && Saved is not null && !_busy);
        DeleteSavedCommand = new RelayCommand(DeleteSaved, () => Saved is not null && !_busy);
        ReadCommand = new AsyncRelayCommand(ReadAsync, () => _axis is not null && !_busy);
        WriteCommand = new AsyncRelayCommand(WriteAsync, () => _axis is { IsMotionActive: false } && _drive is not null && !_busy);
    }

    public IAsyncRelayCommand ReadCommand { get; }
    public IAsyncRelayCommand WriteCommand { get; }
    /// <summary>드라이브에 있는 현재 값을 이 축의 설정으로 저장 → 다음 연결부터 자동 적용.</summary>
    public IRelayCommand SaveCommand { get; }
    public IAsyncRelayCommand ApplySavedCommand { get; }
    public IRelayCommand DeleteSavedCommand { get; }

    private HomingOptions? Saved => _axis is null ? null : _getSaved(_axis.Id);

    public string SavedText
    {
        get
        {
            if (_axis is null) return "";
            if (Saved is not { } s) return "저장된 설정 없음 (드라이브 값을 그대로 사용)";
            static string N(double? v) => v?.ToString("0.###", CultureInfo.CurrentCulture) ?? "-";
            return $"저장됨: 방식 {s.Method?.ToString() ?? "-"} · 탐색 {N(s.SearchSpeedUm)} · 저속 {N(s.CreepSpeedUm)} µm/s · 가감속 {N(s.AccelerationUm)} µm/s²"
                   + (string.IsNullOrWhiteSpace(s.DriveProfile) ? "" : $" ({s.DriveProfile})");
        }
    }

    /// <summary>저장된 설정이 있고 드라이브 값이 그와 다르면 true.</summary>
    private bool DiffersFromSaved =>
        _axis is not null && _drive is { } d && Saved is { } s
        && (s.TryToDrive(_axis, out var want) is not null
            || (want.Method is { } m && m != d.Method) || (want.SearchSpeed is { } a && a != d.SearchSpeed)
            || (want.CreepSpeed is { } b && b != d.CreepSpeed) || (want.Acceleration is { } c && c != d.Acceleration));

    private IReadOnlyList<HomingMethodOption> _methods = [];
    public IReadOnlyList<HomingMethodOption> Methods { get => _methods; private set => SetProperty(ref _methods, value); }

    private HomingMethodOption? _selectedMethod;
    public HomingMethodOption? SelectedMethod
    {
        get => _selectedMethod;
        set { if (SetProperty(ref _selectedMethod, value)) NotifyDerived(); }
    }

    // 드라이브에 없는 항목은 빈 칸으로 두므로 문자열로 다룬다
    private string _searchSpeed = "";
    public string SearchSpeed { get => _searchSpeed; set { if (SetProperty(ref _searchSpeed, value)) NotifyDerived(); } }

    private string _creepSpeed = "";
    public string CreepSpeed { get => _creepSpeed; set { if (SetProperty(ref _creepSpeed, value)) NotifyDerived(); } }

    private string _acceleration = "";
    public string Acceleration { get => _acceleration; set { if (SetProperty(ref _acceleration, value)) NotifyDerived(); } }

    private string _message = "";
    public string Message { get => _message; private set => SetProperty(ref _message, value); }

    public bool HasMethod => _drive?.Method is not null;
    public bool HasSearchSpeed => _drive?.SearchSpeed is not null;
    public bool HasCreepSpeed => _drive?.CreepSpeed is not null;
    public bool HasAcceleration => _drive?.Acceleration is not null;

    public string SearchSpeedRpm => RpmHint(SearchSpeed);
    public string CreepSpeedRpm => RpmHint(CreepSpeed);

    /// <summary>입력값이 아직 드라이브에 쓰이지 않았으면 true. 원점 복귀는 드라이브에 있는 값으로 동작한다.</summary>
    public bool HasUnsavedChanges =>
        _drive is not null && _axis is not null && (!TryBuildRequest(out var req, out _) || req != new HomingParameters());

    public string Notice
    {
        get
        {
            if (_axis?.HomingBlockReason is { } blocked) return $"⛔ 원점 복귀 차단됨: {blocked}. 값을 확인한 뒤 '이 축 설정으로 저장'하거나 저장된 설정을 다시 적용하세요.";
            if (_drive is null) return "";
            if (HasUnsavedChanges) return "⚠ 아직 드라이브에 쓰지 않은 변경이 있습니다. 원점 복귀는 드라이브에 있는 값으로 동작합니다.";
            if (DiffersFromSaved) return "⚠ 드라이브 값이 이 축에 저장된 설정과 다릅니다. 저장하지 않으면 다음 연결 때 저장된 값으로 돌아갑니다.";
            return SelectedMethod is { Moves: false } ? "이 방식은 모터를 움직이지 않고 현재 위치를 원점으로 잡습니다." : "";
        }
    }

    /// <summary>축 선택·연결 상태가 바뀔 때. 연결돼 있으면 드라이브 값을 읽어 온다.</summary>
    public void SetAxis(IEtherCatMaster? master, Axis? axis)
    {
        _master = master;
        _axis = master is null ? null : axis;
        _drive = null;
        Message = "";
        Methods = _axis?.Profile.HomingMethods ?? [];
        LoadFields();
        if (_axis is not null) _ = ReadAsync();
    }

    /// <summary>표시 단위·기구 상수가 바뀌었을 때 드라이브 값 기준으로 다시 표시.</summary>
    public void OnUnitChanged() => LoadFields();

    /// <summary>주기 갱신 (버튼 활성 상태, rpm 환산).</summary>
    public void Refresh()
    {
        ReadCommand.NotifyCanExecuteChanged();
        WriteCommand.NotifyCanExecuteChanged();
        ApplySavedCommand.NotifyCanExecuteChanged();
        DeleteSavedCommand.NotifyCanExecuteChanged();
        NotifyDerived();
    }

    private Task ReadAsync() => RunAsync("읽기", (m, a) => HomingAccess.Read(m, a));

    private Task WriteAsync()
    {
        if (!TryBuildRequest(out var req, out string? error)) { Message = error!; return Task.CompletedTask; }
        if (req == new HomingParameters()) { Message = "변경된 항목이 없습니다"; return Task.CompletedTask; }
        return RunAsync("쓰기", (m, a) => HomingAccess.Write(m, a, req));
    }

    private void Save()
    {
        if (_axis is not { } axis || _drive is not { } drive) return;
        if (!_setSaved(axis.Id, HomingOptions.FromDrive(axis, drive)))
        {
            Message = "설정 파일(devices.json)에 저장하지 못했습니다";
            _log(LogLevel.Error, $"[{axis.Name}] 원점 설정 저장 실패 (devices.json)");
            return;
        }
        axis.HomingBlockReason = null;   // 사용자가 현재 드라이브 값을 이 축의 설정으로 확정함
        Message = "이 축의 원점 설정으로 저장했습니다. 다음 연결부터 자동으로 적용됩니다.";
        _log(LogLevel.Information, $"[{axis.Name}] 원점 설정 저장 (devices.json): {SavedText}");
        Refresh();
    }

    private void DeleteSaved()
    {
        if (_axis is not { } axis) return;
        if (!_setSaved(axis.Id, null)) { Message = "설정 파일(devices.json)을 수정하지 못했습니다"; return; }
        axis.HomingBlockReason = null;
        Message = "저장된 원점 설정을 지웠습니다. 드라이브 값은 그대로입니다.";
        _log(LogLevel.Information, $"[{axis.Name}] 저장된 원점 설정 삭제 (devices.json)");
        Refresh();
    }

    private Task ApplySavedAsync() =>
        Saved is { } saved ? RunAsync("저장값 적용", (m, a) => HomingAccess.ApplySaved(m, a, saved)) : Task.CompletedTask;

    private async Task RunAsync(string what, Func<IEtherCatMaster, Axis, HomingParametersResult> action)
    {
        if (_master is not { } master || _axis is not { } axis) return;
        _busy = true;
        Refresh();
        try
        {
            var r = await Task.Run(() => action(master, axis));
            string text = r.Messages.Count > 0 ? string.Join("\n", r.Messages) : "드라이브에서 읽음";
            _log(r.Success ? LogLevel.Information : LogLevel.Warning,
                $"[{axis.Name}] 원점 파라미터 {what}: {string.Join(" | ", r.Parameters is { } p ? r.Messages.Append(Describe(p, axis.Profile)) : r.Messages)}");
            if (!ReferenceEquals(axis, _axis)) return;   // 그 사이 축을 바꿨거나 연결을 끊음

            if (r.Parameters is not null) { _drive = r.Parameters; LoadFields(); }
            Message = text;
        }
        catch (Exception ex)
        {
            _log(LogLevel.Error, $"[{axis.Name}] 원점 파라미터 {what} 실패: {ex.Message}");
            if (ReferenceEquals(axis, _axis)) Message = $"{what} 실패: {ex.Message}";
        }
        finally
        {
            _busy = false;
            Refresh();
        }
    }

    private static string Describe(HomingParameters p, IDriveProfile u) =>
        $"방식 {p.Method?.ToString() ?? "-"}, 탐색 {p.SearchSpeed?.ToString() ?? "-"}, 저속 {p.CreepSpeed?.ToString() ?? "-"} {u.VelocityUnit}, 가감속 {p.Acceleration?.ToString() ?? "-"} {u.AccelerationUnit}";

    private void LoadFields()
    {
        if (_drive?.Method is { } method)
        {
            var baseList = _axis!.Profile.HomingMethods;
            var known = baseList.FirstOrDefault(m => m.Value == method);
            if (known is null) known = new HomingMethodOption(method, "(목록에 없는 방식)");
            Methods = baseList.Contains(known) ? baseList : [known, .. baseList];
            SelectedMethod = known;
        }
        else SelectedMethod = null;

        SearchSpeed = Show(_drive?.SearchSpeed);
        CreepSpeed = Show(_drive?.CreepSpeed);
        Acceleration = Show(_drive?.Acceleration);
        OnPropertyChanged(nameof(HasMethod));
        OnPropertyChanged(nameof(HasSearchSpeed));
        OnPropertyChanged(nameof(HasCreepSpeed));
        OnPropertyChanged(nameof(HasAcceleration));
        NotifyDerived();
    }

    private string Show(uint? raw) =>
        raw is { } v && _axis is not null ? _axis.Mechanics.StepsToUser(v).ToString("0.###", CultureInfo.CurrentCulture) : "";

    /// <summary>드라이브 값과 달라진 항목만 담는다. 표시할 때 반올림된 값을 그대로 둔 칸은 변경으로 보지 않는다.</summary>
    private bool TryBuildRequest(out HomingParameters request, out string? error)
    {
        request = new HomingParameters();
        string? err = null;
        uint? Changed(string text, uint? current, string name, bool allowZero)
        {
            if (current is null || text == Show(current)) return null;
            if (!double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out double v) || !double.IsFinite(v) || v < 0)
            {
                err ??= $"{name}: 0 이상의 숫자를 입력하세요";
                return null;
            }
            if (_axis!.Mechanics.UserToStepsExact(v) > uint.MaxValue) { err ??= $"{name}: 값이 너무 큽니다"; return null; }
            uint raw = _axis.Mechanics.UserToStepsUnsigned(v);
            if (raw == 0 && !(allowZero && v == 0)) { err ??= $"{name}: 0 보다 커야 합니다"; return null; }
            return raw == current ? null : raw;
        }

        var search = Changed(SearchSpeed, _drive?.SearchSpeed, "탐색 속도", false);
        var creep = Changed(CreepSpeed, _drive?.CreepSpeed, "저속", false);
        var acc = Changed(Acceleration, _drive?.Acceleration, "가감속", true);
        int? method = _drive?.Method is { } cur && SelectedMethod is { } sel && sel.Value != cur ? sel.Value : null;
        error = err;
        if (err is not null) return false;
        request = new HomingParameters(method, search, creep, acc);
        return true;
    }

    private string RpmHint(string text) =>
        _axis is not null && double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out double v)
            ? $"≈ {_axis.Mechanics.UserVelocityToRpm(v):0.#} rpm" : "";

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(SearchSpeedRpm));
        OnPropertyChanged(nameof(CreepSpeedRpm));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(SavedText));
        SaveCommand.NotifyCanExecuteChanged();
    }
}
