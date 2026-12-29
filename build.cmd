@echo off
rem Builds HlpToChm.exe with the C# compiler that ships with Windows.
rem No SDK, no NuGet, no MSBuild - just the .NET Framework 4 csc.

setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo Could not find csc.exe from .NET Framework 4.
  exit /b 1
)

"%CSC%" /nologo /target:winexe /optimize+ /out:HlpToChm.exe ^
  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  src\Hlp.cs src\Chm.cs src\Pics.cs src\Converter.cs src\Gui.cs

if errorlevel 1 exit /b 1
echo Built HlpToChm.exe
