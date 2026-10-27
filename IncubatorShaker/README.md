# 인큐베이터 쉐이커 (IncubatorShaker)

7인치 터치 패널용 모터 RPM 제어 프로그램. `EcatMaster.Core` 로 EtherCAT 드라이브(AZD 등) 1축을 직접 돌린다.
대상 장비: LattePanda (구형, Atom x5-Z8350, Windows 10 x64).

## 기능

| 버튼 | 동작 |
|---|---|
| 키패드 | 설정 RPM 입력 (0 ~ 500 r/min, 500 초과 입력은 막힘) |
| ▶ 운전 | 알람이면 자동 리셋 → 서보 온 → 설정 RPM 으로 연속 회전 (PV 모드). 회전 중에는 "속도 적용" 으로 바뀌어 속도만 변경 |
| ■ 정지 | 감속 정지 (서보는 유지) |
| ⟳ 재연결 | 정지 → 서보 오프 → EtherCAT 해제 → NIC 재탐색 → 재연결 |
| ✕ | 확인 후 종료 (정지 → 서보 오프 → 해제) |

**이상 알림창**: 연결 실패, 운전 중 통신 끊김, 드라이브 알람(코드 표시), 운전 거부·동작 오류가 생기면 화면에 알림창이 뜬다.
알림창은 하단 운전/정지/재연결 버튼을 가리지 않는다. 같은 이상은 한 번만 알린다.

RPM 은 출력축 회전수다. 드라이브에서 읽은 전자기어·기어비로 step/s 로 바꿔 보낸다.

## 배포

1. (최초 1회, 개발 PC) `powershell -ExecutionPolicy Bypass -File native\soemshim\build-win.ps1`
2. 개발 PC 에서 `powershell -ExecutionPolicy Bypass -File IncubatorShaker\publish.ps1`
   → `IncubatorShaker\publish\` (.NET 런타임 포함이라 LattePanda 에 .NET 설치 불필요)
3. `publish` 폴더를 통째로 LattePanda 에 복사 (예: `C:\IncubatorShaker\`).
4. LattePanda 에 **Npcap** 설치 (<https://npcap.com>, "WinPcap API-compatible Mode" 체크, "Administrators only" 는 체크 해제).
5. 자동 시작: `IncubatorShaker.exe` 바로가기를 `shell:startup` 폴더에 넣는다.

### LattePanda 권장 설정

- 전원 옵션 "고성능", 절전·화면 꺼짐 "안 함" (프로그램도 실행 중 절전을 막는다).
- EtherCAT 용 이더넷 어댑터 속성에서 Npcap 외 항목(IPv4/IPv6 등) 체크 해제, 고급 설정에서 Energy Efficient Ethernet 끔.
- Windows 업데이트 자동 재시작 끄기 (운전 중 재부팅 방지).
- 디스플레이 배율 100%. 화면은 1024×600 기준으로 그리고 해상도에 맞춰 늘어난다.

### 저사양 대응 내용

- 런타임 동봉 + ReadyToRun 사전 컴파일 → Atom CPU 에서도 시작이 빠름.
- 화면 갱신 200 ms 타이머 하나, 애니메이션·그림자 없음, 고정 브러시.
- 워크스테이션 GC / 백그라운드 GC 끔, 프로세스 우선순위 High → EtherCAT 사이클 지터 감소.
- 터치 길게 누르기(우클릭)·탭 효과·플릭 끔, 화면 키패드 사용(윈도우 터치 키보드 안 뜸).
- 중복 실행 방지 (NIC 는 한 프로그램만 잡을 수 있음).

## 설정 파일

`%LOCALAPPDATA%\IncubatorShaker\settings.json` (첫 실행 때 생성). 로그는 같은 폴더 `logs\yyyyMMdd.log`.

| 항목 | 기본 | 설명 |
|---|---|---|
| `MaxRpm` | 500 | 입력 상한. 500 보다 크게 해도 500 으로 제한 |
| `LastRpm` | 100 | 마지막 운전 RPM (다음 실행 때 표시) |
| `AxisId` | 1 | 돌릴 축 번호 |
| `Reverse` | false | 회전 방향 반대 |
| `AccelerationRpmPerSec` | 0 | 가감속 [r/min/s]. 0 = 드라이브 저장값 |
| `AdapterName` | "" | 마지막 연결 NIC (자동 기록) |
| `CycleTimeUs` | 2000 | EtherCAT 사이클 |
| `CpuCore` | -1 | 실시간 스레드 고정 코어. LattePanda 는 3 권장 |
| `Simulate` | false | 하드웨어 없이 가상 드라이브 |
| `FullScreen` | true | 전체 화면 |

## 개발 PC 에서 확인

```
IncubatorShaker.exe --sim --window
```

`--sim` 은 가상 드라이브, `--window` 는 창 모드 (설정 파일은 바꾸지 않음).
`--sim` 일 때만 키보드로 이상 상황을 흉내 낼 수 있다: **F8** 통신 끊김, **F9** 드라이브 알람, **F7** 정상 복귀 (재연결해도 복귀).
