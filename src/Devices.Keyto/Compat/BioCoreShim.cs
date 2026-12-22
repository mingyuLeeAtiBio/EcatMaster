// 원본(ATI_BIO_MVVM)의 BioCore 에서 SP13 코드가 실제로 쓰는 형식만 같은 이름으로 옮긴 호환 계층.
// 원본 소스를 거의 그대로 컴파일하기 위한 것이므로 여기에 새 기능을 넣지 않는다.

namespace BioCore.Models
{
    using BioCore.Services;

    /// <summary>원본의 모듈(Task 큐) 자리. 이 솔루션에는 모듈이 없어 항상 null 로 둔다.</summary>
    public interface IModule;

    public interface IComponent
    {
        IModule? ParentModule { get; set; }
        ISettings Settings { get; }

        /// <summary>실제 장치 대신 가상 장치로 동작 중이면 true.</summary>
        bool IsSimulationMode => false;
    }
}

namespace BioCore.Services
{
    public interface ISettings;

    public enum LogLevel
    {
        Debug,
        Info,
        Warning,
        Error,
    }

    public interface ILoggerService
    {
        void LogInfo(string message, string publisher = "");
        void LogWarning(string message, string publisher = "");
        void LogError(string message, string publisher = "");
        void LogDebug(string message, string publisher = "");
    }
}

namespace BioCore.ViewModels
{
    using System.Windows;
    using BioCore.Services;
    using CommunityToolkit.Mvvm.ComponentModel;

    public abstract class ViewModelBase : ObservableObject, IDisposable
    {
        protected readonly ILoggerService? _loggerService;

        protected ViewModelBase(ILoggerService? loggerService) => _loggerService = loggerService;

        /// <summary>되돌릴 수 없는 동작 앞의 확인. 예 → true. 기본 선택은 아니요.</summary>
        protected static bool Confirm(string message, string title)
        {
            var owner = Application.Current?.MainWindow;
            var result = owner is { IsLoaded: true }
                ? MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                : MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            return result == MessageBoxResult.Yes;
        }

        protected bool IsDisposed { get; private set; }

        /// <summary>최초 호출만 true. 하위 클래스의 Dispose 첫 줄에서 쓴다.</summary>
        protected bool MarkDisposed()
        {
            if (IsDisposed) return false;
            IsDisposed = true;
            return true;
        }

        public virtual void Dispose() => IsDisposed = true;
    }
}
