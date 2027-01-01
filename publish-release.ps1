param(
    [string]$Version = "",
    [string[]]$Rids = @("win-x64", "osx-arm64", "osx-x64", "linux-x64"),
    [switch]$UploadToGitHub,
    [string]$ReleaseNotes = "",
    [switch]$AllowDirty
)

$ErrorActionPreference = "Stop"
$ProjectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$Csproj = Join-Path $ProjectDir "FlashView.csproj"

# Auto-detect <Version> from FlashView.csproj if omitted
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$xml = Get-Content $Csproj
    $Version = $xml.Project.PropertyGroup.Version | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($Version)) { $Version = "1.3.0" }
}

$GitHubAccount = "oddity1968"
$GitHubRepo = "oddity1968/FlashView"
$DistDir = Join-Path $ProjectDir "dist"
$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
$Dotnet = if ($dotnetCmd) { $dotnetCmd.Source } else { "dotnet" }
$ghCmd = Get-Command gh -ErrorAction SilentlyContinue
$GhExe = if ($ghCmd) { $ghCmd.Source } elseif (Test-Path "C:\Program Files\GitHub CLI\gh.exe") { "C:\Program Files\GitHub CLI\gh.exe" } else { "gh" }

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

function New-CrossPlatformZip([string]$SourceDir, [string]$DestZip, [bool]$SetPosixExec) {
    if (Test-Path $DestZip) { Remove-Item $DestZip -Force }
    $zip = [System.IO.Compression.ZipFile]::Open($DestZip, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $baseLen = $SourceDir.TrimEnd('\', '/').Length + 1
        foreach ($file in (Get-ChildItem -Path $SourceDir -Recurse -File)) {
            $rel = $file.FullName.Substring($baseLen).Replace('\', '/')
            $entry = [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip, $file.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal)
            if ($SetPosixExec) {
                if ($file.Name -eq "FlashView") {
                    # -rwxr-xr-x (0100755)
                    $entry.ExternalAttributes = [int]0x81ED0000
                } else {
                    # -rw-r--r-- (0100644)
                    $entry.ExternalAttributes = [int]0x81A40000
                }
            }
        }
    } finally {
        $zip.Dispose()
    }
}

$assetsToUpload = New-Object System.Collections.Generic.List[string]

foreach ($rid in $Rids) {
    $PublishDir = Join-Path $DistDir "FlashView-v$Version-$rid"
    $ZipPath = Join-Path $DistDir "FlashView-v$Version-$rid.zip"

    Write-Host "Building FlashView v$Version ($rid, Self-Contained Single-File)..." -ForegroundColor Cyan
    if (Test-Path $PublishDir) { Remove-Item $PublishDir -Recurse -Force }
    if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }

    & $Dotnet publish $Csproj -c Release -r $rid --self-contained true `
        -p:Version=$Version `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=none `
        -o $PublishDir --no-restore -v minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $rid with exit code $LASTEXITCODE" }

    Write-Host "Creating zip: $ZipPath" -ForegroundColor Cyan
    $isUnix = ($rid -ne "win-x64")
    New-CrossPlatformZip -SourceDir $PublishDir -DestZip $ZipPath -SetPosixExec $isUnix
    $assetsToUpload.Add($ZipPath)

    if ($rid -eq "win-x64") {
        $exeAsset = Join-Path $PublishDir "FlashView.exe"
        if (Test-Path $exeAsset) { $assetsToUpload.Add($exeAsset) }
    }
}

if ($UploadToGitHub) {
    if (-not (Test-Path $GhExe)) { throw "GitHub CLI (gh.exe) not found at '$GhExe'." }

    # Enforce release order: source & docs must be committed and pushed to origin/main BEFORE tagging/uploading
    if (-not $AllowDirty) {
        $dirty = (& git -C $ProjectDir status --porcelain)
        if ($dirty) {
            throw "커밋되지 않은 변경 사항이 있습니다. 먼저 main 브랜치에 커밋·푸시한 뒤 릴리스를 진행하세요. (강제 진행: -AllowDirty)"
        }
        $ahead = (& git -C $ProjectDir rev-list --count "@{u}..HEAD" 2>$null)
        if ($ahead -and [int]$ahead -gt 0) {
            throw "origin/main에 푸시되지 않은 커밋($ahead 건)이 있습니다. 먼저 'git push origin main' 후 릴리스하세요."
        }
    }

    # Pin oddity1968 token ONLY for this process — NEVER run 'gh auth switch' so global active account (e.g. eqway2019) is untouched!
    $token = (& $GhExe auth token -u $GitHubAccount).Trim()
    if ([string]::IsNullOrWhiteSpace($token)) {
        throw "Could not retrieve GitHub token for '$GitHubAccount' from Windows keyring."
    }
    $env:GH_TOKEN = $token

    # Generate SHA256SUMS.txt for all built assets
    $checksumFile = Join-Path $DistDir "SHA256SUMS.txt"
    $hashLines = foreach ($asset in $assetsToUpload) {
        $h = (Get-FileHash -Path $asset -Algorithm SHA256).Hash.ToLowerInvariant()
        "$h  $([System.IO.Path]::GetFileName($asset))"
    }
    [System.IO.File]::WriteAllLines($checksumFile, $hashLines, (New-Object System.Text.UTF8Encoding($false)))
    $assetsToUpload.Add($checksumFile)

    $tag = "v$Version"
    if ([string]::IsNullOrWhiteSpace($ReleaseNotes)) {
        $ReleaseNotes = "FlashView $tag Release (Windows · macOS · Linux)"
    }
    if ($ReleaseNotes -notmatch "Windows의 PC 보호") {
        $ReleaseNotes = $ReleaseNotes.TrimEnd() + "`n`n---`n> **💡 Windows 최초 실행 안내:** 유료 코드 서명 없이 무료 배포되는 신규 빌드에서 **""Windows의 PC 보호""** 창이 뜰 수 있습니다. **`추가 정보` → `실행`**을 누르거나 파일 속성에서 **`차단 해제`**를 체크하면 정상 실행됩니다. *(1회만 허용하면 이후에는 뜨지 않습니다.)*"
    }

    # Ensure tag exists on current HEAD and is pushed so GitHub auto-generates Source code (zip/tar.gz) from latest commit
    $localTag = (& git -C $ProjectDir tag -l $tag)
    if ([string]::IsNullOrWhiteSpace($localTag)) {
        & git -C $ProjectDir tag $tag
        if ($LASTEXITCODE -ne 0) { throw "git tag $tag failed" }
    }
    & git -C $ProjectDir push origin $tag
    if ($LASTEXITCODE -ne 0) { throw "git push origin $tag failed" }

    Write-Host "Uploading $tag assets ($($assetsToUpload.Count) files) to $GitHubRepo as '$GitHubAccount'..." -ForegroundColor Cyan
    & $GhExe release view $tag -R $GitHubRepo *> $null
    if ($LASTEXITCODE -eq 0) {
        & $GhExe release upload $tag $assetsToUpload --clobber -R $GitHubRepo
    } else {
        & $GhExe release create $tag $assetsToUpload --title "FlashView $tag" --notes $ReleaseNotes --latest -R $GitHubRepo
    }
    if ($LASTEXITCODE -ne 0) { throw "gh release upload failed with exit code $LASTEXITCODE" }
    Write-Host "Successfully published $tag to https://github.com/$GitHubRepo/releases/tag/$tag" -ForegroundColor Green
} else {
    Write-Host "Done! Built packages for: $($Rids -join ', ')" -ForegroundColor Green
}
