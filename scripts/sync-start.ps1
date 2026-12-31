<#
.SYNOPSIS
  Start a work session on any PC synchronized with the latest verified build.
.DESCRIPTION
  1) Verifies clean working tree
  2) Fetches & fast-forward pulls latest origin/main
  3) Checks latest GitHub Actions CI status (when gh is authenticated)
  4) Restores, builds, and runs automated tests
  5) Displays DEV_STATUS.md handoff summary
#>
param(
    [switch]$Offline,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot

Push-Location $RepoRoot
try {
    Write-Host "=== FlashView 작업 시작 동기화 (sync-start) ===" -ForegroundColor Cyan

    # 1. Working tree check
    $dirty = (& git status --porcelain)
    if ($dirty) {
        Write-Warning "현재 PC에 커밋되지 않은 변경 사항이 있습니다:"
        $dirty | ForEach-Object { Write-Host "  $_" -ForegroundColor Yellow }
        if (-not $Offline) {
            throw "충돌 방지를 위해 먼저 변경 사항을 커밋/스태시한 뒤 다시 sync-start.ps1을 실행하세요. (오프라인 검증만 하려면 -Offline 사용)"
        }
    }

    # 2. Fast-forward pull latest main
    if (-not $Offline) {
        $branch = (& git rev-parse --abbrev-ref HEAD).Trim()
        Write-Host "[1/4] 원격 최신 코드 동기화 중 (브랜치: $branch)..." -ForegroundColor Cyan
        & git fetch origin --prune
        if ($LASTEXITCODE -ne 0) { throw "git fetch 실패" }

        & git pull --ff-only origin $branch
        if ($LASTEXITCODE -ne 0) {
            throw "Fast-forward pull 불가 — 원격과 로컬 이력이 분기되었습니다. 'git pull --rebase'로 정리하세요."
        }

        # Optional CI status check (process-scoped token, never switches global gh account)
        $ghCmd = Get-Command gh -ErrorAction SilentlyContinue
        if ($ghCmd) {
            $tok = (& gh auth token -u oddity1968 2>$null)
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($tok)) {
                $env:GH_TOKEN = $tok.Trim()
                Write-Host "[2/4] 최근 GitHub Actions CI 빌드 상태:" -ForegroundColor Cyan
                & gh run list -R oddity1968/FlashView -L 3
            }
        }
    } else {
        Write-Host "[1-2/4] 오프라인 모드 — 원격 fetch/pull 건너뜀" -ForegroundColor Yellow
    }

    $head = (& git log -n 1 --oneline).Trim()
    Write-Host "[HEAD] $head" -ForegroundColor Green

    # 3. Build & test latest code
    Write-Host "[3/4] 최신 빌드 및 테스트 검증 중..." -ForegroundColor Cyan
    if ($Offline) {
        & dotnet build FlashView.sln --no-restore -m:1 -v minimal
    } else {
        & dotnet build FlashView.sln -m:1 -v minimal
    }
    if ($LASTEXITCODE -ne 0) { throw "빌드 실패!" }

    if (-not $SkipTests) {
        & dotnet test tests\FlashView.Tests\FlashView.Tests.csproj --no-build -v minimal
        if ($LASTEXITCODE -ne 0) { throw "테스트 실패!" }
    }

    # 4. Print DEV_STATUS.md handoff board
    $statusFile = Join-Path $RepoRoot "DEV_STATUS.md"
    if (Test-Path $statusFile) {
        Write-Host ""
        Write-Host "[4/4] === 현재 인수인계 상태 (DEV_STATUS.md) ===" -ForegroundColor Cyan
        Get-Content $statusFile -Encoding UTF8 | Select-Object -First 45 | ForEach-Object { Write-Host $_ }
    }

    Write-Host ""
    Write-Host "=== 최신 검증 빌드 동기화 완료! 바로 작업을 이어가세요 ===" -ForegroundColor Green
}
finally {
    Pop-Location
}
