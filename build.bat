@echo off
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo The Windows C# compiler was not found. Install .NET Framework 4.8.
  pause
  exit /b 1
)
"%CSC%" /nologo /target:winexe /optimize+ /out:FRG8800CAT.exe /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /resource:memories.csv,memories.csv FRG8800CAT.cs
if errorlevel 1 (
  echo.
  echo Build failed. Copy the messages above and send them back to Claude.
  pause
  exit /b 1
)
echo Built FRG8800CAT.exe
start "" FRG8800CAT.exe
