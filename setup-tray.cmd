@echo off
setlocal
chcp 65001 >nul
cd /d "%~dp0"
set "WIFITRACKPAD_TRAY_DIR=%LOCALAPPDATA%\WifiTrackpad\App"

dotnet publish WifiTrackpad.csproj -c Release -p:TrackpadTrayApp=true --self-contained false -o "%WIFITRACKPAD_TRAY_DIR%"
if errorlevel 1 goto failed

powershell.exe -NoProfile -Command "$ErrorActionPreference = 'Stop'; $app = $env:WIFITRACKPAD_TRAY_DIR; $shell = New-Object -ComObject WScript.Shell; $desktop = [Environment]::GetFolderPath('DesktopDirectory'); $shortcut = $shell.CreateShortcut((Join-Path $desktop 'Wi-Fi Trackpad.lnk')); $shortcut.TargetPath = Join-Path $app 'WifiTrackpad.exe'; $shortcut.WorkingDirectory = $app; $shortcut.Save()"
if errorlevel 1 goto failed

start "" "%WIFITRACKPAD_TRAY_DIR%\WifiTrackpad.exe"
exit /b 0

:failed
echo 安装失败。请确认已安装 .NET 10 SDK，更新前先退出正在运行的触摸板。
pause
exit /b 1
