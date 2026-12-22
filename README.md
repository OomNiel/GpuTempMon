# GpuTempMon

GPU temperature monitor for Windows 11. Shows the current GPU temperature in a
resizable, topmost window that starts maximised on the monitor (title bar,
min/max/close, drag edges to resize), colour-coded green / amber / red,
refreshed every 5 seconds. With the session-0 daemon it also appears on the
login screen before sign-in and follows the active desktop afterwards.
While the window runs, the readings are also served to other PCs on the LAN:
a web dashboard, a JSON API and a raw TCP socket (see Remote access). When the
Strata terminal engine runs, its current AI activity and token rate are shown
alongside the temperature, and the saved Strata launch presets can be listed
and swapped from the LAN (see AI activity and Strata model control).
Supports NVIDIA (NVML) and AMD Radeon
(LibreHardwareMonitor/ADLX, with ADL2, nvidia-smi and WMI fallbacks).

## Project layout

    GpuTempMon.slnx                   Build everything:  dotnet build
    src/GpuTempMon/
      GpuTempMon.csproj               SDK-style project, targets .NET Framework 4.8 x64
      Program.cs                      The whole application (single file by design)
      libs/                           LibreHardwareMonitor 0.9.6 (x64) + its runtime
                                      dependencies; copied next to the exe
    .vscode/
      tasks.json                      Ctrl+Shift+B builds; run tasks for every mode
      launch.json                     F5 debugging (.NET Framework "clr" debugger)
    package/                          autostart + firewall .bat helpers
    dist/                             packaged release output (folder + zip)

## Requirements

- **Building:** any recent .NET SDK. The .NET Framework 4.8 targeting pack is
  required for `net48` builds (installed with Visual Studio or the Windows SDK).
- **Running:** nothing extra. .NET Framework 4.8 ships with Windows 11, so the
  produced `GpuTempMon.exe` runs as-is.

## Build

    dotnet build
    # Output: src\GpuTempMon\bin\Debug\net48\GpuTempMon.exe

In VS Code press **Ctrl+Shift+B** (default *build* task), or use
**Terminal → Run Task…** for the Release build.

## Run / debug

Terminal:

    dotnet run --project src/GpuTempMon              # temperature window (default)
    dotnet run --project src/GpuTempMon -- --once    # print readings once
    dotnet run --project src/GpuTempMon -- --diag    # reader diagnostics
    dotnet run --project src/GpuTempMon -- --daemon  # session-0 daemon (autostart)
    dotnet run --project src/GpuTempMon -- --port 9000   # window + LAN servers on 9000/9001
    dotnet run --project src/GpuTempMon -- --no-server   # window only, no LAN servers

VS Code: **F5** starts debugging with one of the pre-configured launch
configurations; the tasks in `.vscode/tasks.json` run each mode without a
debugger.

| Mode       | Purpose                                                                   |
| ---------- | ------------------------------------------------------------------------- |
| (none) or `--ui` | Temperature window - starts maximised, resizable, colour-coded. STOP button or ESC closes it. |
| `--daemon` | Session-0 service; injects the UI into the user session at startup, even before logon. |
| `--once`   | Print current readings once (self-test).                                  |
| `--diag`   | Show which readers load and probe ADL2 sensor indices.                    |
| `--port N` | LAN servers: http on N, tcp on N+1 (default 8597). With `--daemon` it is forwarded to the UI. |
| `--no-server` | Start the window without the LAN servers.                              |

## Packaged release (double-click exe)

`dotnet build -c Release` produces the runnable package in
`src\GpuTempMon\bin\Release\net48`: copy that folder anywhere and double-click
`GpuTempMon.exe` to open the temperature window. Keep the DLLs next to the exe
(the AMD reader loads LibreHardwareMonitorLib.dll from the exe directory).
Nothing else to install - .NET Framework 4.8 ships with Windows 11.

A zip plus autostart helpers is assembled in `dist\`:

    dist\GpuTempMon\             GpuTempMon.exe + runtime DLLs + README + *.bat
    dist\GpuTempMon-0.2.2.zip    the same folder, zipped

`install-autostart.bat` (run as administrator) registers the daemon to start
with Windows; `uninstall-autostart.bat` removes it. To rebuild the package:
build Release, then copy `bin\Release\net48\*`, `package\*.bat`, `README.md`
and `Remote commands.md` into `dist\GpuTempMon` and compress it.

## Optional autostart (daemon)

Register the daemon to run as SYSTEM at startup. It re-launches the UI window in
the interactive session (even before logon - it borrows a SYSTEM token from the
logon screen, then relaunches the window with the signed-in user's token and
environment once someone signs in) and logs to
`C:\ProgramData\GpuTempMon\daemon.log`. Closing the window (STOP button or the X)
counts as a user shutdown: the daemon keeps it closed for that session and only
re-opens it on the next power-on boot (or a new sign-in session):

    schtasks /Create /TN GpuTempMon /RU SYSTEM /SC ONSTART /RL HIGHEST /TR "\"C:\Projekte\GpuTempMon\src\GpuTempMon\bin\Release\net48\GpuTempMon.exe\" --daemon"

Use a **Release** build for the scheduled task so Debug rebuilds don't disturb
the running daemon.

## Remote access (LAN)

While the temperature window runs, GpuTempMon also serves its readings to other
PCs on the same network. Nothing needs to be installed on the remote PC - a
browser is enough for the web dashboard.

| What          | Address                         | Notes |
| ------------- | ------------------------------- | ----- |
| Web dashboard | `http://<gpu-pc>:8597/`         | Dark, colour-coded page; auto-refreshes every 5 s. |
| JSON API      | `http://<gpu-pc>:8597/api/temp` | `{"host", "updated", "main", "sensors":[...], "ai":{...}}` for scripts. |
| Strata presets | `http://<gpu-pc>:8597/GetPresetModels` | JSON list of the saved Strata launch presets. |
| Strata model swap | `http://<gpu-pc>:8597/Swop/<preset>` | Stops the currently serving model and restarts Strata with the named preset. URL-encode spaces as `%20`. |
| TCP socket    | `<gpu-pc>:8598`                 | JSON lines: a snapshot on connect and every 5 s. Send any line (e.g. `ping`) to request one immediately; `quit` disconnects. |

`<gpu-pc>` is the machine's name or its IPv4 address (`ipconfig` on the GPU
PC). `--port N` moves both servers (http `N`, tcp `N+1`); `--no-server` turns
them off. The servers live inside the window process, so closing the window
also closes them - with the autostart daemon the window stays up across boots,
so remote access is effectively always on.

**Firewall** - allow the ports once, as administrator (or run
`package\open-firewall.bat` elevated):

    netsh advfirewall firewall add rule name="GpuTempMon" dir=in action=allow protocol=TCP localport=8597-8598

Windows may additionally show an "Allow access" dialog on the first run;
approving it creates the same rule.

Examples from the remote PC:

    curl http://<gpu-pc>:8597/api/temp
    curl http://<gpu-pc>:8597/GetPresetModels
    curl "http://<gpu-pc>:8597/Swop/Compact%20256K"

    # The Strata endpoints need the Strata terminal installed and the
    # GpuTempMon window running. /Swop/<preset> stops the model that is
    # currently serving and restarts Strata with that saved preset.

    # one-shot reading over the TCP socket (PowerShell)
    $c = New-Object Net.Sockets.TcpClient('gpu-pc', 8598)
    $r = New-Object IO.StreamReader($c.GetStream())
    $r.ReadLine()          # prints the current JSON snapshot
    $c.Close()

### AI activity (Strata)

When the Strata terminal engine is running, its current activity - reading the
prompt, thinking, answering, writing a tool call, or idle - and the generation
rate in tok/s are shown in the window footer and on the web dashboard, and are
served as the `ai` object in the JSON API (`activity`, `tokPerSecond`,
`doneTokens`, `model`, `updated`). GpuTempMon reads the same engine log the
terminal interface uses (found via `%LOCALAPPDATA%\Strata\procs\*.json`, then
`%LOCALAPPDATA%\Strata\runtime\<profile>.server.log`); nothing is installed,
and a generation that dies mid-line is reported as idle after 20 s.

### Strata model control

Two further LAN routes let another PC drive the local Strata terminal without
touching the GPU PC. They are served by the window process on the same port as
the dashboard:

| Route | Effect |
| ----- | ------ |
| `GET /GetPresetModels` | Returns the saved Strata launch presets as JSON. The Strata CLI's own `launch --list-presets --output json` object is forwarded unchanged (`schema_version`, `ok`, `presets[]` with `name`, `family`, `model`, `context`, `tuned_at`, `last_used`, …). |
| `GET /Swop/<preset>` | Stops the model that is currently serving and restarts Strata with the named saved preset (`strata launch --preset "<preset>" --restart --no-tui`). Replies `{"ok":true,"preset":"…","message":"Strata model swap completed."}` once the new model is up. |

Preset names are matched case-insensitively against the live preset list and
URL-decoded first, so `http://<gpu-pc>:8597/Swop/UD-Q4_K_M%20256K` selects the
`UD-Q4_K_M 256K` preset. An unknown name is rejected with HTTP 400 and the
known presets are listed in the error text, so a typo can never stop a running
model. A query string is ignored (`/Swop/<preset>?x=1` works).

Status codes for `/Swop/<preset>`:

| Code | Meaning |
| ---- | ------- |
| 200 | Previous model stopped, named preset launched and ready. |
| 400 | Missing or invalid preset name, or the preset does not exist. |
| 409 | Another swap is still running - only one may run at a time. |
| 500 | The Strata CLI failed; its output is in the `error` field. |
| 502 | The preset list could not be read (Strata CLI missing or failing). |
| 504 | The launch did not finish within 30 minutes; the process tree is killed. |

Notes:

- Requirements: the Strata terminal installed
  (`%LOCALAPPDATA%\Strata\terminal\current\bin\strata.cmd`) and the GpuTempMon
  **window** running. The routes live in the window process, which the
  session-0 daemon keeps running even before sign-in.
- They work before sign-in too. The logon-screen window runs as SYSTEM, so it
  uses the Strata folder of the user profile that has Strata installed and runs
  the Strata CLI with that user's own token (borrowed from a process the user
  already runs, e.g. a boot-time Strata autostart). That is needed because the
  saved presets and runtime files are private to the user; without such a
  process the CLI runs as SYSTEM and sees an empty preset list.
- A swap takes as long as the model needs to load - minutes for large models -
  and the request only returns when the new model is ready, so give the HTTP
  client a long timeout (e.g. `curl --max-time 1800`).
- Only one swap runs at a time; concurrent requests get 409 instead of racing.
- The routes are unauthenticated and reachable from the LAN: anyone who can
  reach port 8597 can change the loaded model. Restrict the firewall rule to the
  trusted subnet, or start with `--no-server`, when that is not wanted.

Exact request lines, curl/PowerShell examples, URL-encoding rules and every
error response are documented in **`Remote commands.md`** in the project root.

## Temperature readers (fallback order)

1. **NVIDIA NVML** (`nvml.dll`) — free to attempt, fails instantly if absent.
2. **LibreHardwareMonitor** (primary for Radeon) — loaded by reflection from the
   copy next to the exe (v0.9.6, x64 build; `libs\` is the source folder the
   build copies). The app runs fine without these DLLs; AMD then falls back
   to ADL2.
3. **AMD ADL2** (`atiadlxx.dll`, ships with the Adrenalin driver).
4. **nvidia-smi.exe** CLI.
5. **WMI** `Win32_TemperatureProbe` (last resort).

> Note: the DLLs originally in this folder were ARM64 builds of LibreHardware
> Monitor 0.9.6 and could not load on x64 machines. They have been replaced
> with the official x64 builds from the v0.9.6 release, together with all of
> its runtime dependencies (HidSharp, System.Memory, DiskInfoToolkit, ...).

## Legacy single-file build

The app is deliberately one C# file and can still be compiled without any SDK
using the .NET Framework 4.8 `csc.exe`:

    C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /platform:x64 /optimize+ /target:winexe /out:GpuTempMon.exe Program.cs /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll