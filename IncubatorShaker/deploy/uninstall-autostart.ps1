# 인큐베이터 쉐이커 자동 실행·자동 로그온 해제 (install-autostart.ps1 되돌리기)
#   관리자 PowerShell:  powershell -ExecutionPolicy Bypass -File C:\IncubatorShaker\uninstall-autostart.ps1
#   -KeepAutoLogon : 자동 로그온은 그대로 두고 자동 실행만 해제
param([switch]$KeepAutoLogon)
$ErrorActionPreference = 'Stop'

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '관리자 권한 PowerShell 에서 실행하세요.'
}

if (Get-ScheduledTask -TaskName 'IncubatorShaker' -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName 'IncubatorShaker' -Confirm:$false
    Write-Host "작업 'IncubatorShaker' 삭제"
} else {
    Write-Host "작업 'IncubatorShaker' 없음"
}

if (-not $KeepAutoLogon) {
    $wl = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
    Set-ItemProperty $wl -Name AutoAdminLogon -Value '0'
    Remove-ItemProperty $wl -Name DefaultPassword -ErrorAction SilentlyContinue
    Write-Host '자동 로그온 해제 (저장된 비밀번호 삭제)'
}

Write-Host '완료. 전원 설정(절전 해제)은 그대로 둡니다.' -ForegroundColor Green
