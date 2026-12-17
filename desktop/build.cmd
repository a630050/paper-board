@echo off
chcp 65001 >nul
rem PaperBoard desktop build: uses the .NET Framework compiler built into Windows, no downloads.
rem Output: desktop\dist\PaperBoard (the whole folder can be copied anywhere, including a cloud drive).
setlocal
set "HERE=%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo 找不到 .NET Framework 4 編譯器 csc.exe
  exit /b 1
)
set "OUT=%HERE%dist\PaperBoard"
if not exist "%OUT%\app" mkdir "%OUT%\app"
if not exist "%OUT%\data" mkdir "%OUT%\data"

set "ICON="
rem The icon is drawn by make-icon.ps1; it is also embedded so the tray can use the 16px version.
if exist "%HERE%paperboard.ico" set ICON=/win32icon:"%HERE%paperboard.ico" /resource:"%HERE%paperboard.ico",PaperBoard.ico

"%CSC%" /nologo /codepage:65001 /optimize+ /target:winexe /platform:anycpu %ICON% ^
  /out:"%OUT%\PaperBoard.exe" ^
  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll ^
  "%HERE%PaperBoard.cs"
if errorlevel 1 (
  echo 編譯失敗
  exit /b 1
)

copy /y "%HERE%..\index.html" "%OUT%\app\index.html" >nul
copy /y "%HERE%使用說明.txt" "%OUT%\使用說明.txt" >nul
echo 完成：%OUT%
endlocal
