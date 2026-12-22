namespace Pipette.Keyto.Models;

/// <summary>용량 보정 포인트 하나: 이 용량을 명령했을 때 실제로 나온 평균 용량(중량 측정).</summary>
public sealed class KeytoSp13CalibrationPoint
{
    /// <summary>명령한 용량(µL).</summary>
    public double NominalUl { get; set; }

    /// <summary>측정한 실제 용량(µL).</summary>
    public double ActualUl { get; set; }
}

/// <summary>
/// 팁 종류 하나의 액면 감지 프로파일. 팁의 길이 · 구경 · 재질(전도성 여부)에 따라 감지 방식과 높이 · 속도가 달라 팁마다 따로 둔다.
/// 방식과 PLLD 속도는 컴포넌트가 감지를 걸 때 읽고, 나머지는 제어 화면이 감지 명령의 인자로 쓴다.
/// </summary>
public sealed class KeytoSp13LldProfile
{
    public KeytoSp13LldMode Mode { get; set; } = KeytoSp13LldMode.Pressure;

    /// <summary>
    /// PLLD 피스톤 속도(µL/s, -200~200). 음수는 배기식, 양수는 흡인식. 매뉴얼 권장은 배기식 -10.
    /// 배기식은 감지 전에 공기를 미리 흡인해 둬야 한다: (감지 구간 / 감지 속도) × |속도| + 30 µL.
    /// </summary>
    public int PlldVelocity { get; set; } = -10;

    /// <summary>이보다 아래로는 내려가지 않는 Z 한계(µm). 감지하지 못하면 여기서 선다.</summary>
    public int TargetZUm { get; set; } = 100000;

    /// <summary>하한 Z 에서 위로 이만큼을 감지 속도로 내려간다(µm).</summary>
    public int DepthUm { get; set; } = 20000;

    /// <summary>감지 시작 높이까지 내려가는 속도(µm/s).</summary>
    public int ApproachUmS { get; set; } = 50000;

    /// <summary>감지 구간을 내려가는 속도(µm/s).</summary>
    public int DetectUmS { get; set; } = 5000;

    /// <summary>압력식 배기 방식에서 감지 전에 공기를 먼저 흡인한다.</summary>
    public bool PreAspirateAir { get; set; } = true;

    /// <summary>감지 후 흡인에서 흡인하는 동안 Z 가 더 내려가는 거리(µm).</summary>
    public int FollowUm { get; set; } = 2000;
}

/// <summary>흡인 · 토출 EX 에서 프로파일의 어느 항목을 쓸지 고르는 옵션.</summary>
/// <param name="UseCalibration">용량 보정을 적용한다</param>
/// <param name="UseLeadingAir">액체 앞에 선흡인 공기를 둔다</param>
/// <param name="UseTrailingAir">액체 뒤에 후행 공기를 둔다</param>
public readonly record struct KeytoSp13LiquidOptions(bool UseCalibration, bool UseLeadingAir, bool UseTrailingAir);

/// <summary>
/// 팁 종류 하나의 프로파일: 용량 보정 포인트, 선흡인 · 후행 공기량, 피스톤 행정 한도, 액면 감지 값.
/// 설정에 팁 종류마다 하나씩 두고, 헤드의 팁 종류가 바뀌면 그 종류의 프로파일이 쓰인다.
/// </summary>
public sealed class KeytoSp13TipProfile
{
    /// <summary>SP13 피스톤 한 행정(µL). 흡인 명령 범위의 끝이다(SP13 매뉴얼 11.1).</summary>
    public const double PistonStrokeUl = 1100;

    public KeytoSp13TipType TipType { get; set; } = KeytoSp13TipType.Tip1000;

    /// <summary>
    /// 피스톤이 담아도 되는 누적 한도(µL): 선흡인 공기 + 보정된 액체량 + 후행 공기의 합이 이 값을 넘으면 EX 흡인을 거절한다.
    /// <see cref="PistonStrokeUl"/> 보다 클 수 없다. 작은 팁은 팁이 실제로 담는 양에 맞춘다.
    /// </summary>
    public double MaxPistonUl { get; set; } = PistonStrokeUl;

    /// <summary>선흡인 공기(LAG, µL). 액체를 끝까지 밀어내는 데 쓴다. SP13 매뉴얼 6.1.3 권장은 20 초과.</summary>
    public double LeadingAirUl { get; set; } = 20;

    /// <summary>후행 공기(TAG, µL). 팁 끝의 액체가 떨어지지 않게 한다. SP13 매뉴얼 6.1.3 권장은 5 초과.</summary>
    public double TrailingAirUl { get; set; } = 5;

    /// <summary>보정 포인트. 비어 있으면 보정하지 않는다. 순서는 상관없다.</summary>
    public List<KeytoSp13CalibrationPoint> Calibration { get; set; } = new();

    /// <summary>이 팁의 액면 감지 값.</summary>
    public KeytoSp13LldProfile Lld { get; set; } = new();

    /// <summary>새 프로파일. 피스톤 한도는 팁 공칭 용량의 110 % 이고 한 행정을 넘지 않는다.</summary>
    public static KeytoSp13TipProfile CreateDefault(KeytoSp13TipType tipType) => new()
    {
        TipType = tipType,
        MaxPistonUl = Math.Min(Math.Round((int)tipType * 1.1, 2), PistonStrokeUl),
    };

    /// <summary>
    /// 실제로 <paramref name="targetUl"/> 이 나오게 하려면 명령해야 하는 용량(µL).
    /// 포인트 사이는 직선으로 잇고(SP13 매뉴얼 6.1.7.2), 가장 작은 포인트 아래는 원점과 잇고,
    /// 가장 큰 포인트 위는 마지막 구간의 기울기를 이어 쓴다. 쓸 수 있는 포인트가 없으면 값을 바꾸지 않는다.
    /// </summary>
    public double ToCommandUl(double targetUl)
    {
        // (실제, 명령) 쌍을 실제 용량 순으로 놓는다. 실제 용량이 늘지 않는 포인트는 역산할 수 없어 뺀다.
        var points = new List<(double Actual, double Nominal)> { (0, 0) };
        foreach (var point in Calibration.Where(p => p.NominalUl > 0 && p.ActualUl > 0).OrderBy(p => p.ActualUl))
        {
            if (point.ActualUl > points[^1].Actual && point.NominalUl > points[^1].Nominal)
                points.Add((point.ActualUl, point.NominalUl));
        }
        if (points.Count < 2 || targetUl <= 0)
            return targetUl;

        int upper = points.FindIndex(p => p.Actual >= targetUl);
        if (upper < 0) upper = points.Count - 1;   // 가장 큰 포인트 위
        if (upper == 0) upper = 1;
        var (a0, n0) = points[upper - 1];
        var (a1, n1) = points[upper];
        return n0 + (targetUl - a0) * (n1 - n0) / (a1 - a0);
    }

    /// <summary>
    /// EX 흡인 한 번이 피스톤에 더하는 양(µL)을 항목별로 낸다.
    /// </summary>
    public (double LeadingAir, double Liquid, double TrailingAir) Plan(double volumeUl, KeytoSp13LiquidOptions options) =>
        (options.UseLeadingAir ? Math.Max(LeadingAirUl, 0) : 0,
         options.UseCalibration ? ToCommandUl(volumeUl) : volumeUl,
         options.UseTrailingAir ? Math.Max(TrailingAirUl, 0) : 0);
}
