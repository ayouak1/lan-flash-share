@echo off
setlocal
set "CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo [ERROR] .NET Framework 4.x csc.exe not found at %CSC%
    exit /b 1
)
if not exist "%~dp0dist" mkdir "%~dp0dist"
"%CSC%" /nologo /target:winexe /optimize+ /platform:anycpu /win32icon:"%~dp0assets\app.ico" /out:"%~dp0dist\LanShare.exe" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Runtime.Serialization.dll "%~dp0src\Program.cs" "%~dp0src\Protocol.cs" "%~dp0src\HttpFileServer.cs" "%~dp0src\UdpDiscovery.cs" "%~dp0src\MultiDownloader.cs" "%~dp0src\MainForm.cs"
if errorlevel 1 (
    echo [ERROR] Build failed.
    exit /b 1
)
echo [OK] Built "%~dp0dist\LanShare.exe"
endlocal
