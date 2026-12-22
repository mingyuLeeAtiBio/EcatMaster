using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Pipette.Keyto.Models;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;

namespace Pipette.Keyto.ViewModels;

/// <summary>스텝의 파라미터 하나(편집 칸). 숫자는 글 상자, 켬/끔은 체크박스로 고친다.</summary>
public sealed partial class KeytoSp13StepParameterViewModel : ObservableObject
{
    public KeytoSp13StepParameterViewModel(KeytoSp13StepParameter definition, double value, string? rangeText = null)
    {
        Key = definition.Key;
        Label = definition.Label;
        IsFlag = definition.IsFlag;
        RangeText = rangeText;
        _value = value;
    }

    public string Key { get; }
    public string Label { get; }

    /// <summary>켬/끔 값이다. 값은 1(켬) · 0(끔)으로 둔다.</summary>
    public bool IsFlag { get; }

    public bool IsNumber => !IsFlag;

    /// <summary>허용 범위(툴팁). 범위가 없는 파라미터는 null.</summary>
    public string? RangeText { get; }

    /// <summary>켬/끔 파라미터의 체크 상태.</summary>
    public bool IsChecked
    {
        get => Value != 0;
        set => Value = value ? 1 : 0;
    }

    partial void OnValueChanged(double value) => OnPropertyChanged(nameof(IsChecked));

    /// <summary>표의 파라미터 열에 보이는 글.</summary>
    public string Display => IsFlag
        ? $"{Label} {(IsChecked ? "켬" : "끔")}"
        : $"{Label} {Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}";

    [ObservableProperty] private double _value;
}

/// <summary>시퀀스 표의 한 줄. 종류를 바꾸면 파라미터 칸이 그 종류의 기본값으로 다시 만들어진다.</summary>
public sealed partial class KeytoSp13StepViewModel : ObservableObject
{
    public KeytoSp13StepViewModel(KeytoSp13SequenceStep step)
    {
        _definition = KeytoSp13StepCatalog.Get(step.Type);
        _channelsText = step.Channels;
        _text = step.Text ?? string.Empty;
        BuildParameters(step);
    }

    public ObservableCollection<KeytoSp13StepParameterViewModel> Parameters { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TypeName), nameof(UsesChannels), nameof(UsesText), nameof(TextLabel), nameof(ChannelsDisplay), nameof(UsesStage))]
    private KeytoSp13StepDefinition _definition;

    [ObservableProperty] private int _number;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChannelsDisplay))]
    private string _channelsText;
    [ObservableProperty] private string _text;
    [ObservableProperty] private string _summary = string.Empty;
    [ObservableProperty] private KeytoSp13StepState _state;
    [ObservableProperty] private string _stateText = string.Empty;

    public string TypeName => Definition.Name;
    public bool UsesChannels => Definition.UsesChannels;

    /// <summary>표에 보이는 채널. 채널을 고르지 않는 스텝은 비운다.</summary>
    public string ChannelsDisplay => UsesChannels ? ChannelsText : string.Empty;

    public bool UsesStageX => Definition.Type is KeytoSp13StepType.MoveStageX or KeytoSp13StepType.MoveStageXY;
    public bool UsesStageY => Definition.Type is KeytoSp13StepType.MoveStageY or KeytoSp13StepType.MoveStageXY;

    /// <summary>X · Y 이동 스텝이다. [현재 위치로 채우기] 가 보인다.</summary>
    public bool UsesStage => UsesStageX || UsesStageY;

    public void SetParameter(string key, double value)
    {
        if (Parameters.FirstOrDefault(p => p.Key == key) is { } parameter)
            parameter.Value = value;
    }

    public bool UsesText => Definition.TextLabel != null;
    public string TextLabel => Definition.TextLabel ?? string.Empty;

    partial void OnDefinitionChanged(KeytoSp13StepDefinition value) => BuildParameters(null);

    partial void OnChannelsTextChanged(string value) => UpdateSummary();

    partial void OnTextChanged(string value) => UpdateSummary();

    private void BuildParameters(KeytoSp13SequenceStep? source)
    {
        foreach (var parameter in Parameters)
            parameter.PropertyChanged -= OnParameterChanged;
        Parameters.Clear();

        foreach (var definition in Definition.Parameters)
        {
            double value = source != null && source.Params.TryGetValue(definition.Key, out double stored) ? stored : definition.Default;
            var parameter = new KeytoSp13StepParameterViewModel(definition, value, KeytoSp13ParameterRanges.ForStepParameter(Definition.Type, definition.Key));
            parameter.PropertyChanged += OnParameterChanged;
            Parameters.Add(parameter);
        }
        UpdateSummary();
    }

    private void OnParameterChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => UpdateSummary();

    private void UpdateSummary()
    {
        var parts = Parameters.Select(p => p.Display).ToList();
        if (UsesText)
            parts.Add(Text);
        Summary = string.Join(", ", parts);
    }

    public void SetState(KeytoSp13StepState state, string? detail)
    {
        State = state;
        string name = state switch
        {
            KeytoSp13StepState.Running => "실행 중",
            KeytoSp13StepState.Done => "완료",
            KeytoSp13StepState.Failed => "실패",
            _ => string.Empty,
        };
        StateText = string.IsNullOrEmpty(detail) ? name : $"{name} · {detail}";
    }

    public KeytoSp13SequenceStep ToModel() => new()
    {
        Type = Definition.Type,
        Channels = UsesChannels ? ChannelsText.Trim() : "1-8",
        Params = Parameters.ToDictionary(p => p.Key, p => p.Value),
        Text = UsesText ? Text : null,
    };
}

/// <summary>
/// 시퀀스 탭. 스텝을 엮어 시퀀스를 만들고, 파일로 저장 · 불러오고, 헤드에 실행한다.
/// 실행은 제어 화면의 동작 잠금(IsBusy)을 같이 쓰므로 수동 동작과 겹치지 않는다.
/// </summary>
public sealed partial class KeytoSp13SequenceViewModel : ObservableObject, IDisposable
{
    private const string FileFilter = "SP13 시퀀스 (*.json)|*.json|모든 파일 (*.*)|*.*";
    private const double ZStrokeMm = 180;

    private readonly KeytoSp13ControlViewModel _host;
    private CancellationTokenSource? _cancel;
    private string? _filePath;

    public KeytoSp13SequenceViewModel(KeytoSp13ControlViewModel host)
    {
        _host = host;
    }

    /// <summary>X · Y 이동 스텝이 쓸 축. 앱이 넣는다.</summary>
    public IKeytoSp13Stage? Stage { get; set; }

    public ObservableCollection<KeytoSp13StepViewModel> Steps { get; } = new();

    public IReadOnlyList<KeytoSp13StepDefinition> StepDefinitions => KeytoSp13StepCatalog.All;

    [ObservableProperty] private KeytoSp13StepViewModel? _selectedStep;

    /// <summary>[스텝 추가] 로 넣을 종류.</summary>
    [ObservableProperty] private KeytoSp13StepDefinition _newStepDefinition = KeytoSp13StepCatalog.All[0];

    [ObservableProperty] private string _name = "새 시퀀스";
    [ObservableProperty] private string _description = string.Empty;
    [ObservableProperty] private int _repeat = 1;
    [ObservableProperty] private string _fileText = "저장하지 않음";
    [ObservableProperty] private string _progressText = string.Empty;

    /// <summary>실행 중이다. 켜져 있는 동안 편집을 막는다.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    private bool _isRunning;

    public bool CanEdit => !IsRunning;

    private static string SequenceDirectory
    {
        get
        {
            string directory = Path.Combine(KeytoPaths.DataRoot, "Sequences");
            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    // ───────────────────────────── 편집 ─────────────────────────────

    private void Renumber()
    {
        for (int i = 0; i < Steps.Count; i++)
            Steps[i].Number = i + 1;
    }

    private void Insert(int index, KeytoSp13StepViewModel step)
    {
        Steps.Insert(Math.Clamp(index, 0, Steps.Count), step);
        Renumber();
        SelectedStep = step;
    }

    /// <summary>고른 스텝 아래(고른 것이 없으면 맨 끝)에 새 스텝을 넣는다.</summary>
    [RelayCommand]
    private void AddStep()
    {
        var step = new KeytoSp13StepViewModel(new KeytoSp13SequenceStep { Type = NewStepDefinition.Type });
        Insert(SelectedStep == null ? Steps.Count : Steps.IndexOf(SelectedStep) + 1, step);
    }

    [RelayCommand]
    private void DuplicateStep()
    {
        if (SelectedStep == null) return;
        Insert(Steps.IndexOf(SelectedStep) + 1, new KeytoSp13StepViewModel(SelectedStep.ToModel()));
    }

    [RelayCommand]
    private void RemoveStep()
    {
        if (SelectedStep == null) return;
        int index = Steps.IndexOf(SelectedStep);
        Steps.RemoveAt(index);
        Renumber();
        SelectedStep = Steps.Count == 0 ? null : Steps[Math.Min(index, Steps.Count - 1)];
    }

    /// <summary>고른 X · Y 이동 스텝의 목표를 지금 축 위치로 바꾼다. 읽은 값은 절대 위치이므로 상대 이동은 끈다.</summary>
    [RelayCommand]
    private void UseCurrentPosition()
    {
        if (SelectedStep is not { UsesStage: true } step) return;

        double x = 0, y = 0;
        string? problem = Stage == null ? "이 프로그램에는 X · Y 축이 없습니다." : Stage.ReadPosition(step.UsesStageX, step.UsesStageY, out x, out y);
        if (problem != null)
        {
            _host.LastResult = $"현재 위치로 채우지 못함: {problem}";
            return;
        }

        if (step.UsesStageX) step.SetParameter(KeytoSp13StepCatalog.XUm, x);
        if (step.UsesStageY) step.SetParameter(KeytoSp13StepCatalog.YUm, y);
        step.SetParameter(KeytoSp13StepCatalog.Relative, 0);
        _host.LastResult = $"{step.Number}번 스텝을 현재 위치로 채움:" + (step.UsesStageX ? $" X {x} µm" : "") + (step.UsesStageY ? $" Y {y} µm" : "");
    }

    [RelayCommand]
    private void MoveStepUp() => MoveSelected(-1);

    [RelayCommand]
    private void MoveStepDown() => MoveSelected(1);

    private void MoveSelected(int offset)
    {
        if (SelectedStep == null) return;
        int index = Steps.IndexOf(SelectedStep), target = index + offset;
        if (target < 0 || target >= Steps.Count) return;
        Steps.Move(index, target);
        Renumber();
    }

    // ───────────────────────────── 파일 ─────────────────────────────

    private KeytoSp13Sequence ToModel() => new()
    {
        Name = Name,
        Description = string.IsNullOrWhiteSpace(Description) ? null : Description,
        TipType = _host.Pipette.TipType,
        Repeat = Repeat,
        Steps = Steps.Select(s => s.ToModel()).ToList(),
    };

    [RelayCommand]
    private void NewSequence()
    {
        if (Steps.Count > 0 && MessageBox.Show("지금 시퀀스를 비우고 새로 시작할까요?", "새 시퀀스", MessageBoxButton.OKCancel) != MessageBoxResult.OK)
            return;

        Steps.Clear();
        SelectedStep = null;
        Name = "새 시퀀스";
        Description = string.Empty;
        Repeat = 1;
        _filePath = null;
        FileText = "저장하지 않음";
        ProgressText = string.Empty;
    }

    [RelayCommand]
    private void OpenSequence()
    {
        var dialog = new OpenFileDialog { Filter = FileFilter, InitialDirectory = SequenceDirectory };
        if (dialog.ShowDialog() != true)
            return;

        KeytoSp13Sequence sequence;
        try
        {
            sequence = KeytoSp13Sequence.Load(dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _host.LastResult = $"시퀀스 불러오기 실패: {ex.Message}";
            return;
        }

        Steps.Clear();
        foreach (var step in sequence.Steps)
            Steps.Add(new KeytoSp13StepViewModel(step));
        Renumber();
        SelectedStep = Steps.FirstOrDefault();
        Name = string.IsNullOrWhiteSpace(sequence.Name) ? Path.GetFileNameWithoutExtension(dialog.FileName) : sequence.Name;
        Description = sequence.Description ?? string.Empty;
        Repeat = Math.Max(sequence.Repeat, 1);
        _filePath = dialog.FileName;
        FileText = Path.GetFileName(dialog.FileName);
        ProgressText = string.Empty;

        _host.LastResult = sequence.TipType == _host.Pipette.TipType
            ? $"시퀀스 '{Name}' 불러옴 — 스텝 {Steps.Count}개"
            : $"시퀀스 '{Name}' 은(는) {sequence.TipType} 팁으로 만든 것인데 지금 팁은 {_host.Pipette.TipType} 입니다. 용량을 확인하세요.";
    }

    [RelayCommand]
    private void SaveSequence()
    {
        if (_filePath == null)
            SaveSequenceAs();
        else
            SaveTo(_filePath);
    }

    [RelayCommand]
    private void SaveSequenceAs()
    {
        var dialog = new SaveFileDialog
        {
            Filter = FileFilter,
            InitialDirectory = _filePath != null ? Path.GetDirectoryName(_filePath) : SequenceDirectory,
            FileName = (string.IsNullOrWhiteSpace(Name) ? "sequence" : Name) + ".json",
        };
        if (dialog.ShowDialog() == true)
            SaveTo(dialog.FileName);
    }

    private void SaveTo(string path)
    {
        try
        {
            ToModel().Save(path);
            _filePath = path;
            FileText = Path.GetFileName(path);
            _host.LastResult = $"시퀀스 저장: {path}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _host.LastResult = $"시퀀스 저장 실패: {ex.Message}";
        }
    }

    // ───────────────────────────── 실행 ─────────────────────────────

    /// <summary>실행 전 검사. 문제가 있으면 모아서 보이고 false.</summary>
    private bool Validate(KeytoSp13Sequence sequence)
    {
        var pipette = _host.Pipette;
        // 최소 간격은 설정에서 읽는다(IPipette 는 최대 간격만 준다).
        int minSpacingUm = (pipette.Settings as KeytoSp13MultiChannelSettings)?.MinSpacingUm ?? 0;
        List<string> errors = sequence.Validate(pipette.TipCount, pipette.MaxVolume,
            minSpacingUm, pipette.MaxSpacing, (int)(ZStrokeMm * 1000), pipette.TipProfile);
        if (sequence.UsesStageX || sequence.UsesStageY)
        {
            string? problem = Stage == null ? "이 프로그램에는 X · Y 축이 없습니다." : Stage.GetProblem(sequence.UsesStageX, sequence.UsesStageY);
            if (problem != null)
                errors.Add($"X · Y 이동 스텝: {problem}");
        }
        if (errors.Count == 0)
            return true;

        ProgressText = $"검사 실패 {errors.Count}건";
        MessageBox.Show(string.Join("\n", errors.Take(20)), "시퀀스 검사", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    /// <summary>처음부터 끝까지 돈다. 시퀀스 반복 횟수를 따른다.</summary>
    [RelayCommand]
    private Task RunAllAsync() => RunFromAsync(0, null);

    /// <summary>고른 스텝부터 끝까지 한 번 돈다. 앞 스텝이 만든 상태(팁 · 액체 · 위치)는 조작하는 사람이 확인한다.</summary>
    [RelayCommand]
    private Task RunFromSelectedAsync() =>
        SelectedStep == null ? Task.CompletedTask : RunFromAsync(Steps.IndexOf(SelectedStep), null);

    /// <summary>고른 스텝 하나만 실행하고 다음 스텝을 고른다. 반복 시작 · 끝은 실행할 것이 없어 지나간다.</summary>
    [RelayCommand]
    private Task RunSingleStepAsync() =>
        SelectedStep == null ? Task.CompletedTask : RunFromAsync(Steps.IndexOf(SelectedStep), 1);

    private async Task RunFromAsync(int startIndex, int? stepCount)
    {
        if (IsRunning || _host.IsBusy)
            return;
        if (!_host.IsConnected)
        {
            ProgressText = "연결되지 않음";
            return;
        }

        KeytoSp13Sequence sequence = ToModel();
        if (!Validate(sequence))
            return;

        // 한 스텝 실행은 그 스텝만 든 시퀀스로 돌린다. 표의 줄 번호와 맞추려고 보고할 때 번호를 옮긴다.
        int offset = 0;
        if (stepCount is int count)
        {
            offset = startIndex;
            sequence = new KeytoSp13Sequence { Name = sequence.Name, Repeat = 1, Steps = sequence.Steps.Skip(startIndex).Take(count).ToList() };
            startIndex = 0;
        }
        else
        {
            foreach (var step in Steps.Skip(startIndex))
                step.SetState(KeytoSp13StepState.Pending, null);
        }

        var runner = new KeytoSp13SequenceRunner(_host.Pipette)
        {
            Logger = _host.Logger,
            Stage = Stage,
            ConfirmHandler = message => Application.Current.Dispatcher.Invoke(() =>
                MessageBox.Show(message, $"시퀀스 '{Name}'", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK),
        };

        _cancel = new CancellationTokenSource();
        CancellationToken token = _cancel.Token;
        IsRunning = true;
        string message = string.Empty;
        int total = Steps.Count;
        try
        {
            await _host.RunAsync($"시퀀스 '{Name}'", () => runner.Run(sequence, startIndex, token, (index, state, detail) =>
            {
                int row = index + offset;
                if (row >= Steps.Count) return;
                Steps[row].SetState(state, detail);
                if (state == KeytoSp13StepState.Running)
                    ProgressText = $"진행 {row + 1} / {total} — {Steps[row].TypeName}";
            }, out message));
        }
        finally
        {
            IsRunning = false;
            _cancel.Dispose();
            _cancel = null;
        }

        ProgressText = message;
        _host.LastResult = $"시퀀스 '{Name}': {message}";

        if (stepCount != null && offset + 1 < Steps.Count && Steps[offset].State != KeytoSp13StepState.Failed)
            SelectedStep = Steps[offset + 1];
    }

    /// <summary>시퀀스를 끝내고 헤드를 세운다. 다시 움직이려면 제어 화면의 [정지 해제] 뒤 초기화가 필요하다.</summary>
    [RelayCommand]
    private void StopSequence()
    {
        _cancel?.Cancel();
        if (_host.StopCommand.CanExecute(null))
            _host.StopCommand.Execute(null);
    }

    public void Dispose()
    {
        _cancel?.Cancel();
    }
}
