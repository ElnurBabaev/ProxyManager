param(
    [switch]$SelfContained,
    [string]$OutputDir = "$PSScriptRoot\..\dist\win-x64"
)

$ErrorActionPreference = "Stop"
$projectPath = Join-Path $PSScriptRoot "..\src\ProxyManager.App\ProxyManager.App.csproj"

$scFlag = if ($SelfContained) { "true" } else { "false" }
Write-Host "Publishing ProxyManager (win-x64, self-contained=$scFlag) to $OutputDir ..."

$publishArgs = @(
    "publish", $projectPath,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", $scFlag,
    "-p:PublishSingleFile=true",
    "-o", $OutputDir
)

if ($SelfContained) {
    $publishArgs += "-p:IncludeNativeLibrariesForSelfExtract=true"
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

Write-Host "Done! Binary: $(Join-Path $OutputDir 'ProxyManager.exe')"
