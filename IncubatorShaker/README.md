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
   → `IncubatorShaker\publish\IncubatorShaker.exe` **단일 exe** (.NET 런타임·WPF·soemshim.dll 포함이라 LattePanda 에 .NET 설치 불필요)
   + `install-autostart.ps1`, `uninstall-autostart.ps1`
3. 이 세 파일을 LattePanda 에 복사 (예: `C:\IncubatorShaker\`).
   네이티브 DLL 은 첫 실행 때 `%TEMP%\.net\IncubatorShaker\` 에 풀린다 (첫 실행만 몇 초 더 걸림).
   UWF 를 켤 장비는 이 폴더도 제외하거나, 환경 변수 `DOTNET_BUNDLE_EXTRACT_BASE_DIR` 로 제외된 폴더를 지정한다.
4. LattePanda 에 **Npcap** 설치 (<https://npcap.com>, "WinPcap API-compatible Mode" 체크, "Administrators only" 는 체크 해제).
5. 부팅 시 자동 실행 설정 (관리자 PowerShell):
   ```
   powershell -ExecutionPolicy Bypass -File C:\IncubatorShaker\install-autostart.ps1 -User <운영 계정>
   ```
   그 뒤 재부팅해서 전원 투입 → 자동 로그온 → 프로그램 실행까지 확인한다.

### 부팅 시 자동 실행 (Windows IoT Enterprise)

`install-autostart.ps1` 이 하는 일:

1. 에디션 확인. **Windows 10 IoT Core 는 WPF 를 실행할 수 없어 중단**한다 (IoT Enterprise/LTSC 또는 일반 Windows 필요).
   Npcap 미설치, 통합 쓰기 필터(UWF) 켜짐이면 경고.
2. 자동 로그온 (`-NoAutoLogon` 으로 생략). 비밀번호를 물어보며 Winlogon 레지스트리에 평문 저장된다.
   더 안전하게 하려면 대신 Sysinternals **Autologon** 으로 설정하고 `-NoAutoLogon` 을 준다.
3. 작업 스케줄러 작업 `IncubatorShaker`: 로그온 10초 후 실행, 실행 시간 제한 없음, 실패 시 1분 간격 3회 재시작, 중복 실행 안 함.
4. 절전·화면 꺼짐·최대 절전 해제.

PC 와 드라이브를 같은 전원으로 켜면 드라이브가 늦게 올라올 수 있다. 프로그램은 시작 후 `StartupRetrySeconds`(기본 60초) 동안
3초 간격으로 다시 연결하고, 그래도 안 되면 그때 "모터 연결 실패" 알림을 띄운다.

**UWF 가 켜진 장비**: 설정이 재부팅 때 사라지므로 `uwfmgr filter disable` → 재부팅 → 설치 스크립트 → 필요하면 다시 `uwfmgr filter enable`.
UWF 를 다시 켤 경우 설정·로그 폴더(`%LOCALAPPDATA%\IncubatorShaker`)는 `uwfmgr file add-exclusion` 으로 제외해야 마지막 RPM 이 유지된다.

해제: `uninstall-autostart.ps1` (작업 삭제 + 자동 로그온 해제, `-KeepAutoLogon` 이면 자동 로그온 유지).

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
| `StartupRetrySeconds` | 60 | 시작 시 드라이브 연결 재시도 시간 [s] |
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
