@echo off
setlocal
set "APP_DIR=%LOCALAPPDATA%\LanShare"
set "EXE_SRC=%~dp0dist\LanShare.exe"
if not exist "%EXE_SRC%" (
    call "%~dp0build.bat"
    if errorlevel 1 (
        pause
        exit /b 1
    )
)
if not exist "%APP_DIR%" mkdir "%APP_DIR%"
copy /y "%EXE_SRC%" "%APP_DIR%\LanShare.exe" >nul
if errorlevel 1 (
    echo [ERROR] Failed to copy LanShare.exe to "%APP_DIR%". Close running LanShare.exe and retry.
    pause
    exit /b 1
)
copy /y "%~dp0dist\*.dll" "%APP_DIR%\" >nul
powershell -NoProfile -ExecutionPolicy Bypass -Command "$n = ([char[]]@(0x5C40,0x57DF,0x7F51,0x6781,0x901F,0x5FEB,0x4F20) -join '') + '.lnk'; $ws = New-Object -ComObject WScript.Shell; $s = $ws.CreateShortcut([Environment]::GetFolderPath('Desktop') + '\' + $n); $s.TargetPath = '%APP_DIR%\LanShare.exe'; $s.Save(); $sm = $ws.CreateShortcut([Environment]::GetFolderPath('Programs') + '\' + $n); $sm.TargetPath = '%APP_DIR%\LanShare.exe'; $sm.Save(); $st = $ws.CreateShortcut([Environment]::GetFolderPath('SendTo') + '\' + $n); $st.TargetPath = '%APP_DIR%\LanShare.exe'; $st.Save()"
netsh advfirewall firewall delete rule name="LanShare" >nul 2>&1
netsh advfirewall firewall add rule name="LanShare" dir=in action=allow program="%APP_DIR%\LanShare.exe" enable=yes profile=any >nul 2>&1
echo [OK] Installed to "%APP_DIR%\LanShare.exe" with Desktop and Start Menu shortcuts.
start "" "%APP_DIR%\LanShare.exe"
endlocal
