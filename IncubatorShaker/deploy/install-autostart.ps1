# 인큐베이터 쉐이커: Windows IoT Enterprise 에서 전원 투입 → 부팅 → 자동 로그온 → 프로그램 자동 실행
#
#   관리자 PowerShell 에서 (publish 폴더를 복사한 장비에서):
#     powershell -ExecutionPolicy Bypass -File C:\IncubatorShaker\install-autostart.ps1
#   옵션:
#     -User operator        자동 로그온·실행할 계정 (기본: 현재 사용자)
#     -NoAutoLogon          자동 로그온은 설정하지 않음 (로그온하면 실행만)
#     -ExePath <경로>       기본: 이 스크립트와 같은 폴더의 IncubatorShaker.exe
#
# 하는 일: ① 에디션 확인 ② 자동 로그온 ③ 로그온 시 실행 작업(작업 스케줄러) ④ 절전·화면 꺼짐 해제
# 되돌리기: uninstall-autostart.ps1
param(
    [string]$User = $env:USERNAME,
    [switch]$NoAutoLogon,
    [string]$ExePath = (Join-Path $PSScriptRoot 'IncubatorShaker.exe')
)
$ErrorActionPreference = 'Stop'
$TaskName = 'IncubatorShaker'

# ---------------------------------------------------------------- 0) 관리자 권한
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '관리자 권한 PowerShell 에서 실행하세요.'
}

# ---------------------------------------------------------------- 1) 에디션 / 파일 확인
$os = Get-CimInstance Win32_OperatingSystem
Write-Host "OS: $($os.Caption) ($($os.Version))"
if ($os.Caption -match 'IoT Core') {
    throw 'Windows IoT Core 에서는 WPF 데스크톱 프로그램을 실행할 수 없습니다. Windows IoT Enterprise(LTSC) 또는 일반 Windows 10/11 이 필요합니다.'
}
if (-not (Test-Path $ExePath)) { throw "실행 파일이 없습니다: $ExePath" }
$ExePath = (Resolve-Path $ExePath).Path
$workDir = Split-Path $ExePath

if (-not (Test-Path "$env:WINDIR\System32\Npcap\wpcap.dll") -and -not (Test-Path "$env:WINDIR\System32\wpcap.dll")) {
    Write-Warning 'Npcap 이 설치되어 있지 않은 것 같습니다. https://npcap.com 에서 설치하세요 (없으면 모터 연결 불가).'
}

# UWF(통합 쓰기 필터)가 켜져 있으면 재부팅 때 설정이 사라진다
$uwf = Get-CimInstance -Namespace root\standardcimv2\embedded -ClassName UWF_Filter -ErrorAction SilentlyContinue
if ($uwf -and $uwf.CurrentEnabled) {
    Write-Warning '통합 쓰기 필터(UWF)가 켜져 있습니다. 이 설정이 재부팅 후 사라지지 않도록 UWF 를 끄고(uwfmgr filter disable → 재부팅) 다시 실행하세요.'
}

# ---------------------------------------------------------------- 2) 자동 로그온
if (-not $NoAutoLogon) {
    Write-Host "`n[자동 로그온] 계정: $User"
    Write-Host '  비밀번호가 없는 계정이면 그냥 Enter.'
    $secure = Read-Host "  '$User' 비밀번호" -AsSecureString
    $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure))

    $wl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
    Set-ItemProperty $wl -Name AutoAdminLogon -Value '1'
    Set-ItemProperty $wl -Name DefaultUserName -Value $User
    Set-ItemProperty $wl -Name DefaultDomainName -Value $env:COMPUTERNAME
    Set-ItemProperty $wl -Name DefaultPassword -Value $plain   # 레지스트리 평문 저장. 더 안전하게 하려면 Sysinternals Autologon 사용
    Remove-ItemProperty $wl -Name AutoLogonCount -ErrorAction SilentlyContinue
    $plain = $null

    # Windows Hello/암호 없는 로그인 강제 정책이 있으면 자동 로그온이 무시되므로 끈다
    $pl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device'
    if (Test-Path $pl) { Set-ItemProperty $pl -Name DevicePasswordLessBuildVersion -Value 0 }
    Write-Host '  자동 로그온 설정 완료'
}

# ---------------------------------------------------------------- 3) 로그온 시 실행 (작업 스케줄러)
Write-Host "`n[자동 실행] $ExePath"
$action = New-ScheduledTaskAction -Execute $ExePath -WorkingDirectory $workDir
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $User
$trigger.Delay = 'PT10S'   # 로그온 직후 NIC·Npcap 준비 여유. 드라이브 대기는 프로그램이 60 초간 재시도
$settings = New-ScheduledTaskSettingsSet `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -MultipleInstances IgnoreNew `
    -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) `
    -Priority 4
$taskPrincipal = New-ScheduledTaskPrincipal -UserId $User -LogonType Interactive -RunLevel Limited
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings -Principal $taskPrincipal `
    -Description '인큐베이터 쉐이커 터치 패널 자동 실행' -Force | Out-Null
Write-Host "  작업 '$TaskName' 등록 완료 (로그온 10초 후 실행, 시간 제한 없음)"

# ---------------------------------------------------------------- 4) 절전·화면 꺼짐 해제
Write-Host "`n[전원] 절전·화면 꺼짐·최대 절전 해제"
powercfg /change standby-timeout-ac 0
powercfg /change monitor-timeout-ac 0
powercfg /change standby-timeout-dc 0
powercfg /change monitor-timeout-dc 0
powercfg /hibernate off

Write-Host "`n완료. 재부팅해서 확인하세요:  Restart-Computer" -ForegroundColor Green
Write-Host '유지보수: 프로그램 ✕ 로 종료하면 바탕화면이 보입니다. 자동 실행을 끄려면 uninstall-autostart.ps1'
