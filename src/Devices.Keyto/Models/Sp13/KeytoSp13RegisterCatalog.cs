namespace Pipette.Keyto.Models;

/// <summary>레지스터가 놓인 곳. 읽고 쓰는 명령이 곳마다 다르다.</summary>
public enum KeytoSp13RegisterTarget
{
    /// <summary>SP13 피펫 노드의 오브젝트 딕셔너리.</summary>
    Adp,

    /// <summary>HSZ 축 노드의 오브젝트 딕셔너리.</summary>
    ZAxis,

    /// <summary>스프레더 노드(주소 0)의 오브젝트 딕셔너리.</summary>
    Spreader,

    /// <summary>스프레더 시스템 레지스터(R · W 명령).</summary>
    System,
}

/// <summary>레지스터 하나의 정의.</summary>
/// <param name="Target">놓인 곳</param>
/// <param name="Index">오브젝트 딕셔너리 인덱스. 시스템 레지스터는 0</param>
/// <param name="SubIndex">서브 인덱스(사용자 · 공용 레지스터는 레지스터 주소). 시스템 레지스터는 레지스터 주소</param>
/// <param name="Name">이름</param>
/// <param name="CanRead">읽을 수 있다</param>
/// <param name="CanWrite">쓸 수 있다</param>
/// <param name="Min">쓰기 허용 최소값. null 이면 검사하지 않는다</param>
/// <param name="Max">쓰기 허용 최대값. null 이면 검사하지 않는다</param>
/// <param name="Unit">단위</param>
/// <param name="Retained">전원이 꺼져도 남는다</param>
/// <param name="Description">풀이</param>
public sealed record KeytoSp13RegisterDefinition(
    KeytoSp13RegisterTarget Target,
    int Index,
    int SubIndex,
    string Name,
    bool CanRead,
    bool CanWrite,
    long? Min,
    long? Max,
    string Unit,
    bool Retained,
    string Description);

/// <summary>
/// SP13 다채널 헤드의 레지스터 목록. 출처: SP13 매뉴얼 G-SADP-017 13장, HSZ 매뉴얼 G-SPHZ-001 13장, 스프레더 매뉴얼 G-SADP-008(1.5) 13장.
/// 사용자 레지스터는 인덱스 0x2000, 공용 레지스터는 0x9F00 이고 레지스터 주소가 서브 인덱스다.
/// 표 형식 레지스터(팁 종류 0x2108~ · 덱 0x2208~ · 용기 0x2308~ · 액체 클래스 0x2408~)와 제어 인덱스(0x40xx)는 여기 없고
/// 인덱스 · 서브 인덱스를 직접 적어 읽고 쓴다. 목록에 없는 레지스터에 쓰면 장치가 오동작할 수 있다(HSZ 매뉴얼 13.1).
/// </summary>
public static class KeytoSp13RegisterCatalog
{
    public const int UserIndex = 0x2000;
    public const int CommonIndex = 0x9F00;

    private const long Int32Min = int.MinValue;
    private const long Int32Max = int.MaxValue;

    public static IReadOnlyList<KeytoSp13RegisterDefinition> All { get; } = Build();

    public static IEnumerable<KeytoSp13RegisterDefinition> For(KeytoSp13RegisterTarget target) => All.Where(r => r.Target == target);

    /// <summary>
    /// 백업 파일의 값을 기기에 되돌려 써도 되는 레지스터인가. 전원이 꺼져도 남는 설정값만 해당한다.
    /// 공용 레지스터(정지 · 재시작 · 하트비트 · CAN 속도), 노드 주소 · 오프셋, 통신 속도는 써 넣으면 통신이 끊기거나
    /// 노드가 재시작하므로 뺀다. 상태 · 측정값은 읽기 전용이거나 남지 않는 값이라 해당하지 않는다.
    /// </summary>
    public static bool IsRestorable(KeytoSp13RegisterDefinition definition)
    {
        if (!definition.CanRead || !definition.CanWrite || !definition.Retained || definition.Index == CommonIndex)
            return false;

        return (definition.Target, definition.SubIndex) switch
        {
            (KeytoSp13RegisterTarget.Adp, 85) => false,                 // 오프셋 ID
            (KeytoSp13RegisterTarget.ZAxis, 120) => false,              // 장치 주소
            (KeytoSp13RegisterTarget.Spreader, 81 or 86) => false,      // CAN 통신 속도 · 주소 오프셋
            (KeytoSp13RegisterTarget.System, 50 or 51) => false,        // 직렬 통신 속도
            _ => true,
        };
    }

    private static List<KeytoSp13RegisterDefinition> Build()
    {
        var list = new List<KeytoSp13RegisterDefinition>();

        // ── SP13 사용자 레지스터 (표 13-1) ──
        const KeytoSp13RegisterTarget adp = KeytoSp13RegisterTarget.Adp;
        void AdpUser(int address, string name, bool write, long? min, long? max, string unit, bool retained, string description)
            => list.Add(new(adp, UserIndex, address, name, true, write, min, max, unit, retained, description));

        AdpUser(1, "상태", true, 0, 64, "", false, "현재 상태(표 12-2). 0 을 쓰면 오류 표시를 지운다");
        AdpUser(2, "액면 감지 여부", false, null, null, "", false, "0 감지 안 됨 · 1 감지됨. 감지 성공 뒤 다음 동작을 시작하면 0 으로 돌아간다");
        AdpUser(3, "팁 유무", false, null, null, "", false, "0 없음 · 1 있음. 팁 배출(초기화) 중에는 대기 판정에 쓸 수 없다");
        AdpUser(4, "압력 센서 값", false, null, null, "", false, "현재 압력 센서 값");
        AdpUser(5, "정전용량 센서 값", false, null, null, "", false, "현재 정전용량 센서 값");
        AdpUser(11, "원점 센서", false, null, null, "", false, "0 꺼짐 · 1 켜짐");
        AdpUser(19, "피스톤 위치", false, null, null, "0.01 µL", false, "현재 피스톤 위치(-4197~110000)");
        AdpUser(22, "피스톤 속도", false, null, null, "µL/s", false, "현재 피스톤 속도(0~1500)");
        AdpUser(29, "최대 흡인량", false, null, null, "0.01 µL", false, "최대 흡인 용량");
        AdpUser(43, "팁 감지 · CAN 보고 설정", true, 0, 7, "비트", true, "bit0 흡인 · 토출 · 액면 감지 중 팁 감지, bit1 상태 변화 CAN 보고, bit2 이상 낙하 CAN 보고");
        AdpUser(45, "피스톤 동작 횟수", false, null, null, "회", false, "누적");
        AdpUser(46, "피스톤 누적 이동", false, null, null, "전 행정 배수", false, "누적 이동 거리");
        AdpUser(47, "팁 배출 횟수", false, null, null, "회", false, "누적");
        AdpUser(48, "초기화 횟수", false, null, null, "회", false, "누적");
        AdpUser(52, "PLLD 점프 문턱", true, 0, 20000, "", true, "작을수록 민감. 기본 800");
        AdpUser(54, "PLLD 계수", true, 0, 1000, "", true, "작을수록 민감. 기본 10");
        AdpUser(60, "흡인 이상 감지 설정", true, 0, 7, "비트", true, "bit0 막힘, bit1 거품, bit2 공흡인");
        AdpUser(61, "흡인 막힘 문턱", true, Int32Min, Int32Max, "", true, "절대값이 작을수록 민감. 기본 -151700");
        AdpUser(62, "흡인 거품 문턱", true, 0, Int32Max, "", true, "작을수록 민감. 기본 55000");
        AdpUser(63, "공흡인 문턱", true, Int32Min, Int32Max, "", true, "절대값이 클수록 민감. 기본 -2900");
        AdpUser(67, "흡인 최대 압력 계수", false, null, null, "", false, "흡인 중 최대 압력 계수");
        AdpUser(68, "흡인 최대 압력 편차", false, null, null, "", false, "흡인 중 최대 압력 편차");
        AdpUser(85, "오프셋 ID", true, 0, 111, "", true, "오프셋 ID");
        AdpUser(110, "압력 버퍼 간격", true, 1, 1000, "ms", true, "압력 센서 데이터 버퍼링 간격. 기본 5");
        AdpUser(111, "압력 버퍼 개수", false, null, null, "개", false, "버퍼에 쌓인 압력 데이터 수(0~5000)");
        AdpUser(112, "동작 후 압력 버퍼 시간", true, 0, 1000, "ms", true, "기본 100");
        AdpUser(115, "정전용량 버퍼 간격", true, 1, 1000, "ms", true, "기본 5");
        AdpUser(116, "정전용량 버퍼 개수", false, null, null, "개", false, "버퍼에 쌓인 정전용량 데이터 수(0~5000)");
        AdpUser(117, "동작 후 정전용량 버퍼 시간", true, 0, 1000, "ms", true, "기본 100");
        AdpUser(120, "CLLD 계수", true, 0, 1000, "", true, "클수록 민감. 기본 30");
        AdpUser(121, "CLLD 점프 문턱", true, 0, 1000, "", true, "작을수록 민감. 기본 100");
        AdpUser(122, "드롭 방지 압력 오프셋", true, 0, 65535, "", true, "기본 0");
        AdpUser(123, "드롭 방지 계수", true, 0, 65535, "", true, "클수록 민감. 기본 20");
        AdpUser(124, "드롭 방지 압력 상한 문턱", true, 0, 65535, "", true, "작을수록 민감. 기본 1500");
        AdpUser(125, "드롭 방지 압력 하한 문턱", true, 0, 65535, "", true, "작을수록 민감. 기본 1500");
        AdpUser(150, "조합 흡인 기록 용량", false, null, null, "0.01 µL", false, "조합 흡인 중 기록한 시약 용량");
        AdpUser(151, "조합 흡인 기록 액면 높이", false, null, null, "µm", false, "조합 흡인 중 기록한 액면 높이");

        // ── SP13 공용 레지스터 (표 13-2) ──
        list.Add(new(adp, CommonIndex, 0, "장치 모델", true, false, null, null, "", false, "기본 2097160"));
        list.Add(new(adp, CommonIndex, 1, "비상 정지", false, true, 0, 0, "", false, "0 을 쓰면 정지한다"));
        list.Add(new(adp, CommonIndex, 2, "CAN 하트비트 간격", true, true, 0, 10000, "ms", true, "0 이면 하트비트 없음"));
        list.Add(new(adp, CommonIndex, 3, "펌웨어 재시작", false, true, 123456, 123456, "", false, "123456 을 쓰면 재시작한다. 재시작 뒤 초기화가 필요하다"));
        list.Add(new(adp, CommonIndex, 4, "펌웨어 버전", true, false, null, null, "", false, ""));
        list.Add(new(adp, CommonIndex, 5, "CAN 자동 보고", true, true, 0, 1, "", true, "0 끔 · 1 켬"));
        list.Add(new(adp, CommonIndex, 7, "CAN 통신 속도", true, true, 100, 1000, "kbps", true, "100 · 125 · 250 · 500 · 1000 중 하나"));
        list.Add(new(adp, CommonIndex, 9, "일련번호", true, false, null, null, "", false, ""));

        // ── HSZ 축 사용자 레지스터 (표 13-1) ──
        const KeytoSp13RegisterTarget axis = KeytoSp13RegisterTarget.ZAxis;
        void AxisUser(int address, string name, bool write, long? min, long? max, string unit, bool retained, string description)
            => list.Add(new(axis, UserIndex, address, name, true, write, min, max, unit, retained, description));

        AxisUser(45, "동작 횟수", false, null, null, "회", false, "누적");
        AxisUser(46, "누적 이동", false, null, null, "180 mm 배수", false, "누적 이동 거리가 180000 µm 에 닿을 때마다 1 증가");
        AxisUser(47, "팁 장착 횟수", false, null, null, "회", false, "누적");
        AxisUser(48, "원점복귀 횟수", false, null, null, "회", false, "누적");
        AxisUser(80, "원점 센서", false, null, null, "", false, "초기화 광센서 상태");
        AxisUser(100, "상태", true, 0, 0, "", false, "현재 상태(표 12-2). 고장 원인을 없애고 원점복귀한 뒤에 0 을 쓴다");
        AxisUser(101, "현재 위치", false, null, null, "µm", false, "0~180000");
        AxisUser(110, "탈조 감지", true, 0, 1, "", true, "0 끔 · 1 켬. 바꾼 뒤 저장하고 재시작해야 적용된다");
        AxisUser(118, "현재 속도", false, null, null, "µm/s", false, "");
        AxisUser(120, "장치 주소", true, 1, 127, "", true, "바꾼 뒤 저장하고 재시작해야 적용된다. SP13 주소 + 40 이어야 한다");

        // ── HSZ 축 공용 레지스터 (표 13-2) ──
        list.Add(new(axis, CommonIndex, 0, "장치 모델", true, false, null, null, "", false, "기본 3145746"));
        list.Add(new(axis, CommonIndex, 1, "비상 정지", false, true, 0, 1, "", false, "0 정지 후 유지 토크 있음 · 1 유지 토크 없음"));
        list.Add(new(axis, CommonIndex, 2, "하트비트 간격", true, true, 0, 10000, "ms", true, "0 이면 하트비트 없음"));
        list.Add(new(axis, CommonIndex, 3, "소프트웨어 재시작", false, true, 123456, 123456, "", false, "123456 을 쓰면 재시작한다"));

        // ── 스프레더 노드 레지스터 (표 13-2 · 13-3) ──
        const KeytoSp13RegisterTarget spreader = KeytoSp13RegisterTarget.Spreader;
        list.Add(new(spreader, UserIndex, 1, "상태", true, false, null, null, "", false, "노드 상태(표 12-2)"));
        list.Add(new(spreader, UserIndex, 81, "CAN 통신 속도", true, true, 100, 1000, "kbps", true, "100 · 125 · 250 · 500 · 1000 중 하나. 저장 뒤 재시작해야 적용된다"));
        list.Add(new(spreader, UserIndex, 86, "주소 오프셋", true, true, 0, 255, "", true, "노드 주소 오프셋"));
        list.Add(new(spreader, 0x4220, 0, "현재 간격", true, false, null, null, "µm", false, "현재 채널 간격"));

        // ── 스프레더 시스템 레지스터 (표 13-1) ──
        const KeytoSp13RegisterTarget system = KeytoSp13RegisterTarget.System;
        list.Add(new(system, 0, 0, "시스템 상태", true, false, null, null, "", false, "표 12-1"));
        list.Add(new(system, 0, 1, "스크립트 실행 위치", true, false, null, null, "", false, "실행 중인 스크립트 문자열의 위치"));
        list.Add(new(system, 0, 2, "전원 투입 시 자동 시작", true, true, 0, 1, "", true, "0 자동 시작 안 함 · 1 자동 시작"));
        list.Add(new(system, 0, 3, "알람 시 스크립트 중단", true, true, 0, 1, "", true, "노드 상태 20~49 알람에서 0 계속 · 1 중단"));
        list.Add(new(system, 0, 4, "오류 자동 보고", true, true, 0, 1, "", true, "노드 상태 20 이상을 w 프레임으로 0 보고 안 함 · 1 보고"));
        list.Add(new(system, 0, 50, "RS232 통신 속도", true, true, 9600, 115200, "bps", true, "9600 · 38400 · 115200 중 하나. 저장 뒤 재시작해야 적용된다"));
        list.Add(new(system, 0, 51, "RS485 통신 속도", true, true, 9600, 115200, "bps", true, "9600 · 38400 · 115200 중 하나. 저장 뒤 재시작해야 적용된다"));

        return list;
    }
}
