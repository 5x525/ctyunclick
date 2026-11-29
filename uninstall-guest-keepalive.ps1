# Run ONCE inside the cloud PC from an elevated PowerShell.
# Stops and removes the scheduled task, then deletes the installed keepalive files.
# The log file is kept by default so you can review past pulses; add -RemoveLog to delete it.

param([switch]$RemoveLog)

$ErrorActionPreference = 'Stop'
$dstDir = 'C:\Tools\TeleAgentKeepAlive'
$taskName = 'TeleAgentGuestKeepAlive'

$task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
if ($task) {
    try { Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue } catch { }
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -Force
    Write-Host "Removed scheduled task: $taskName"
} else {
    Write-Host "Scheduled task not found: $taskName (nothing to unregister)"
}

# Make sure no leftover hidden PowerShell process from the launcher is still running.
$procs = Get-CimInstance Win32_Process -Filter "name = 'powershell.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -like ('*' + $dstDir + '\guest-keepalive.ps1*') }
foreach ($p in $procs) {
    try { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue; Write-Host "Stopped leftover process PID $($p.ProcessId)" } catch { }
}

foreach ($f in @('guest-keepalive.ps1', 'run-hidden.vbs')) {
    $path = Join-Path $dstDir $f
    if (Test-Path $path) { Remove-Item -Path $path -Force; Write-Host "Deleted $path" }
}

if ($RemoveLog -and (Test-Path (Join-Path $dstDir 'guest-keepalive.log'))) {
    Remove-Item -Path (Join-Path $dstDir 'guest-keepalive.log') -Force
    Write-Host "Deleted guest-keepalive.log"
}

if ((Test-Path $dstDir) -and -not (Get-ChildItem -Path $dstDir -Force | Select-Object -First 1)) {
    Remove-Item -Path $dstDir -Force
    Write-Host "Removed empty directory $dstDir"
}

Write-Host "Uninstall finished."
