using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;

namespace IncubatorShaker;

/// <summary>
/// 인큐베이터 쉐이커 터치 패널 화면. 기능은 RPM 입력(키패드), 운전, 정지, 재연결뿐이다.
/// 상태 표시는 200 ms 타이머로만 갱신한다 (저사양 CPU 에서 UI 가 EtherCAT 스레드를 방해하지 않도록).
/// </summary>
public partial class MainWindow : Window
{
    private readonly PanelSettings _settings = PanelSettings.Load();
    private readonly MotorController _motor;
    private readonly DispatcherTimer _timer;

    /// <summary>키패드 입력 문자열 (숫자만).</summary>
    private string _entry;

    /// <summary>운전 직후 true: 다음 숫자 입력은 기존 값을 지우고 새로 시작.</summary>
    private bool _replaceOnNextDigit = true;

    private bool _closing;
    private bool _closeReady;
    private string? _lastState;

    // 이상 감지(상승 에지)용 직전 상태. 같은 이상으로 알림이 반복해서 뜨지 않게 한다
    private bool _prevCommOk = true;
    private bool _prevFault;
    private string? _prevError;

    private static readonly Brush OkBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2F, 0xBF, 0x71)));
    private static readonly Brush WarnBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF5, 0xA5, 0x24)));
    private static readonly Brush BadBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)));
    private static readonly Brush DimBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0xA3, 0xAF)));
    private static readonly Brush IdleBadge = Freeze(new SolidColorBrush(Color.FromRgb(0x3A, 0x41, 0x4C)));
    private static readonly Brush RunBadge = Freeze(new SolidColorBrush(Color.FromRgb(0x1F, 0x8A, 0x52)));
    private static readonly Brush FaultBadge = Freeze(new SolidColorBrush(Color.FromRgb(0xC4, 0x37, 0x3C)));

    public MainWindow()
    {
        InitializeComponent();

        // 개발 PC 확인용 실행 인자 (설정 파일은 바꾸지 않음): --sim 가상 드라이브, --window 창 모드
        var args = Environment.GetCommandLineArgs();
        if (args.Contains("--sim")) _settings.ForceSimulate = true;
        bool fullScreen = _settings.FullScreen && !args.Contains("--window");

        _motor = new MotorController(_settings);
        if (_settings.UseSimulation) KeyDown += SimFault_KeyDown;

        double max = _settings.EffectiveMaxRpm;
        _entry = Math.Clamp(Math.Round(_settings.LastRpm), 0, max).ToString(CultureInfo.InvariantCulture);
        LimitText.Text = $"0 ~ {max:0}  (최대 {max:0})";
        EntryText.Text = _entry;

        if (fullScreen)
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }

        FileLog.Written += OnLogWritten;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => RefreshStatus();
        Loaded += async (_, _) =>
        {
            _timer.Start();
            await ConnectAtStartupAsync();
        };
    }

    // ------------------------------------------------------------------ 키패드

    private void Digit_Click(object sender, RoutedEventArgs e)
    {
        var digit = (string)((Button)sender).Content;
        string next = _replaceOnNextDigit ? digit : _entry + digit;
        next = next.TrimStart('0');
        if (next.Length == 0) next = "0";

        double max = _settings.EffectiveMaxRpm;
        if (double.Parse(next, CultureInfo.InvariantCulture) > max)
        {
            ShowMessage($"최대 {max:0} r/min 까지 입력할 수 있습니다.", warn: true);
            return;
        }
        SetEntry(next);
    }

    private void Back_Click(object sender, RoutedEventArgs e) =>
        SetEntry(_replaceOnNextDigit || _entry.Length <= 1 ? "0" : _entry[..^1]);

    private void Clear_Click(object sender, RoutedEventArgs e) => SetEntry("0");

    private void SetEntry(string value)
    {
        _entry = value;
        _replaceOnNextDigit = false;
        EntryText.Text = value;
    }

    // ------------------------------------------------------------------ 운전 / 정지 / 재연결

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        double rpm = double.Parse(_entry, CultureInfo.InvariantCulture);
        if (rpm <= 0)
        {
            ShowMessage("RPM 을 입력하세요.", warn: true);
            return;
        }

        RunButton.IsEnabled = false;
        try
        {
            var error = await _motor.RunAsync(rpm);
            if (error is not null)
            {
                ShowMessage(error, warn: true);
                ShowAlert("운전 실패", error, "드라이브 상태와 케이블을 확인하세요. 통신이 끊겼으면 [재연결]을 누르세요.");
                return;
            }
            _replaceOnNextDigit = true;
            _settings.LastRpm = rpm;
            _settings.Save();
            ShowMessage($"{rpm:0} r/min 운전");
        }
        finally
        {
            _prevError = _motor.GetSnapshot().Error;   // 방금 알린 거부 사유를 상태 감시가 다시 띄우지 않도록
            RunButton.IsEnabled = true;
            RefreshStatus();
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        _motor.Stop();
        ShowMessage("정지");
        RefreshStatus();
    }

    private async void Reconnect_Click(object sender, RoutedEventArgs e) => await ConnectAsync(reconnect: true);

    /// <summary>
    /// 부팅 직후 자동 실행되면 드라이브가 PC 보다 늦게 켜질 수 있으므로, 설정 시간 동안 3 초 간격으로 다시 시도한다.
    /// 끝내 실패할 때만 알림창을 띄운다. 그 사이 사용자가 [재연결]로 연결했거나 종료 중이면 멈춘다.
    /// </summary>
    private async Task ConnectAtStartupAsync()
    {
        long deadline = Environment.TickCount64 + Math.Max(0, _settings.StartupRetrySeconds) * 1000L;
        for (int attempt = 1; ; attempt++)
        {
            if (_closing || _motor.GetSnapshot().Connected) return;
            bool last = Environment.TickCount64 + 3000 >= deadline;
            if (await ConnectAsync(reconnect: false, alertOnError: last) || last) return;

            ShowMessage($"드라이브 대기 중… 3초 후 다시 연결 ({attempt}회 실패)", warn: true);
            await Task.Delay(3000);
        }
    }

    private async Task<bool> ConnectAsync(bool reconnect, bool alertOnError = true)
    {
        ReconnectButton.IsEnabled = false;
        RunButton.IsEnabled = false;
        try
        {
            void Progress(string text) => Dispatcher.BeginInvoke(() => { CommText.Text = text; CommLed.Fill = WarnBrush; });
            if (reconnect) _motor.TestFault = null;   // 시험용 고장 주입은 재연결로 해소
            var error = reconnect ? await _motor.ReconnectAsync(Progress) : await _motor.ConnectAsync(Progress);
            ShowMessage(error ?? $"연결됨: {_motor.AdapterDescription}", warn: error is not null);
            _prevCommOk = true;
            _prevFault = false;
            _prevError = null;
            if (error is not null && alertOnError)
                ShowAlert("모터 연결 실패", error, "EtherCAT 케이블과 드라이브 전원을 확인한 뒤 [재연결]을 누르세요.");
            else if (AlertOverlay.Visibility == Visibility.Visible && reconnect)
                AlertOverlay.Visibility = Visibility.Collapsed;   // 재연결 성공이면 이전 알림은 해소됨
            return error is null;
        }
        finally
        {
            ReconnectButton.IsEnabled = true;
            RunButton.IsEnabled = true;
            RefreshStatus();
        }
    }

    /// <summary>예외 처리기에서 호출. 무조건 감속 정지 명령.</summary>
    public void EmergencyStop()
    {
        try { _motor.Stop(); } catch { /* ignore */ }
    }

    // ------------------------------------------------------------------ 상태 표시

    private void RefreshStatus()
    {
        if (_motor.IsBusy && !_motor.GetSnapshot().Connected) return;   // 연결 중엔 진행 문구 유지

        var s = _motor.GetSnapshot();
        ActualRpmText.Text = s.ActualRpm.ToString("0", CultureInfo.InvariantCulture);

        if (!s.Connected)
        {
            SetComm(DimBrush, "연결 안 됨");
            SetState("미연결", IdleBadge);
            return;
        }
        if (!s.CommOk) SetComm(BadBrush, "통신 끊김 — 재연결");
        else SetComm(OkBrush, "연결됨");
        DetectFaults(s);

        if (s.Fault) SetState($"알람 0x{s.ErrorCode:X4}", FaultBadge);
        else if (s.Running) SetState("운전 중", RunBadge);
        else if (s.ActualRpm >= 1) SetState("감속 중", IdleBadge);
        else SetState(s.Enabled ? "정지 (서보 ON)" : "정지", IdleBadge);

        RunButton.Content = s.Running ? "▶  속도 적용" : "▶  운전";
    }

    /// <summary>운전 중 생긴 이상을 상승 에지에서 한 번씩 알린다.</summary>
    private void DetectFaults(MotorSnapshot s)
    {
        if (_prevCommOk && !s.CommOk)
        {
            FileLog.Write(LogLevel.Error, "EtherCAT 통신 끊김");
            _motor.Stop();
            ShowAlert("통신 끊김", "모터 드라이브와의 EtherCAT 통신이 끊겼습니다.",
                "케이블·드라이브 전원을 확인한 뒤 [재연결]을 누르세요. 드라이브는 통신 이상 시 스스로 정지합니다.");
        }
        else if (!_prevFault && s.Fault)
        {
            FileLog.Write(LogLevel.Error, $"드라이브 알람 0x{s.ErrorCode:X4}");
            _motor.Stop();   // 알람 리셋 후 저절로 다시 돌지 않도록 운전 명령 해제
            ShowAlert("드라이브 알람", $"모터 드라이브에 알람이 발생했습니다 (코드 0x{s.ErrorCode:X4}).",
                "원인을 제거한 뒤 [운전]을 누르면 알람 리셋 후 다시 운전합니다.");
        }
        else if (s.Error is not null && s.Error != _prevError)
        {
            FileLog.Write(LogLevel.Error, $"동작 오류: {s.Error}");
            ShowAlert("동작 오류", $"모터 동작 중 오류가 발생했습니다: {s.Error}", "[정지] 후 상태를 확인하세요.");
        }
        _prevCommOk = s.CommOk;
        _prevFault = s.Fault;
        _prevError = s.Error;
    }

    private void ShowAlert(string title, string text, string hint)
    {
        AlertTitle.Text = $"⚠  {title}";
        AlertText.Text = text;
        AlertHint.Text = hint;
        AlertOverlay.Visibility = Visibility.Visible;
    }

    private void AlertOk_Click(object sender, RoutedEventArgs e) => AlertOverlay.Visibility = Visibility.Collapsed;

    /// <summary>--sim 전용 화면 시험: F8 통신 끊김, F9 드라이브 알람, F7 정상 복귀 (재연결해도 복귀).</summary>
    private void SimFault_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        switch (e.Key)
        {
            case System.Windows.Input.Key.F8: _motor.TestFault = s => s with { CommOk = false, ActualRpm = 0, Running = false }; break;
            case System.Windows.Input.Key.F9: _motor.TestFault = s => s with { Fault = true, ErrorCode = 0x7300, ActualRpm = 0, Running = false }; break;
            case System.Windows.Input.Key.F7: _motor.TestFault = null; break;
        }
    }

    private void SetComm(Brush led, string text)
    {
        if (CommText.Text != text) CommText.Text = text;
        if (CommLed.Fill != led) CommLed.Fill = led;
    }

    private void SetState(string text, Brush badge)
    {
        if (_lastState == text) return;
        _lastState = text;
        StateText.Text = text;
        StateBadge.Background = badge;
    }

    private void ShowMessage(string text, bool warn = false)
    {
        MessageText.Text = $"{DateTime.Now:HH:mm:ss}  {text}";
        MessageText.Foreground = warn ? WarnBrush : DimBrush;
    }

    private void OnLogWritten(LogLevel level, string message)
    {
        if (level < LogLevel.Warning) return;
        Dispatcher.BeginInvoke(() => ShowMessage(message, warn: true));
    }

    // ------------------------------------------------------------------ 종료

    private void Exit_Click(object sender, RoutedEventArgs e) => ExitOverlay.Visibility = Visibility.Visible;

    private void ExitCancel_Click(object sender, RoutedEventArgs e) => ExitOverlay.Visibility = Visibility.Collapsed;

    private void ExitConfirm_Click(object sender, RoutedEventArgs e) => Close();

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closeReady) { base.OnClosing(e); return; }
        e.Cancel = true;
        if (_closing) return;
        _closing = true;

        _timer.Stop();
        FileLog.Written -= OnLogWritten;
        ShowMessage("정지 후 종료 중…");
        IsEnabled = false;
        try
        {
            await _motor.ShutdownAsync();
        }
        finally
        {
            _closeReady = true;
            // 미연결이면 ShutdownAsync 가 동기로 끝나 아직 Closing 처리 중이다. 그때 Close() 를 부르면 WPF 가 예외를 던지므로
            // 이번 Closing 이 끝난 뒤에 다시 닫는다
            Dispatcher.BeginInvoke(Close);
        }
    }

    private static Brush Freeze(Brush b)
    {
        b.Freeze();
        return b;
    }
}
