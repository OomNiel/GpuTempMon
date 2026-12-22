# GpuTempMon - remote commands (LAN)

How to drive the GPU PC from another machine on the LAN: list the Strata launch
presets, and swap the model that Strata is currently serving. Both commands are
plain HTTP GET requests on the GpuTempMon port (default **8597**), served by the
GpuTempMon window process.

Every format and behaviour below was verified against a running instance.

## Transport basics

| Item | Value |
| ---- | ----- |
| Protocol | Plain **HTTP/1.1** (no TLS) |
| Address | `http://<gpu-pc>:8597` - the port moves with `--port N` (http `N`, tcp `N+1`) |
| Method | **GET** only, any case. Any other method returns **404** (not 405) |
| Body | None. Request headers are ignored; only the request line is parsed |
| Auth | None - anyone who can reach the port can run these commands |
| Response | `Content-Type: application/json; charset=utf-8`, `Cache-Control: no-store`, `Connection: close` |
| Paths | Matched case-insensitively; a query string is stripped before matching |

`<gpu-pc>` is the machine name or IPv4 address of the GPU PC (`ipconfig` on that
machine). Allow the port once, as administrator:

    netsh advfirewall firewall add rule name="GpuTempMon" dir=in action=allow protocol=TCP localport=8597-8598

## Prerequisites

- The GpuTempMon **window** is running on the GPU PC. These routes live in the
  window process, which the session-0 daemon also runs before sign-in
  (logon screen).
- The Strata terminal is installed at
  `%LOCALAPPDATA%\Strata\terminal\current\bin\strata.cmd`. Before sign-in the
  window uses the Strata folder of the user profile that has Strata installed
  and runs the CLI with that user's token (from a process the user already
  runs, e.g. a boot-time Strata autostart); a preset list answered as SYSTEM
  would be empty because the preset files are private to the user.

## 1. GetPresetModels

Lists the saved Strata launch presets.

**Exact request line**

```http
GET /GetPresetModels HTTP/1.1
Host: <gpu-pc>

```

The path must be exactly `/GetPresetModels`; a trailing slash
(`/GetPresetModels/`) returns **404**. A query string is ignored.

**From the other machine**

```bash
curl http://<gpu-pc>:8597/GetPresetModels
```

```powershell
(Invoke-WebRequest 'http://<gpu-pc>:8597/GetPresetModels' -UseBasicParsing).Content
```

```text
http://<gpu-pc>:8597/GetPresetModels        # browser address bar
```

**Response - HTTP 200.** Strata's own JSON is forwarded verbatim, so the shape
follows the Strata CLI (`strata launch --list-presets --output json`):

```json
{"schema_version":1,"ok":true,"presets":[
  {"schema":"strata.launch/1","name":"UD-Q4_K_M 256K","family":"qwen4-35b-a3b",
   "model":"UD-Q4_K_M","context":262144,"vision":"cpu","tune":"quick",
   "tuned_at":"2026-12-19","last_used":"2026-12-21 11:25:37.431915"},
  "... more presets ..."
]}
```

Take the `name` field of an entry and use it as the preset for command 2.

**Failure - HTTP 502** when the Strata CLI cannot be run:

```json
{"ok":false,"error":"Could not list Strata presets: <stderr>"}
```

## 2. Swop

Stops the model that is currently serving and restarts Strata with the named
saved preset. GpuTempMon runs
`strata launch --preset "<name>" --restart --no-tui` and replies only once the
new model is up.

**Exact request line**

```http
GET /Swop/<url-encoded-preset-name> HTTP/1.1
Host: <gpu-pc>

```

Everything after the literal `/Swop/` prefix is the preset name. It is
URL-decoded once, then matched **case-insensitively** against the live preset
list.

**From the other machine** - swapping to `UD-Q4_K_M 256K`:

```bash
curl --max-time 1800 "http://<gpu-pc>:8597/Swop/UD-Q4_K_M%20256K"
```

```powershell
Invoke-WebRequest 'http://<gpu-pc>:8597/Swop/UD-Q4_K_M%20256K' -UseBasicParsing -TimeoutSec 1800
```

```text
http://<gpu-pc>:8597/Swop/UD-Q4_K_M%20256K
```

**Success - HTTP 200:**

```json
{"ok":true,"preset":"UD-Q4_K_M 256K","message":"Strata model swap completed."}
```

Measured on an AMD Radeon RX 9070 XT: **2 min 04 s** for `UD-Q4_K_M 256K`.

### Encoding rules (verified)

| What you send | What the server sees | Result |
| ------------- | -------------------- | ------ |
| `UD-Q4_K_M%20256K` | `UD-Q4_K_M 256K` | matches the preset |
| `UD-Q4_K_M+256K` | `UD-Q4_K_M+256K` | **400 unknown preset** - `+` is *not* a space here |
| `__Test%20Name` | `__Test Name` | decoding confirmed |
| `__Test%22Name` | `__Test"Name` | **400 invalid characters** |
| a literal space in the URL | request-line parsing truncates at the space | never reaches the handler |
| `ud-q4_k_m 256k` (lowercase) | matched case-insensitively | matches the preset |

Always percent-encode spaces as `%20`; never use `+`, and never put a raw space
in the URL. Percent-encoding is decoded once only, so `%2541` arrives as `%A`.
The request line is read as ASCII, so preset names must be ASCII.

### Status codes

| Code | Body |
| ---- | ---- |
| 200 | `{"ok":true,"preset":"<name>","message":"Strata model swap completed."}` |
| 400 | `{"ok":false,"error":"Missing Strata preset name."}` - e.g. `/Swop/` |
| 400 | `{"ok":false,"error":"Strata preset name contains invalid characters."}` - name contains `"` or a control character |
| 400 | `{"ok":false,"error":"Unknown Strata preset: <name>. Known presets: <list>"}` |
| 409 | `{"ok":false,"error":"A Strata model swap is already running."}` |
| 500 | `{"ok":false,"error":"Strata model swap failed: <stderr>"}` |
| 502 | `{"ok":false,"error":"Could not verify Strata preset: <stderr>"}` |
| 504 | `{"ok":false,"error":"Strata command timed out after 1800 s."}` - the process tree is killed |

## Raw wire example

```http
GET /Swop/Compact%20256K HTTP/1.1
Host: 192.168.11.33:8597

```

```http
HTTP/1.1 200 OK
Content-Type: application/json; charset=utf-8
Content-Length: 92
Cache-Control: no-store
Connection: close

{"ok":true,"preset":"Compact 256K","message":"Strata model swap completed."}
```

## Notes and troubleshooting

- **The request blocks until the model is ready.** Use a long client timeout
  (`curl --max-time 1800`, `-TimeoutSec 1800`). A browser may report a timeout
  while the swap still completes on the GPU PC.
- **Only one swap runs at a time.** A second concurrent request gets 409 instead
  of racing the first.
- **An unknown name is rejected before anything is stopped**, and the error text
  lists the known presets, so a typo can never take the model down.
- **These endpoints are unauthenticated.** Anyone who can reach port 8597 can
  change the loaded model; restrict the firewall rule to a trusted subnet or run
  GpuTempMon with `--no-server`.
- **Closing the GpuTempMon window closes the servers.** With the autostart
  daemon the window comes back on the next boot, so remote access is normally
  always on.
- Related documentation: `README.md` (project overview, build, remote access
  table, AI activity) and the URL list in the header comment of
  `src/GpuTempMon/Program.cs`.

