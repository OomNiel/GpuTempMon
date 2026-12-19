@echo off
rem Registers GpuTempMon to start with Windows as SYSTEM.
rem Right-click this file and choose "Run as administrator".

schtasks /Create /F /TN GpuTempMon /RU SYSTEM /SC ONSTART /RL HIGHEST /TR "\"%~dp0GpuTempMon.exe\" --daemon"

if %errorlevel%==0 (
    echo GpuTempMon installed - it will start at boot. Launching it now...
    schtasks /Run /TN GpuTempMon >nul
) else (
    echo Install failed. Re-run this file as administrator.
)

pause