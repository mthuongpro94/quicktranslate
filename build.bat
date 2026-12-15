@echo off
chcp 65001 >nul
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo Khong tim thay csc.exe - may chua co .NET Framework 4.x
  pause & exit /b 1
)
"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 /out:QuickTranslate.exe ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  /r:System.Web.Extensions.dll /r:System.Security.dll QuickTranslate.cs NLayer.cs
if errorlevel 1 (echo BUILD LOI & pause & exit /b 1)
echo Xong: QuickTranslate.exe
pause
