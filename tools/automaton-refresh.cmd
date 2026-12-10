@echo off
setlocal

REM Kill, clean, sync, rebuild, restart.
REM
REM The kill comes first because a running Automaton holds its own DLLs open: a build
REM with the app up fails on the copy step, not the compile, which reads as a broken
REM build when nothing is wrong with the code.
REM
REM Each step stops on failure rather than carrying on. Restarting a build that did not
REM finish would launch the previous binary and look like the changes did not take.
REM
REM The exception is the sync: uncommitted work only stops the pull and push, not the
REM build. Wanting to run what you have just changed is the usual reason for running
REM this, and refusing to build it was the script protecting the git tree at the cost of
REM the thing it exists to do.

if not defined AUTOMATON_REPO set "AUTOMATON_REPO=%USERPROFILE%\dev\Automaton"
set "REPO=%AUTOMATON_REPO%"
set APP=%REPO%\src\Automaton.Desktop\bin\Debug\net10.0-windows\Automaton.Desktop.exe

title Automaton refresh
cd /d "%REPO%" || (echo Could not find %REPO% & goto :failed)

echo.
echo [1/5] Closing Automaton...
taskkill /IM Automaton.Desktop.exe /F >nul 2>&1
if errorlevel 1 (echo       not running.) else (echo       closed.)

REM The file locks go when the process does, but not always before the next command
REM starts; a moment here saves a "being used by another process" build failure.
timeout /t 2 /nobreak >nul

echo.
echo [2/5] Cleaning...
dotnet clean Automaton.slnx -v q --nologo
if errorlevel 1 goto :failed

echo.
echo [3/5] Syncing with origin...
git rev-parse --abbrev-ref HEAD > "%TEMP%\automaton-branch.txt"
set /p BRANCH=<"%TEMP%\automaton-branch.txt"
del "%TEMP%\automaton-branch.txt" >nul 2>&1
echo       on branch %BRANCH%

REM A rebase over uncommitted work stops half way and leaves the tree in a state this
REM script cannot reason about. So the sync is skipped, loudly, and the build carries on
REM with exactly what is in the working tree.
set SKIPSYNC=
git diff --quiet
if errorlevel 1 set SKIPSYNC=1
git diff --cached --quiet
if errorlevel 1 set SKIPSYNC=1

if defined SKIPSYNC (
    echo       uncommitted changes - not pulling or pushing:
    git status --short
    echo       building what is in the working tree.
) else (
    git pull --rebase
    if errorlevel 1 goto :failed

    git push
    if errorlevel 1 goto :failed
)

echo.
echo [4/5] Building...
dotnet build Automaton.slnx -v q --nologo
if errorlevel 1 goto :failed

echo.
echo [5/5] Starting Automaton...
if not exist "%APP%" (echo       %APP% is missing & goto :failed)
start "" "%APP%"

echo.
if defined SKIPSYNC (
    echo Done - built and restarted, but NOT synced. Your changes are still local.
) else (
    echo Done.
)
timeout /t 3 /nobreak >nul
exit /b 0

:failed
echo.
echo ****  Stopped: the step above failed. Automaton has NOT been restarted.  ****
echo.
pause
exit /b 1
