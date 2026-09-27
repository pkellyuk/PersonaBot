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

set REPO=C:\Users\developer\dev\Automaton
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

REM Uncommitted work would make the rebase stop half way and leave the tree in a state
REM this script cannot reason about, so it says so and stops instead.
git diff --quiet && git diff --cached --quiet
if errorlevel 1 (
    echo.
    echo       You have uncommitted changes. Commit or stash them first:
    git status --short
    goto :failed
)

git pull --rebase
if errorlevel 1 goto :failed

git push
if errorlevel 1 goto :failed

echo.
echo [4/5] Building...
dotnet build Automaton.slnx -v q --nologo
if errorlevel 1 goto :failed

echo.
echo [5/5] Starting Automaton...
if not exist "%APP%" (echo       %APP% is missing & goto :failed)
start "" "%APP%"

echo.
echo Done.
timeout /t 3 /nobreak >nul
exit /b 0

:failed
echo.
echo ****  Stopped: the step above failed. Automaton has NOT been restarted.  ****
echo.
pause
exit /b 1
