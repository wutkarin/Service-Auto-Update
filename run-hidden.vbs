Option Explicit

Dim fso, shell, projectDir, exePath, exitCode
Set fso = CreateObject("Scripting.FileSystemObject")
Set shell = CreateObject("WScript.Shell")

projectDir = fso.GetParentFolderName(WScript.ScriptFullName)
shell.CurrentDirectory = projectDir

exePath = fso.BuildPath(projectDir, "bin\Debug\net10.0\ServiceNowAutoUpdater.exe")

If Not fso.FileExists(exePath) Then
    exitCode = shell.Run("dotnet build --nologo", 0, True)
    If exitCode <> 0 Then
        WScript.Quit exitCode
    End If
End If

exitCode = shell.Run("""" & exePath & """ --headless", 0, True)
WScript.Quit exitCode
