using System.IO;
using System.Windows;
using LabController.Infrastructure;
using LabController.ViewModels;
using LabController.Views;
using Pipette.Keyto;

namespace LabController;

public partial class App : Application
{
    /// <summary>NIC 와 COM 포트를 단독으로 잡으므로 두 번 실행되면 안 된다.</summary>
    private static Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _single = new Mutex(true, @"Local\LabController.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("LabController 가 이미 실행 중입니다.", "LabController", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        KeytoPaths.DataRoot = LabPaths.Root;
        var log = new AppLog(LabPaths.LogDir);
        var vm = new MainViewModel(LabSettings.Load(log), log);

        // 화면 오류로 앱이 죽으면 정지 버튼도 사라진다. 장비를 세우고 화면은 살려 둔다.
        DispatcherUnhandledException += (_, args) =>
        {
            log.LogError($"처리되지 않은 예외 — 모든 장비를 정지합니다: {args.Exception}", "앱");
            vm.StopAll();
            args.Handled = true;
        };

        Exit += (_, _) => log.Dispose();
        MainWindow = new MainWindow(vm);
        MainWindow.Show();
    }
}
