@echo off
rem Builds OledSaver.exe with the C# compiler that ships with Windows (.NET Framework 4).
rem Close OLED Saver first (tray icon > Exit), otherwise the .exe is locked.
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set ICON=
if exist app.ico set ICON=/win32icon:app.ico
"%CSC%" /nologo /target:winexe /optimize+ /out:OledSaver.exe %ICON% ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  OledSaver.cs
if errorlevel 1 (echo Build failed. & pause & exit /b 1)
echo Built OledSaver.exe
