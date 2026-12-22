@echo off
title WoW Forever Post-Raid Consume Auditor
echo ==================================================
echo   WoW Forever Post-Raid Consumable Spend Auditor
echo ==================================================
echo.
set /p ZONE="Zone filter [All / Hyjal / Barrow / Onyxia] (default: All): "
if "%ZONE%"=="" set ZONE=All

set /p ANON="Hide player names / Anonymize? [Y/N] (default: N): "
set ANON_FLAG=
if /I "%ANON%"=="Y" set ANON_FLAG=-Anonymize

set /p AMMO="Hunter ammo pricing [Thorium / Swiftfeather] (default: Thorium): "
if "%AMMO%"=="" set AMMO=Thorium

echo.
powershell -ExecutionPolicy Bypass -File "%~dp0raid_consume_audit.ps1" -Zone %ZONE% %ANON_FLAG% -AmmoType %AMMO% -HideAmmoName -OutMarkdown -OutCsv
echo.
echo Reports saved in "%~dp0output\"
pause
