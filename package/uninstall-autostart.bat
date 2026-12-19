@echo off
rem Removes the GpuTempMon autostart task.
rem Right-click this file and choose "Run as administrator".

schtasks /Delete /F /TN GpuTempMon
if %errorlevel%==0 (
    echo GpuTempMon autostart removed.
) else (
    echo Nothing to remove (or re-run as administrator).
)

pause