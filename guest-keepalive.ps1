param([int]$IntervalSeconds = 300)

# Guest-side keepalive for TeleAgent cloud PC.
# Injects a 1px mouse round-trip + F15 at a randomized interval, and calls
# SetThreadExecutionState to block sleep / screen-off.
# Must run under an INTERACTIVE user session (not SYSTEM / service session).

$src = @'
using System;
using System.Runtime.InteropServices;
public static class NativeMethods {
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint esFlags);
    public const uint MOUSEEVENTF_MOVE = 0x0001;
    public const byte VK_F15 = 0x7E;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const uint ES_CONTINUOUS = 0x80000000;
    public const uint ES_SYSTEM_REQUIRED = 0x00000001;
    public const uint ES_DISPLAY_REQUIRED = 0x00000002;
}
'@
Add-Type -TypeDefinition $src

$logDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$log = Join-Path $logDir 'guest-keepalive.log'
function Write-Log([string]$msg) {
    $line = (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' ' + $msg
    try { Add-Content -Path $log -Value $line -Encoding UTF8 } catch { }
}

$flags = [NativeMethods]::ES_CONTINUOUS -bor [NativeMethods]::ES_SYSTEM_REQUIRED -bor [NativeMethods]::ES_DISPLAY_REQUIRED
[NativeMethods]::SetThreadExecutionState($flags) | Out-Null
Write-Log "started (interval=${IntervalSeconds}s, pid=$PID, user=$env:USERNAME)"

while ($true) {
    try {
        # 1px relative mouse move and back: real input event, resets idle timer.
        [NativeMethods]::mouse_event([NativeMethods]::MOUSEEVENTF_MOVE, 1, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 120
        [NativeMethods]::mouse_event([NativeMethods]::MOUSEEVENTF_MOVE, [uint32]4294967295, 0, 0, [UIntPtr]::Zero)

        # F15, same pulse used by the local tray program.
        [NativeMethods]::keybd_event([NativeMethods]::VK_F15, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 30
        [NativeMethods]::keybd_event([NativeMethods]::VK_F15, 0, [NativeMethods]::KEYEVENTF_KEYUP, [UIntPtr]::Zero)

        [NativeMethods]::SetThreadExecutionState($flags) | Out-Null
        Write-Log 'pulse ok (mouse + F15)'
    } catch {
        Write-Log ('pulse error: ' + $_.Exception.Message)
    }

    $jitter = Get-Random -Minimum 0 -Maximum 31
    Start-Sleep -Seconds ($IntervalSeconds + $jitter)
}
