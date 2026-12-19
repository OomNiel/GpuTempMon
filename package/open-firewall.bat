@echo off
rem Opens the Windows Firewall for the GpuTempMon LAN servers (ports 8597-8598)
rem so other PCs on the LAN can reach the temperature window.
rem Right-click this file and choose "Run as administrator".

netsh advfirewall firewall add rule name="GpuTempMon" dir=in action=allow protocol=TCP localport=8597-8598
if %errorlevel%==0 (
    echo Firewall rule "GpuTempMon" added.
    echo Other PCs on the LAN can now open  http://this-pc:8597/  and
    echo connect to  this-pc:8598  for JSON temperature lines.
) else (
    echo Adding the rule failed. Re-run this file as administrator.
)

pause