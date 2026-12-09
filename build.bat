@echo off
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo ERROR: csc.exe not found. It ships with Windows (.NET Framework 4.x^).
  exit /b 1
)
cd /d "%~dp0"
"%CSC%" /nologo /target:winexe /out:BootDiskBuilder.exe /win32manifest:app.manifest /win32icon:app.ico /resource:scripts\build_iso_shell_uefi.sh,BootDiskBuilder.build_iso_shell_uefi.sh /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Web.Extensions.dll Program.cs
if errorlevel 1 (
  echo ERROR: build failed.
  exit /b 1
)
echo Built BootDiskBuilder.exe - right-click it, or just double-click (it asks for administrator).
