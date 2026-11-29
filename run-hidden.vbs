' Silent launcher for guest-keepalive.ps1.
' wscript.exe is a GUI-subsystem host: it allocates no console window.
' WScript.Shell.Run with window style 0 (SW_HIDE) hides the PowerShell window too.
Dim fso, shell, here, cmd
Set fso = CreateObject("Scripting.FileSystemObject")
here = fso.GetParentFolderName(WScript.ScriptFullName)
Set shell = CreateObject("WScript.Shell")
cmd = "powershell.exe -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File """ & here & "\guest-keepalive.ps1"""
shell.Run cmd, 0, False
