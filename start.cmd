@echo off
cd /d "%~dp0"
dotnet run --project WifiTrackpad.csproj
if errorlevel 1 pause
