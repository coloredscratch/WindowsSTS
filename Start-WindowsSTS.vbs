Option Explicit

Dim shell, files, folder, powershell, script, command
Set shell = CreateObject("WScript.Shell")
Set files = CreateObject("Scripting.FileSystemObject")
folder = files.GetParentFolderName(WScript.ScriptFullName)
powershell = shell.ExpandEnvironmentStrings("%SystemRoot%") & "\System32\WindowsPowerShell\v1.0\powershell.exe"
script = files.BuildPath(folder, "Run-ScreenLens.ps1")
command = Chr(34) & powershell & Chr(34) & _
    " -NoProfile -WindowStyle Hidden -STA -ExecutionPolicy Bypass -File " & _
    Chr(34) & script & Chr(34) & " -Tray"
shell.Run command, 0, False
