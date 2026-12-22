' OwlAgents.Mcp cloud: lanzador oculto para el Programador de tareas.
Dim shell, fso, scriptDir, exitCode
Set shell = CreateObject("WScript.Shell")
Set fso = CreateObject("Scripting.FileSystemObject")
scriptDir = fso.GetParentFolderName(WScript.ScriptFullName)
exitCode = shell.Run("powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File """ & scriptDir & "\Start-OwlAgentsMcpCloud.ps1""", 0, True)
WScript.Quit exitCode
