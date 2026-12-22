using System.ComponentModel;
using System.Windows;
using LabController.ViewModels;

namespace LabController.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _closing;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        // 장비를 세우고 포트 · 마스터를 놓은 뒤에 닫는다.
        e.Cancel = true;
        if (_closing) return;
        if (_vm.IsAnyMoving && MessageBox.Show(this, "움직이는 장비가 있습니다. 모두 정지하고 종료할까요?", "종료",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        _closing = true;
        IsEnabled = false;
        try { await _vm.ShutdownAsync(); }
        finally { Application.Current.Shutdown(); }
    }
}
