<#
.SYNOPSIS
  Safely finish a work session before switching to another PC.
.DESCRIPTION
  1) Verifies build & automated tests pass (blocks broken pushes)
  2) Checks DEV_STATUS.md handoff update
  3) Commits & pushes to oddity1968/FlashView (triggering multi-OS CI)
#>
param(
    [string]$Message = "",
    [switch]$AllowWithoutStatusUpdate,
    [switch]$NoPush
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot

Push-Location $RepoRoot
try {
    Write-Host "=== FlashView 작업 종료 검증 및 동기화 (sync-end) ===" -ForegroundColor Cyan

    # 1. Verify build & tests before committing
    Write-Host "[1/3] 빌드 및 테스트 검증 중..." -ForegroundColor Cyan
    & dotnet build FlashView.sln --no-restore -m:1 -v minimal
    if ($LASTEXITCODE -ne 0) {
        & dotnet build FlashView.sln -m:1 -v minimal
        if ($LASTEXITCODE -ne 0) { throw "빌드 실패 — 푸시가 차단되었습니다." }
    }

    & dotnet test tests\FlashView.Tests\FlashView.Tests.csproj --no-build -v minimal
    if ($LASTEXITCODE -ne 0) { throw "테스트 실패 — 푸시가 차단되었습니다." }

    # 2. Check changes & DEV_STATUS.md reminder
    $changes = (& git status --porcelain)
    if (-not $changes) {
        Write-Host "변경된 파일이 없습니다." -ForegroundColor Yellow
        if (-not $NoPush) {
            $ahead = (& git rev-list --count "@{u}..HEAD" 2>$null)
            if ($ahead -and [int]$ahead -gt 0) {
                Write-Host "미푸시 커밋 $ahead 건을 원격으로 푸시합니다..." -ForegroundColor Cyan
                & git push origin HEAD
            }
        }
        return
    }

    Write-Host "[2/3] 변경 파일 목록:" -ForegroundColor Cyan
    $changes | ForEach-Object { Write-Host "  $_" }

    $statusUpdated = $changes | Where-Object { $_ -match "DEV_STATUS\.md" }
    if (-not $statusUpdated -and -not $AllowWithoutStatusUpdate) {
        Write-Warning "DEV_STATUS.md가 수정되지 않았습니다. 다음 PC에서 맥락을 바로 이어가려면 DEV_STATUS.md를 업데이트하는 것을 권장합니다."
        Write-Host "그래도 계속하려면 -AllowWithoutStatusUpdate 옵션을 사용하세요." -ForegroundColor Yellow
        exit 2
    }

    if ([string]::IsNullOrWhiteSpace($Message)) {
        $Message = Read-Host "커밋 메시지를 입력하세요"
        if ([string]::IsNullOrWhiteSpace($Message)) {
            throw "커밋 메시지가 비어 있어 중단되었습니다."
        }
    }

    & git add -A
    & git commit -m $Message
    if ($LASTEXITCODE -ne 0) { throw "git commit 실패" }

    if (-not $NoPush) {
        Write-Host "[3/3] 원격 저장소(origin)로 푸시 중..." -ForegroundColor Cyan
        & git push origin HEAD
        if ($LASTEXITCODE -ne 0) { throw "git push 실패" }
        Write-Host "=== 완료! 다른 PC에서 scripts\sync-start.ps1 실행 시 바로 이어서 작업할 수 있습니다 ===" -ForegroundColor Green
    } else {
        Write-Host "=== 로컬 커밋 완료 (-NoPush 지정됨) ===" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
