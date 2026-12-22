using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Pipette.Keyto.Models;
using System.Globalization;
using System.IO;

namespace Pipette.Keyto.ViewModels;

// 레지스터 백업: 기기 값을 파일로 저장하고, 파일을 불러와 표에 보이고, 기기와 견주고, 다른 값만 기기에 쓴다.
// 파일을 불러오는 것만으로는 기기에 아무것도 쓰지 않는다.
public sealed partial class KeytoSp13ControlViewModel
{
    private const string BackupFilter = "레지스터 백업 (*.json)|*.json|모든 파일 (*.*)|*.*";

    private KeytoSp13RegisterBackup? _backup;

    /// <summary>[기기와 비교] 결과. 키는 (대상, 인덱스, 서브 인덱스).</summary>
    private readonly Dictionary<(KeytoSp13RegisterTarget, int, int), string> _backupDiffs = new();

    /// <summary>불러온 백업 파일 이름과 저장 시각.</summary>
    [ObservableProperty] private string _backupFileText = "불러온 백업 없음";

    [ObservableProperty] private bool _hasBackup;

    private static string BackupDirectory
    {
        get
        {
            string directory = Path.Combine(KeytoPaths.DataRoot, "RegisterBackups");
            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    /// <summary>목록의 읽을 수 있는 레지스터 전부를 모든 채널에서 읽어 파일 하나로 저장한다.</summary>
    [RelayCommand]
    private Task BackupRegistersAsync()
    {
        var dialog = new SaveFileDialog
        {
            Filter = BackupFilter,
            InitialDirectory = BackupDirectory,
            FileName = $"sp13-registers-{DateTime.Now:yyyy-MM-dd-HHmmss}.json",
        };
        if (dialog.ShowDialog() != true)
            return Task.CompletedTask;

        string path = dialog.FileName;
        string port = PortName;
        BackupSummary = null;
        return RunAsync("레지스터 백업", () =>
        {
            var backup = new KeytoSp13RegisterBackup { SavedAt = DateTime.Now, Port = port, ChannelCount = _pipette.TipCount };
            int failed = 0;
            foreach (var definition in KeytoSp13RegisterCatalog.All.Where(d => d.CanRead))
            {
                Dictionary<string, long?> values = ReadFromDevice(definition);
                failed += values.Count(v => v.Value == null);
                backup.Registers.Add(new KeytoSp13RegisterBackupEntry
                {
                    Target = definition.Target,
                    Index = definition.Target == KeytoSp13RegisterTarget.System ? "0" : definition.Index.ToString("X4", CultureInfo.InvariantCulture),
                    Sub = definition.SubIndex,
                    Name = definition.Name,
                    Values = values,
                });
            }

            backup.Save(path);
            BackupSummary = $"레지스터 {backup.Registers.Count}개 저장, 읽지 못한 값 {failed}개 — {Path.GetFileName(path)}";
            return true;
        }).ContinueWith(_ => LastResult = BackupSummary ?? LastResult, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>마지막 백업 · 비교 · 적용의 요약. 작업 스레드가 적고 끝난 뒤 화면 스레드가 결과 줄에 옮긴다.</summary>
    private string? BackupSummary { get; set; }

    /// <summary>백업 파일을 열어 표의 "백업 값" 칸에 보인다. 기기에는 쓰지 않는다.</summary>
    [RelayCommand]
    private void LoadBackup()
    {
        var dialog = new OpenFileDialog { Filter = BackupFilter, InitialDirectory = BackupDirectory };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            _backup = KeytoSp13RegisterBackup.Load(dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            LastResult = $"백업 불러오기 실패: {ex.Message}";
            return;
        }

        _backupDiffs.Clear();
        HasBackup = true;
        BackupFileText = $"{Path.GetFileName(dialog.FileName)} · {_backup.SavedAt:yyyy-MM-dd HH:mm} · {_backup.Port} · 레지스터 {_backup.Registers.Count}개";
        ShowBackupInRows();
        LastResult = "백업을 불러왔습니다. 기기에는 쓰지 않았습니다 — [기기와 비교] 로 차이를 보고 [기기 적용] 으로 씁니다.";
    }

    /// <summary>불러온 백업의 값을 지금 기기 값과 견줘 줄마다 같음 · 다른 채널을 보인다.</summary>
    [RelayCommand]
    private Task CompareBackupAsync()
    {
        KeytoSp13RegisterBackup? backup = _backup;
        if (backup == null)
            return Task.CompletedTask;

        BackupSummary = null;
        return RunAsync("백업과 기기 비교", () =>
        {
            var diffs = new Dictionary<(KeytoSp13RegisterTarget, int, int), string>();
            int different = 0;
            foreach (var definition in KeytoSp13RegisterCatalog.All.Where(d => d.CanRead))
            {
                KeytoSp13RegisterBackupEntry? entry = backup.Find(definition);
                if (entry == null)
                    continue;

                List<string> keys = DifferentKeys(entry, ReadFromDevice(definition));
                if (keys.Count > 0) different++;
                diffs[Key(definition)] = keys.Count == 0 ? "같음" : DescribeKeys(definition, keys);
            }

            lock (_backupDiffs)
            {
                _backupDiffs.Clear();
                foreach (var pair in diffs) _backupDiffs[pair.Key] = pair.Value;
            }
            BackupSummary = $"백업과 다른 레지스터 {different}개";
            return true;
        }).ContinueWith(_ =>
        {
            ShowBackupInRows();
            LastResult = BackupSummary ?? LastResult;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>
    /// 백업의 값을 기기에 쓴다. 되돌려 써도 되는 레지스터(<see cref="KeytoSp13RegisterCatalog.IsRestorable"/>) 가운데
    /// 지금 기기 값과 다른 채널에만 쓰고, 쓴 뒤 다시 읽어 확인한다.
    /// </summary>
    [RelayCommand]
    private Task ApplyBackupAsync()
    {
        KeytoSp13RegisterBackup? backup = _backup;
        if (backup == null)
            return Task.CompletedTask;

        if (!Confirm(
                "불러온 백업의 값을 기기에 씁니다.\n" +
                "· 대상: 전원이 꺼져도 남는 설정 레지스터 중 기기 값과 다른 것\n" +
                "· 제외: 주소 · 통신 속도 · 재시작 · 정지 · 상태 레지스터\n" +
                "기기 설정이 바뀝니다. 계속할까요?", "백업을 기기에 적용"))
            return Task.CompletedTask;

        BackupSummary = null;
        return RunAsync("백업을 기기에 적용", () =>
        {
            int written = 0, failed = 0;
            bool systemChanged = false;
            foreach (var definition in KeytoSp13RegisterCatalog.All.Where(KeytoSp13RegisterCatalog.IsRestorable))
            {
                KeytoSp13RegisterBackupEntry? entry = backup.Find(definition);
                if (entry == null)
                    continue;

                List<string> keys = DifferentKeys(entry, ReadFromDevice(definition));
                foreach (string key in keys)
                {
                    long value = entry.Values[key]!.Value;
                    if ((definition.Min is long min && value < min) || (definition.Max is long max && value > max))
                    {
                        _loggerService?.LogWarning($"백업 값 {value} 이(가) {TargetName(definition.Target)} {definition.Name} 범위 밖이라 쓰지 않는다.");
                        failed++;
                        continue;
                    }

                    if (Write(definition.Target, MaskOf(key), definition.Index, definition.SubIndex, value))
                        written++;
                    else
                        failed++;
                }

                // 노드가 값을 받아들였는지 다시 읽어 견준다.
                if (keys.Count > 0)
                {
                    failed += DifferentKeys(entry, ReadFromDevice(definition)).Count(keys.Contains) > 0 ? 1 : 0;
                    systemChanged |= definition.Target == KeytoSp13RegisterTarget.System;
                }
            }

            BackupSummary = $"기기 적용: 쓴 값 {written}개, 실패 {failed}개" +
                            (systemChanged ? " — 시스템 레지스터는 [시스템 저장] 을 눌러야 전원이 꺼져도 남습니다" : "");
            return failed == 0;
        }).ContinueWith(_ => LastResult = BackupSummary ?? LastResult, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>표의 줄마다 불러온 백업 값과 비교 결과를 적는다. 화면 스레드에서 부른다.</summary>
    private void ShowBackupInRows()
    {
        foreach (var row in RegisterRows)
        {
            KeytoSp13RegisterBackupEntry? entry = _backup?.Find(row.Definition);
            row.BackupText = entry == null ? string.Empty : FormatValues(row.Definition, entry.Values);
            lock (_backupDiffs)
                row.DiffText = _backupDiffs.TryGetValue(Key(row.Definition), out string? diff) ? diff : string.Empty;
        }
    }

    private static (KeytoSp13RegisterTarget, int, int) Key(KeytoSp13RegisterDefinition definition) =>
        (definition.Target, definition.Target == KeytoSp13RegisterTarget.System ? 0 : definition.Index, definition.SubIndex);

    private static bool IsPerChannel(KeytoSp13RegisterTarget target) =>
        target is KeytoSp13RegisterTarget.Adp or KeytoSp13RegisterTarget.ZAxis;

    /// <summary>레지스터 하나를 모든 채널에서 읽는다. 키는 채널 번호, 채널이 없는 대상은 "0". 읽지 못하면 값이 null.</summary>
    private Dictionary<string, long?> ReadFromDevice(KeytoSp13RegisterDefinition definition)
    {
        var values = new Dictionary<string, long?>();
        if (definition.Target == KeytoSp13RegisterTarget.System)
        {
            values[KeytoSp13RegisterBackup.SingleKey] = _pipette.ReadSystemRegister(definition.SubIndex);
            return values;
        }

        bool[] all = Enumerable.Repeat(true, _pipette.TipCount).ToArray();
        long?[]? read = _pipette.ReadNodeObject(ToNode(definition.Target), all, definition.Index, definition.SubIndex);
        if (!IsPerChannel(definition.Target))
        {
            values[KeytoSp13RegisterBackup.SingleKey] = read is { Length: > 0 } ? read[0] : null;
            return values;
        }

        for (int i = 0; i < _pipette.TipCount; i++)
            values[(i + 1).ToString(CultureInfo.InvariantCulture)] = read != null && i < read.Length ? read[i] : null;
        return values;
    }

    /// <summary>백업에 값이 있고 기기 값과 다른(또는 기기에서 읽지 못한) 키.</summary>
    private static List<string> DifferentKeys(KeytoSp13RegisterBackupEntry entry, Dictionary<string, long?> device) =>
        entry.Values.Where(v => v.Value != null && (!device.TryGetValue(v.Key, out long? now) || now != v.Value))
            .Select(v => v.Key).ToList();

    private static string DescribeKeys(KeytoSp13RegisterDefinition definition, List<string> keys) =>
        IsPerChannel(definition.Target) ? $"다름: 채널 {string.Join(",", keys)}" : "다름";

    private static string FormatValues(KeytoSp13RegisterDefinition definition, Dictionary<string, long?> values)
    {
        if (!IsPerChannel(definition.Target))
            return values.Values.FirstOrDefault()?.ToString(CultureInfo.InvariantCulture) ?? "?";

        return string.Join("  ", values.OrderBy(v => int.TryParse(v.Key, out int channel) ? channel : 0)
            .Select(v => $"{v.Key}:{v.Value?.ToString(CultureInfo.InvariantCulture) ?? "?"}"));
    }

    /// <summary>값의 키(채널 번호)를 그 채널 하나만 고른 선택 배열로 바꾼다.</summary>
    private bool[] MaskOf(string key)
    {
        var mask = new bool[_pipette.TipCount];
        if (int.TryParse(key, out int channel) && channel >= 1 && channel <= mask.Length)
            mask[channel - 1] = true;
        else if (mask.Length > 0)
            mask[0] = true;
        return mask;
    }
}
