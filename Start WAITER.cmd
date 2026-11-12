@echo off
cd /d "%~dp0"
if exist "%~dp0artifacts\waiter-portable\WAITER.exe" (
    start "" "%~dp0artifacts\waiter-portable\WAITER.exe"
    exit /b
)
dotnet run --project src\WAITER.Desktop\WAITER.Desktop.csproj
