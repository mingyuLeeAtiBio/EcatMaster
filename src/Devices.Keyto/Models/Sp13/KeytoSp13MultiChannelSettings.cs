using BioCore.Services;
using System.ComponentModel;

namespace Pipette.Keyto.Models;

/// <summary>SP13 액면 감지 방식(SP13 매뉴얼 6.1.2).</summary>
public enum KeytoSp13LldMode
{
    /// <summary>압력식(PLLD). 일반 팁 · 전도성 팁 모두 쓴다.</summary>
    Pressure,

    /// <summary>정전용량식(CLLD). 검은 전도성 팁만 감지된다.</summary>
    Capacitive,
}

/// <summary>SP13 에 꽂는 팁 종류. 값은 팁 한 개의 최대 용량(µL)이다.</summary>
public enum KeytoSp13TipType
{
    /// <summary>1000 µL (1 mL) 팁</summary>
    Tip1000 = 1000,

    /// <summary>200 µL 팁</summary>
    Tip200 = 200,

    /// <summary>50 µL 팁</summary>
    Tip50 = 50,
}

/// <summary>
/// Keyto SP13 다채널 헤드(SP13 + HSZ 축 + 스프레더) 설정.
/// PC 는 스프레더의 직렬 포트 하나로 통신한다. 직렬 프레임은 8 데이터 비트 · 패리티 없음 · 1 스톱 비트 고정이다.
/// </summary>
public sealed class KeytoSp13MultiChannelSettings : ISettings
{
    [Category("통신")]
    public string PortName { get; set; } = "COM1";

    /// <summary>9600/38400/115200 중 하나. 스프레더 기본값은 38400(시스템 레지스터 50 · 51).</summary>
    [Category("통신")]
    public int BaudRate { get; set; } = 38400;

    /// <summary>명령 한 개의 응답 프레임 대기 시간.</summary>
    [Category("통신")]
    public int ResponseTimeoutMs { get; set; } = 1000;

    /// <summary>동작 완료를 기다릴 때 상태를 묻는 간격.</summary>
    [Category("통신")]
    public int StatusPollIntervalMs { get; set; } = 50;

    /// <summary>헤드에 달린 채널 수(1~8). SP13 주소는 1 부터, HSZ 축 주소는 41 부터 채널 순서대로다.</summary>
    [Category("구성")]
    public int ChannelCount { get; set; } = 8;

    /// <summary>한 채널 최대 용량(µL). SP13 은 1000 µL 팁 기준 1000.</summary>
    [Category("구성")]
    public int MaxVolumeUl { get; set; } = 1000;

    /// <summary>꽂아 쓰는 팁 종류. 흡인 · 토출 용량은 이 팁 용량과 <see cref="MaxVolumeUl"/> 중 작은 값까지만 받는다.</summary>
    [Category("구성")]
    public KeytoSp13TipType TipType { get; set; } = KeytoSp13TipType.Tip1000;

    /// <summary>
    /// 팁 종류별 흡인 · 토출 프로파일(용량 보정 · 공기량 · 피스톤 한도). 종류마다 하나이고, 없는 종류는
    /// <see cref="GetTipProfile"/> 이 기본값으로 만들어 넣는다.
    /// </summary>
    [Browsable(false)]
    public List<KeytoSp13TipProfile> TipProfiles { get; set; } = new();

    /// <summary>팁 종류의 프로파일. 목록에 없으면 기본 프로파일을 만들어 목록에 넣고 돌려준다.</summary>
    public KeytoSp13TipProfile GetTipProfile(KeytoSp13TipType tipType)
    {
        KeytoSp13TipProfile? profile = TipProfiles.FirstOrDefault(p => p.TipType == tipType);
        if (profile == null)
        {
            profile = KeytoSp13TipProfile.CreateDefault(tipType);
            TipProfiles.Add(profile);
        }
        return profile;
    }

    /// <summary>스프레더 최소 간격(µm). ADP-XD8-12 는 9000.</summary>
    [Category("구성")]
    public int MinSpacingUm { get; set; } = 9000;

    /// <summary>스프레더 최대 간격(µm). ADP-XD8-12 는 21000.</summary>
    [Category("구성")]
    public int MaxSpacingUm { get; set; } = 21000;

    /// <summary>
    /// Z 이동을 저속 — 요청 속도 — 저속 세 구간으로 나눈다. HSZ 축은 가감속을 정할 수 없어, 출발과 정지의 충격으로 장비가 흔들릴 때 켠다.
    /// 목표 이동과 상대 이동에만 적용하고, 구간 사이에 축이 잠깐 선다.
    /// </summary>
    [Category("Z 이동")]
    public bool ZSoftMove { get; set; }

    /// <summary>저속으로 가는 출발 · 도착 구간의 길이(µm).</summary>
    [Category("Z 이동")]
    public int ZSoftDistanceUm { get; set; } = 3000;

    /// <summary>출발 · 도착 구간의 속도(µm/s, 100~400000).</summary>
    [Category("Z 이동")]
    public int ZSoftVelocityUm { get; set; } = 10000;

    /// <summary>SP13 초기화 속도(µL/s, 3~1500). 팁을 배출하지 않는 초기화에서 피스톤이 0 위치로 가는 속도다.</summary>
    [Category("초기화")]
    public int InitializeAdpVelocity { get; set; } = 500;

    /// <summary>HSZ 축 초기화 속도(µm/s, 100~400000).</summary>
    [Category("초기화")]
    public int InitializeZVelocity { get; set; } = 30000;

    /// <summary>스프레더 초기화 속도(µm/s, 200~100000).</summary>
    [Category("초기화")]
    public int InitializeSpacingVelocity { get; set; } = 10000;

    /// <summary>
    /// 초기화 한 단계(Z 축 · 스프레더 · 피스톤)가 끝난 뒤 다음 명령을 보내기 전에 쉬는 시간(ms).
    /// 노드 상태가 대기(0)가 된 직후에 다른 모터의 초기화를 바로 시작하면 SP13 이 모터 드라이버 오류(51)를 보고하고 스프레더가 응답을 멈춘다.
    /// </summary>
    [Category("초기화")]
    public int InitializeStageSettleMs { get; set; } = 500;

    /// <summary>
    /// 액면 감지 제한 시간에 더하는 여유(ms). 제한 시간은 감지 구간을 감지 속도로 내려가는 시간 + 이 값이며 20000 ms 를 넘지 않는다.
    /// </summary>
    [Category("액면 감지")]
    public int LldTimeoutMarginMs { get; set; } = 500;
}
