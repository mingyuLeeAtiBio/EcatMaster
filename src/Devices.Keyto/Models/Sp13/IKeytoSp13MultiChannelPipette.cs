using Pipette.Core.Models;

namespace Pipette.Keyto.Models;

/// <summary>SP13 다채널 헤드를 이루는 장치 종류. 스프레더 버스의 노드 주소가 종류마다 다르다.</summary>
public enum KeytoSp13Node
{
    /// <summary>SP13 피펫. 노드 주소 1~8.</summary>
    Adp,

    /// <summary>HSZ 축. 노드 주소 41~48.</summary>
    ZAxis,

    /// <summary>스프레더(간격 조절). 노드 주소 0.</summary>
    Spreader,
}

/// <summary>채널 하나의 현재 값. 읽지 못한 값은 null 이다.</summary>
/// <param name="Channel">채널 번호(1부터)</param>
/// <param name="AdpStatus">SP13 상태 레지스터 1</param>
/// <param name="ZStatus">HSZ 축 상태 레지스터 100</param>
/// <param name="LiquidDetected">액면 감지 여부</param>
/// <param name="TipPresent">팁 유무</param>
/// <param name="Pressure">압력 센서 값</param>
/// <param name="ZPositionUm">Z 위치(µm)</param>
/// <param name="PistonRaw">피스톤 위치(0.01 µL)</param>
public sealed record KeytoSp13ChannelSnapshot(
    int Channel,
    int? AdpStatus,
    int? ZStatus,
    bool? LiquidDetected,
    bool? TipPresent,
    int? Pressure,
    int? ZPositionUm,
    int? PistonRaw);

/// <summary>헤드 전체의 현재 값. 읽지 못한 값은 null 이다.</summary>
/// <param name="SystemStatus">스프레더 시스템 상태(시스템 레지스터 0)</param>
/// <param name="SpreaderStatus">스프레더 노드 상태</param>
/// <param name="SpacingUm">채널 간격(µm)</param>
public sealed record KeytoSp13Snapshot(
    int? SystemStatus,
    int? SpreaderStatus,
    int? SpacingUm,
    IReadOnlyList<KeytoSp13ChannelSnapshot> Channels);

/// <summary>
/// 헤드 밖의 사정(예: 헤드를 옮기는 축이 이동 중)으로 동작 스크립트를 막는 쪽이 구현한다. 부르는 쪽 스레드에서 바로 불리므로 오래 걸리면 안 된다.
/// </summary>
public interface IKeytoSp13ScriptGuard
{
    /// <summary>동작 스크립트를 보내기 직전. 막으려면 이유를, 보내도 되면 null 을 준다. null 을 주면 <see cref="EndScript"/> 가 꼭 불린다.</summary>
    string? BeginScript(string script);

    /// <summary>스크립트 전송이 끝났다(실패 포함). 동작 완료가 아니다.</summary>
    void EndScript(string script);

    /// <summary>상태 묶음을 읽었다. 읽지 못했으면 null. <paramref name="readTime"/> 은 읽는 데 걸린 시간.</summary>
    void OnSnapshot(KeytoSp13Snapshot? snapshot, TimeSpan readTime);

    /// <summary>새로 연결했거나 노드를 재시작한다. 전에 한 초기화는 더 이상 믿을 수 없다.</summary>
    void OnHeadReset();
}

/// <summary>
/// <see cref="IPipette"/> 에 없는 SP13 다채널 헤드의 기능: 연결 상태, 한 번에 읽는 상태 묶음,
/// 오브젝트 딕셔너리 · 시스템 레지스터 읽기/쓰기, 스크립트 직접 실행.
/// 제어 화면과 시험 코드가 쓴다. 모듈의 Task 는 <see cref="IPipette"/> 로 쓴다.
/// </summary>
public interface IKeytoSp13MultiChannelPipette : IPipette
{
    /// <summary>직렬 포트가 열려 있는가.</summary>
    bool IsConnected { get; }

    /// <summary>Stop 으로 멈춰 있어 Reset 전까지 동작 명령을 받지 않는 상태인가.</summary>
    bool IsStopped { get; }

    /// <summary>
    /// Stop 과 같지만 정지 명령이 장치에 모두 전달됐는지 돌려준다. false 여도 Reset 전까지 새 동작은 막힌다.
    /// </summary>
    bool TryStop();

    /// <summary>꽂아 쓰는 팁 종류. IPipette.MaxVolume 은 이 팁 용량과 설정 최대 용량 중 작은 값이다.</summary>
    KeytoSp13TipType TipType { get; set; }

    /// <summary>지금 팁 종류의 흡인 · 토출 프로파일(용량 보정 · 공기량 · 피스톤 한도). 설정에 든 것 그대로다.</summary>
    KeytoSp13TipProfile TipProfile { get; }

    /// <summary>
    /// 피스톤을 0.01 µL 단위 양만큼 흡인 쪽으로 움직인다. 공기 갭과 보정된 액체량처럼 팁 공칭 용량과 무관한 양에 쓴다.
    /// 고른 채널의 지금 피스톤 위치에 이 양을 더한 값이 프로파일의 피스톤 한도를 넘으면 보내지 않고 false.
    /// </summary>
    bool AspirateRaw(bool[] tips, int rawVolume, int velocity, int cutoffVelocity = 10);

    /// <summary>피스톤을 0.01 µL 단위 양만큼 토출 쪽으로 움직인다. 고른 채널이 담고 있는 양보다 많으면 보내지 않고 false.</summary>
    bool DispenseRaw(bool[] tips, int rawVolume, int velocity, int cutoffVelocity = 10, int reAspirateVolume = 0);

    /// <summary>고른 채널의 피스톤 위치(0.01 µL)를 읽는다. 채널 순서이고 고르지 않은 채널은 0. 읽지 못하면 null.</summary>
    int[]? ReadPistonRaw(bool[] tips);

    /// <summary>상태 · 팁 · 액면 · 압력 · Z 위치 · 피스톤 위치 · 간격을 한 번에 읽는다. 연결이 없거나 스프레더가 답하지 않으면 null.</summary>
    KeytoSp13Snapshot? ReadSnapshot();

    /// <summary>
    /// 고른 채널 노드의 오브젝트 딕셔너리 값을 읽는다(스프레더 c 명령). 스프레더는 채널과 무관하게 노드 0 하나다.
    /// 돌려주는 배열은 채널 순서이고(스프레더는 길이 1) 고르지 않았거나 답이 없는 자리는 null 이다. 통신 · 읽기 오류면 null.
    /// </summary>
    long?[]? ReadNodeObject(KeytoSp13Node node, bool[] channels, int index, int subIndex);

    /// <summary>
    /// 고른 채널 노드의 오브젝트 딕셔너리에 값을 쓴다(스크립트 D 명령). 스프레더가 스크립트를 받아들이면 true 이고,
    /// 노드가 값을 받아들였는지는 다시 읽어 확인한다. 제어 인덱스(0x40xx)에 쓰면 동작이 시작된다.
    /// </summary>
    bool WriteNodeObject(KeytoSp13Node node, bool[] channels, int index, int subIndex, long value);

    /// <summary>스프레더 시스템 레지스터를 읽는다(R 명령). 실패하면 null.</summary>
    long? ReadSystemRegister(int address);

    /// <summary>스프레더 시스템 레지스터에 쓴다(W 명령).</summary>
    bool WriteSystemRegister(int address, long value);

    /// <summary>스프레더 시스템 레지스터를 전원이 꺼져도 남게 저장한다(s 명령).</summary>
    bool SaveSystemRegisters();

    /// <summary>버스에 붙은 노드 주소와 장치 모델을 묻는다(n 명령). 응답 문자열 그대로이고 실패하면 null.</summary>
    string? QueryNodes();

    /// <summary>스크립트 문자열을 그대로 실행한다(E 명령). 예: <c>1-8Ai10000,100,10</c>. 완료는 Wait*Done 으로 본다.</summary>
    bool RunRawScript(string script);

    /// <summary>
    /// Z 축과 채널 간격을 함께 움직인다. 스크립트 하나로 보내 두 동작이 같이 시작된다. 완료는 <c>WaitZAxisDone</c> 과 <c>WaitSpaceDone</c> 둘 다로 기다린다.
    /// 저속 출발 · 도착 설정은 적용하지 않는다. 팁이 랙이나 용기 안에 있을 때 부르면 간격 이동에 걸린다.
    /// </summary>
    /// <param name="position">Z 목표(µm)</param>
    /// <param name="velocityZ">Z 속도(µm/s)</param>
    /// <param name="interval">채널 간격(µm)</param>
    /// <param name="spacingVelocity">간격 속도(µm/s)</param>
    bool MoveZAndSpacing(bool[] tips, int position, int velocityZ, int interval, int spacingVelocity);

    /// <summary>드롭 방지 제어를 켜거나 끈다(Ac 명령). 흡인 · 토출이 끝날 때마다 다시 보내야 유지된다.</summary>
    /// <param name="velocity">µL/s, 0~1000</param>
    /// <param name="maxAdjust">위치 보정 최대값, 0~1000</param>
    bool SetAntiDroplet(bool[] tips, bool enable, int velocity = 200, int maxAdjust = 50);

    /// <summary>고른 채널의 SP13 · HSZ 축 상태 레지스터에 0 을 써서 오류 · 알람 표시를 지운다. 원인을 없앤 뒤에 부른다.</summary>
    bool ClearNodeStatus(bool[] channels);

    /// <summary>장치 종류별 상태 코드 풀이.</summary>
    string DescribeStatus(KeytoSp13Node node, int status);

    /// <summary>스프레더 시스템 상태 코드 풀이.</summary>
    string DescribeSystemStatus(int status);
}
