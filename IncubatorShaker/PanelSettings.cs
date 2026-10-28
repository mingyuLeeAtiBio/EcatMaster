using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IncubatorShaker;

/// <summary>
/// %LOCALAPPDATA%\IncubatorShaker\settings.json. 첫 실행 때 기본값으로 만들어진다.
/// 현장에서 바꿀 일이 있는 값만 둔다 (터치 화면에는 설정 UI 없음).
/// </summary>
public sealed class PanelSettings
{
    /// <summary>코드 상한. 설정 파일로 이보다 높일 수 없다.</summary>
    public const double HardMaxRpm = 500;

    /// <summary>입력 상한 [r/min]. HardMaxRpm 이하로만 적용된다.</summary>
    public double MaxRpm { get; set; } = HardMaxRpm;

    /// <summary>마지막으로 운전한 RPM (다음 실행 때 입력란 초기값).</summary>
    public double LastRpm { get; set; } = 100;

    /// <summary>제어할 축 번호 (EtherCAT 에 연결된 Oriental 드라이브 등록 순서, 1-based).</summary>
    public int AxisId { get; set; } = 1;

    /// <summary>true 면 반대 방향으로 회전.</summary>
    public bool Reverse { get; set; }

    /// <summary>가감속 [r/min/s]. 0 이면 드라이브에 저장된 6083h/6084h 값을 쓴다.</summary>
    public double AccelerationRpmPerSec { get; set; }

    /// <summary>마지막으로 연결에 성공한 NIC (\Device\NPF_{GUID}). 재연결 때 먼저 시도한다.</summary>
    public string AdapterName { get; set; } = "";

    /// <summary>시작 시 드라이브 연결을 다시 시도하는 시간 [s]. 부팅 직후 드라이브가 늦게 켜지는 경우 대비. 0 = 한 번만.</summary>
    public int StartupRetrySeconds { get; set; } = 60;

    /// <summary>EtherCAT 사이클 [us].</summary>
    public int CycleTimeUs { get; set; } = 2000;

    /// <summary>실시간 스레드 고정 코어. -1 = 고정 안 함. LattePanda(4코어)는 3 권장.</summary>
    public int CpuCore { get; set; } = -1;

    /// <summary>하드웨어 없이 가상 드라이브로 실행 (화면 확인용).</summary>
    public bool Simulate { get; set; }

    /// <summary>전체 화면(테두리 없음). 개발 PC 에서는 false 로.</summary>
    public bool FullScreen { get; set; } = true;

    /// <summary>실행 인자 --sim (파일에 저장하지 않음).</summary>
    [JsonIgnore] public bool ForceSimulate { get; set; }

    [JsonIgnore] public bool UseSimulation => Simulate || ForceSimulate;

    [JsonIgnore] public double EffectiveMaxRpm =>MaxRpm > 0 ? Math.Min(MaxRpm, HardMaxRpm) : HardMaxRpm;

    public static string Folder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IncubatorShaker");
    public static string FilePath { get; } = Path.Combine(Folder, "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static PanelSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<PanelSettings>(File.ReadAllText(FilePath)) ?? new PanelSettings();
        }
        catch
        {
            // 깨진 파일은 기본값으로 덮어쓴다
        }
        var s = new PanelSettings();
        s.Save();
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch
        {
            // 저장 실패는 동작에 영향 없음
        }
    }
}
