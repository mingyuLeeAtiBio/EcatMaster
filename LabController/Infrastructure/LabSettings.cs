using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using BioCore.Services;
using EcatMaster.Infrastructure;
using Pipette.Keyto.Models;

namespace LabController.Infrastructure;

/// <summary>모터(EtherCAT) 연결과 입력값. 의미는 EcatMaster 의 <see cref="UserSettings"/> 와 같다.</summary>
public sealed class MotorSettings
{
    public bool UseSimulation { get; set; }
    public string? AdapterName { get; set; }
    public int CycleTimeUs { get; set; } = 2000;
    public int AxisCount { get; set; } = 12;
    public bool RemapPdo { get; set; } = true;
    public int CpuCore { get; set; } = -1;
    public int DcSyncOffsetUs { get; set; } = 500;
    public int SyncErrorCounterLimit { get; set; } = 300;
    public string Unit { get; set; } = "um";
    public double LeadUm { get; set; } = 10_000;

    public double TargetPosition { get; set; } = 1000;
    public double Velocity { get; set; } = 1000;
    public double Acceleration { get; set; } = 300_000;
    public double Deceleration { get; set; } = 300_000;
    public double JogVelocity { get; set; } = 500;

    /// <summary>첫 실행: EcatMaster 에서 맞춰 둔 연결 설정을 가져온다(읽기만 한다).</summary>
    public static MotorSettings FromEcatMaster()
    {
        var u = UserSettings.Load();
        return new MotorSettings
        {
            UseSimulation = u.UseSimulation,
            AdapterName = u.AdapterName,
            CycleTimeUs = u.CycleTimeUs,
            AxisCount = u.AxisCount,
            RemapPdo = u.RemapPdo,
            CpuCore = u.CpuCore,
            DcSyncOffsetUs = u.DcSyncOffsetUs > 0 ? u.DcSyncOffsetUs : 500,
            SyncErrorCounterLimit = u.SyncErrorCounterLimit,
            Unit = u.Unit,
            LeadUm = u.LeadUm,
            TargetPosition = u.TargetPosition,
            Velocity = u.Velocity,
            Acceleration = u.Acceleration,
            Deceleration = u.Deceleration,
            JogVelocity = u.JogVelocity,
        };
    }
}

/// <summary>앱 설정 파일 하나 (%LOCALAPPDATA%\LabController\settings.json).</summary>
public sealed class LabSettings
{
    public MotorSettings Motor { get; set; } = new();
    public KeytoSp13MultiChannelSettings Sp13 { get; set; } = new();

    /// <summary>SP13 의 Z 가 이 값(µm) 이하일 때만 축 1 · 3 이 움직인다. 정하기 전에는 맨 위(0)에서만 움직인다.</summary>
    public int Sp13SafeZUm { get; set; }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private ILoggerService? _log;

    public static LabSettings Load(ILoggerService log)
    {
        LabSettings? loaded = null;
        if (File.Exists(LabPaths.SettingsFile))
        {
            try
            {
                loaded = JsonSerializer.Deserialize<LabSettings>(File.ReadAllText(LabPaths.SettingsFile), JsonOpts);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // 팁 보정값이 들어 있는 파일이므로 다음 저장이 덮어쓰기 전에 사본을 남긴다.
                string backup = LabPaths.SettingsFile + $".broken-{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(LabPaths.SettingsFile, backup); } catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { backup = "(사본 저장 실패)"; }
                log.LogError($"설정 파일을 읽지 못해 기본값으로 시작합니다: {ex.Message} 원래 파일 사본: {backup}", "설정");
            }
        }

        loaded ??= new LabSettings { Motor = MotorSettings.FromEcatMaster() };
        loaded._log = log;
        return loaded;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(LabPaths.Root);
            // 쓰다가 끊겨도 이전 파일이 남도록 임시 파일에 쓴 뒤 바꾼다.
            string temp = LabPaths.SettingsFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOpts));
            File.Move(temp, LabPaths.SettingsFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.LogError($"설정 저장 실패: {ex.Message}", "설정");
        }
    }
}
