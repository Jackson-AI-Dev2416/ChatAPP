param(
    [switch]$SkipInno
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
& (Join-Path $PSScriptRoot "build.ps1") -Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$helperProj = Join-Path $root "src\ScreenHelper\ScreenHelper.csproj"
$distDir = Join-Path $root "dist\TS3 Messenger"
dotnet publish $helperProj -c Release -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $distDir `
    --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Remove-Item -LiteralPath (Join-Path $distDir "Ts3ScreenWatch.exe") -Force -ErrorAction SilentlyContinue

Write-Host "Published ScreenHelper.exe to $distDir"

if ($SkipInno) { return }

$iscc = @(
    "${env:LocalAppData}\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $iscc) {
    Write-Warning "Inno Setup not found. Skipping setup.exe (install Inno Setup 6)."
    return
}

& $iscc (Join-Path $root "installer\Ts3Messenger.iss")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Installer: $(Join-Path $root 'dist\installer\TS3Messenger-Setup.exe')"