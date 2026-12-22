namespace Pipette.Keyto.Models;

/// <summary>
/// 동작 파라미터의 허용 범위를 화면 툴팁에 보이는 글. 값은 컴포넌트가 명령을 만들 때 맞추거나 거절하는 범위와 같다
/// (SP13 매뉴얼 11.1, HSZ 매뉴얼 11.1, 스프레더 매뉴얼 9.2.2). 팁 용량과 간격처럼 설정에 따라 달라지는 범위는
/// 제어 화면 ViewModel 이 만든다.
/// </summary>
public static class KeytoSp13ParameterRanges
{
    public const string ZPosition = "범위: 0 ~ 180000 µm";
    public const string ZVelocity = "범위: 100 ~ 400000 µm/s";
    public const string ZDistance = "범위: 1 ~ 180000 µm (행정 0 ~ 180000 µm 를 넘는 만큼은 가지 않는다)";
    public const string Spacing = "범위: 설정의 최소 ~ 최대 간격 (ADP-XD8-12 는 9000 ~ 21000 µm)";
    public const string SpacingVelocity = "범위: 200 ~ 100000 µm/s";
    public const string PickupPercent = "범위: 0 ~ 100 %";
    public const string EjectVelocity = "범위: 3 ~ 1500. 팁을 밀어내는 피스톤의 속도다. 기기 명령값은 피스톤 속도를 µL/s 환산으로 받는다";
    public const string ZSoftDistance = "범위: 1 이상 (µm). 이동 거리가 이 값의 두 배 이하이면 전체를 저속으로 간다";
    public const string Volume = "범위: 1 ~ 팁 최대 용량 (µL)";
    public const string LiquidVelocity = "범위: 1 ~ 1500 µL/s";
    public const string CutoffVelocity = "범위: 1 ~ 200 µL/s (토출에서는 토출 속도 이하)";
    public const string ReAspirate = "범위: 0 ~ 10000 (0.01 µL 단위, 최대 100 µL)";
    public const string Count = "범위: 1 이상";
    public const string AntiDropletVelocity = "범위: 0 ~ 1000 µL/s";
    public const string AntiDropletMaxAdjust = "범위: 0 ~ 1000";
    public const string PlldVelocity = "범위: -200 ~ 200 µL/s (음수는 배기식, 양수는 흡인식. 매뉴얼 권장 -10)";
    public const string LldDepth = "범위: 0 ~ 하한 Z (µm). 하한 Z 에서 이만큼 위부터 감지 속도로 내려간다";
    public const string LldFollow = "범위: 0 이상 (µm). 하한 Z 를 넘지 않는다";
    public const string DelayMs = "범위: 0 이상 (ms)";
    public const string MaxPiston = "범위: 0 초과 ~ 1100 µL (기기 피스톤 한 행정)";
    public const string AirVolume = "범위: 0 이상 (µL). 공기 + 보정된 액체량의 합이 피스톤 한도를 넘으면 EX 흡인이 거절된다";

    /// <summary>시퀀스 스텝 파라미터(<see cref="KeytoSp13StepCatalog"/> 의 이름)의 범위 글. 같은 이름이라도 스텝 종류에 따라 범위가 다른 것은 종류로 가른다. 범위가 없으면 null.</summary>
    public static string? ForStepParameter(KeytoSp13StepType type, string key) => key switch
    {
        KeytoSp13StepCatalog.PositionUm or KeytoSp13StepCatalog.TargetZUm or KeytoSp13StepCatalog.ZUm => ZPosition,
        KeytoSp13StepCatalog.DistanceUm => ZDistance,
        KeytoSp13StepCatalog.SpacingUm => Spacing,
        KeytoSp13StepCatalog.VelocityUmS => type == KeytoSp13StepType.SetSpacing ? SpacingVelocity : ZVelocity,
        KeytoSp13StepCatalog.SpacingUmS => SpacingVelocity,
        KeytoSp13StepCatalog.VelocityUlS when type == KeytoSp13StepType.EjectTip => EjectVelocity,
        KeytoSp13StepCatalog.ApproachUmS or KeytoSp13StepCatalog.DetectUmS => ZVelocity,
        KeytoSp13StepCatalog.Percent => PickupPercent,
        KeytoSp13StepCatalog.VolumeUl => Volume,
        KeytoSp13StepCatalog.VelocityUlS or KeytoSp13StepCatalog.DispenseUlS => LiquidVelocity,
        KeytoSp13StepCatalog.CutoffUlS => CutoffVelocity,
        KeytoSp13StepCatalog.ReAspirateRaw => ReAspirate,
        KeytoSp13StepCatalog.Cycles or KeytoSp13StepCatalog.Count => Count,
        KeytoSp13StepCatalog.DepthUm => LldDepth,
        KeytoSp13StepCatalog.FollowUm => LldFollow,
        KeytoSp13StepCatalog.Ms or KeytoSp13StepCatalog.SettleMs => DelayMs,
        _ => null,
    };
}
