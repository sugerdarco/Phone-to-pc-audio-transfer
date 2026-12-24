@echo off
rem Builds the test tools and runs the automated link test and the audio quality simulation.
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist out mkdir out
"%CSC%" /nologo /optimize+ /codepage:65001 /r:System.dll /r:System.Core.dll /out:out\linktest.exe linktest.cs ..\windows\Receiver.cs ..\windows\Link.cs ..\windows\Limiter.cs || exit /b 1
"%CSC%" /nologo /optimize+ /codepage:65001 /r:System.dll /r:System.Core.dll /out:out\sim.exe sim.cs ..\windows\Receiver.cs ..\windows\Link.cs || exit /b 1
if "%1"=="build" exit /b 0
rem The two parts don't share anything, so they run side by side.
start "" /b cmd /c "out\sim.exe 45 5 100 300 > out\sim.txt"
out\linktest.exe selftest || exit /b 1
type out\sim.txt
