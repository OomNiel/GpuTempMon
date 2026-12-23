/*
 * GpuTempMon.cs - GPU temperature overlay for Windows 11.
 *
 *   GpuTempMon.exe           Temperature window (default - also what a double-click runs):
 *                            resizable frame, huge colour-coded reading. "--ui" is an alias.
 *                            While the window runs, the readings are also served to the LAN
 *                            (see below) unless --no-server is given.
 *   GpuTempMon.exe --daemon  Runs as SYSTEM in session 0 (Task Scheduler "At startup") and
 *                            injects the --ui process into the interactive session so it is
 *                            visible before the user signs in. Closing the window (STOP
 *                            button or the X) keeps it closed until the next boot.
 *   GpuTempMon.exe --once    Print current readings once (self-test).
 *
 * LAN access (the servers run with the window; both ports move with --port N):
 *   http://<ip>:8597/          web dashboard, auto-refreshing every 5 s
 *   http://<ip>:8597/api/temp  JSON with every sensor reading
 *   http://<ip>:8597/GetPresetModels  list Strata launch presets
 *   http://<ip>:8597/Swop/<preset>    stop current model, restart Strata with preset
 *   tcp  <ip>:8598             JSON lines: snapshot on connect and every 5 s;
 *                              send any line to request one now, "quit" to close.
 *   --port N                   http on N, tcp on N+1 (default N = 8597)
 *   --no-server                window only, no LAN servers
 *
 * Strata: while the Strata terminal engine runs, its AI activity ("thinking",
 * "writing a tool call", ...) and tok/s are shown in the window footer, on the
 * web dashboard and as the "ai" field of the JSON API.
 *
 * Build with the .NET SDK (recommended):
 *   dotnet build
 *
 * Legacy single-file build (no SDK needed, .NET Framework 4.8 ships with
 * Windows 11):
 *   csc /nologo /platform:x64 /optimize+ /target:winexe /out:GpuTempMon.exe Program.cs
 *       /r:System.dll /r:System.Core.dll /r:System.Drawing.dll
 *       /r:System.Windows.Forms.dll /r:System.Management.dll
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using Microsoft.Win32;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { } // PerMonitorV2

        string mode = args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal)) ?? "";

        // LAN server options: --port N (http on N, tcp on N+1) and --no-server.
        int port = 0;
        bool serve = true;
        bool noServer = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                int p;
                if (int.TryParse(args[i + 1], out p) && p >= 1 && p <= 65534) port = p;
            }
            else if (string.Equals(args[i], "--no-server", StringComparison.OrdinalIgnoreCase))
            { serve = false; noServer = true; }
        }
        PortArg = port;         // the daemon forwards both to the UI process it injects
        NoServerArg = noServer;

        switch (mode.ToLowerInvariant())
        {
            case "--daemon": return Daemon.Run();
	    case "--once": return Once();
	    case "--diag": return Diag();
            default:         return Ui.Run(port, serve);   // no arguments (double-click) or --ui: the window itself
        }
    }

    // --port value from the command line (0 = none). Daemon.TryLaunchUi appends
    // it to the UI command line, so a scheduled task can pin the LAN ports.
    internal static int PortArg;
    internal static bool NoServerArg;

    private static int Once()
    {
        try { Native.AttachConsole(-1); } catch { }
        Console.Error.WriteLine(Native.ConsoleAvailable ? "ok" : "no console");
        var r = Gpu.Read();
        Console.WriteLine(r == null || r.Count == 0
            ? "No temperature sensor found."
            : string.Join("  |  ", r.Select(x => x.Name + " = " + x.TempC + " C")));
        return 0;
    }
    private static int Diag()
    {
        try { if (!Native.AttachConsole(-1)) Native.AllocConsole(); } catch { }

        Console.WriteLine("64-bit process : " + Environment.Is64BitProcess);
        Console.WriteLine("atiadlxx.dll   : " + (Native.LoadLibrary("atiadlxx.dll") != IntPtr.Zero));
        Console.WriteLine("nvml.dll       : " + (Native.LoadLibrary("nvml.dll")     != IntPtr.Zero));

        Console.WriteLine();
        Console.WriteLine("[NVML]  " + Fmt(Nvml.Read()));
        Console.WriteLine("[LHM]   " + Fmt(Lhm.Read()));
        Console.WriteLine("        " + (Lhm.LastError ?? ""));
        Console.WriteLine("[ADL2]  " + Fmt(AmdAdl2.Read()));
        Console.WriteLine("[WMI]   " + Fmt(Wmi.Read()));

        Console.WriteLine();
        Console.WriteLine("ADL2 raw probe (trim AmdAdl2.TempIndices to match a real reading):");
        foreach (var r in AmdAdl2.ProbeAll()) Console.WriteLine("   " + r.Name);

        return 0;
    }

    private static string Fmt(List<Gpu.Reading> r)
    {
        return (r == null || r.Count == 0)
            ? "no data"
            : string.Join("  |  ", r.Select(x => x.Name + " = " + x.TempC + " C"));
    }
}

/* ============================ SESSION-0 DAEMON ============================ */

internal static class Daemon
{
    private static readonly string LogDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GpuTempMon");
    private static readonly string LogPath = Path.Combine(LogDir, "daemon.log");

    public static int Run()
    {
        bool first;
        using (new Mutex(true, @"Global\GpuTempMon.Daemon", out first))
        {
            if (!first) return 0;
            Log("daemon start pid=" + Process.GetCurrentProcess().Id);

            uint runningSession = 0;
            uint stoppedSession = 0;      // session whose UI the user closed; stay closed there
            uint loggedSession = uint.MaxValue;
            Process ui = null;
            bool uiAsUser = false;        // UI runs with the signed-in user's token

            while (true)
            {
                try
                {
                    uint session = Native.WTSGetActiveConsoleSessionId();
                    if (session != loggedSession) { loggedSession = session; Log("console session " + session); }
                    if (session == 0) { Thread.Sleep(5000); continue; }        // no one at the console

                    if (ui != null && !ui.HasExited)
                    {
                        if (session == runningSession && (uiAsUser || !UserTokenAvailable(session)))
                        { Thread.Sleep(3000); continue; }

                        // Either the session changed (sign-out / sign-in), or the
                        // window came up on the logon screen with a borrowed token
                        // and the user has now signed in: replace it with a fresh
                        // UI so it runs as the user with the user's environment
                        // (Strata AI status and LAN model control).
                        if (session == runningSession) Log("user signed in to session " + session + " - relaunching the UI as the user");
                        try { ui.Kill(); ui.WaitForExit(10000); } catch { }
                        ui = null;
                        uiAsUser = false;
                    }
                    else if (ui != null && ui.HasExited)
                    {
                        // The UI we launched has exited. Treat that as a user
                        // shutdown and keep it closed for this session; it
                        // reopens on the next boot (the task runs at startup)
                        // or when a new session appears.
                        stoppedSession = runningSession;
                        ui = null;
                        uiAsUser = false;
                        Log("ui exited; staying closed for session " + runningSession);
                    }

                    if (session == stoppedSession) { Thread.Sleep(5000); continue; }

                    ui = TryLaunchUi(session, out uiAsUser);
                    runningSession = session;
                    stoppedSession = 0;
                    if (ui != null) Log("ui pid=" + ui.Id + " session=" + session + " token=" + (uiAsUser ? "user" : "logon-screen"));
                    else Thread.Sleep(5000);
                }
                catch (Exception ex) { Log("error: " + ex.Message); Thread.Sleep(5000); }
            }
        }
    }

    // True once a user is signed in to the session: WTSQueryUserToken only
    // returns a token for a logged-on session.
    private static bool UserTokenAvailable(uint sessionId)
    {
        IntPtr token;
        if (!Native.WTSQueryUserToken(sessionId, out token) || token == IntPtr.Zero) return false;
        Native.CloseHandle(token);
        return true;
    }

    // Failure lines are written once per distinct message: the attempt runs
    // every 5 seconds, so the log must not fill with the same error.
    private static string _lastLaunchProblem;
    private static void LogLaunchProblem(string msg)
    {
        if (msg == _lastLaunchProblem) return;
        _lastLaunchProblem = msg;
        Log(msg);
    }

    private static Process TryLaunchUi(uint sessionId, out bool userToken)
    {
        IntPtr token = IntPtr.Zero;
        userToken = false;

        // Normal path: token of the user logged into that session.
        if (Native.WTSQueryUserToken(sessionId, out token) && token != IntPtr.Zero)
        {
            userToken = true;
        }
        else
        {
            // Logon screen: nobody is signed in yet, so borrow the token of a
            // process that already runs in the session (LogonUI / winlogon).
            token = TokenOfSessionProcess(sessionId);
            if (token == IntPtr.Zero)
            {
                LogLaunchProblem("ui launch: no token for session " + sessionId);
                return null;
            }
        }

        IntPtr primary = IntPtr.Zero;
        bool dup = Native.DuplicateTokenEx(token, Native.TOKEN_ASSIGN_PRIMARY | Native.TOKEN_DUPLICATE | Native.TOKEN_QUERY,
            IntPtr.Zero, Native.SecurityImpersonation, Native.TokenPrimary, out primary);
        int dupErr = Marshal.GetLastWin32Error();
        Native.CloseHandle(token);
        if (!dup || primary == IntPtr.Zero)
        {
            LogLaunchProblem("ui launch: DuplicateTokenEx failed err=" + dupErr);
            return null;
        }

        // The child must see the logged-in user's environment, not the daemon's:
        // with lpEnvironment = NULL it inherits the SYSTEM environment, whose
        // LOCALAPPDATA points into the service profile - the UI then cannot find
        // the Strata engine under %LOCALAPPDATA%\Strata and the AI status stays
        // empty. CreateProcessAsUser rejects the block returned by
        // CreateEnvironmentBlock on this machine (ERROR_INVALID_PARAMETER), so we
        // lay out a minimal block ourselves from the user's registry hive. On any
        // failure we fall back to no environment block, as before.
        IntPtr env = BuildUserEnvironment(primary);

        try
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            var si = new Native.STARTUPINFO();
            si.cb = Marshal.SizeOf(typeof(Native.STARTUPINFO));
            si.lpDesktop = "WinSta0\\Default";   // session-1 window station; UI re-targets the active desktop itself

            // Forward inherited LAN options so the UI serves on the same ports.
            StringBuilder cmdline = new StringBuilder("\"" + exe + "\" --ui");
            if (Program.PortArg > 0) cmdline.Append(" --port " + Program.PortArg);
            if (Program.NoServerArg) cmdline.Append(" --no-server");

            var pi = new Native.PROCESS_INFORMATION();
            uint flags = env != IntPtr.Zero ? 0x00000400u : 0u;   // CREATE_UNICODE_ENVIRONMENT
            bool ok = Native.CreateProcessAsUser(primary, null,
                cmdline,
                IntPtr.Zero, IntPtr.Zero, false, flags, env, Path.GetDirectoryName(exe),
                ref si, out pi);
            int err = Marshal.GetLastWin32Error();
            if (!ok && env != IntPtr.Zero)
            {
                // The environment block was rejected; retry inheriting the daemon's
                // environment so the window still comes up (AI status then empty).
                si.cb = Marshal.SizeOf(typeof(Native.STARTUPINFO));
                ok = Native.CreateProcessAsUser(primary, null,
                    cmdline,
                    IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, Path.GetDirectoryName(exe),
                    ref si, out pi);
                err = Marshal.GetLastWin32Error();
                if (!ok) LogLaunchProblem("ui launch retry-no-env ok=False err=" + err);
            }
            if (!ok)
            {
                LogLaunchProblem("ui launch ok=False err=" + err + " env=" + (env != IntPtr.Zero ? "user" : "inherit"));
                return null;
            }

            _lastLaunchProblem = null;
            Log("ui launch ok=True token=" + (userToken ? "user" : "logon-screen") + " env=" + (env != IntPtr.Zero ? "user" : "inherit"));
            return Process.GetProcessById(pi.dwProcessId);
        }
        finally
        {
            Native.CloseHandle(primary);
            if (env != IntPtr.Zero) Marshal.FreeHGlobal(env);
        }
    }

    // Builds a minimal environment block (multi-SZ, double-null terminated) for
    // the token's user, so the launched UI sees the user's USERPROFILE /
    // LOCALAPPDATA / APPDATA / TEMP and the PATH, plus the machine-wide
    // SystemRoot / windir its socket layer needs - not the daemon's SYSTEM
    // profile ones. On Windows 10/11 the profile variables live in HKU\<SID>\
    // "Volatile Environment", not in the "Environment" key, so they are read
    // from there; TEMP / TMP / Path come from "Environment" (REG_EXPAND_SZ)
    // and the machine values from HKLM. The values are read unexpanded and
    // %USERPROFILE% is substituted here: letting GetValue expand them in the
    // daemon's SYSTEM context would resolve it to the service profile.
    // Returns IntPtr.Zero on any failure.
    private static IntPtr BuildUserEnvironment(IntPtr token)
    {
        try
        {
            var kv = new List<string>();

            string sid = UserSidOf(token);
            string userProfile = null;
            string userPath = null;
            if (sid != null)
            {
                RegistryKey hku = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                RegistryKey envKey = hku.OpenSubKey(sid + @"\Environment");
                RegistryKey volKey = hku.OpenSubKey(sid + @"\Volatile Environment");
                using (envKey)
                using (volKey)
                {
                    userProfile = ReadValue(volKey, "USERPROFILE");

                    Add(kv, volKey, "USERPROFILE");
                    Add(kv, volKey, "USERDOMAIN");
                    Add(kv, volKey, "USERNAME");
                    Add(kv, volKey, "APPDATA");
                    Add(kv, volKey, "LOCALAPPDATA");

                    AddExpanded(kv, envKey, "TEMP", userProfile);
                    AddExpanded(kv, envKey, "TMP", userProfile);
                    userPath = Expand(ReadValue(envKey, "Path"), userProfile);
                }

                // Standard locations when the hive carries none.
                if (userProfile != null)
                {
                    AddIfMissing(kv, "USERPROFILE", userProfile);
                    AddIfMissing(kv, "APPDATA", userProfile + @"\AppData\Roaming");
                    AddIfMissing(kv, "LOCALAPPDATA", userProfile + @"\AppData\Local");
                    AddIfMissing(kv, "TEMP", userProfile + @"\AppData\Local\Temp");
                    AddIfMissing(kv, "TMP", userProfile + @"\AppData\Local\Temp");
                }
            }

            RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using (RegistryKey se = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"))
            {
                // One merged PATH: user entries first, machine entries after.
                // Duplicate names in the block would hide the machine path,
                // because the first occurrence of a name wins.
                string machinePath = Expand(ReadValue(se, "Path"), userProfile);
                string path = string.IsNullOrEmpty(userPath) ? machinePath
                            : string.IsNullOrEmpty(machinePath) ? userPath
                            : userPath + ";" + machinePath;
                if (!string.IsNullOrEmpty(path)) kv.Add("Path=" + path);

                AddExpanded(kv, se, "SystemRoot", null);
            }

            // SystemRoot and windir are not stored in the registry - the kernel
            // injects them into every process environment, so the read above
            // finds nothing on most machines. Without SystemRoot the UI's socket
            // layer fails to initialize and the LAN servers never bind, so take
            // both from the daemon's own environment: they are machine-wide and
            // identical for every user.
            string sysRoot = Environment.GetEnvironmentVariable("SystemRoot");
            if (!string.IsNullOrEmpty(sysRoot)) AddIfMissing(kv, "SystemRoot", sysRoot);
            string windir = Environment.GetEnvironmentVariable("windir");
            if (!string.IsNullOrEmpty(windir)) AddIfMissing(kv, "windir", windir);

            if (kv.Count == 0) return IntPtr.Zero;

            StringBuilder block = new StringBuilder();
            foreach (string s in kv) block.Append(s).Append('\0');
            block.Append('\0');                       // final empty string -> double-null terminator
            byte[] raw = Encoding.Unicode.GetBytes(block.ToString());

            IntPtr mem = Marshal.AllocHGlobal(raw.Length + 2);   // fixed, readable memory for the block
            Marshal.Copy(raw, 0, mem, raw.Length);
            Marshal.WriteInt16(IntPtr.Add(mem, raw.Length), 0);   // explicit trailing null
            return mem;
        }
        catch (Exception ex) { Log("envbuild exception: " + ex.Message); return IntPtr.Zero; }
    }

    // Unexpanded string value, or null. DoNotExpandEnvironmentNames keeps
    // REG_EXPAND_SZ raw - the daemon must not expand %USERPROFILE% against
    // its own SYSTEM environment.
    private static string ReadValue(RegistryKey key, string name)
    {
        if (key == null) return null;
        return key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    private static void Add(List<string> kv, RegistryKey key, string name)
    {
        string v = ReadValue(key, name);
        if (!string.IsNullOrEmpty(v)) kv.Add(name + "=" + v);
    }

    // Adds a value expanded against the user's own variables.
    private static void AddExpanded(List<string> kv, RegistryKey key, string name, string userProfile)
    {
        string v = Expand(ReadValue(key, name), userProfile);
        if (!string.IsNullOrEmpty(v)) kv.Add(name + "=" + v);
    }

    // %USERPROFILE% substitution plus standard expansion. The daemon must not
    // expand against its own SYSTEM environment, so the user's profile path
    // goes in first and ExpandEnvironmentVariables only fills the rest.
    private static string Expand(string v, string userProfile)
    {
        if (v == null) return null;
        if (userProfile != null) v = v.Replace("%USERPROFILE%", userProfile);
        return Environment.ExpandEnvironmentVariables(v);
    }

    private static void AddIfMissing(List<string> kv, string name, string value)
    {
        foreach (string s in kv)
            if (s.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return;
        kv.Add(name + "=" + value);
    }

    // The SID string of the user a token belongs to, or null.
    private static string UserSidOf(IntPtr token)
    {
        uint len;
        Native.GetTokenInformation(token, 1, IntPtr.Zero, 0, out len);   // TokenUser = 1
        if (len == 0) return null;

        IntPtr buf = Marshal.AllocHGlobal((int)len);
        try
        {
            if (!Native.GetTokenInformation(token, 1, buf, len, out len)) return null;
            IntPtr sid = Marshal.ReadIntPtr(buf);          // TOKEN_USER.User.Sid
            if (sid == IntPtr.Zero) return null;
            IntPtr str;
            if (!Native.ConvertSidToStringSid(sid, out str)) return null;
            try { return Marshal.PtrToStringUni(str); }
            finally { Native.LocalFree(str); }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    // Fallback for the logon screen, where no user token exists yet: borrow the token of
    // a process that already runs in that session (LogonUI.exe is the preferred donor,
    // then winlogon.exe). Only SYSTEM tokens qualify - a window on the secure logon
    // desktop needs them.
    private static IntPtr TokenOfSessionProcess(uint sessionId)
    {
        IntPtr info; uint count;
        if (!Native.WTSEnumerateProcesses(IntPtr.Zero, 0, 1, out info, out count)) return IntPtr.Zero;
        try
        {
            int size = Marshal.SizeOf(typeof(Native.WTS_PROCESS_INFO));
            IntPtr logonui = IntPtr.Zero, winlogon = IntPtr.Zero, system = IntPtr.Zero;

            for (int i = 0; i < count; i++)
            {
                var wpi = (Native.WTS_PROCESS_INFO)Marshal.PtrToStructure(info + i * size, typeof(Native.WTS_PROCESS_INFO));
                if (wpi.SessionId != (int)sessionId) continue;

                string name = wpi.pProcessName == IntPtr.Zero ? "" : Marshal.PtrToStringUni(wpi.pProcessName);
                IntPtr hProc = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, wpi.ProcessId);
                if (hProc == IntPtr.Zero) continue;

                // TOKEN_DUPLICATE is required for DuplicateTokenEx below; with
                // TOKEN_QUERY alone the duplicate fails with ERROR_ACCESS_DENIED
                // and the logon screen never gets a UI process.
                IntPtr tk;
                bool got = Native.OpenProcessToken(hProc, Native.TOKEN_QUERY | Native.TOKEN_DUPLICATE, out tk);
                Native.CloseHandle(hProc);
                if (!got || tk == IntPtr.Zero) continue;

                IntPtr primary;
                bool dup = Native.DuplicateTokenEx(tk, Native.TOKEN_ASSIGN_PRIMARY | Native.TOKEN_DUPLICATE | Native.TOKEN_QUERY,
                    IntPtr.Zero, Native.SecurityImpersonation, Native.TokenPrimary, out primary);
                Native.CloseHandle(tk);
                if (!dup || primary == IntPtr.Zero) continue;

                if (UserSidOf(primary) != "S-1-5-18")
                {
                    Native.CloseHandle(primary);
                    continue;
                }

                if (name.EndsWith("logonui.exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (logonui == IntPtr.Zero) logonui = primary; else Native.CloseHandle(primary);
                }
                else if (name.EndsWith("winlogon.exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (winlogon == IntPtr.Zero) winlogon = primary; else Native.CloseHandle(primary);
                }
                else if (system == IntPtr.Zero)
                {
                    system = primary;
                }
                else Native.CloseHandle(primary);
            }

            IntPtr best = logonui != IntPtr.Zero ? logonui : (winlogon != IntPtr.Zero ? winlogon : system);
            if (logonui != IntPtr.Zero && logonui != best) Native.CloseHandle(logonui);
            if (winlogon != IntPtr.Zero && winlogon != best) Native.CloseHandle(winlogon);
            if (system != IntPtr.Zero && system != best) Native.CloseHandle(system);
            return best;
        }
        finally { Native.WTSFreeMemory(info); }
    }

    internal static void Log(string msg)
    {
        string line = DateTime.Now.ToString("s") + "  " + msg + Environment.NewLine;
        try
        {
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(LogPath, line);
        }
        catch
        {
            // daemon.log is owned by SYSTEM when the daemon created it, so the
            // interactive UI process may not be able to append to it. Keep the
            // log reachable for the user in that case.
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "GpuTempMon.log"), line); }
            catch { }
        }
    }
}

/* ================================ OVERLAY UI ================================ */

internal static class Ui
{
    public static int Run(int port, bool serve)
    {
        bool first;
        using (new Mutex(true, @"Global\GpuTempMon.Ui", out first))
        {
            if (!first) return 0;          // a window is already running - don't open a second one

            // Surface UI-thread exceptions in the log instead of letting the
            // default ThreadExceptionDialog mask them (the dialog can die
            // itself on a font query, taking the whole process with it).
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            { Daemon.Log("ui exception: " + e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            { Daemon.Log("fatal exception: " + e.ExceptionObject); };

            Application.EnableVisualStyles();

            // Serve the readings to the LAN while the window is open.
            if (serve) Server.Start(port > 0 ? port : Server.DefaultPort);

            // Follow Default <-> Winlogon (login screen): create the window on
            // the active desktop and re-create it whenever that desktop
            // changes, so it is visible before sign-in and back afterwards.
            while (true)
            {
                Native.AttachToInputDesktop();
                Overlay f = new Overlay();
                Application.Run(f);
                if (!f.SwitchDesktop) break;   // ESC / close ends the loop
            }
        }
        return 0;
    }
}

internal sealed class Overlay : Form
{
    private readonly Label _head = new Label();
    private readonly Label _big  = new Label();
    private readonly FootLabel _foot = new FootLabel();
    private readonly Button _stop = new Button();
    private Thread _worker;
    private bool _exiting;
    private Font _bigFont;       // the font DoLayout created for _big (null until first layout)

    // Desktop-follow state: the desktop the window handle lives on, the watch
    // timer that notices a switch (sign-in: Winlogon -> Default, lock screen
    // back), and the flag that asks Ui.Run to re-create the window.
    private string _desktopName;
    private System.Windows.Forms.Timer _desktopWatch;
    internal bool SwitchDesktop;

    // Footer label that draws its line by hand in segments: sensor names keep
    // the small style of the control's own Font/ForeColor (white), while the
    // temperature values render in TempFont - the footer font at double the
    // size, bold, in cyan. A Label holds a single font and colour, so the
    // mixed line cannot be expressed through Text alone; the fallback lines
    // (no sensors, update stamp) stay plain Text drawn by the base class.
    private sealed class FootLabel : Label
    {
        internal sealed class Seg
        {
            public readonly string Text;
            public readonly bool Big;
            public Seg(string text, bool big) { Text = text; Big = big; }
        }

        internal readonly List<Seg> Segs = new List<Seg>();
        internal Font TempFont;    // assigned by the Overlay constructor

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);   // paints the background and plain Text (fallback lines)
            if (Segs.Count == 0 || TempFont == null) return;

            int x = 0;
            foreach (Seg s in Segs)
            {
                Font f = s.Big ? TempFont : Font;
                Color c = s.Big ? Color.Cyan : ForeColor;
                Size sz = TextRenderer.MeasureText(s.Text, f, Size.Empty, TextFormatFlags.NoPadding);
                TextRenderer.DrawText(e.Graphics, s.Text, f, new Point(x, Height - sz.Height), c,
                                      TextFormatFlags.NoPadding);
                x += sz.Width;
            }
        }
    }

    public Overlay()
    {
        // Normal resizable window: title bar, sizing borders, min/max buttons.
        Text              = "GpuTempMon";
        FormBorderStyle   = FormBorderStyle.Sizable;
        StartPosition     = FormStartPosition.CenterScreen;
        ShowInTaskbar     = true;
        TopMost           = true;
        BackColor         = Color.FromArgb(16, 16, 20);
        ClientSize        = new Size(900, 500);
        MinimumSize       = new Size(360, 220);
        // Start maximised so the window fills the monitor - on the login
        // screen as well as on the user's desktop.
        WindowState       = FormWindowState.Maximized;

        _head.AutoSize = true;
        _head.ForeColor = Color.White;
        _head.Font = new Font("Segoe UI", 22F, FontStyle.Regular);

        _big.AutoSize = false;
        _big.TextAlign = ContentAlignment.MiddleCenter;
        _big.ForeColor = Color.White;
        _big.Text = "--";

        _foot.AutoSize = false;
        _foot.ForeColor = Color.White;
        float footPt = 18F;
        _foot.Font     = new Font("Segoe UI", footPt, FontStyle.Regular);
        // The footer temperatures render at double the footer font size, bold,
        // in cyan (see FootLabel); the control is sized to fit that font.
        _foot.TempFont = new Font("Segoe UI", footPt * 2F, FontStyle.Bold);
        _foot.Height   = TextRenderer.MeasureText("0°C", _foot.TempFont, Size.Empty,
                                                  TextFormatFlags.NoPadding).Height + 4;

        // Large STOP button in the bottom-right corner: closes the window,
        // which ends the app. The session-0 daemon then leaves it closed
        // until the next boot (see Daemon.Run).
        _stop.Text      = "STOP";
        _stop.Font      = new Font("Segoe UI", 15F, FontStyle.Bold);
        _stop.ForeColor = Color.White;
        _stop.BackColor = Color.FromArgb(178, 34, 34);
        _stop.FlatStyle = FlatStyle.Flat;
        _stop.Size      = new Size(150, 70);
        _stop.Anchor    = AnchorStyles.Bottom | AnchorStyles.Right;
        _stop.Click += delegate { Close(); };

        Controls.Add(_head);
        Controls.Add(_big);
        Controls.Add(_foot);
        Controls.Add(_stop);
        // Keep the STOP button above the full-width footer label so clicks on
        // its lower half are not swallowed by the label.
        _stop.BringToFront();

        Load += OnLoad;
        SizeChanged += (s, e) => DoLayout();   // re-fit the labels while resizing
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
    }

    private void OnLoad(object sender, EventArgs e)
    {
        DoLayout();
        _desktopWatch = new System.Windows.Forms.Timer { Interval = 1500 };
        _desktopWatch.Tick += CheckDesktop;
        _desktopWatch.Start();
        _worker = new Thread(Poll) { IsBackground = true };
        _worker.Start();
    }

    // The window lives on whichever desktop its handle was created on. Note
    // the desktop now, so CheckDesktop can tell when the active one moves.
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Never let a failure here abort form creation - just leave the name
        // unknown so CheckDesktop adopts the active desktop instead.
        try { _desktopName = Native.DesktopName(Native.GetThreadDesktop(Native.GetCurrentThreadId())); }
        catch { _desktopName = null; }
    }

    // Windows moves the session between the "Default" desktop (the user's
    // desktop) and "Winlogon" (the logon / lock screen), and a window lives
    // on whichever desktop its handle was created on. So when the active
    // desktop changes, close the window: Ui.Run re-creates it on the new
    // desktop, which keeps it visible on the login screen and brings it back
    // after the user signs in. Any other desktop is left alone.
    private void CheckDesktop(object sender, EventArgs e)
    {
        string input = Native.InputDesktopName();
        if (input == null) return;
        if (!input.Equals("Default", StringComparison.OrdinalIgnoreCase)
            && !input.Equals("Winlogon", StringComparison.OrdinalIgnoreCase)) return;
        if (_desktopName == null) { _desktopName = input; return; }  // adopt, do not recreate
        if (input.Equals(_desktopName, StringComparison.OrdinalIgnoreCase)) return;
        SwitchDesktop = true;
        Close();
    }

    private void Poll()
    {
        while (!_exiting)
        {
            Stopwatch sw = Stopwatch.StartNew();
            List<Gpu.Reading> d = Gpu.Read();
            Feed.Publish(d);      // hand the snapshot to the LAN servers
            Ai.Poll();            // refresh the Strata AI status from its engine log
            try { BeginInvoke(new Action<List<Gpu.Reading>>(Render), d); } catch { }

            // Refresh exactly every 5 seconds, regardless of how long the read took.
            int remain = 5000 - (int)sw.ElapsedMilliseconds;
            Thread.Sleep(remain > 0 ? remain : 0);
        }
    }

    private void Render(List<Gpu.Reading> data)
    {
        // Stamp the refresh time into the title bar - visible proof the
        // display is being updated (and how fresh the reading is).
        Text = "GpuTempMon  ·  updated " + DateTime.Now.ToString("HH:mm:ss");

        if (data == null || data.Count == 0)
        {
            _head.Text = "GPU temperature";
            _big.Text  = "n/a";
            _foot.Segs.Clear();
            _foot.Text = "no temperature sensor available";
            DoLayout();
            return;
        }

        // Headline = GPU core temperature (what other monitoring tools report
        // by default). Fall back to the hottest sensor when no core sensor
        // exists, e.g. single-sensor NVIDIA readings. The LAN servers show the
        // same headline (Gpu.PickMain), so all views agree.
        Gpu.Reading main = Gpu.PickMain(data);

        if (main == null)
        {
            _head.Text = "GPU temperature";
            _big.Text  = "n/a";
            _foot.Segs.Clear();
            _foot.Text = data.Count + " GPU(s) reporting no temperature";
            DoLayout();
            return;
        }

        _head.Text = "GPU  ·  " + main.Name;
        _big.Text  = main.TempC.Value + "°C";
        _big.ForeColor = main.TempC.Value >= 85 ? Color.FromArgb(255, 90, 70)
                        : main.TempC.Value >= 70 ? Color.FromArgb(255, 190, 80)
                        : Color.FromArgb(120, 235, 150);

        List<Gpu.Reading> others = data.Where(r => r != main && r.TempC.HasValue).ToList();
        _foot.Segs.Clear();
        for (int i = 0; i < others.Count; i++)
        {
            if (i > 0) _foot.Segs.Add(new FootLabel.Seg("   ", false));
            _foot.Segs.Add(new FootLabel.Seg(Gpu.Short(others[i].Name) + " ", false));
            _foot.Segs.Add(new FootLabel.Seg(others[i].TempC.Value + "°C", true));
        }

        // Strata AI status in the same segment style: grey activity name,
        // large cyan rate, grey unit. While idle only "AI idle" is shown.
        Ai.Status ai = Ai.Current;
        if (ai != null && !string.IsNullOrEmpty(ai.Activity))
        {
            if (others.Count > 0) _foot.Segs.Add(new FootLabel.Seg("   ", false));
            if (ai.Activity.Equals("idle", StringComparison.Ordinal))
            {
                _foot.Segs.Add(new FootLabel.Seg("AI idle", false));
            }
            else
            {
                string act = char.ToUpperInvariant(ai.Activity[0]) + ai.Activity.Substring(1);
                _foot.Segs.Add(new FootLabel.Seg("AI " + act + " ", false));
                if (ai.TokPerSecond.HasValue)
                {
                    _foot.Segs.Add(new FootLabel.Seg(ai.TokPerSecond.Value.ToString("0.0"), true));
                    _foot.Segs.Add(new FootLabel.Seg(" tok/s", false));
                }
            }
        }

        _foot.Text = _foot.Segs.Count > 0 ? "" : "updated " + DateTime.Now.ToString("HH:mm:ss");
        _foot.Invalidate();
        DoLayout();
    }

    // Pick the largest font size that still fits the upper area, then lay out the labels.
    private void DoLayout()
    {
        if (!IsHandleCreated) return;

        int pad = Math.Max(14, ClientSize.Width / 70);
        _head.Location = new Point(pad, pad);

        _big.Location = new Point(0, _head.Bottom);
        // Reserve the footer's height so the enlarged reading never collides
        // with the (taller) footer line.
        _big.Size     = new Size(ClientSize.Width, Math.Max(40, ClientSize.Height - _head.Bottom - _foot.Height - pad * 2));

        _foot.Width    = ClientSize.Width - 2 * pad;
        _foot.Location = new Point(pad, ClientSize.Height - pad - _foot.Height);

        // Keep the STOP button pinned to the bottom-right corner.
        _stop.Location = new Point(ClientSize.Width - _stop.Width - pad,
                                   ClientSize.Height - _stop.Height - pad);

        int maxW = (int)(_big.Width * 0.92);
        int maxH = _big.Height;

        float size = Math.Max(24F, _big.Height * 0.62F);
        while (size > 24F)
        {
            Size s = Measure(_big.Text, size);
            if (s.Width <= maxW && s.Height <= maxH) break;
            size -= 2F;
        }

        // Replace the font only when the chosen size actually changed.
        // Control.Font compares by value: assigning a Font equal to the one the
        // label already has is a no-op, so the label keeps the old instance -
        // and disposing that instance here would dispose the very font the
        // label is still using. Graphics.DrawString then throws ArgumentException
        // and WinForms paints the failed label as a red cross on white instead
        // of the temperature. When the size does change the setter takes the new
        // instance, so the replaced font is unreferenced and safe to dispose.
        // On the very first call _big.Font is still Control.DefaultFont - a
        // shared static font - and disposing it would break every later
        // default-font query (which is what made WinForms' ThreadExceptionDialog
        // die with an ArgumentException); the null check guards that case.
        if (_bigFont == null || _bigFont.SizeInPoints != size)
        {
            Font old = _bigFont;
            _bigFont = new Font("Segoe UI", size, FontStyle.Bold);
            _big.Font = _bigFont;
            if (old != null) old.Dispose();
        }
    }

    private static Size Measure(string text, float pt)
    {
        using (var f = new Font("Segoe UI", pt, FontStyle.Bold))
            return TextRenderer.MeasureText(text, f, Size.Empty, TextFormatFlags.NoPadding);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _exiting = true;
        if (_desktopWatch != null) _desktopWatch.Stop();
        base.OnFormClosed(e);
    }
}

/* ================================ LAN SERVERS ================================ */

// Latest sensor snapshot, published by the window's poll loop every 5 seconds.
// The LAN servers serve whatever is in here, so remote clients always see the
// same readings as the window.
internal static class Feed
{
    // Immutable holder: one volatile reference write publishes data and its
    // timestamp atomically (volatile fields may not be DateTime or long).
    private sealed class Snapshot
    {
        public readonly List<Gpu.Reading> Data;
        public readonly DateTime Updated;
        public Snapshot(List<Gpu.Reading> data, DateTime updated) { Data = data; Updated = updated; }
    }

    private static volatile Snapshot _latest;

    public static bool HasData { get { return _latest != null; } }
    public static List<Gpu.Reading> Latest { get { return _latest != null ? _latest.Data : null; } }
    public static DateTime Updated { get { return _latest != null ? _latest.Updated : new DateTime(); } }

    public static void Publish(List<Gpu.Reading> data)
    {
        _latest = new Snapshot(data, DateTime.Now);
    }
}

/* ---- Where Strata lives.

   The window normally runs as the signed-in user, so %LOCALAPPDATA%\Strata is
   the user's own folder. Before sign-in the session-0 daemon starts the window
   with a borrowed logon-screen (SYSTEM) token, and that profile has no Strata:
   its LOCALAPPDATA is the service profile. Then the folder of the user profile
   that has Strata installed is used instead. Strata's procs, runtime and
   launch-presets folders are private to that user (their presets hold the API
   key), so the AI status is read under a token of that user borrowed from a
   process they already run, and the Strata CLI is started with the same token. ---- */
internal static class StrataHome
{
    private static readonly object Sync = new object();
    private static bool _resolved;
    private static string _localAppData;   // %LOCALAPPDATA% that holds Strata, or null
    private static string _profile;        // its user profile when that is not the current one, else null
    private static string _sid;            // the SID of that profile
    private static IntPtr _profileToken;   // duplicated token of that user, once obtained

    // The Strata data folder (...\AppData\Local\Strata), or null when no Strata exists.
    public static string Root
    {
        get { Resolve(); return _localAppData == null ? null : Path.Combine(_localAppData, "Strata"); }
    }

    public static string LocalAppData { get { Resolve(); return _localAppData; } }

    // The owning user profile (e.g. C:\Users\Niel) when Strata was found in
    // another profile (the pre-logon SYSTEM window), else null.
    public static string Profile { get { Resolve(); return _profile; } }

    // A primary token of the profile owner, for the pre-logon SYSTEM window:
    // Strata's per-user folders (procs, runtime, launch-presets) are private to
    // the user, so a SYSTEM process cannot read them without that user's token.
    // The token is borrowed from a process the user already runs in another
    // session (the boot-time Strata autostart). IntPtr.Zero in the normal case
    // (the window already runs as the user) or while the user has no process yet.
    // Only a successful borrow is cached: the donor process may start long after
    // the window (a boot today had no user process for ten minutes), so a failed
    // lookup is retried on the next call. A one-shot failure would otherwise
    // leave the logon-screen window serving the empty SYSTEM preset list for
    // GetPresetModels, and an empty AI status, until the next sign-in.
    public static IntPtr ProfileToken
    {
        get
        {
            Resolve();
            if (_profile == null) return IntPtr.Zero;
            lock (Sync)
            {
                if (_profileToken != IntPtr.Zero) return _profileToken;
                _profileToken = FindProfileToken(_sid);
                return _profileToken;
            }
        }
    }

    private static void Resolve()
    {
        lock (Sync)
        {
            if (_resolved) return;
            _resolved = true;

            string current = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (HasStrata(current)) { _localAppData = current; return; }

            string best = null, bestSid = null;
            DateTime bestWrite = DateTime.MinValue;
            foreach (KeyValuePair<string, string> entry in UserProfiles())
            {
                string local = Path.Combine(entry.Key, "AppData", "Local");
                if (!HasStrata(local)) continue;
                DateTime write;
                try { write = Directory.GetLastWriteTimeUtc(Path.Combine(local, "Strata")); }
                catch { continue; }
                if (best == null || write > bestWrite) { best = local; bestWrite = write; bestSid = entry.Value; }
            }
            if (best == null) return;

            _localAppData = best;
            _profile = Path.GetDirectoryName(Path.GetDirectoryName(best));   // <profile>\AppData\Local -> <profile>
            _sid = bestSid;
        }
    }

    private static bool HasStrata(string localAppData)
    {
        if (string.IsNullOrEmpty(localAppData)) return false;
        try { return Directory.Exists(Path.Combine(localAppData, "Strata")); }
        catch { return false; }
    }

    // Borrows the token of any live process owned by the user with that SID.
    private static IntPtr FindProfileToken(string sid)
    {
        if (string.IsNullOrEmpty(sid)) return IntPtr.Zero;
        IntPtr info; uint count;
        if (!Native.WTSEnumerateProcesses(IntPtr.Zero, 0, 1, out info, out count)) return IntPtr.Zero;
        try
        {
            int size = Marshal.SizeOf(typeof(Native.WTS_PROCESS_INFO));
            for (int i = 0; i < count; i++)
            {
                var wpi = (Native.WTS_PROCESS_INFO)Marshal.PtrToStructure(
                    (IntPtr)(info.ToInt64() + i * size), typeof(Native.WTS_PROCESS_INFO));
                if (wpi.pUserSid == IntPtr.Zero) continue;

                IntPtr sidStr;
                if (!Native.ConvertSidToStringSid(wpi.pUserSid, out sidStr)) continue;
                string procSid;
                try { procSid = Marshal.PtrToStringUni(sidStr); }
                finally { Native.LocalFree(sidStr); }
                if (procSid != sid) continue;

                IntPtr hProc = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, wpi.ProcessId);
                if (hProc == IntPtr.Zero) continue;
                IntPtr tk;
                bool got = Native.OpenProcessToken(hProc, Native.TOKEN_DUPLICATE | Native.TOKEN_QUERY, out tk);
                Native.CloseHandle(hProc);
                if (!got || tk == IntPtr.Zero) continue;

                IntPtr primary;
                bool dup = Native.DuplicateTokenEx(tk, Native.TOKEN_ASSIGN_PRIMARY | Native.TOKEN_DUPLICATE | Native.TOKEN_QUERY,
                    IntPtr.Zero, Native.SecurityImpersonation, Native.TokenPrimary, out primary);
                Native.CloseHandle(tk);
                if (dup && primary != IntPtr.Zero) return primary;
            }
            return IntPtr.Zero;
        }
        finally { Native.WTSFreeMemory(info); }
    }

    // Every user profile of the machine as (profile path, SID): ProfileList
    // first, the Users folder as a fallback (SID null there).
    private static List<KeyValuePair<string, string>> UserProfiles()
    {
        List<KeyValuePair<string, string>> list = new List<KeyValuePair<string, string>>();
        try
        {
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(
                       @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList"))
            {
                if (key != null)
                {
                    foreach (string sid in key.GetSubKeyNames())
                    {
                        string path = null;
                        try
                        {
                            using (RegistryKey p = key.OpenSubKey(sid))
                            {
                                if (p != null) path = p.GetValue("ProfileImagePath") as string;
                            }
                        }
                        catch { }
                        if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                            list.Add(new KeyValuePair<string, string>(path, sid));
                    }
                }
            }
        }
        catch { }

        if (list.Count == 0)
        {
            try
            {
                string users = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), "Users");
                if (Directory.Exists(users))
                    foreach (string dir in Directory.GetDirectories(users))
                        list.Add(new KeyValuePair<string, string>(dir, null));
            }
            catch { }
        }
        return list;
    }
}

/* ---- Strata AI activity, shown next to the GPU temperature in the window
   footer, on the web dashboard and as the "ai" field of the JSON API.

   The Strata terminal interface gets its live activity ("reading the prompt",
   "thinking", "answering", "writing a tool call", "done") and tok/s from the
   engine's own log. This does the same: find the running engine in
   %LOCALAPPDATA%\Strata\procs\*.json (role "engine" with a live pid -> its
   profile name), then read the last "[strata] ..." line of that profile's
   server log in %LOCALAPPDATA%\Strata\runtime. A progress line that stops
   updating (over 20 s) counts as idle, so a generation that died mid-line is
   never reported as active. ---- */
internal static class Ai
{
    internal sealed class Status
    {
        public readonly string Activity;      // "", "idle", or the log's activity word
        public readonly double? TokPerSecond; // generation rate while busy
        public readonly int DoneTokens;       // tokens of the last finished generation
        public readonly string Model;         // the engine's profile name
        public readonly DateTime Updated;     // last log write

        public Status(string activity, double? tokPerSecond, int doneTokens, string model, DateTime updated)
        { Activity = activity; TokPerSecond = tokPerSecond; DoneTokens = doneTokens; Model = model; Updated = updated; }
    }

    private sealed class Engine
    {
        public readonly int Pid;
        public readonly string Profile;
        public readonly double WrittenAt;     // epoch seconds from the procs file
        public Engine(int pid, string profile, double writtenAt) { Pid = pid; Profile = profile; WrittenAt = writtenAt; }
    }

    private static volatile Status _current;
    public static Status Current { get { return _current; } }

    private static readonly Regex ReRole    = new Regex("\"role\"\\s*:\\s*\"([a-z]+)\"", RegexOptions.Compiled);
    private static readonly Regex RePid     = new Regex("\"pid\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
    private static readonly Regex ReProfile = new Regex("\"profile\"\\s*:\\s*\"([^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex ReWritten = new Regex("\"written_at\"\\s*:\\s*([0-9.eE+-]+)", RegexOptions.Compiled);

    private static readonly Regex ReProgress = new Regex(
        @"^\[strata\]\s+(reading the prompt|thinking|answering|writing a tool call)\s*:.*", RegexOptions.Compiled);
    private static readonly Regex ReRate = new Regex(@"([0-9]+(?:\.[0-9]+)?)\s*tok/s", RegexOptions.Compiled);
    private static readonly Regex ReDone = new Regex(@"^\[strata\]\s+done:\s*(\d+)\s*tokens", RegexOptions.Compiled);

    private static readonly object Sync = new object();

    // Called from the window's poll loop every 5 seconds.
    public static void Poll()
    {
        lock (Sync)
        {
            // Pre-logon the window is SYSTEM and the Strata folders are private to
            // the user: read them under the user's token, when one is available.
            IntPtr token = StrataHome.ProfileToken;
            bool impersonating = token != IntPtr.Zero && Native.ImpersonateLoggedOnUser(token);
            try { _current = Read(); }
            catch { }
            finally { if (impersonating) Native.RevertToSelf(); }
        }
    }

    private static Status Read()
    {
        Engine eng = FindEngine();
        if (eng == null) return new Status("", null, 0, "", DateTime.MinValue);

        string line;
        DateTime written;
        if (!TryLastLine(eng.Profile, out line, out written))
            return new Status("", null, 0, eng.Profile, DateTime.MinValue);

        Match m = ReProgress.Match(line);
        if (m.Success)
        {
            double rate = 0;
            Match r = ReRate.Match(line);
            if (r.Success) rate = double.Parse(r.Groups[1].Value, CultureInfo.InvariantCulture);
            // A progress line that stopped updating means the generation died
            // without writing its "done" line - show idle, not a frozen state.
            if ((DateTime.Now - written).TotalSeconds > 20)
                return new Status("idle", null, 0, eng.Profile, written);
            return new Status(m.Groups[1].Value, rate, 0, eng.Profile, written);
        }

        Match done = ReDone.Match(line);
        if (done.Success)
            return new Status("idle", null, int.Parse(done.Groups[1].Value, CultureInfo.InvariantCulture),
                              eng.Profile, written);

        return new Status("", null, 0, eng.Profile, written);
    }

    // The engine with a live pid; the newest written_at among several.
    private static Engine FindEngine()
    {
        string root = StrataHome.Root;
        if (root == null) return null;
        string dir = Path.Combine(root, "procs");
        if (!Directory.Exists(dir)) return null;

        Engine best = null;
        foreach (string file in Directory.GetFiles(dir, "*.json"))
        {
            string text;
            try { text = File.ReadAllText(file); } catch { continue; }

            Match role = ReRole.Match(text);
            if (role == Match.Empty || role.Groups[1].Value != "engine") continue;
            Match pid = RePid.Match(text);
            if (pid == Match.Empty) continue;

            int p;
            if (!int.TryParse(pid.Groups[1].Value, out p)) continue;
            try { Process.GetProcessById(p); } catch { continue; }   // engine process gone

            string profile = "";
            Match prof = ReProfile.Match(text);
            if (prof != Match.Empty) profile = prof.Groups[1].Value;

            double writtenAt = 0;
            Match wr = ReWritten.Match(text);
            if (wr != Match.Empty)
                double.TryParse(wr.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out writtenAt);

            if (best == null || writtenAt > best.WrittenAt) best = new Engine(p, profile, writtenAt);
        }
        return best;
    }

    // The last "[strata]" line of the profile's server log plus the log's last
    // write time (staleness check). Shared read access, so the engine keeps writing.
    private static bool TryLastLine(string profile, out string line, out DateTime written)
    {
        line = null;
        written = DateTime.MinValue;
        if (profile.Length == 0) return false;

        string root = StrataHome.Root;
        if (root == null) return false;
        string path = Path.Combine(root, "runtime", profile + ".server.log");
        if (!File.Exists(path)) return false;

        try
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                fs.Seek(fs.Length > 65536 ? fs.Length - 65536 : 0, SeekOrigin.Begin);
                using (StreamReader sr = new StreamReader(fs))
                {
                    string result = null;
                    string l;
                    while ((l = sr.ReadLine()) != null)
                        if (l.StartsWith("[strata]", StringComparison.Ordinal)) result = l;
                    if (result == null) return false;
                    line = result;
                    written = File.GetLastWriteTime(path);
                    return true;
                }
            }
        }
        catch { return false; }
    }
}

/* ---- Two tiny servers make the readings available to other PCs on the LAN.
   Both are built on TcpListener: no extra assembly references (the legacy bare-csc
   build keeps working) and no HTTP.sys URL reservations. They run inside the
   window process - closing the window closes the servers.

   HTTP  (default port 8597)   GET /           auto-refreshing web dashboard
                               GET /api/temp   JSON with every sensor reading
   TCP   (default port 8598)   JSON lines: a snapshot on connect and every 5 s;
                               send any line to request one immediately,
                               "quit" to disconnect.

   --port N moves both (http N, tcp N+1); --no-server disables them. ---- */
internal static class Server
{
    public const int DefaultPort = 8597;      // the TCP server listens on DefaultPort + 1

    private static int _httpPort;
    private static int _tcpPort;

    public static void Start(int port)
    {
        _httpPort = port;
        _tcpPort  = port + 1;

        Thread http = new Thread(HttpLoop) { IsBackground = true };
        Thread tcp  = new Thread(TcpLoop)  { IsBackground = true };
        http.Start();
        tcp.Start();
    }

    /* ------------------------------- HTTP ------------------------------- */

    private static void HttpLoop()
    {
        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.Any, _httpPort);
            listener.Start();
            Daemon.Log("http server listening on port " + _httpPort + " (" + LocalIPv4() + ")");
        }
        catch (Exception ex)
        {
            Daemon.Log("http server not started on port " + _httpPort + ": " + ex.Message);
            return;
        }

        while (true)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch { Thread.Sleep(1000); continue; }

            Thread t = new Thread(delegate(object o) { HandleHttp((TcpClient)o); }) { IsBackground = true };
            t.Start(client);
        }
    }

    private static void HandleHttp(TcpClient client)
    {
        try
        {
            client.ReceiveTimeout = 15000;
            client.SendTimeout    = 15000;

            using (NetworkStream ns = client.GetStream())
            using (StreamReader rd = new StreamReader(ns, Encoding.ASCII))
            {
                string line = rd.ReadLine();
                if (line == null) return;

                // Drain the request headers; none of them are needed.
                for (int i = 0; i < 64; i++)
                {
                    string h = rd.ReadLine();
                    if (h == null || h.Length == 0) break;
                }

                string method = "", path = "";
                int sp1 = line.IndexOf(' ');
                if (sp1 > 0)
                {
                    method = line.Substring(0, sp1);
                    int sp2 = line.IndexOf(' ', sp1 + 1);
                    path = sp2 > sp1 ? line.Substring(sp1 + 1, sp2 - sp1 - 1) : line.Substring(sp1 + 1);
                }
                int q = path.IndexOf('?');
                if (q >= 0) path = path.Substring(0, q);

                if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    Send(ns, 404, "Not Found", "text/plain", "404 Not Found");
                }
                else if (path == "/" || path == "/index.html")
                {
                    Send(ns, 200, "OK", "text/html; charset=utf-8", Html());
                }
                else if (path == "/api/temp" || path == "/api")
                {
                    Send(ns, 200, "OK", "application/json; charset=utf-8", Json());
                }
                else if (path.Equals("/GetPresetModels", StringComparison.OrdinalIgnoreCase))
                {
                    int code; string body;
                    GetPresetModels(out code, out body);
                    Send(ns, code, Reason(code), "application/json; charset=utf-8", body);
                }
                else if (path.StartsWith("/Swop/", StringComparison.OrdinalIgnoreCase))
                {
                    string preset = path.Substring("/Swop/".Length);
                    try { preset = Uri.UnescapeDataString(preset); } catch { }
                    int code; string body;
                    Swop(preset, out code, out body);
                    Send(ns, code, Reason(code), "application/json; charset=utf-8", body);
                }
                else
                {
                    Send(ns, 404, "Not Found", "text/plain", "404 Not Found");
                }
            }
        }
        catch { }
        finally { try { client.Close(); } catch { } }
    }

    private static void Send(NetworkStream ns, int code, string status, string contentType, string body)
    {
        byte[] b = Encoding.UTF8.GetBytes(body);
        StringBuilder head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(code).Append(' ').Append(status).Append("\r\n");
        head.Append("Content-Type: ").Append(contentType).Append("\r\n");
        head.Append("Content-Length: ").Append(b.Length).Append("\r\n");
        head.Append("Cache-Control: no-store\r\n");
        head.Append("Connection: close\r\n\r\n");
        byte[] h = Encoding.ASCII.GetBytes(head.ToString());
        ns.Write(h, 0, h.Length);
        ns.Write(b, 0, b.Length);
        ns.Flush();
    }

    /* ------------------------- Strata model control ------------------------- */

    private const int StrataListTimeoutMs = 60000;
    private const int StrataSwapTimeoutMs = 30 * 60 * 1000;
    private static int _swapRunning;

    // GET /GetPresetModels: forward Strata's own JSON preset list. Keeping the
    // CLI's object shape means new preset fields stay visible to LAN clients.
    private static void GetPresetModels(out int code, out string body)
    {
        string stdout, stderr;
        int rc = RunStrata("launch --list-presets --output json", StrataListTimeoutMs, out stdout, out stderr);
        if (rc == 0)
        {
            code = 200;
            body = string.IsNullOrWhiteSpace(stdout)
                ? Err("Strata returned an empty preset list.")
                : stdout;
            return;
        }
        code = 502;
        body = Err("Could not list Strata presets: " + FirstText(stderr, stdout));
    }

    // GET /Swop/<preset>: verify the preset exists, then let Strata stop the
    // currently serving model and start the named one. Only one swap may run
    // at a time; the lock is released even when the CLI fails or times out.
    private static void Swop(string preset, out int code, out string body)
    {
        if (string.IsNullOrWhiteSpace(preset))
        {
            code = 400;
            body = Err("Missing Strata preset name.");
            return;
        }
        if (HasInvalidArgChars(preset))
        {
            code = 400;
            body = Err("Strata preset name contains invalid characters.");
            return;
        }
        if (Interlocked.CompareExchange(ref _swapRunning, 1, 0) != 0)
        {
            code = 409;
            body = Err("A Strata model swap is already running.");
            return;
        }
        try
        {
            string list, listErr;
            int listCode = RunStrata("launch --list-presets --output json", StrataListTimeoutMs, out list, out listErr);
            if (listCode != 0)
            {
                code = 502;
                body = Err("Could not verify Strata preset: " + FirstText(listErr, list));
                return;
            }

            List<string> presets = ParsePresetNames(list);
            string match = null;
            foreach (string name in presets)
                if (string.Equals(name, preset, StringComparison.OrdinalIgnoreCase)) { match = name; break; }
            if (match == null)
            {
                code = 400;
                body = Err("Unknown Strata preset: " + preset + ". Known presets: " + string.Join(", ", presets.ToArray()));
                return;
            }

            string stdout, stderr;
            int rc = RunStrata("launch --preset " + QuoteArg(match) + " --restart --no-tui",
                               StrataSwapTimeoutMs, out stdout, out stderr);
            if (rc == 0)
            {
                code = 200;
                body = "{\"ok\":true,\"preset\":" + Js(match) + ",\"message\":\"Strata model swap completed.\"}";
            }
            else
            {
                code = rc == -3 ? 504 : 500;
                body = Err("Strata model swap failed: " + FirstText(stderr, stdout));
            }
        }
        finally
        {
            Interlocked.Exchange(ref _swapRunning, 0);
        }
    }

    // Runs the Strata CLI without a window and captures both streams. Returns
    // the process exit code, or a negative value when the CLI could not be
    // started (-1), failed to start (-2), or timed out (-3).
    private static int RunStrata(string arguments, int timeoutMs, out string stdout, out string stderr)
    {
        stdout = "";
        stderr = "";
        string cli = FindStrataCli();
        if (cli == null)
        {
            stderr = "Strata CLI not found. Expected %LOCALAPPDATA%\\Strata\\terminal\\current\\bin\\strata.cmd.";
            return -1;
        }

        // Pre-logon the window is SYSTEM and Strata's per-user folders are private
        // to the user, so run the CLI with the user's own token when one is available.
        if (StrataHome.Profile != null)
        {
            int asUser;
            if (RunStrataAsProfileUser(cli, arguments, timeoutMs, out stdout, out stderr, out asUser))
                return asUser;
        }

        try
        {
            var psi = new ProcessStartInfo();
            psi.FileName = cli;
            psi.Arguments = arguments;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.WorkingDirectory = Path.GetDirectoryName(cli);

            // Pre-logon the window runs as SYSTEM, but the CLI must act on the
            // user profile that owns the Strata folder, not the service profile.
            string profile = StrataHome.Profile;
            if (profile != null)
            {
                string local = StrataHome.LocalAppData;
                string temp = Path.Combine(local, "Temp");
                psi.EnvironmentVariables["USERPROFILE"] = profile;
                psi.EnvironmentVariables["LOCALAPPDATA"] = local;
                psi.EnvironmentVariables["APPDATA"] = Path.Combine(profile, "AppData", "Roaming");
                psi.EnvironmentVariables["USERNAME"] = Path.GetFileName(profile);
                psi.EnvironmentVariables["TEMP"] = temp;
                psi.EnvironmentVariables["TMP"] = temp;
                string rootPath = Path.GetPathRoot(profile);
                if (!string.IsNullOrEmpty(rootPath) && profile.Length > rootPath.Length)
                {
                    psi.EnvironmentVariables["HOMEDRIVE"] = rootPath.TrimEnd('\\');
                    psi.EnvironmentVariables["HOMEPATH"] = profile.Substring(rootPath.Length - 1);
                }
            }

            StringBuilder ob = new StringBuilder();
            StringBuilder eb = new StringBuilder();
            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (ob) ob.AppendLine(e.Data);
                };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) lock (eb) eb.AppendLine(e.Data);
                };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                if (!p.WaitForExit(timeoutMs))
                {
                    KillTree(p.Id);
                    try { p.WaitForExit(); } catch { }
                    stdout = ob.ToString();
                    stderr = "Strata command timed out after " + (timeoutMs / 1000) + " s." + Environment.NewLine + eb.ToString();
                    return -3;
                }
                p.WaitForExit();
                stdout = ob.ToString();
                stderr = eb.ToString();
                return p.ExitCode;
            }
        }
        catch (Exception ex)
        {
            stderr = ex.Message;
            return -2;
        }
    }

    // Runs the CLI as the user who owns the Strata folder (pre-logon the window
    // itself is SYSTEM): the saved presets and runtime files are private to that
    // user, and a swap has to stop and start the user's engine. Returns false
    // when no token of that user could be obtained, so the caller falls back to
    // running the CLI as SYSTEM with the profile's environment.
    private static bool RunStrataAsProfileUser(string cli, string arguments, int timeoutMs,
                                               out string stdout, out string stderr, out int code)
    {
        stdout = "";
        stderr = "";
        code = -2;
        IntPtr token = StrataHome.ProfileToken;
        if (token == IntPtr.Zero) return false;

        string temp = Path.Combine(StrataHome.LocalAppData, "Temp");
        if (!Directory.Exists(temp)) temp = Path.GetTempPath();
        string stem = Guid.NewGuid().ToString("N");
        string outFile = Path.Combine(temp, "gputm-strata-" + stem + ".out");
        string errFile = Path.Combine(temp, "gputm-strata-" + stem + ".err");

        try
        {
            string comspec = Environment.GetEnvironmentVariable("ComSpec");
            if (string.IsNullOrEmpty(comspec))
                comspec = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

            // cmd.exe /d /s /c ""<cli>" <arguments> > "<out>" 2> "<err>""
            // (/s strips the outer quotes, so the quoted CLI path stays intact.)
            StringBuilder cmd = new StringBuilder();
            cmd.Append('"').Append(comspec).Append("\" /d /s /c \"");
            cmd.Append('"').Append(cli).Append("\" ").Append(arguments);
            cmd.Append(" > \"").Append(outFile).Append("\" 2> \"").Append(errFile).Append("\"");
            cmd.Append('"');

            IntPtr env = BuildProfileEnvironment(StrataHome.Profile, StrataHome.LocalAppData);
            var si = new Native.STARTUPINFO();
            si.cb = Marshal.SizeOf(typeof(Native.STARTUPINFO));
            var pi = new Native.PROCESS_INFORMATION();
            uint flags = 0x08000000u | 0x00000400u;   // CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT
            bool ok;
            try
            {
                ok = Native.CreateProcessAsUser(token, null, cmd, IntPtr.Zero, IntPtr.Zero, false,
                    flags, env, Path.GetDirectoryName(cli), ref si, out pi);
                if (!ok)
                {
                    stderr = "Strata CLI launch as user failed err=" + Marshal.GetLastWin32Error();
                    return false;
                }
            }
            finally
            {
                if (env != IntPtr.Zero) Marshal.FreeHGlobal(env);
            }

            bool exited;
            uint exitCode = 0;
            try
            {
                exited = Native.WaitForSingleObject(pi.hProcess, (uint)timeoutMs) == 0;
                if (!exited)
                {
                    KillTree(pi.dwProcessId);
                    Native.WaitForSingleObject(pi.hProcess, 10000);
                }
                Native.GetExitCodeProcess(pi.hProcess, out exitCode);
            }
            finally
            {
                Native.CloseHandle(pi.hThread);
                Native.CloseHandle(pi.hProcess);
            }

            stdout = ReadTextFile(outFile);
            stderr = ReadTextFile(errFile);
            if (!exited)
            {
                code = -3;
                stderr = "Strata command timed out after " + (timeoutMs / 1000) + " s." + Environment.NewLine + stderr;
            }
            else
            {
                code = unchecked((int)exitCode);
            }
            return true;
        }
        finally
        {
            try { File.Delete(outFile); } catch { }
            try { File.Delete(errFile); } catch { }
        }
    }

    private static string ReadTextFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                return sr.ReadToEnd();
        }
        catch { return ""; }
    }

    // Environment block for a child that runs under another profile's token:
    // the window's environment with the profile paths substituted.
    private static IntPtr BuildProfileEnvironment(string profile, string localAppData)
    {
        var vars = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry de in Environment.GetEnvironmentVariables())
        {
            string k = de.Key as string, v = de.Value as string;
            if (!string.IsNullOrEmpty(k) && v != null) vars[k] = v;
        }
        string temp = Path.Combine(localAppData, "Temp");
        vars["USERPROFILE"] = profile;
        vars["LOCALAPPDATA"] = localAppData;
        vars["APPDATA"] = Path.Combine(profile, "AppData", "Roaming");
        vars["USERNAME"] = Path.GetFileName(profile);
        vars["TEMP"] = temp;
        vars["TMP"] = temp;
        string rootPath = Path.GetPathRoot(profile);
        if (!string.IsNullOrEmpty(rootPath) && profile.Length > rootPath.Length)
        {
            vars["HOMEDRIVE"] = rootPath.TrimEnd('\\');
            vars["HOMEPATH"] = profile.Substring(rootPath.Length - 1);
        }

        StringBuilder block = new StringBuilder();
        foreach (KeyValuePair<string, string> kv in vars)
            block.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        block.Append('\0');
        byte[] raw = Encoding.Unicode.GetBytes(block.ToString());
        IntPtr mem = Marshal.AllocHGlobal(raw.Length + 2);
        Marshal.Copy(raw, 0, mem, raw.Length);
        Marshal.WriteInt16(IntPtr.Add(mem, raw.Length), 0);
        return mem;
    }

    private static string FindStrataCli()
    {
        string root = StrataHome.Root;
        if (root != null)
        {
            string local = Path.Combine(root, @"terminal\current\bin\strata.cmd");
            if (File.Exists(local)) return local;
        }

        foreach (string prog in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        })
        {
            if (string.IsNullOrEmpty(prog)) continue;
            string p = Path.Combine(prog, @"Strata\terminal\current\bin\strata.cmd");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    // A timed-out Strata launch can leave its Python/server child running, so
    // the whole process tree is ended rather than only the batch wrapper.
    private static void KillTree(int pid)
    {
        try
        {
            var psi = new ProcessStartInfo();
            psi.FileName = "taskkill.exe";
            psi.Arguments = "/PID " + pid + " /T /F";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            Process.Start(psi);
        }
        catch
        {
            try { Process.GetProcessById(pid).Kill(); } catch { }
        }
    }

    // Minimal reader for the CLI's preset JSON: pulls every "name" string out
    // of the preset objects. The CLI owns the full schema; GpuTempMon only
    // needs the names for validation and the unknown-preset error message.
    private static List<string> ParsePresetNames(string json)
    {
        List<string> names = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return names;
        MatchCollection matches = Regex.Matches(json, "\"name\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
        foreach (Match m in matches)
            names.Add(JsonUnescape(m.Groups[1].Value));
        return names;
    }

    private static string JsonUnescape(string s)
    {
        if (s == null || s.IndexOf('\\') < 0) return s;
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c != '\\' || i == s.Length - 1) { sb.Append(c); continue; }
            char n = s[++i];
            switch (n)
            {
                case '"':  sb.Append('"');  break;
                case '\\': sb.Append('\\'); break;
                case '/':  sb.Append('/');  break;
                case 'b':  sb.Append('\b'); break;
                case 'f':  sb.Append('\f'); break;
                case 'n':  sb.Append('\n'); break;
                case 'r':  sb.Append('\r'); break;
                case 't':  sb.Append('\t'); break;
                case 'u':
                    if (i + 4 < s.Length)
                    {
                        int code;
                        if (int.TryParse(s.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                        {
                            sb.Append((char)code);
                            i += 4;
                        }
                        else sb.Append(n);
                    }
                    else sb.Append(n);
                    break;
                default: sb.Append(n); break;
            }
        }
        return sb.ToString();
    }

    private static bool HasInvalidArgChars(string s)
    {
        foreach (char c in s)
            if (c == '"' || c < 32) return true;
        return false;
    }

    private static string QuoteArg(string value)
    {
        return "\"" + value + "\"";
    }

    private static string Err(string message)
    {
        return "{\"ok\":false,\"error\":" + Js(message) + "}";
    }

    private static string FirstText(string first, string second)
    {
        string s = !string.IsNullOrWhiteSpace(first) ? first : second;
        if (string.IsNullOrWhiteSpace(s)) return "no Strata output";
        s = s.Trim();
        return s.Length > 2000 ? s.Substring(0, 2000) + "..." : s;
    }

    private static string Reason(int code)
    {
        switch (code)
        {
            case 200: return "OK";
            case 400: return "Bad Request";
            case 404: return "Not Found";
            case 409: return "Conflict";
            case 500: return "Internal Server Error";
            case 502: return "Bad Gateway";
            case 504: return "Gateway Timeout";
            default:  return "OK";
        }
    }

    /* ------------------------------- TCP ------------------------------- */

    // Per-connection state shared between the reader thread (sets Request/Quit)
    // and the writer loop (clears Request, honours Quit).
    private sealed class TcpSession
    {
        public volatile bool Request;
        public volatile bool Quit;
    }

    private static void TcpLoop()
    {
        TcpListener listener;
        try
        {
            listener = new TcpListener(IPAddress.Any, _tcpPort);
            listener.Start();
            Daemon.Log("tcp server listening on port " + _tcpPort + " (" + LocalIPv4() + ")");
        }
        catch (Exception ex)
        {
            Daemon.Log("tcp server not started on port " + _tcpPort + ": " + ex.Message);
            return;
        }

        while (true)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch { Thread.Sleep(1000); continue; }

            Thread t = new Thread(delegate(object o) { HandleTcp((TcpClient)o); }) { IsBackground = true };
            t.Start(client);
        }
    }

    private static void HandleTcp(TcpClient client)
    {
        TcpSession session = new TcpSession();
        try
        {
            using (NetworkStream ns = client.GetStream())
            using (StreamReader rd = new StreamReader(ns, Encoding.ASCII))
            using (StreamWriter wr = new StreamWriter(ns, new UTF8Encoding(false)))
            {
                Thread reader = new Thread(delegate() { TcpReadLoop(rd, session); }) { IsBackground = true };
                reader.Start();

                // Snapshot on connect, then every 5 s, and immediately whenever
                // the client sends a line (poll semantics).
                DateTime next = DateTime.Now;
                while (!session.Quit)
                {
                    if (session.Request)
                    {
                        session.Request = false;
                        wr.WriteLine(Json());
                        wr.Flush();
                    }
                    if (DateTime.Now >= next)
                    {
                        wr.WriteLine(Json());
                        wr.Flush();
                        next = DateTime.Now.AddSeconds(5);
                    }
                    Thread.Sleep(200);
                }
            }
        }
        catch { }
        finally { try { client.Close(); } catch { } }
    }

    private static void TcpReadLoop(StreamReader rd, TcpSession session)
    {
        try
        {
            while (!session.Quit)
            {
                string line = rd.ReadLine();
                if (line == null) { session.Quit = true; break; }

                string t = line.Trim();
                if (t.Length == 0) continue;
                if (t.Equals("quit", StringComparison.OrdinalIgnoreCase)
                    || t.Equals("bye", StringComparison.OrdinalIgnoreCase)
                    || t.Equals("q", StringComparison.OrdinalIgnoreCase))
                { session.Quit = true; break; }

                session.Request = true;   // any other line: send a reading now
            }
        }
        catch { session.Quit = true; }
    }

    /* ----------------------------- payloads ----------------------------- */

    // JSON snapshot: host, timestamp, the headline sensor, every reading and
    // the Strata AI status.
    private static string Json()
    {
        List<Gpu.Reading> d = Feed.Latest;
        Gpu.Reading main = Gpu.PickMain(d);

        StringBuilder sb = new StringBuilder();
        sb.Append("{\"host\":").Append(Js(Environment.MachineName));
        sb.Append(",\"updated\":").Append(Js(Feed.HasData ? Feed.Updated.ToString("s") : ""));
        sb.Append(",\"main\":");
        if (main == null) sb.Append("null");
        else
        {
            sb.Append("{\"name\":").Append(Js(main.Name));
            sb.Append(",\"tempC\":").Append(main.TempC.Value);
            sb.Append('}');
        }
        sb.Append(",\"sensors\":[");
        if (d != null)
        {
            for (int i = 0; i < d.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"name\":").Append(Js(d[i].Name)).Append(",\"tempC\":");
                if (d[i].TempC.HasValue) sb.Append(d[i].TempC.Value);
                else sb.Append("null");
                sb.Append('}');
            }
        }
        sb.Append("]");
        sb.Append(",\"ai\":").Append(AiJson());
        sb.Append("}");
        return sb.ToString();
    }

    // Strata AI status: activity, generation rate, last finished token count,
    // model profile and freshness. An empty activity means no engine was found.
    private static string AiJson()
    {
        Ai.Status ai = Ai.Current;
        if (ai == null) ai = new Ai.Status("", null, 0, "", DateTime.MinValue);

        StringBuilder sb = new StringBuilder();
        sb.Append("{\"activity\":").Append(Js(ai.Activity));
        sb.Append(",\"tokPerSecond\":");
        if (ai.TokPerSecond.HasValue) sb.Append(ai.TokPerSecond.Value.ToString("0.0", CultureInfo.InvariantCulture));
        else sb.Append("null");
        sb.Append(",\"doneTokens\":").Append(ai.DoneTokens);
        sb.Append(",\"model\":").Append(Js(ai.Model));
        sb.Append(",\"updated\":").Append(Js(ai.Updated.ToString("s")));
        sb.Append('}');
        return sb.ToString();
    }

    // Minimal JSON string escaping: quotes, backslash and control characters.
    private static string Js(string s)
    {
        if (s == null) return "\"\"";
        StringBuilder sb = new StringBuilder("\"");
        foreach (char c in s)
        {
            if (c == '"' || c == '\\') sb.Append('\\').Append(c);
            else if (c < 32) sb.Append('\\').Append('u').Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        sb.Append('"');
        return sb.ToString();
    }

    // The web dashboard: the same headline logic and colours as the window, all
    // sensor readings in the footer, and a 5 s auto-refresh (no JavaScript).
    private static string Html()
    {
        List<Gpu.Reading> d = Feed.Latest;
        Gpu.Reading main = Gpu.PickMain(d);

        string head, big, bigStyle, foot;
        if (!Feed.HasData)
        {
            head = "GPU temperature";
            big = "waiting for first reading";
            bigStyle = "font-size:8vh;color:#aaafbb";
            foot = "GpuTempMon has not read a sensor yet";
        }
        else if (main == null)
        {
            head = "GPU temperature";
            big = "n/a";
            bigStyle = "font-size:8vh;color:#aaafbb";
            foot = d.Count + " GPU(s) reporting no temperature";
        }
        else
        {
            head = "GPU  ·  " + Esc(main.Name);
            big = main.TempC.Value + "°C";
            bigStyle = "font-size:22vh;color:"
                + (main.TempC.Value >= 85 ? "#ff5a46"
                : main.TempC.Value >= 70 ? "#ffbe50" : "#78eb96");

            List<Gpu.Reading> others = new List<Gpu.Reading>();
            foreach (Gpu.Reading r in d)
                if (r != main && r.TempC.HasValue) others.Add(r);

            StringBuilder f = new StringBuilder();
            for (int i = 0; i < others.Count; i++)
            {
                if (i > 0) f.Append("&nbsp;&nbsp;&nbsp;");
                f.Append("<span class=\"s\">").Append(Esc(Gpu.Short(others[i].Name)))
                 .Append(" <b>").Append(others[i].TempC.Value).Append("&deg;C</b></span>");
            }
            foot = f.ToString();
        }

        // Strata AI status line, the same information as the window footer.
        Ai.Status ai = Ai.Current;
        if (ai != null && !string.IsNullOrEmpty(ai.Activity))
        {
            StringBuilder a = new StringBuilder("&nbsp;&nbsp;&nbsp;<span class=\"ai\">AI ");
            if (ai.Activity.Equals("idle", StringComparison.Ordinal))
            {
                a.Append("idle");
            }
            else
            {
                a.Append(Esc(char.ToUpperInvariant(ai.Activity[0]) + ai.Activity.Substring(1)));
                if (ai.TokPerSecond.HasValue)
                    a.Append(" <b>").Append(ai.TokPerSecond.Value.ToString("0.0", CultureInfo.InvariantCulture))
                     .Append(" tok/s</b>");
            }
            a.Append("</span>");
            foot += a.ToString();
        }

        StringBuilder html = new StringBuilder();
        html.Append("<!DOCTYPE html>\n<html>\n<head>\n");
        html.Append("<meta charset=\"utf-8\">\n");
        html.Append("<meta http-equiv=\"refresh\" content=\"5\">\n");
        html.Append("<title>GpuTempMon</title>\n");
        html.Append("<style>\n");
        html.Append("body{margin:0;height:100vh;display:flex;flex-direction:column;");
        html.Append("background:#101014;color:#fff;font-family:'Segoe UI',Arial,sans-serif;}\n");
        html.Append("header{color:#fff;font-size:30px;padding:16px 20px 0 20px;}\n");
        html.Append("main{flex:1;display:flex;align-items:center;justify-content:center;text-align:center;}\n");
        html.Append("footer{color:#fff;font-size:26px;padding:0 20px 14px 20px;}\n");
        html.Append("footer b{color:#0ff;}\n");
        html.Append(".meta{float:right;color:#787d87;font-size:13px;}\n");
        html.Append(".meta a{color:#787d87;}\n");
        html.Append("</style>\n</head>\n<body>\n");
        html.Append("<header>").Append(head).Append("</header>\n");
        html.Append("<main><div style=\"").Append(bigStyle).Append(";font-weight:700;line-height:1;\">")
            .Append(big).Append("</div></main>\n");
        html.Append("<footer>").Append(foot);
        html.Append("<span class=\"meta\">").Append(Esc(Environment.MachineName));
        if (Feed.HasData) html.Append(" · updated ").Append(Feed.Updated.ToString("HH:mm:ss"));
        html.Append(" · <a href=\"/api/temp\">JSON</a></span>\n");
        html.Append("</footer>\n</body>\n</html>");
        return html.ToString();
    }

    // Minimal HTML escaping for sensor names.
    private static string Esc(string s)
    {
        if (s == null) return "";
        StringBuilder sb = new StringBuilder();
        foreach (char c in s)
        {
            switch (c)
            {
                case '<':  sb.Append("&lt;");   break;
                case '>':  sb.Append("&gt;");   break;
                case '&':  sb.Append("&amp;");  break;
                case '"':  sb.Append("&quot;"); break;
                default:   sb.Append(c);        break;
            }
        }
        return sb.ToString();
    }

    // Best IPv4 of this machine for the log line: prefer an UP adapter that
    // has a default gateway (the real LAN adapter) over VirtualBox/host-only
    // adapters, then any non-loopback, non-APIPA address.
    private static string LocalIPv4()
    {
        try
        {
            string fallback = null;
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                IPInterfaceProperties props = ni.GetIPProperties();
                foreach (UnicastIPAddressInformation u in props.UnicastAddresses)
                {
                    IPAddress a = u.Address;
                    if (a.AddressFamily != AddressFamily.InterNetwork || a.Equals(IPAddress.Loopback)) continue;
                    bool apiPA = a.ToString().StartsWith("169.254.", StringComparison.Ordinal);
                    if (!apiPA && props.GatewayAddresses.Count > 0) return a.ToString();
                    if (!apiPA && fallback == null) fallback = a.ToString();
                }
            }
            if (fallback != null) return fallback;
        }
        catch { }
        return "?";
    }
}

/* ============================ TEMPERATURE READERS ============================ */

internal static class Gpu
{
    public sealed class Reading
    {
        public readonly string Name;
        public readonly int? TempC;
        public Reading(string name, int? t) { Name = name; TempC = t; }
    }

    // NVML is free to attempt (fails instantly if nvml.dll is absent), so it stays first
    // to keep NVIDIA machines fast. AMD falls through to LHM, then ADL2.
    public static List<Reading> Read()
    {
        return Nvml.Read() ?? Lhm.Read() ?? AmdAdl2.Read() ?? NvSmi.Read() ?? Wmi.Read();
    }

    // The headline sensor: the GPU "Core" temperature (what other monitoring
    // tools report by default), or - when no core sensor exists, e.g. on
    // single-sensor NVIDIA readings - the hottest sensor. Shared by the window
    // and the LAN servers so all views agree. Null when no reading carries a
    // temperature.
    public static Reading PickMain(List<Reading> data)
    {
        if (data == null) return null;
        Reading hottest = null, core = null;
        foreach (Reading r in data)
        {
            if (!r.TempC.HasValue) continue;
            if (hottest == null || r.TempC.Value > hottest.TempC) hottest = r;
            if (core == null && r.Name.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0) core = r;
        }
        return core ?? hottest;
    }

    // "AMD Radeon RX 9070 XT - GPU Memory" -> "GPU Memory" for compact display.
    public static string Short(string name)
    {
        int i = name.LastIndexOf(" - ", StringComparison.Ordinal);
        return i >= 0 ? name.Substring(i + 3) : name;
    }
}

// NVIDIA via NVML.
internal static class Nvml
{
    const int NVML_TEMPERATURE_GPU = 0;
    private static bool _loaded;

    [DllImport("nvml.dll")] private static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] private static extern int nvmlShutdown();
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetCount_v2(ref int count);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetHandleByIndex_v2(int index, out IntPtr handle);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetName(IntPtr h, StringBuilder name, int length);
    [DllImport("nvml.dll")] private static extern int nvmlDeviceGetTemperature(IntPtr h, int sensor, ref int temp);

    public static List<Gpu.Reading> Read()
    {
        if (!_loaded && !TryLoad()) return null;

        if (nvmlInit_v2() != 0) return null;
        try
        {
            int count = 0;
            if (nvmlDeviceGetCount_v2(ref count) != 0 || count <= 0) return null;

            var list = new List<Gpu.Reading>();
            for (int i = 0; i < count; i++)
            {
                IntPtr h;
                if (nvmlDeviceGetHandleByIndex_v2(i, out h) != 0) continue;

                var sb = new StringBuilder(64);
                string name = nvmlDeviceGetName(h, sb, sb.Capacity) == 0 ? sb.ToString() : "GPU " + i;

                int t = -1000;
                if (nvmlDeviceGetTemperature(h, NVML_TEMPERATURE_GPU, ref t) == 0 && t >= 0)
                    list.Add(new Gpu.Reading(name, t));
            }
            return list.Count > 0 ? list : null;
        }
        finally { nvmlShutdown(); }
    }

    private static bool TryLoad()
    {
        if (Native.LoadLibrary("nvml.dll") != IntPtr.Zero) { _loaded = true; return true; }

        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (string p in new[]
        {
            Path.Combine(pf, @"NVIDIA Corporation\NVSMI\nvml.dll"),
            Path.Combine(pf, @"NVIDIA Corporation\NvContainer\nvml.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvml.dll"),
        })
        {
            if (File.Exists(p) && Native.LoadLibrary(p) != IntPtr.Zero) { _loaded = true; return true; }
        }
        return false;
    }
}

/* ---- PRIMARY for Radeon: LibreHardwareMonitor (ADLX). Loaded by reflection so the
   app still runs without the DLL present. Put LibreHardwareMonitorLib.dll next to the exe. ---- */
/* ---- PRIMARY for Radeon: LibreHardwareMonitor (ADLX). C# 5 compatible - no '?.' ---- */
internal static class Lhm
{
    private static object _computer;
    private static string _error;

    public static string LastError { get { return _error; } }

    private static System.Reflection.PropertyInfo PI(object o, string name)
    {
        if (o == null) return null;
        return o.GetType().GetProperty(name);
    }

    private static object PV(object o, string name)
    {
        System.Reflection.PropertyInfo pi = PI(o, name);
        if (pi == null) return null;
        return pi.GetValue(o, null);
    }

    private static void SetFlag(object computer, string prop, bool value)
    {
        System.Reflection.PropertyInfo pi = PI(computer, prop);
        if (pi != null && pi.CanWrite) pi.SetValue(computer, value, null);
    }

    // LHM renamed these flags in 0.9.6 (IsCpu -> IsCpuEnabled, IsRAM ->
    // IsMemoryEnabled, IsGpu -> IsGpuEnabled, ...) and added IsPsu /
    // IsPowerMonitor. Try every spelling so this reader works against
    // either library generation.
    private static void SetFlagAny(object computer, bool value, params string[] names)
    {
        foreach (string name in names) SetFlag(computer, name, value);
    }

    public static List<Gpu.Reading> Read()
    {
        try
        {
            string dir = Path.GetDirectoryName(typeof(Program).Assembly.Location) ?? ".";
            string dll = Path.Combine(dir, "LibreHardwareMonitorLib.dll");
            if (!File.Exists(dll)) { _error = "missing: " + dll; return null; }

            if (_computer == null)
            {
                System.Reflection.Assembly asm = System.Reflection.Assembly.LoadFrom(dll);
                Type t = asm.GetType("LibreHardwareMonitor.Hardware.Computer");
                if (t == null) { _error = "type Computer not found"; return null; }

                _computer = Activator.CreateInstance(t);
                SetFlagAny(_computer, false, "IsCpuEnabled",         "IsCpu");
                SetFlagAny(_computer, false, "IsMotherboardEnabled", "IsMotherboard");
                SetFlagAny(_computer, false, "IsMemoryEnabled",      "IsRAM");
                SetFlagAny(_computer, false, "IsStorageEnabled",     "IsStorage");
                SetFlagAny(_computer, false, "IsNetworkEnabled",     "IsNetwork");
                SetFlagAny(_computer, false, "IsControllerEnabled",  "IsController");
                SetFlagAny(_computer, false, "IsBatteryEnabled",     "IsBattery");
                SetFlagAny(_computer, false, "IsPsuEnabled",         "IsPsu");
                SetFlagAny(_computer, false, "IsPowerMonitorEnabled","IsPowerMonitor");
                SetFlagAny(_computer, true,  "IsGpuEnabled",         "IsGpu");

                System.Reflection.MethodInfo open = t.GetMethod("Open");
                if (open != null) open.Invoke(_computer, null);
            }

            // LHM caches sensor values; they only refresh when the hardware
            // is updated. Without this, every read returns the values captured
            // when Open() ran, so the display freezes.
            foreach (object hwNow in (System.Collections.IEnumerable)PV(_computer, "Hardware"))
            {
                System.Reflection.MethodInfo up =
                    hwNow.GetType().GetMethod("Update",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                        null, new System.Type[0], null);
                if (up != null) up.Invoke(hwNow, null);
            }

            var list = new List<Gpu.Reading>();
            object hardware = PV(_computer, "Hardware");
            if (hardware == null) { _error = "Hardware collection unavailable"; return null; }

            foreach (object hw in (System.Collections.IEnumerable)hardware)
            {
                object hv = PV(hw, "HardwareType");
                string htypeName = (hv == null) ? "" : hv.ToString();
                if (!htypeName.StartsWith("Gpu", StringComparison.OrdinalIgnoreCase)) continue;

                object nameObj = PV(hw, "Name");
                string hwName = (nameObj as string) ?? htypeName;

                object sensors = PV(hw, "Sensors");
                if (sensors == null) continue;

                foreach (object sensor in (System.Collections.IEnumerable)sensors)
                {
                    object sv = PV(sensor, "SensorType");
                    if (sv == null || sv.ToString() != "Temperature") continue;

                    object valObj = PV(sensor, "Value");
                    if (!(valObj is float)) continue;      // null or non-float -> skip
                    float val = (float)valObj;
                    if (val < -200F || val > 200F) continue;

                    object nameSensor = PV(sensor, "Name");
                    string sName = (nameSensor as string) ?? "Temp";
                    list.Add(new Gpu.Reading(hwName + " - " + sName, (int)Math.Round(val)));
                }
            }

            if (list.Count == 0) _error = "LHM opened but reported no GPU temperature sensor";
            return (list.Count > 0) ? list : null;
        }
        catch (Exception ex)
        {
            _error = ex.GetBaseException().Message;
            return null;
        }
    }
}

/* ---- FALLBACK for Radeon: AMD Display Library v2 (atiadlxx.dll). Ships with
   Adrenalin, lives in System32, so this path needs no extra files at all. ---- */
internal static class AmdAdl2
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CounterInfo
    {
        public int iValue;
        public int iMinValue;
        public int iMaxValue;
        public int iMinMeasured;
        public int iMaxMeasured;
        public int iAvg;
        public int iStopBit;
        public int iLatency;
    }

    [DllImport("atiadlxx.dll", EntryPoint = "ADL2_Initialize")]
    private static extern int AdlInitialize();

    [DllImport("atiadlxx.dll", EntryPoint = "ADL2_Main_SensorInfoInitialize")]
    private static extern int MainSensorInitialize(int adapterIndex);

    [DllImport("atiadlxx.dll", EntryPoint = "ADL2_Main_SensorInfoGet")]
    private static extern int MainSensorGet(int adapterIndex, int sensorType, int sensorIndex, ref CounterInfo info);

    // Candidate main-sensor indices that can hold an ASIC/board temperature. Return
    // conventions vary between ADL2 builds, so we probe rather than trust one constant.
    // Run  GpuTempMon.exe --diag  to see which index yields a real reading, then trim this.
    private static readonly int[] TempIndices = new[] { 3, 4, 5, 6 };

    public static List<Gpu.Reading> Read()
    {
        try
        {
            if (Native.LoadLibrary("atiadlxx.dll") == IntPtr.Zero) return null;
            try { AdlInitialize(); } catch { }

            const int adapter = 0;
            MainSensorInitialize(adapter);

            for (int n = 0; n < TempIndices.Length; n++)
            {
                var ci = new CounterInfo();
                if (MainSensorGet(adapter, TempIndices[n], 0, ref ci) != 0) continue;

                int t = ci.iValue;
                if (t > 0 && t <= 120)
                    return new List<Gpu.Reading> { new Gpu.Reading("GPU (ADL2)", t) };
            }
            return null;
        }
        catch { return null; }
    }

    // Diagnostic helper: returns every plausible reading across the probed indices.
    public static List<Gpu.Reading> ProbeAll()
    {
        var list = new List<Gpu.Reading>();
        try
        {
            if (Native.LoadLibrary("atiadlxx.dll") == IntPtr.Zero) return list;
            try { AdlInitialize(); } catch { }

            for (int a = 0; a < 2; a++)
            {
                MainSensorInitialize(a);
                for (int idx = 0; idx < 16; idx++)
                {
                    var ci = new CounterInfo();
                    if (MainSensorGet(a, idx, 0, ref ci) != 0) continue;
                    list.Add(new Gpu.Reading("adapter " + a + " sensor " + idx + " = " + ci.iValue, ci.iValue));
                }
            }
        }
        catch { }
        return list;
    }
}

// NVIDIA CLI fallback.
internal static class NvSmi
{
    public static List<Gpu.Reading> Read()
    {
        try
        {
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
            if (!File.Exists(exe)) return null;

            var psi = new ProcessStartInfo(exe,
                "--query-gpu=name,temperature.gpu --format=csv,noheader,nounits")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };

            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(3000);

                var list = new List<Gpu.Reading>();
                foreach (string line in output.Split('\n'))
                {
                    string[] parts = line.Trim().Split(',');
                    if (parts.Length < 2) continue;
                    int t;
                    if (int.TryParse(parts[1].Trim(), out t)) list.Add(new Gpu.Reading(parts[0].Trim(), t));
                }
                return list.Count > 0 ? list : null;
            }
        }
        catch { return null; }
    }
}

// Last resort.
internal static class Wmi
{
    public static List<Gpu.Reading> Read()
    {
        try
        {
            var list = new List<Gpu.Reading>();

            using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                       "SELECT Name, CurrentReading FROM Win32_TemperatureProbe"))
            using (ManagementObjectCollection coll = searcher.Get())
            {
                foreach (ManagementObject o in coll)
                {
                    object raw = o["CurrentReading"];
                    if (raw == null) continue;

                    double v = Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture);

                    // Implementations vary: some report Kelvin, some tenths-of-Kelvin.
                    // Pick whichever interpretation lands in a sane Celsius range.
                    double asTenths = (v / 10.0) - 273.15;
                    double asKelvin = v - 273.15;

                    double celsius;
                    if (asTenths >= -100.0 && asTenths <= 200.0)      celsius = asTenths;
                    else if (asKelvin >= -100.0 && asKelvin <= 200.0) celsius = asKelvin;
                    else continue;

                    object nameObj = o["Name"];
                    string name = (nameObj as string) ?? "Probe";

                    list.Add(new Gpu.Reading(name, (int)Math.Round(celsius)));
                }
            }

            return (list.Count > 0) ? list : null;
        }
        catch { return null; }
    }
}
/* ================================== NATIVE ================================== */

internal static class Native
{
    public const int  TOKEN_ASSIGN_PRIMARY          = 0x0001;
    public const int  TOKEN_DUPLICATE               = 0x0002;
    public const int  TOKEN_QUERY                   = 0x0008;
    public const int  PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const int  SecurityImpersonation         = 2;
    public const int  TokenPrimary                  = 1;

    private const uint DESKTOP_READOBJECTS     = 0x0001;
    private const uint DESKTOP_CREATEWINDOW    = 0x0002;
    private const uint DESKTOP_CREATEMENU      = 0x0004;
    private const uint DESKTOP_WRITEOBJECTS    = 0x0080;
    private const uint DESKTOP_SWITCHDESKTOP   = 0x0100;
    private const int  UOI_NAME                = 2;

    public static bool ConsoleAvailable { get; private set; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved;
        public string lpDesktop;
        public IntPtr lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput, hStdOutput, hStdError;
    }

    public struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    // Native layout (WTS_PROCESS_INFOW): SessionId, ProcessId, pProcessName, pUserSid.
    // Field order must match or pProcessName reads garbage and PtrToStringUni
    // faults with an AccessViolationException.
    public struct WTS_PROCESS_INFO
    {
        public int SessionId;
        public int ProcessId;
        public IntPtr pProcessName;
        public IntPtr pUserSid;
    }

    [DllImport("kernel32.dll")]                  public static extern uint  WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr LoadLibrary(string name);
    [DllImport("kernel32.dll")]                  public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")]                  public static extern bool  CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern uint WaitForSingleObject(IntPtr h, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetExitCodeProcess(IntPtr h, out uint exitCode);
    [DllImport("kernel32.dll")]                  public static extern bool  AttachConsole(int pid);
    [DllImport("kernel32.dll")]                  public static extern bool  AllocConsole();
    [DllImport("user32.dll")]                    public static extern IntPtr GetThreadDesktop(int id);
    [DllImport("kernel32.dll")]                  public static extern int   GetCurrentThreadId();
    [DllImport("user32.dll")]                    public static extern bool  SetProcessDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")]                    public static extern bool  SetThreadDesktop(IntPtr desktop);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    public static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool ImpersonateLoggedOnUser(IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool RevertToSelf();

    // CharSet.Unicode picks WTSEnumerateProcessesW: the ANSI variant returns
    // single-byte pProcessName strings that PtrToStringUni would read as UTF-16
    // and run off the end, crashing with an AccessViolationException.
    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool WTSEnumerateProcesses(IntPtr hServer, int reserved, uint version,
                                                   out IntPtr ppProcessInfo, out uint pCount);
    [DllImport("wtsapi32.dll")] public static extern void WTSFreeMemory(IntPtr pMemory);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool DuplicateTokenEx(IntPtr existing, int desiredAccess, IntPtr tokenAttributes,
                                               int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);

    // Reads the user's SID from a token (TokenUser = 1) so the daemon can locate
    // the logged-in user's registry hive (HKU\<SID>) and build an environment
    // block for the child process.
    [DllImport("advapi32.dll")]
    public static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr tokenInfo, uint length, out uint returnLength);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr stringSid);

    [DllImport("kernel32.dll")]
    public static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessAsUser(IntPtr token, string app, StringBuilder commandLine,
        IntPtr processSecurity, IntPtr threadSecurity, bool inheritHandles, uint creationFlags,
        IntPtr environment, string currentDirectory, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

    [DllImport("user32.dll")] public static extern IntPtr OpenInputDesktop(uint access, bool inherit, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr OpenDesktop(string name, uint flags, bool inherit, uint access);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetUserObjectInformation(IntPtr obj, int index, StringBuilder info, uint length, out uint needed);

    // If the process we were injected into is on a different desktop than the active one
    // (e.g. we are on "Default" but the logon screen is running on "Winlogon"), move the UI thread.
    public static void AttachToInputDesktop()
    {
        try
        {
            uint access = DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS | DESKTOP_CREATEWINDOW
                        | DESKTOP_CREATEMENU | DESKTOP_SWITCHDESKTOP;

            IntPtr input = OpenInputDesktop(0, false, access);
            if (input == IntPtr.Zero) return;

            var inName = new StringBuilder(256);
            uint need;
            if (!GetUserObjectInformation(input, UOI_NAME, inName, (uint)inName.Capacity, out need))
            { CloseHandle(input); return; }

            IntPtr cur = GetThreadDesktop(GetCurrentThreadId());
            var curName = new StringBuilder(256);
            GetUserObjectInformation(cur, UOI_NAME, curName, (uint)curName.Capacity, out need);

            if (curName.ToString() != inName.ToString())
            {
                IntPtr target = OpenDesktop(inName.ToString(), 0, false, access);
                if (target != IntPtr.Zero) { SetThreadDesktop(target); CloseHandle(target); }
            }
            CloseHandle(input);
        }
        catch { }
    }

    // Name of a desktop handle ("Default", "Winlogon", ...) or null.
    public static string DesktopName(IntPtr desktop)
    {
        if (desktop == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(256);
            uint need;
            if (!GetUserObjectInformation(desktop, UOI_NAME, sb, (uint)sb.Capacity, out need)) return null;
            return sb.ToString();
        }
        catch { return null; }
    }

    // Name of the session's active (input) desktop.
    public static string InputDesktopName()
    {
        IntPtr input = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (input == IntPtr.Zero) return null;
        try { return DesktopName(input); }
        finally { CloseHandle(input); }
    }
}