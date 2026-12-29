# Builds Command Center and installs it to %LOCALAPPDATA%\Programs\CommandCenter, then starts it.
# Run again after code changes. Settings in %APPDATA%\CommandCenter are kept.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$target = Join-Path $env:LOCALAPPDATA 'Programs\CommandCenter'

Get-Process CommandCenter -ErrorAction SilentlyContinue | ForEach-Object {
    Write-Host "Stopping running Command Center (pid $($_.Id))..."
    $_.CloseMainWindow() | Out-Null
    if (-not $_.WaitForExit(3000)) { $_.Kill() }
}

dotnet publish (Join-Path $root 'src\CommandCenter\CommandCenter.csproj') -c Release -r win-x64 --self-contained false -o $target
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

Start-Process (Join-Path $target 'CommandCenter.exe')
Write-Host "Installed to $target and started."
