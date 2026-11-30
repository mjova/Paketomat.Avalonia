@echo off
REM Izdanje kioska v4 za Windows i Linux - pokrece build-release.ps1 iz istog foldera (opis i parametri u njemu).
REM Argumenti idu direktno u skriptu, npr.:
REM   build-release.cmd                     (patch: 4.0.3 -> 4.0.4)
REM   build-release.cmd -Increment minor
REM   build-release.cmd -Version 4.0.0-proba -KeyPath test.key -PublicKeyPath test.pub -SkipWindows

setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build-release.ps1" %*
set RESULT=%errorlevel%
if not "%RESULT%"=="0" echo Izdanje nije uspelo (exit %RESULT%).

REM Pokrenut dvoklikom: prozor ostaje otvoren da se vidi rezultat.
echo %cmdcmdline% | find /i "%~0" >nul && pause
exit /b %RESULT%
