<#
.SYNOPSIS
  New PC one-command bootstrap for FlashView (multi-account safe).
.DESCRIPTION
  Verifies required tools (.NET 10 SDK, Git, optional gh CLI), configures repo-local
  Git identity & pre-push safety guard WITHOUT touching global Git config,
  and verifies build + tests so this PC is immediately ready for development.
#>
param(
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$ExpectedOwner = "oddity1968"
$ExpectedEmail = "374564746+oddity1968@users.noreply.github.com"
$ExpectedRemote = "https://oddity1968@github.com/oddity1968/FlashView.git"

Write-Host "=== FlashView New-PC Bootstrap ===" -ForegroundColor Cyan

# 1. Verify tools
$gitCmd = Get-Command git -ErrorAction SilentlyContinue
if (-not $gitCmd) { throw "Git이 설치되어 있지 않습니다. 먼저 Git을 설치하세요 (winget install Git.Git)." }

$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnetCmd) { throw ".NET 10 SDK가 설치되어 있지 않습니다 (winget install Microsoft.DotNet.SDK.10)." }

$sdkVer = (& dotnet --version).Trim()
Write-Host "[OK] Git: $($gitCmd.Source)" -ForegroundColor Green
Write-Host "[OK] .NET SDK: $sdkVer" -ForegroundColor Green
if (-not $sdkVer.StartsWith("10.")) {
    Write-Warning ".NET 10 SDK가 권장됩니다 (현재: $sdkVer, global.json 확인)."
}

# 2. Configure repo-local Git identity (NEVER touch --global)
Push-Location $RepoRoot
try {
    & git config --local user.name $ExpectedOwner
    & git config --local user.email $ExpectedEmail
    & git remote set-url origin $ExpectedRemote
    Write-Host "[OK] 로컬 Git 작성자 고정: $ExpectedOwner <$ExpectedEmail>" -ForegroundColor Green
    Write-Host "[OK] 원격 저장소 고정: $ExpectedRemote" -ForegroundColor Green

    # 3. Install repo-local pre-push safety guard
    $hookPath = Join-Path $RepoRoot ".git\hooks\pre-push"
    $hookContent = @'
#!/bin/sh
remote_url="$2"
author_name="$(git config --local user.name)"

case "$remote_url" in
  *oddity1968/FlashView*) ;;
  *)
    echo "[BLOCKED] FlashView repo can only push to oddity1968/FlashView (got: $remote_url)" >&2
    exit 1
    ;;
esac

if [ "$author_name" != "oddity1968" ]; then
  echo "[BLOCKED] Local git user.name must be 'oddity1968' (got: '$author_name')" >&2
  exit 1
fi
exit 0
'@
    [System.IO.File]::WriteAllText($hookPath, $hookContent.Replace("`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "[OK] 로컬 pre-push 안전장치 설치 완료" -ForegroundColor Green

    # 4. Optional gh CLI check
    $ghCmd = Get-Command gh -ErrorAction SilentlyContinue
    if ($ghCmd) {
        Write-Host "[INFO] GitHub CLI 감지됨: $($ghCmd.Source)" -ForegroundColor Gray
        & gh auth token -u $ExpectedOwner *> $null
        if ($LASTEXITCODE -eq 0) {
            Write-Host "[OK] gh CLI '$ExpectedOwner' 인증 확인됨" -ForegroundColor Green
        } else {
            Write-Warning "gh CLI에 '$ExpectedOwner' 계정이 아직 로그인되지 않았습니다. 'gh auth login'으로 추가하세요."
        }
    }

    # 5. Restore, build, and verify tests
    Write-Host "솔루션 복원 및 빌드 중..." -ForegroundColor Cyan
    & dotnet restore FlashView.sln -v minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet restore 실패" }

    & dotnet build FlashView.sln --no-restore -m:1 -v minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet build 실패" }

    if (-not $SkipTests) {
        Write-Host "자동화 테스트 실행 중..." -ForegroundColor Cyan
        & dotnet test tests\FlashView.Tests\FlashView.Tests.csproj --no-build -v minimal
        if ($LASTEXITCODE -ne 0) { throw "dotnet test 실패" }
    }

    Write-Host ""
    Write-Host "=== 준비 완료! 이제 scripts\sync-start.ps1 로 작업을 시작할 수 있습니다 ===" -ForegroundColor Green
}
finally {
    Pop-Location
}
