# ==============================================================================
#  z2roN_Sync Install.ps1  (Install.bat 이 실행합니다. 어떤 경우에도 창이 바로 닫히지 않고, 로그를 남깁니다)
#  흐름
#   1) 이 폴더에 z2roN_Sync.exe 가 있으면(= 이미 빌드된 Setup / GitHub 빌드 결과) 바로 3) 으로
#   2) 소스 폴더라면 .NET 8 SDK 확인 -> 없으면 자동 설치(dotnet-install 스크립트 -> winget 순서, 관리자 불필요)
#      -> dotnet publish 로 Setup 폴더 생성 (.NET 이 없는 PC 에서도 실행되는 단일 exe)
#   3) %LOCALAPPDATA%\z2roN_Sync\App 에 복사 + 바탕화면/시작메뉴 아이콘 + (관리자면) 방화벽 허용
#  다른 PC: 설치된 PC 의 App 폴더(또는 Setup 폴더) 내용을 통째로 복사해 가서 Install.bat 만 실행하면 인터넷/.NET 없이 설치됩니다.
# ==============================================================================
$ErrorActionPreference = 'Continue'
$log = Join-Path $env:TEMP 'z2roN_install.log'
try { Start-Transcript -Path $log -Force | Out-Null } catch {}
function Say($m, $c = 'White') { Write-Host $m -ForegroundColor $c }
function Pause-End { Write-Host ''; try { Stop-Transcript | Out-Null } catch {}; Read-Host '엔터를 누르면 닫힙니다' | Out-Null }

try {
  $here  = Split-Path -Parent $MyInvocation.MyCommand.Path
  $dest  = Join-Path $env:LOCALAPPDATA 'z2roN_Sync\App'
  $ldn   = Join-Path $env:LOCALAPPDATA 'z2roN_dotnet'
  $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
  [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
  Say "z2roN_Sync 설치  (폴더: $here)" Cyan

  function Find-Sdk {
    foreach ($c in @('dotnet', (Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'), (Join-Path $ldn 'dotnet.exe'))) {
      try { $o = & $c --list-sdks 2>$null; if ($o | Where-Object { $_ -match '^8\.' }) { return $c } } catch {}
    }
    return $null
  }

  $src = $here
  if (-not (Test-Path (Join-Path $here 'z2roN_Sync.exe'))) {
    if (-not (Test-Path (Join-Path $here 'z2roN_Sync.csproj'))) {
      Say '이 폴더에 z2roN_Sync.exe 도 소스(z2roN_Sync.csproj)도 없습니다. zip 을 먼저 "압축 풀기" 한 폴더에서 실행하세요.' Red
      Pause-End; return
    }
    Say '[1/3] .NET 8 SDK 확인 중...'
    $dn = Find-Sdk
    if (-not $dn) {
      Say '  .NET 8 SDK 가 없습니다. 자동 설치합니다. (인터넷 필요, 몇 분 걸립니다)' Yellow
      Say '  [방법 1] Microsoft 설치 스크립트'
      try {
        $s1 = Join-Path $env:TEMP 'z2roN_dotnet-install.ps1'
        Invoke-WebRequest -UseBasicParsing 'https://dot.net/v1/dotnet-install.ps1' -OutFile $s1
        & $s1 -Channel 8.0 -InstallDir $ldn -NoPath
      } catch { Say "  실패: $_" Yellow }
      $dn = Find-Sdk
      if (-not $dn) {
        Say '  [방법 2] winget'
        if (Get-Command winget -ErrorAction SilentlyContinue) {
          winget install --id Microsoft.DotNet.SDK.8 -e --accept-source-agreements --accept-package-agreements
        } else { Say '  winget 없음' Yellow }
        $dn = Find-Sdk
      }
    }
    if (-not $dn) {
      Say '' 
      Say '.NET 8 SDK 를 자동으로 설치하지 못했습니다. (인터넷 연결 / 백신·보안 프로그램 / 회사 방화벽 확인)' Red
      Say ' 가장 쉬운 방법: 이미 설치된 PC 의 %LOCALAPPDATA%\z2roN_Sync\App 폴더 안 파일을 모두 이 폴더에 복사한 뒤 Install.bat 을 다시 실행 (.NET·인터넷 필요 없음)' Yellow
      Say ' 또는: GitHub Actions 로 빌드한 z2roN_Sync-windows zip 을 풀어 그 안의 Install.bat 실행' Yellow
      Start-Process 'https://dotnet.microsoft.com/download/dotnet/8.0'
      Pause-End; return
    }
    Say "  사용할 dotnet: $dn" DarkGray
    Say '[2/3] 프로그램 만드는 중... (처음에는 몇 분 걸릴 수 있습니다. 인터넷 필요)'
    $out = Join-Path $here 'Setup'
    & $dn publish (Join-Path $here 'z2roN_Sync.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o $out
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path (Join-Path $out 'z2roN_Sync.exe'))) {
      Say '만들기에 실패했습니다. 위의 오류 메시지(빨간 글씨)를 캡처해서 알려주세요.' Red
      Pause-End; return
    }
    foreach ($f in 'Install.bat', 'Install.ps1', 'Run.bat') { Copy-Item (Join-Path $here $f) $out -Force -ErrorAction SilentlyContinue }
    $src = $out
  }

  Say "[3/3] 설치 중...  ($dest)"
  Get-Process z2roN_Sync -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
  Start-Sleep -Milliseconds 500
  New-Item -ItemType Directory -Force -Path $dest | Out-Null
  if ((Resolve-Path $src).Path.TrimEnd('\') -ne (Resolve-Path $dest).Path.TrimEnd('\')) {
    Copy-Item (Join-Path $src '*') $dest -Recurse -Force -Exclude '*.zip'
  }
  if (-not (Test-Path (Join-Path $dest 'z2roN_Sync.exe'))) { Say '복사에 실패했습니다. 실행 중인 z2roN_Sync 를 모두 종료한 뒤 다시 시도하세요.' Red; Pause-End; return }

  $exe = Join-Path $dest 'z2roN_Sync.exe'
  try {
    $w = New-Object -ComObject WScript.Shell
    foreach ($p in @([Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('Programs'))) {
      $s = $w.CreateShortcut((Join-Path $p 'z2roN_Sync.lnk'))
      $s.TargetPath = $exe; $s.WorkingDirectory = $dest; $s.IconLocation = "$exe,0"; $s.Description = 'z2roN_Sync 폴더 동기화'; $s.Save()
    }
  } catch { Say "폴더 동기화 실패(무시): $_" Yellow }

  Say ''
  Say '===================================================' Green
  Say '  설치 완료!  바탕화면의 [z2roN_Sync] 아이콘으로 실행하세요.' Green
  Say '  처음 로그인: admin / admin1234  (로그인 후 [설정]에서 암호를 바꾸세요)' Green
  Say '===================================================' Green
  $a = Read-Host '지금 실행할까요? (Y/N)'
  if ($a -match '^[Yy]') { Start-Process $exe -WorkingDirectory $dest }
  Pause-End
} catch {
  Say "예상하지 못한 오류: $_" Red
  Pause-End
}
