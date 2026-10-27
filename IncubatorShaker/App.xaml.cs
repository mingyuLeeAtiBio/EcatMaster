using System.Diagnostics;
using System.Windows;
using Microsoft.Extensions.Logging;

namespace IncubatorShaker;

public partial class App : Application
{
    /// <summary>SOEM 은 NIC 을 단독으로 잡으므로 두 번 실행되면 안 된다.</summary>
    private static Mutex? _single;

    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    protected override void OnStartup(StartupEventArgs e)
    {
        _single = new Mutex(true, @"Local\IncubatorShaker.SingleInstance", out bool first);
        if (!first)
        {
            Shutdown();
            return;
        }

        // 저사양 CPU 에서 UI·백그라운드 작업이 EtherCAT 사이클을 밀어내지 않도록 프로세스 우선순위를 올린다
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch { /* 권한 없으면 무시 */ }

        // 패널 장비: 시스템 절전·화면 꺼짐 방지 (절전 들어가면 EtherCAT 사이클이 멈춘다)
        SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);

        DispatcherUnhandledException += (_, args) =>
        {
            FileLog.Write(LogLevel.Critical, $"처리되지 않은 예외: {args.Exception}");
            (MainWindow as MainWindow)?.EmergencyStop();
            args.Handled = true;
        };

        base.OnStartup(e);
        new MainWindow().Show();
    }
}
