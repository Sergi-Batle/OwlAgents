' Start the adjacent PowerShell launcher and propagate its exit code.
Dim fso, launcher, exitCode
Set fso = CreateObject("Scripting.FileSystemObject")
launcher = fso.BuildPath(fso.GetParentFolderName(WScript.ScriptFullName), "start-owlagents-api.ps1")
exitCode = CreateObject("WScript.Shell").Run( _
    "powershell.exe -NoProfile -File " & Chr(34) & launcher & Chr(34), 0, True)
WScript.Quit exitCode
