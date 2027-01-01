param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64"
)
$ErrorActionPreference = "Stop"
$source = Join-Path $PSScriptRoot "publish/$Runtime/CameraOrganizer.exe"
if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "Run build.ps1 first." }
$destination = Join-Path $env:LOCALAPPDATA "CameraOrganizerApp"
New-Item -ItemType Directory -Path $destination -Force | Out-Null
$exe = Join-Path $destination "CameraOrganizer.exe"
Copy-Item -LiteralPath $source -Destination $exe -Force
$desktop = [Environment]::GetFolderPath("DesktopDirectory")
$shortcutName = -join ([char[]](0x5199,0x771F,0x3092,0x6574,0x7406,0x3059,0x308B))
$path = Join-Path $desktop ($shortcutName + ".lnk")
$ws = New-Object -ComObject WScript.Shell
$link = $ws.CreateShortcut($path)
if ((Test-Path -LiteralPath $path) -and $link.TargetPath -ne $exe) {
    throw "An unrelated shortcut with the same name already exists. The existing shortcut was not changed."
}
$link.TargetPath = $exe
$link.IconLocation = $exe + ",0"
$link.WorkingDirectory = $destination
$link.Description = "Camera Organizer"
$link.Save()
Write-Host "Installed: $exe"
Write-Host "Shortcut: $path"
