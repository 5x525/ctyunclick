# Run ONCE inside the cloud PC, from an elevated PowerShell as the normal logon user.
# Copies the keepalive files to C:\Tools\TeleAgentKeepAlive and registers a silent
# scheduled task that starts at logon under the INTERACTIVE user token.

$ErrorActionPreference = 'Stop'
$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$dstDir = 'C:\Tools\TeleAgentKeepAlive'
$taskName = 'TeleAgentGuestKeepAlive'

New-Item -ItemType Directory -Force -Path $dstDir | Out-Null
Copy-Item -Force (Join-Path $srcDir 'guest-keepalive.ps1') (Join-Path $dstDir 'guest-keepalive.ps1')
Copy-Item -Force (Join-Path $srcDir 'run-hidden.vbs') (Join-Path $dstDir 'run-hidden.vbs')
$uninstallSrc = Join-Path $srcDir 'uninstall-guest-keepalive.ps1'
if (Test-Path $uninstallSrc) {
    Copy-Item -Force $uninstallSrc (Join-Path $dstDir 'uninstall-guest-keepalive.ps1')
} else {
    Write-Warning "uninstall-guest-keepalive.ps1 not found next to installer; skipped."
}

$action = New-ScheduledTaskAction -Execute 'wscript.exe' -Argument ('//B //Nologo "' + (Join-Path $dstDir 'run-hidden.vbs') + '"')
$trigger = New-ScheduledTaskTrigger -AtLogOn
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit 0 -MultipleInstances IgnoreNew -Hidden

Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Write-Host "Registered task: $taskName"
Write-Host "Files: $dstDir"
Write-Host "Start now: Start-ScheduledTask -TaskName '$taskName'"
Write-Host "Check:     Get-ScheduledTask -TaskName '$taskName' | Get-ScheduledTaskInfo"
Write-Host "Uninstall: & '$dstDir\uninstall-guest-keepalive.ps1'"
