param(
    [string]$Version = "",
    [string[]]$Rids = @("win-x64", "osx-arm64", "osx-x64", "linux-x64"),
    [switch]$UploadToGitHub,
    [string]$ReleaseNotes = ""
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

    # Pin oddity1968 token ONLY for this process — NEVER run 'gh auth switch' so global active account (e.g. eqway2019) is untouched!
    $token = (& $GhExe auth token -u $GitHubAccount).Trim()
    if ([string]::IsNullOrWhiteSpace($token)) {
        throw "Could not retrieve GitHub token for '$GitHubAccount' from Windows keyring."
    }
    $env:GH_TOKEN = $token

    $tag = "v$Version"
    if ([string]::IsNullOrWhiteSpace($ReleaseNotes)) {
        $ReleaseNotes = "FlashView $tag Release (Windows · macOS · Linux)"
    }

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
