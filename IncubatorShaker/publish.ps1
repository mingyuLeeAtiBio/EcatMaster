# 인큐베이터 쉐이커 LattePanda 배포용 빌드: .NET 런타임 동봉(설치 불필요) + ReadyToRun(시작 속도)
#   powershell -ExecutionPolicy Bypass -File IncubatorShaker\publish.ps1
# 결과: IncubatorShaker\publish\  → 폴더째 LattePanda 로 복사 → install-autostart.ps1 실행(부팅 시 자동 실행)
$ErrorActionPreference = 'Stop'
$proj = Join-Path $PSScriptRoot 'IncubatorShaker.csproj'
$out = Join-Path $PSScriptRoot 'publish'

if (-not (Test-Path (Join-Path $PSScriptRoot '..\native\soemshim\build-win\soemshim.dll'))) {
    Write-Warning 'soemshim.dll 이 없습니다. native\soemshim\build-win.ps1 을 먼저 실행하세요 (없으면 실기 연결 불가).'
}

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish $proj -c Release -r win-x64 -o $out
if ($LASTEXITCODE -ne 0) { throw 'publish 실패' }

# 자동 실행 설치/해제 스크립트를 exe 옆에 같이 둔다
Copy-Item (Join-Path $PSScriptRoot 'deploy\*.ps1') $out

$size = (Get-ChildItem $out -Recurse | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("완료: {0}  ({1:0} MB)" -f $out, $size)
