Option Explicit

Dim shell, files, folder, host, launcher
Set shell = CreateObject("WScript.Shell")
Set files = CreateObject("Scripting.FileSystemObject")
folder = files.GetParentFolderName(WScript.ScriptFullName)
host = shell.ExpandEnvironmentStrings("%SystemRoot%") & "\System32\wscript.exe"
launcher = files.BuildPath(folder, "Start-WindowsSTS.vbs")
shell.Run Chr(34) & host & Chr(34) & " " & Chr(34) & launcher & Chr(34), 0, False
