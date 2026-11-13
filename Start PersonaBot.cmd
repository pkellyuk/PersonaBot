@echo off
cd /d "%~dp0"
if exist "%~dp0artifacts\personabot-portable\PersonaBot.exe" (
    start "" "%~dp0artifacts\personabot-portable\PersonaBot.exe"
    exit /b
)
dotnet run --project src\PersonaBot.Desktop\PersonaBot.Desktop.csproj
