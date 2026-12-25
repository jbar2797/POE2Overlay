# Builds the single-file Windows x64 program and zips it. The release workflow uses it too.
# Usage:  ./publish.ps1            (zip named 'dev')
#         ./publish.ps1 v0.29.0
# -Release marks the build as an official one, which updates itself. Only the workflow passes it.
param([string]$Version = "dev", [switch]$Release)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

dotnet publish "$root/src/POE2Overlay.App/POE2Overlay.App.csproj" `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:PublishReadyToRun=true `
    -p:DebugType=none -p:DebugSymbols=false `
    -p:Deterministic=true -p:ContinuousIntegrationBuild=true `
    -p:ReleaseBuild=$($Release.IsPresent.ToString().ToLowerInvariant()) `
    -o "$root/publish"
if ($LASTEXITCODE -ne 0) { throw "The build failed." }

$zip = "$root/POE2Overlay-$Version-win-x64.zip"
Compress-Archive -LiteralPath "$root/publish/POE2Overlay.exe", "$root/README.md", "$root/LICENSE" -DestinationPath $zip -Force
Write-Host "Built: $zip"
