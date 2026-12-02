@echo off
REM Izdanje kioska v4, samo Linux (v4 je samo za Linux od 1.12.2026) - pokrece build-release.ps1 iz istog foldera sa
REM -SkipWindows (opis i parametri u njemu). Ostali argumenti idu direktno u skriptu, npr.:
REM   build-release.cmd                     (patch: 4.0.3 -> 4.0.4)
REM   build-release.cmd -Increment minor
REM   build-release.cmd -Version 4.0.0-proba -KeyPath test.key -PublicKeyPath test.pub

setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build-release.ps1" -SkipWindows %*
set RESULT=%errorlevel%
if not "%RESULT%"=="0" echo Izdanje nije uspelo (exit %RESULT%).

REM Pokrenut dvoklikom: prozor ostaje otvoren da se vidi rezultat.
echo %cmdcmdline% | find /i "%~0" >nul && pause
exit /b %RESULT%
