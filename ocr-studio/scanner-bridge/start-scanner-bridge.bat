@echo off
title OCR Studio scanner bridge
cd /d "%~dp0"
if exist ScannerBridge.exe goto run

set CSC=
if exist "%windir%\Microsoft.NET\Framework\v4.0.30319\csc.exe" set CSC=%windir%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not defined CSC if exist "%windir%\Microsoft.NET\Framework\v3.5\csc.exe" set CSC=%windir%\Microsoft.NET\Framework\v3.5\csc.exe
if not defined CSC if exist "%windir%\Microsoft.NET\Framework\v2.0.50727\csc.exe" set CSC=%windir%\Microsoft.NET\Framework\v2.0.50727\csc.exe
if not defined CSC goto nocompiler

echo Preparing the scanner bridge, first time only...
"%CSC%" /nologo /target:exe /out:ScannerBridge.exe ScannerBridge.cs
if errorlevel 1 goto failed
if not exist ScannerBridge.exe goto failed

:run
ScannerBridge.exe %*
pause
exit /b 0

:nocompiler
echo Could not find the .NET Framework compiler on this computer.
pause
exit /b 1

:failed
echo Preparation failed. Please send the messages above.
pause
exit /b 1
