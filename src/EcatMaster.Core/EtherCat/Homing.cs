namespace EcatMaster.Core.EtherCat;

/// <summary>원점 복귀 방식(6098h) 하나. <see cref="Moves"/> 가 false 면 모터를 돌리지 않고 현재 위치를 원점으로 잡는다.</summary>
public sealed record HomingMethodOption(int Value, string Description, bool Moves = true)
{
    public string Text => $"{Value} · {Description}";
    public override string ToString() => Text;
}

/// <summary>
/// 원점 복귀 파라미터 (드라이브 원단위). 읽기 결과에서 null 은 드라이브에 없거나 읽지 못한 항목, 쓰기 요청에서 null 은 유지.
/// </summary>
/// <param name="Method">6098h 원점 복귀 방식</param>
/// <param name="SearchSpeed">6099h:01 센서(스위치) 탐색 속도</param>
/// <param name="CreepSpeed">6099h:02 원점(Z상) 탐색 저속</param>
/// <param name="Acceleration">609Ah 원점 복귀 가감속</param>
public sealed record HomingParameters(int? Method = null, uint? SearchSpeed = null, uint? CreepSpeed = null, uint? Acceleration = null);

/// <summary>Parameters 는 드라이브에서 다시 읽은 값. 드라이브에 접근하지 않고 거부했으면 null.</summary>
public sealed record HomingParametersResult(bool Success, HomingParameters? Parameters, IReadOnlyList<string> Messages);

/// <summary>
/// 축별로 저장하는 원점 복귀 설정 (<see cref="AxisOptions.Homing"/>). 속도·가감속은 전자기어가 바뀌어도 실제 속도가 유지되도록 µm 단위다.
/// null 인 항목은 드라이브 값을 건드리지 않는다.
/// </summary>
public sealed class HomingOptions
{
    /// <summary>저장할 때의 드라이브 프로파일 ("MR-J5" 등). 연결된 드라이브와 다르면 쓰지 않고 원점 복귀를 막는다. 비우면 검사 안 함.</summary>
    public string? DriveProfile { get; set; }
    /// <summary>6098h 원점 복귀 방식</summary>
    public int? Method { get; set; }
    /// <summary>6099h:01 탐색 속도 [µm/s]</summary>
    public double? SearchSpeedUm { get; set; }
    /// <summary>6099h:02 저속 [µm/s]</summary>
    public double? CreepSpeedUm { get; set; }
    /// <summary>609Ah 가감속 [µm/s²]</summary>
    public double? AccelerationUm { get; set; }

    public static HomingOptions FromDrive(Axis axis, HomingParameters p)
    {
        double? Um(uint? raw) => raw is { } v ? Math.Round(axis.Mechanics.StepsToUser(v, UserUnit.Um), 6) : null;
        return new HomingOptions
        {
            DriveProfile = axis.Profile.Name,
            Method = p.Method,
            SearchSpeedUm = Um(p.SearchSpeed),
            CreepSpeedUm = Um(p.CreepSpeed),
            AccelerationUm = Um(p.Acceleration),
        };
    }

    /// <summary>드라이브 원단위로 변환. 값이 잘못됐으면 사유를 돌려주고 parameters 는 비어 있다.</summary>
    public string? TryToDrive(Axis axis, out HomingParameters parameters)
    {
        parameters = new HomingParameters();
        string? error = null;
        uint? Raw(double? um, string name, bool allowZero)
        {
            if (um is not { } v) return null;
            double steps = axis.Mechanics.UserToStepsExact(v, UserUnit.Um);
            if (!double.IsFinite(steps) || steps < 0 || steps > uint.MaxValue || (Math.Round(steps) == 0 && !(allowZero && v == 0)))
            {
                error ??= $"저장된 {name} 값이 잘못됨 ({v} µm)";
                return null;
            }
            return (uint)Math.Round(steps);
        }
        if (Method is < sbyte.MinValue or > sbyte.MaxValue) error = $"저장된 방식 값이 잘못됨 ({Method})";
        var p = new HomingParameters(Method, Raw(SearchSpeedUm, "탐색 속도", false), Raw(CreepSpeedUm, "저속", false), Raw(AccelerationUm, "가감속", true));
        if (error is null) parameters = p;
        return error;
    }
}

/// <summary>6098h/6099h/609Ah SDO 접근. 모두 CiA402 공통 오브젝트라 벤더 구분이 없다. 블로킹이므로 UI 스레드에서 직접 부르지 말 것.</summary>
public static class HomingAccess
{
    public const ushort MethodIndex = 0x6098, SpeedsIndex = 0x6099, AccelerationIndex = 0x609A;

    public static HomingParametersResult Read(IEtherCatMaster master, Axis axis)
    {
        var msgs = new List<string>();
        uint? Get(ushort index, byte sub, int size, string name)
        {
            var r = master.SdoRead(axis.Slave, index, sub, size);
            if (r.Success) return r.Value;
            msgs.Add($"{name} 읽기 실패: {r.Error}");
            return null;
        }

        uint? method = Get(MethodIndex, 0, 1, "6098h 방식");
        var p = new HomingParameters(
            method is { } v ? unchecked((sbyte)v) : null,
            Get(SpeedsIndex, 1, 4, "6099h:01 탐색 속도"),
            Get(SpeedsIndex, 2, 4, "6099h:02 저속"),
            Get(AccelerationIndex, 0, 4, "609Ah 가감속"));
        return new HomingParametersResult(msgs.Count == 0, p, msgs);
    }

    /// <summary>
    /// 저장된 설정을 드라이브와 비교해 다른 항목만 쓴다. 성공하면 축의 원점 복귀 차단을 풀고, 실패하면 사유와 함께 막는다
    /// (잘못된 방식·속도로 움직이는 것을 막기 위해). 값만 쓰므로 모터는 움직이지 않는다.
    /// </summary>
    public static HomingParametersResult ApplySaved(IEtherCatMaster master, Axis axis, HomingOptions saved)
    {
        // 동작 중 거부는 설정 문제가 아니므로 차단 상태를 바꾸지 않는다
        if (axis.IsMotionActive)
            return new HomingParametersResult(false, null, ["축이 동작 중입니다. 정지 후 다시 적용하세요."]);

        var r = ApplyCore(master, axis, saved);
        axis.HomingBlockReason = r.Success ? null : string.Join(" | ", r.Messages);
        return r;
    }

    private static HomingParametersResult ApplyCore(IEtherCatMaster master, Axis axis, HomingOptions saved)
    {
        if (!string.IsNullOrWhiteSpace(saved.DriveProfile) && !string.Equals(saved.DriveProfile, axis.Profile.Name, StringComparison.OrdinalIgnoreCase))
            return new HomingParametersResult(false, null, [$"저장된 설정은 {saved.DriveProfile} 용인데 연결된 드라이브는 {axis.Profile.Name}"]);
        if (!axis.Mechanics.ReadFromDrive)
            return new HomingParametersResult(false, null, ["전자기어를 드라이브에서 읽지 못해 속도를 환산할 수 없음"]);
        if (saved.TryToDrive(axis, out var want) is { } bad)
            return new HomingParametersResult(false, null, [bad]);

        var now = Read(master, axis).Parameters!;
        var missing = new List<string>();
        T? Diff<T>(T? w, T? n, string name) where T : struct
        {
            if (w is null) return null;
            if (n is null) { missing.Add($"{name} 을 드라이브에서 읽을 수 없음"); return null; }
            return w.Equals(n) ? null : w;
        }
        var change = new HomingParameters(
            Diff(want.Method, now.Method, "6098h 방식"),
            Diff(want.SearchSpeed, now.SearchSpeed, "6099h:01 탐색 속도"),
            Diff(want.CreepSpeed, now.CreepSpeed, "6099h:02 저속"),
            Diff(want.Acceleration, now.Acceleration, "609Ah 가감속"));
        if (missing.Count > 0) return new HomingParametersResult(false, now, missing);
        if (change == new HomingParameters()) return new HomingParametersResult(true, now, ["저장된 설정과 드라이브 값이 같음"]);

        // 저장 항목은 모두 확인됐으므로, 저장하지 않은(드라이브에 없는) 항목을 다시 읽지 못한 것은 실패로 보지 않는다
        return Write(master, axis, change);
    }

    /// <summary>
    /// null 이 아닌 항목만 쓰고 다시 읽어 돌려준다. 속도·가감속을 먼저 쓰고 방식은 마지막에 쓴다.
    /// 앞 항목이 하나라도 실패하면 방식은 쓰지 않는다 (의도하지 않은 속도로 움직이는 방식이 되는 것을 막기 위해).
    /// </summary>
    public static HomingParametersResult Write(IEtherCatMaster master, Axis axis, HomingParameters request)
    {
        if (axis.IsMotionActive)
            return new HomingParametersResult(false, null, ["축이 동작 중입니다. 정지 후 다시 쓰세요."]);

        var msgs = new List<string>();
        bool ok = true;
        void Put(ushort index, byte sub, int size, uint value, string name, string shown)
        {
            var r = master.SdoWrite(axis.Slave, index, sub, size, value);
            msgs.Add(r.Success ? $"{name} ← {shown}" : $"{name} 쓰기 실패: {r.Error}");
            ok &= r.Success;
        }

        var u = axis.Profile;
        if (request.SearchSpeed is { } s) Put(SpeedsIndex, 1, 4, s, "6099h:01 탐색 속도", $"{s} {u.VelocityUnit}");
        if (request.CreepSpeed is { } c) Put(SpeedsIndex, 2, 4, c, "6099h:02 저속", $"{c} {u.VelocityUnit}");
        if (request.Acceleration is { } a) Put(AccelerationIndex, 0, 4, a, "609Ah 가감속", $"{a} {u.AccelerationUnit}");
        if (request.Method is { } m)
        {
            if (ok) Put(MethodIndex, 0, 1, unchecked((byte)(sbyte)m), "6098h 방식", m.ToString());
            else msgs.Add("6098h 방식은 앞 항목 쓰기가 실패해 바꾸지 않음");
        }

        var back = Read(master, axis);
        var now = back.Parameters!;

        void Verify<T>(T? want, T? got, string name) where T : struct
        {
            if (want is null || want.Equals(got)) return;
            msgs.Add(got is null ? $"{name}: 쓴 뒤 다시 읽지 못함" : $"{name}: 쓴 값 {want} 과 드라이브 값 {got} 이 다름");
            ok = false;
        }
        if (ok)
        {
            Verify(request.SearchSpeed, now.SearchSpeed, "6099h:01");
            Verify(request.CreepSpeed, now.CreepSpeed, "6099h:02");
            Verify(request.Acceleration, now.Acceleration, "609Ah");
            Verify(request.Method, now.Method, "6098h");
        }
        return new HomingParametersResult(ok, now, msgs);
    }
}

/// <summary>드라이브별로 고를 수 있는 원점 복귀 방식 목록.</summary>
public static class HomingMethods
{
    private static HomingMethodOption M(int value, string description, bool moves = true) => new(value, description, moves);

    /// <summary>CiA402 표준 방식. 실제 지원 범위는 드라이브 매뉴얼로 확인 (미지원 방식은 드라이브가 거부한다).</summary>
    public static IReadOnlyList<HomingMethodOption> Standard { get; } =
    [
        M(1, "- 리밋 + Z상"), M(2, "+ 리밋 + Z상"),
        M(3, "+ 원점 스위치 + Z상 (3)"), M(4, "+ 원점 스위치 + Z상 (4)"),
        M(5, "- 원점 스위치 + Z상 (5)"), M(6, "- 원점 스위치 + Z상 (6)"),
        M(7, "+ 방향 시작, 원점 스위치 + Z상 (7)"), M(8, "+ 방향 시작, 원점 스위치 + Z상 (8)"),
        M(9, "+ 방향 시작, 원점 스위치 + Z상 (9)"), M(10, "+ 방향 시작, 원점 스위치 + Z상 (10)"),
        M(11, "- 방향 시작, 원점 스위치 + Z상 (11)"), M(12, "- 방향 시작, 원점 스위치 + Z상 (12)"),
        M(13, "- 방향 시작, 원점 스위치 + Z상 (13)"), M(14, "- 방향 시작, 원점 스위치 + Z상 (14)"),
        M(17, "- 리밋 (Z상 없음)"), M(18, "+ 리밋 (Z상 없음)"),
        M(19, "+ 원점 스위치 (Z상 없음, 19)"), M(20, "+ 원점 스위치 (Z상 없음, 20)"),
        M(21, "- 원점 스위치 (Z상 없음, 21)"), M(22, "- 원점 스위치 (Z상 없음, 22)"),
        M(23, "+ 방향 시작, 원점 스위치 (Z상 없음, 23)"), M(24, "+ 방향 시작, 원점 스위치 (Z상 없음, 24)"),
        M(25, "+ 방향 시작, 원점 스위치 (Z상 없음, 25)"), M(26, "+ 방향 시작, 원점 스위치 (Z상 없음, 26)"),
        M(27, "- 방향 시작, 원점 스위치 (Z상 없음, 27)"), M(28, "- 방향 시작, 원점 스위치 (Z상 없음, 28)"),
        M(29, "- 방향 시작, 원점 스위치 (Z상 없음, 29)"), M(30, "- 방향 시작, 원점 스위치 (Z상 없음, 30)"),
        M(33, "- 방향 첫 Z상"), M(34, "+ 방향 첫 Z상"),
        M(35, "현재 위치를 원점으로 (이동 안 함)", false), M(37, "현재 위치를 원점으로 (이동 안 함)", false),
    ];

    /// <summary>VPH-HD 지원 방식 (매뉴얼 K_TJ-42620).</summary>
    public static IReadOnlyList<HomingMethodOption> Vph { get; } =
        Standard.Where(m => m.Value is 8 or 12 or 20 or 22 or 33 or 34 or 35).ToArray();

    /// <summary>MR-J5 [Pr. PT45] 방식 (매뉴얼 SH(NA)-030308ENG). 음수는 미쓰비시 고유 방식.</summary>
    public static IReadOnlyList<HomingMethodOption> MrJ5 { get; } =
    [
        M(37, "현재 위치를 원점으로 (이동 안 함, 초기값)", false), M(35, "현재 위치를 원점으로 (이동 안 함)", false),
        M(-3, "데이터 세트: 현재 위치를 원점으로 (이동 안 함)", false),
        .. Standard.Where(m => m.Value is (>= 1 and <= 14) or (>= 17 and <= 24) or 27 or 28 or 33 or 34),
        M(-1, "+ 방향 DOG 후단 + Z상"), M(-33, "- 방향 DOG 후단 + Z상"),
        M(-2, "+ 방향 카운트식, DOG 전단 + Z상"), M(-34, "- 방향 카운트식, DOG 전단 + Z상"),
        M(-4, "+ 방향 스토퍼 밀어붙임"), M(-36, "- 방향 스토퍼 밀어붙임"),
        M(-6, "+ 방향 DOG 후단 기준"), M(-38, "- 방향 DOG 후단 기준"),
        M(-7, "+ 방향 카운트식, DOG 전단 기준"), M(-39, "- 방향 카운트식, DOG 전단 기준"),
        M(-8, "+ 방향 DOG 크래들"), M(-40, "- 방향 DOG 크래들"),
        M(-9, "+ 방향 DOG 직전 Z상"), M(-41, "- 방향 DOG 직전 Z상"),
        M(-10, "+ 방향 DOG 전단 기준"), M(-42, "- 방향 DOG 전단 기준"),
        M(-11, "+ 방향 첫 Z상 (DOG 없음)"), M(-43, "- 방향 첫 Z상 (DOG 없음)"),
    ];
}
