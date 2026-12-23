@echo off
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /optimize+ /codepage:65001 /out:"%~dp0WowForeverRaidAudit.exe" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Core.dll /reference:System.Web.Extensions.dll "%~dp0WowForeverRaidAudit.cs"
if %ERRORLEVEL% EQU 0 (
    echo Build succeeded: %~dp0WowForeverRaidAudit.exe
) else (
    echo Build failed!
)
pause
