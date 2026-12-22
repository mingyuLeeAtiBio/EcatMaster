using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using BioCore.Services;
using BioCore.Services.Logging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LabController.Infrastructure;

namespace LabController.ViewModels;

/// <summary>화면 아래 공통 로그. 최근 줄이 맨 위다.</summary>
public sealed partial class LogViewModel : ObservableObject
{
    private const int MaxLines = 500;

    private readonly AppLog _log;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    public ObservableCollection<LogEntry> Lines { get; } = new();

    /// <summary>통신 줄(TX/RX)도 화면과 파일에 남긴다.</summary>
    [ObservableProperty] private bool _showDebug;

    [ObservableProperty] private bool _errorsOnly;

    public LogViewModel(AppLog log)
    {
        _log = log;
        log.Added += entry => _dispatcher.BeginInvoke(DispatcherPriority.Background, () => Add(entry));
    }

    partial void OnShowDebugChanged(bool value) => _log.IncludeDebug = value;

    private void Add(LogEntry entry)
    {
        if (ErrorsOnly && entry.Level != LogLevel.Error) return;
        Lines.Insert(0, entry);
        while (Lines.Count > MaxLines) Lines.RemoveAt(Lines.Count - 1);
    }

    [RelayCommand]
    private void Clear() => Lines.Clear();

    [RelayCommand]
    private void OpenFolder()
    {
        Directory.CreateDirectory(_log.Directory);
        Process.Start(new ProcessStartInfo(_log.Directory) { UseShellExecute = true });
    }
}
