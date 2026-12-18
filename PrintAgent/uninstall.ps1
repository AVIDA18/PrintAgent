$ErrorActionPreference = "Continue"

Get-Process -Name "PrintAgent" -ErrorAction SilentlyContinue | Stop-Process -Force

$startup = [Environment]::GetFolderPath("Startup")
$shortcutPath = Join-Path $startup "Print Agent.lnk"

if (Test-Path $shortcutPath) {
    Remove-Item $shortcutPath -Force
}

$installDir = Join-Path $env:LOCALAPPDATA "PrintAgent"

if (Test-Path $installDir) {
    Remove-Item $installDir -Recurse -Force
}

Write-Host "Print Agent uninstalled."
