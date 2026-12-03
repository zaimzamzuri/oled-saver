@echo off
rem Builds OledSaver.exe with the C# compiler that ships with Windows (.NET Framework 4).
rem Close OLED Saver first (tray icon > Exit), otherwise the .exe is locked.
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set REFS=/r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll
if not exist app.ico (
  "%CSC%" /nologo /target:winexe /optimize+ /out:OledSaver.exe %REFS% OledSaver.cs || goto failed
  rem (written to TEMP first: Windows Security may block new programs from writing into Documents)
  "%~dp0OledSaver.exe" --make-icon "%TEMP%\OledSaver-app.ico"
  copy /y "%TEMP%\OledSaver-app.ico" "%~dp0app.ico" >nul
)
"%CSC%" /nologo /target:winexe /optimize+ /out:OledSaver.exe /win32icon:app.ico %REFS% OledSaver.cs || goto failed
echo Built OledSaver.exe
exit /b 0
:failed
echo Build failed.
pause
exit /b 1
