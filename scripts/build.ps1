param(
    [switch]$Release
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root "src\Ts3Messenger\Ts3Messenger.csproj"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Error ".NET 8 SDK가 필요합니다: https://aka.ms/dotnet/download"
}

$config = if ($Release) { "Release" } else { "Debug" }
$sln = Join-Path $root "Ts3Messenger.sln"
$iconScript = Join-Path $PSScriptRoot "generate-app-icon.ps1"
if (Test-Path $iconScript) {
    & $iconScript
}
dotnet restore $sln
dotnet build $sln -c $config
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$testProj = Join-Path $root "tests\Ts3Messenger.Tests\Ts3Messenger.Tests.csproj"
dotnet test $testProj -c $config --no-build
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($Release) {
    if (Test-Path $iconScript) {
        & $iconScript
        dotnet build $sln -c Release
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    $outDir = Join-Path $root "dist\TS3 Messenger"
    $distRoot = Join-Path $root "dist"
    $clearedDist = $false
    if (Test-Path $distRoot) {
        try {
            Remove-Item -LiteralPath $distRoot -Recurse -Force -ErrorAction Stop
            $clearedDist = $true
        } catch {
            Write-Warning "dist is in use (close Ts3Messenger.exe to replace in-place). Will try publish into existing folder or staging."
        }
    }
    if ($clearedDist -or -not (Test-Path $outDir)) {
        New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    }

    function Invoke-AppPublish {
        param(
            [string]$ProjectPath,
            [string]$TargetDir,
            [string]$Label
        )
        dotnet publish $ProjectPath -c Release -r win-x64 `
            --self-contained true `
            -p:PublishSingleFile=true `
            -p:IncludeNativeLibrariesForSelfExtract=true `
            -o $TargetDir `
            --nologo
        if ($LASTEXITCODE -eq 0) { return $true }
        $staging = Join-Path $distRoot "TS3 Messenger-staging"
        Write-Warning "$Label publish to '$TargetDir' failed (file locked?). Retrying: $staging"
        New-Item -ItemType Directory -Path $staging -Force | Out-Null
        dotnet publish $ProjectPath -c Release -r win-x64 `
            --self-contained true `
            -p:PublishSingleFile=true `
            -p:IncludeNativeLibrariesForSelfExtract=true `
            -o $staging `
            --nologo
        if ($LASTEXITCODE -ne 0) { return $false }
        $exeName = [System.IO.Path]::GetFileNameWithoutExtension($ProjectPath) + ".exe"
        Write-Host "Published (staging): $(Join-Path $staging $exeName)"
        return $true
    }

    $helperProj = Join-Path $root "src\ScreenHelper\ScreenHelper.csproj"
    if (-not (Invoke-AppPublish -ProjectPath $proj -TargetDir $outDir -Label "Ts3Messenger")) { exit 1 }
    if (-not (Invoke-AppPublish -ProjectPath $helperProj -TargetDir $outDir -Label "ScreenHelper")) { exit 1 }
    Remove-Item -LiteralPath (Join-Path $outDir "Ts3ScreenWatch.exe") -Force -ErrorAction SilentlyContinue
    Write-Host "Published: $(Join-Path $outDir 'Ts3Messenger.exe')"
    Write-Host "Published: $(Join-Path $outDir 'ScreenHelper.exe')"
}
