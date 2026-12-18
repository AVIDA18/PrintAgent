param(
    [string]$PrinterName = "",
    [int]$Port = 10089,
    [switch]$NoStart
)

$ErrorActionPreference = "Stop"

$source = $PSScriptRoot
$installDir = Join-Path $env:LOCALAPPDATA "PrintAgent"
$appDir = Join-Path $installDir "app"
$exe = Join-Path $appDir "PrintAgent.exe"
$settingsPath = Join-Path $installDir "PrintAgent.settings.json"

Write-Host "Publishing Print Agent..."
$publishDir = Join-Path $source "publish"

if (Test-Path $publishDir) {
    Remove-Item $publishDir -Recurse -Force
}

dotnet publish (Join-Path $source "PrintAgent.csproj") -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=embedded -o $publishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed."
}

Get-Process -Name "PrintAgent" -ErrorAction SilentlyContinue | Stop-Process -Force

if (Test-Path $appDir) {
    Remove-Item $appDir -Recurse -Force
}

New-Item -ItemType Directory -Path $appDir -Force | Out-Null
Copy-Item (Join-Path $publishDir "PrintAgent.exe") $exe -Force

if (-not (Test-Path $settingsPath)) {
    @{ Port = $Port; PrinterName = $PrinterName } | ConvertTo-Json | Set-Content -LiteralPath $settingsPath -Encoding UTF8
}

$startup = [Environment]::GetFolderPath("Startup")
$shortcutPath = Join-Path $startup "Print Agent.lnk"
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $exe
$shortcut.WorkingDirectory = $appDir
$shortcut.Description = "Local print agent for invoice printing"
$shortcut.Save()

if (-not $NoStart) {
    Start-Process -FilePath $exe
}

Write-Host ""
Write-Host "Print Agent installed."
Write-Host "  App      : $exe"
Write-Host "  Settings : $settingsPath"
Write-Host "  Startup  : $shortcutPath"
Write-Host ""
Write-Host "Edit the settings file (PrinterName, Port) and restart the agent to apply changes."
