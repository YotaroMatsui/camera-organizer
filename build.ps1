param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64"
)
$ErrorActionPreference = "Stop"
Set-Location -LiteralPath $PSScriptRoot
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "Install the .NET 10 SDK first."
}
& dotnet run --project tests/Tests.csproj -c Release
if ($LASTEXITCODE -ne 0) { throw "Tests failed; publish cancelled." }
$out = Join-Path $PSScriptRoot "publish/$Runtime"
& dotnet publish src/Windows/Windows.csproj -c Release -r $Runtime --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $out
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }
Write-Host "Published: $out/CameraOrganizer.exe"
