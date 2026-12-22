using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pipette.Keyto.Models;

/// <summary>시퀀스 스텝 종류. 스텝 하나는 헤드 동작 하나이고 끝날 때까지 기다린 뒤 다음 스텝으로 간다.</summary>
public enum KeytoSp13StepType
{
    InitializeAll,
    InitializeZ,
    InitializeSpreader,
    InitializeAdp,
    MoveZ,
    MoveZUp,
    MoveZDown,
    SetSpacing,
    PickupTip,
    EjectTip,
    Aspirate,
    Dispense,
    AspirateEx,
    DispenseEx,
    WasteLiquid,
    Mix,
    DetectLiquid,
    DetectAndAspirate,
    Wait,
    RepeatStart,
    RepeatEnd,
    Confirm,
    RawScript,
    MoveZAndSpacing,

    // 헤드 밖의 모터 축(IKeytoSp13Stage)
    MoveStageX,
    MoveStageY,
    MoveStageXY,
}

/// <summary>스텝 파라미터 하나의 정의.</summary>
/// <param name="Key">파일에 적는 이름</param>
/// <param name="Label">화면에 보이는 이름(단위 포함)</param>
/// <param name="Default">새 스텝의 값</param>
/// <param name="IsFlag">켬/끔 값이다. 파일에는 1(켬) · 0(끔)으로 적고 화면에서는 체크박스로 고친다</param>
public sealed record KeytoSp13StepParameter(string Key, string Label, double Default, bool IsFlag = false);

/// <summary>스텝 종류의 정의: 화면 이름, 채널을 고르는지, 글(메시지 · 스크립트)을 받는지, 숫자 파라미터.</summary>
public sealed record KeytoSp13StepDefinition(
    KeytoSp13StepType Type,
    string Name,
    bool UsesChannels,
    string? TextLabel,
    IReadOnlyList<KeytoSp13StepParameter> Parameters)
{
    /// <summary>콤보박스에 고른 항목을 표시할 때 쓴다(앱 테마가 DisplayMemberPath 를 반영하지 않는다).</summary>
    public override string ToString() => Name;
}

/// <summary>스텝 종류별 정의 목록. 화면의 [스텝 추가] 순서가 이 순서다.</summary>
public static class KeytoSp13StepCatalog
{
    // 파라미터 이름. 실행기와 검사가 같은 문자열을 쓴다.
    public const string PositionUm = "positionUm";
    public const string DistanceUm = "distanceUm";
    public const string SpacingUm = "spacingUm";
    public const string VelocityUmS = "velocityUmS";
    public const string SpacingUmS = "spacingUmS";
    public const string Percent = "percent";
    public const string VolumeUl = "volumeUl";
    public const string VelocityUlS = "velocityUlS";
    public const string DispenseUlS = "dispenseUlS";
    public const string CutoffUlS = "cutoffUlS";
    public const string UseCalibration = "useCalibration";
    public const string UseLeadingAir = "useLeadingAir";
    public const string UseTrailingAir = "useTrailingAir";
    public const string UseZ = "useZ";
    public const string ZUm = "zUm";
    public const string SettleMs = "settleMs";
    public const string ReAspirateRaw = "reAspirateRaw";
    public const string Cycles = "cycles";
    public const string TargetZUm = "targetZUm";
    public const string ApproachUmS = "approachUmS";
    public const string DetectUmS = "detectUmS";
    public const string DepthUm = "depthUm";
    public const string PreAspirateAir = "preAspirateAir";
    public const string FollowUm = "followUm";
    public const string Ms = "ms";
    public const string Count = "count";
    public const string XUm = "xUm";
    public const string XUmS = "xUmS";
    public const string YUm = "yUm";
    public const string YUmS = "yUmS";
    public const string AccelerationUmS2 = "accelerationUmS2";
    public const string Relative = "relative";

    private static KeytoSp13StepParameter P(string key, string label, double value) => new(key, label, value);

    /// <summary>켬/끔 파라미터.</summary>
    private static KeytoSp13StepParameter F(string key, string label, bool value) => new(key, label, value ? 1 : 0, true);

    private static readonly KeytoSp13StepParameter[] None = Array.Empty<KeytoSp13StepParameter>();

    private static readonly KeytoSp13StepParameter[] Lld =
    {
        P(TargetZUm, "하한 Z (µm)", 100000), P(DepthUm, "감지 구간 (µm)", 20000),
        P(ApproachUmS, "접근 속도 (µm/s)", 50000), P(DetectUmS, "감지 속도 (µm/s)", 5000),
        F(PreAspirateAir, "공기 선흡인", true),
    };

    private static readonly KeytoSp13StepParameter[] StageCommon =
    {
        P(AccelerationUmS2, "가감속 (µm/s²)", 20000), F(Relative, "상대 이동", false),
    };

    private static readonly KeytoSp13StepParameter[] StageX = { P(XUm, "X (µm)", 0), P(XUmS, "X 속도 (µm/s)", 10000) };
    private static readonly KeytoSp13StepParameter[] StageY = { P(YUm, "Y (µm)", 0), P(YUmS, "Y 속도 (µm/s)", 10000) };

    public static IReadOnlyList<KeytoSp13StepDefinition> All { get; } = new KeytoSp13StepDefinition[]
    {
        new(KeytoSp13StepType.InitializeAll, "전체 초기화 (Z→간격→피스톤)", false, null, None),
        new(KeytoSp13StepType.InitializeZ, "Z 축 초기화", false, null, None),
        new(KeytoSp13StepType.InitializeSpreader, "스프레더 초기화", false, null, None),
        new(KeytoSp13StepType.InitializeAdp, "피스톤 초기화", false, null, None),
        new(KeytoSp13StepType.MoveZ, "Z 절대 이동", true, null,
            new[] { P(PositionUm, "위치 (µm)", 0), P(VelocityUmS, "속도 (µm/s)", 50000) }),
        new(KeytoSp13StepType.MoveZUp, "Z 위로", true, null,
            new[] { P(DistanceUm, "거리 (µm)", 5000), P(VelocityUmS, "속도 (µm/s)", 50000) }),
        new(KeytoSp13StepType.MoveZDown, "Z 아래로", true, null,
            new[] { P(DistanceUm, "거리 (µm)", 5000), P(VelocityUmS, "속도 (µm/s)", 50000) }),
        new(KeytoSp13StepType.SetSpacing, "채널 간격", false, null,
            new[] { P(SpacingUm, "간격 (µm)", 9000), P(VelocityUmS, "속도 (µm/s)", 10000) }),
        new(KeytoSp13StepType.MoveZAndSpacing, "Z + 간격 동시 이동", true, null,
            new[]
            {
                P(PositionUm, "Z 위치 (µm)", 0), P(VelocityUmS, "Z 속도 (µm/s)", 50000),
                P(SpacingUm, "간격 (µm)", 9000), P(SpacingUmS, "간격 속도 (µm/s)", 10000),
            }),
        new(KeytoSp13StepType.MoveStageX, "X 이동 (상단축)", false, null, StageX.Concat(StageCommon).ToArray()),
        new(KeytoSp13StepType.MoveStageY, "Y 이동 (하단축)", false, null, StageY.Concat(StageCommon).ToArray()),
        new(KeytoSp13StepType.MoveStageXY, "X + Y 동시 이동", false, null, StageX.Concat(StageY).Concat(StageCommon).ToArray()),
        new(KeytoSp13StepType.PickupTip, "팁 장착", true, null,
            new[] { P(VelocityUmS, "속도 (µm/s)", 40000), P(Percent, "힘 (%)", 60) }),
        new(KeytoSp13StepType.EjectTip, "팁 배출", true, null,
            new[] { P(VelocityUlS, "피스톤 속도", 500) }),
        new(KeytoSp13StepType.Aspirate, "흡인", true, null,
            new[] { P(VolumeUl, "용량 (µL)", 100), P(VelocityUlS, "속도 (µL/s)", 100), P(CutoffUlS, "차단 속도 (µL/s)", 10) }),
        new(KeytoSp13StepType.Dispense, "토출", true, null,
            new[]
            {
                P(VolumeUl, "용량 (µL)", 100), P(VelocityUlS, "속도 (µL/s)", 100), P(CutoffUlS, "차단 속도 (µL/s)", 10),
                P(ReAspirateRaw, "되흡인 (0.01 µL)", 0),
            }),
        new(KeytoSp13StepType.AspirateEx, "흡인 EX (보정 · 공기)", true, null,
            new[]
            {
                P(VolumeUl, "용량 (µL)", 100), P(VelocityUlS, "속도 (µL/s)", 100),
                F(UseCalibration, "보정 적용", true), F(UseLeadingAir, "선흡인 공기", true), F(UseTrailingAir, "후행 공기", true),
                F(UseZ, "Z 이동 사용", false), P(ZUm, "흡인 Z (µm)", 0), P(VelocityUmS, "Z 속도 (µm/s)", 50000), P(SettleMs, "안정 대기 (ms)", 500),
            }),
        new(KeytoSp13StepType.DispenseEx, "토출 EX (보정 · 공기)", true, null,
            new[]
            {
                P(VolumeUl, "용량 (µL)", 100), P(VelocityUlS, "속도 (µL/s)", 100),
                F(UseCalibration, "보정 적용", true), F(UseLeadingAir, "선흡인 공기", true), F(UseTrailingAir, "후행 공기", true),
                F(UseZ, "Z 이동 사용", false), P(ZUm, "토출 Z (µm)", 0), P(VelocityUmS, "Z 속도 (µm/s)", 50000),
            }),
        new(KeytoSp13StepType.WasteLiquid, "전량 토출", true, null,
            new[] { P(VelocityUlS, "속도 (µL/s)", 100), P(CutoffUlS, "차단 속도 (µL/s)", 10) }),
        new(KeytoSp13StepType.Mix, "혼합", true, null,
            new[]
            {
                P(VolumeUl, "용량 (µL)", 100), P(VelocityUlS, "흡인 속도 (µL/s)", 100), P(DispenseUlS, "토출 속도 (µL/s)", 100),
                P(CutoffUlS, "차단 속도 (µL/s)", 10), P(Cycles, "횟수", 3),
            }),
        new(KeytoSp13StepType.DetectLiquid, "액면 감지", true, null, Lld),
        new(KeytoSp13StepType.DetectAndAspirate, "액면 감지 후 흡인", true, null,
            Lld.Concat(new[] { P(FollowUm, "흡인 추종 (µm)", 2000), P(VolumeUl, "용량 (µL)", 100), P(VelocityUlS, "흡인 속도 (µL/s)", 100) }).ToArray()),
        new(KeytoSp13StepType.Wait, "대기", false, null, new[] { P(Ms, "시간 (ms)", 500) }),
        new(KeytoSp13StepType.RepeatStart, "반복 시작", false, null, new[] { P(Count, "횟수", 2) }),
        new(KeytoSp13StepType.RepeatEnd, "반복 끝", false, null, None),
        new(KeytoSp13StepType.Confirm, "사용자 확인", false, "메시지", None),
        new(KeytoSp13StepType.RawScript, "원시 스크립트", false, "스크립트", None),
    };

    public static KeytoSp13StepDefinition Get(KeytoSp13StepType type) => All.First(d => d.Type == type);
}

/// <summary>시퀀스 파일의 스텝 하나.</summary>
public sealed class KeytoSp13SequenceStep
{
    public KeytoSp13StepType Type { get; set; }

    /// <summary>대상 채널. "1-8", "1,3,5", "1-4,8" 처럼 적는다. 채널을 고르지 않는 스텝은 쓰지 않는다.</summary>
    public string Channels { get; set; } = "1-8";

    /// <summary>숫자 파라미터(<see cref="KeytoSp13StepCatalog"/> 의 이름 → 값). 없는 이름은 정의의 기본값으로 돈다.</summary>
    public Dictionary<string, double> Params { get; set; } = new();

    /// <summary>사용자 확인의 메시지, 원시 스크립트의 스크립트.</summary>
    public string? Text { get; set; }

    public double Get(string key)
    {
        if (Params.TryGetValue(key, out double value))
            return value;
        return KeytoSp13StepCatalog.Get(Type).Parameters.FirstOrDefault(p => p.Key == key)?.Default ?? 0;
    }

    /// <summary>채널 글을 채널별 선택 배열로 바꾼다. 해석할 수 없거나 범위를 벗어나면 null.</summary>
    public static bool[]? ParseChannels(string? text, int channelCount)
    {
        var selected = new bool[channelCount];
        if (string.IsNullOrWhiteSpace(text))
            return null;

        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] range = part.Split('-', StringSplitOptions.TrimEntries);
            if (range.Length is < 1 or > 2 || !int.TryParse(range[0], out int first))
                return null;
            int last = first;
            if (range.Length == 2 && !int.TryParse(range[1], out last))
                return null;
            if (first < 1 || last > channelCount || first > last)
                return null;
            for (int channel = first; channel <= last; channel++)
                selected[channel - 1] = true;
        }

        return selected.Any(s => s) ? selected : null;
    }
}

/// <summary>
/// SP13 헤드 동작을 순서대로 엮은 시퀀스. 파일 하나가 시퀀스 하나다.
/// 스텝이 실패하면 그 자리에서 끝나고, 조건에 따라 갈라지는 길은 없다.
/// </summary>
public sealed class KeytoSp13Sequence
{
    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>이 시퀀스를 만들 때의 팁 종류. 불러올 때 화면의 팁과 다르면 알린다.</summary>
    public KeytoSp13TipType TipType { get; set; } = KeytoSp13TipType.Tip1000;

    /// <summary>시퀀스 전체를 도는 횟수(1 이상).</summary>
    public int Repeat { get; set; } = 1;

    public List<KeytoSp13SequenceStep> Steps { get; set; } = new();

    [JsonIgnore]
    public bool UsesStageX => Steps.Any(s => s.Type is KeytoSp13StepType.MoveStageX or KeytoSp13StepType.MoveStageXY);

    [JsonIgnore]
    public bool UsesStageY => Steps.Any(s => s.Type is KeytoSp13StepType.MoveStageY or KeytoSp13StepType.MoveStageXY);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public void Save(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    /// <exception cref="InvalidDataException">파일이 시퀀스 형식이 아니다.</exception>
    public static KeytoSp13Sequence Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<KeytoSp13Sequence>(File.ReadAllText(path), JsonOptions)
                   ?? throw new InvalidDataException("파일이 비어 있습니다.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"시퀀스 파일을 읽을 수 없습니다: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// 실행 전에 보는 검사. 문제를 "스텝 번호: 내용" 으로 모두 모아 돌려준다(비어 있으면 통과).
    /// </summary>
    /// <param name="channelCount">헤드 채널 수</param>
    /// <param name="maxVolumeUl">지금 팁으로 한 채널이 담는 최대 용량</param>
    /// <param name="minSpacingUm">스프레더 최소 간격</param>
    /// <param name="maxSpacingUm">스프레더 최대 간격</param>
    /// <param name="zStrokeUm">Z 축 행정</param>
    /// <param name="profile">지금 팁의 프로파일. 주면 EX 흡인의 공기 + 보정된 액체량이 피스톤 한도 안인지도 본다</param>
    public List<string> Validate(int channelCount, int maxVolumeUl, int minSpacingUm, int maxSpacingUm, int zStrokeUm,
        KeytoSp13TipProfile? profile = null)
    {
        var errors = new List<string>();
        if (Repeat < 1)
            errors.Add("시퀀스 반복 횟수는 1 이상이어야 합니다.");
        if (Steps.Count == 0)
            errors.Add("스텝이 없습니다.");

        int depth = 0;
        for (int i = 0; i < Steps.Count; i++)
        {
            KeytoSp13SequenceStep step = Steps[i];
            KeytoSp13StepDefinition definition = KeytoSp13StepCatalog.Get(step.Type);
            void Error(string message) => errors.Add($"{i + 1}번 {definition.Name}: {message}");

            if (definition.UsesChannels && KeytoSp13SequenceStep.ParseChannels(step.Channels, channelCount) == null)
                Error($"채널 '{step.Channels}' 을(를) 1~{channelCount} 범위로 읽을 수 없습니다.");

            bool Has(string key) => definition.Parameters.Any(p => p.Key == key);

            if (Has(KeytoSp13StepCatalog.VolumeUl))
            {
                double volume = step.Get(KeytoSp13StepCatalog.VolumeUl);
                if (volume < 1 || volume > maxVolumeUl)
                    Error($"용량 {volume} µL 이 팁 범위 1~{maxVolumeUl} µL 밖입니다.");
            }
            if (step.Type == KeytoSp13StepType.AspirateEx && profile != null)
            {
                var options = new KeytoSp13LiquidOptions(step.Get(KeytoSp13StepCatalog.UseCalibration) != 0,
                    step.Get(KeytoSp13StepCatalog.UseLeadingAir) != 0, step.Get(KeytoSp13StepCatalog.UseTrailingAir) != 0);
                var (lag, liquid, tag) = profile.Plan(step.Get(KeytoSp13StepCatalog.VolumeUl), options);
                if (lag + liquid + tag > profile.MaxPistonUl)
                    Error($"선흡인 공기 {lag:0.##} + 액체 {liquid:0.##} + 후행 공기 {tag:0.##} = {lag + liquid + tag:0.##} µL 이 피스톤 한도 {profile.MaxPistonUl:0.##} µL 을 넘습니다.");
            }
            if (Has(KeytoSp13StepCatalog.SettleMs) && step.Get(KeytoSp13StepCatalog.SettleMs) < 0)
                Error("안정 대기 시간은 0 이상이어야 합니다.");
            foreach (string key in new[] { KeytoSp13StepCatalog.PositionUm, KeytoSp13StepCatalog.TargetZUm, KeytoSp13StepCatalog.ZUm })
            {
                if (Has(key) && (step.Get(key) < 0 || step.Get(key) > zStrokeUm))
                    Error($"Z {step.Get(key)} µm 가 0~{zStrokeUm} µm 밖입니다.");
            }
            if (Has(KeytoSp13StepCatalog.DistanceUm) && (step.Get(KeytoSp13StepCatalog.DistanceUm) <= 0 || step.Get(KeytoSp13StepCatalog.DistanceUm) > zStrokeUm))
                Error($"거리 {step.Get(KeytoSp13StepCatalog.DistanceUm)} µm 가 0 초과 ~ {zStrokeUm} µm 밖입니다.");
            if (Has(KeytoSp13StepCatalog.SpacingUm) &&
                (step.Get(KeytoSp13StepCatalog.SpacingUm) < minSpacingUm || step.Get(KeytoSp13StepCatalog.SpacingUm) > maxSpacingUm))
                Error($"간격 {step.Get(KeytoSp13StepCatalog.SpacingUm)} µm 가 {minSpacingUm}~{maxSpacingUm} µm 밖입니다.");
            foreach (string key in new[]
                     {
                         KeytoSp13StepCatalog.VelocityUmS, KeytoSp13StepCatalog.SpacingUmS, KeytoSp13StepCatalog.VelocityUlS, KeytoSp13StepCatalog.DispenseUlS,
                         KeytoSp13StepCatalog.ApproachUmS, KeytoSp13StepCatalog.DetectUmS, KeytoSp13StepCatalog.DepthUm,
                         KeytoSp13StepCatalog.XUmS, KeytoSp13StepCatalog.YUmS, KeytoSp13StepCatalog.AccelerationUmS2,
                     })
            {
                if (Has(key) && step.Get(key) <= 0)
                    Error($"{definition.Parameters.First(p => p.Key == key).Label} 은(는) 0 보다 커야 합니다.");
            }
            foreach (string key in new[] { KeytoSp13StepCatalog.Cycles, KeytoSp13StepCatalog.Count })
            {
                if (Has(key) && step.Get(key) < 1)
                    Error("횟수는 1 이상이어야 합니다.");
            }
            if (Has(KeytoSp13StepCatalog.Ms) && step.Get(KeytoSp13StepCatalog.Ms) < 0)
                Error("대기 시간은 0 이상이어야 합니다.");
            if (step.Type == KeytoSp13StepType.RawScript && string.IsNullOrWhiteSpace(step.Text))
                Error("스크립트가 비어 있습니다.");

            if (step.Type == KeytoSp13StepType.RepeatStart)
                depth++;
            else if (step.Type == KeytoSp13StepType.RepeatEnd && --depth < 0)
            {
                Error("짝이 되는 반복 시작이 없습니다.");
                depth = 0;
            }
        }

        if (depth > 0)
            errors.Add($"반복 시작 {depth}개에 짝이 되는 반복 끝이 없습니다.");

        return errors;
    }
}
