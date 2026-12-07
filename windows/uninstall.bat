@echo off
setlocal
taskkill /im LanShare.exe /f >nul 2>&1
set "APP_DIR=%LOCALAPPDATA%\LanShare"
if exist "%APP_DIR%" rmdir /s /q "%APP_DIR%"
powershell -NoProfile -ExecutionPolicy Bypass -Command "$n = ([char[]]@(0x5C40,0x57DF,0x7F51,0x6781,0x901F,0x5FEB,0x4F20) -join '') + '.lnk'; $d = [Environment]::GetFolderPath('Desktop') + '\' + $n; $p = [Environment]::GetFolderPath('Programs') + '\' + $n; if(Test-Path $d){Remove-Item $d -Force}; if(Test-Path $p){Remove-Item $p -Force}"
netsh advfirewall firewall delete rule name="LanShare" >nul 2>&1
echo [OK] Uninstalled LanShare.
endlocal
