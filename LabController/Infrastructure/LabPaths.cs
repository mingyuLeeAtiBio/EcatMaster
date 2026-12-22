using System.IO;

namespace LabController.Infrastructure;

/// <summary>
/// 이 앱의 데이터 폴더 (%LOCALAPPDATA%\LabController): settings.json, logs\, Sequences\, RegisterBackups\.
/// 축 별칭 · 인터록 · 원점 설정은 장비의 구성이므로 EcatMaster 의 devices.json 을 함께 쓴다.
/// </summary>
public static class LabPaths
{
    public static string Root { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LabController");

    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string LogDir => Path.Combine(Root, "logs");
}
