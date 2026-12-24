// TaskbarDrawer — a hover-reveal second row for the Windows 11 taskbar.
//
// The native taskbar is left untouched (pinned + running apps). When the cursor rests on
// the taskbar, a borderless, non-activating drawer slides up out of it showing shortcuts
// from a folder plus every AppGroup group. Items move between the two bars by dragging:
//   taskbar -> drawer : press an app on the taskbar and drag it up into the drawer
//                       (it is added to the drawer and unpinned from the taskbar)
//   drawer -> taskbar : drag a drawer icon onto the taskbar (Windows pins it; the drawer
//                       removes it once the pin appears)
//   within the drawer : drag to reorder (saved to order.txt)
//
// Runs on the .NET Framework 4.8 that's part of every Windows 11 install, so it needs no runtime
// install. Language level: C# 5.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: System.Reflection.AssemblyTitle("TaskbarDrawer")]
[assembly: System.Reflection.AssemblyProduct("TaskbarDrawer")]
[assembly: System.Reflection.AssemblyDescription("A second row of apps above the Windows 11 taskbar")]
[assembly: System.Reflection.AssemblyCompany("shawnm07")]
[assembly: System.Reflection.AssemblyCopyright("MIT License, https://github.com/shawnm07/TaskbarDrawer")]
[assembly: System.Reflection.AssemblyVersion("1.0.4.0")]

namespace TaskbarDrawer
{
    static class Program
    {
        const string MutexName = @"Local\TaskbarDrawer.Instance";
        const string ExitEventName = @"Local\TaskbarDrawer.Exit";
        const string SettingsEventName = @"Local\TaskbarDrawer.ShowSettings";
        const string TrayMenuEventName = @"Local\TaskbarDrawer.ShowTrayMenu";
        public const string HeartbeatEventName = @"Local\TaskbarDrawer.Heartbeat";
        public const int ExitRestart = 3; // the drawer asks its watchdog to start it again
        public static string PreviewMenuName;
        public static int PreviewSplitDelayMs = 900;
        public static bool Supervised; // run by a Watchdog, which restarts it if it stops
        public static bool Basic;      // it kept stopping: run without what a Windows update is most likely to have broken

        [STAThread]
        static int Main(string[] args)
        {
            bool wantExit = false, wantSettings = false, wantTrayMenu = false, child = false, noWatchdog = false, welcome = false, uninstall = false, quiet = false, restorePreviews = false, uninstallAppGroup = false;
            int afterPid = 0;
            int previewSeconds = 0;
            bool previewMenu = false, previewSplit = false, previewGroup = false;
            foreach (string raw in args)
            {
                string a = raw.TrimStart('-', '/').ToLowerInvariant();
                if (a == "exit" || a == "quit") wantExit = true;
                else if (a == "child") child = true;
                else if (a == "no-watchdog") noWatchdog = true;
                else if (a == "basic") Basic = true;
                else if (a == "settings") wantSettings = true;
                else if (a == "welcome") welcome = true;
                else if (a == "uninstall") uninstall = true;
                else if (a == "uninstall-appgroup") uninstallAppGroup = true;
                else if (a == "quiet") quiet = true;
                else if (a == "restore-preview-delay") restorePreviews = true;
                else if (a == "tray-menu") wantTrayMenu = true;
                else if (a.StartsWith("after=")) int.TryParse(a.Substring(6), out afterPid);
                else if (a.StartsWith("preview-menu=")) { previewMenu = true; PreviewMenuName = raw.Substring(raw.IndexOf('=') + 1); if (previewSeconds == 0) previewSeconds = 8; }
                else if (a == "preview-menu") { previewMenu = true; if (previewSeconds == 0) previewSeconds = 8; }
                else if (a == "preview-split" || a.StartsWith("preview-split="))
                {
                    previewSplit = true;
                    if (previewSeconds == 0) previewSeconds = 8;
                    int ms;
                    if (a.Contains("=") && int.TryParse(a.Substring(a.IndexOf('=') + 1), out ms)) { PreviewSplitDelayMs = ms; previewSeconds = ms / 1000 + 8; }
                }
                else if (a == "preview-group") { previewGroup = true; if (previewSeconds == 0) previewSeconds = 8; }
                else if (a.StartsWith("preview"))
                {
                    previewSeconds = 8;
                    int eq = a.IndexOf('=');
                    int n;
                    if (eq > 0 && int.TryParse(a.Substring(eq + 1), out n)) previewSeconds = n;
                }
            }

            if (wantExit)
            {
                EventWaitHandle ev;
                if (EventWaitHandle.TryOpenExisting(ExitEventName, out ev)) { ev.Set(); ev.Dispose(); return 0; }
                return 1;
            }

            if (restorePreviews) { Setup.RestorePreviewDelay(); return 0; }
            if (uninstallAppGroup) return AppGroupSetup.Uninstall(quiet);
            if (uninstall) return Setup.Uninstall(quiet);
            if (!child && !noWatchdog && previewSeconds == 0 && Setup.IsNeeded()) return Setup.Install();

            // A normal launch (sign-in, Start, the installer) runs the watchdog, which runs the drawer as its child
            // and starts it again if it crashes, is killed or stops responding. Previews run on their own.
            if (!child && !noWatchdog && previewSeconds == 0)
            {
                if (afterPid != 0) WaitForExit(afterPid);
                string first = wantTrayMenu ? "--tray-menu" : wantSettings ? "--settings" : welcome ? "--welcome" : "";
                return Watchdog.Run(first, () => Signal(wantTrayMenu ? TrayMenuEventName : SettingsEventName));
            }
            Supervised = child;
            return RunDrawer(afterPid, previewSeconds, previewMenu, previewSplit, previewGroup, wantSettings, wantTrayMenu, welcome);
        }

        public static void SignalExit() { Signal(ExitEventName); }

        static void WaitForExit(int pid)
        {
            try { using (var old = Process.GetProcessById(pid)) old.WaitForExit(5000); }
            catch (Exception) { }
        }

        // Kept out of Main so the watchdog never loads WPF: it stays a few MB.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static int RunDrawer(int afterPid, int previewSeconds, bool previewMenu, bool previewSplit, bool previewGroup,
                             bool wantSettings, bool wantTrayMenu, bool welcome)
        {
            // A restart: the old copy has to be gone before this one can take over.
            if (afterPid != 0) WaitForExit(afterPid);

            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    // A copy from before the watchdog is still running: leave it be.
                    if (Supervised) { Log.Write("Already running without the watchdog; it takes over after a restart"); return 0; }
                    // Already running: opening it again means "show me", unless this was only a preview.
                    if (previewSeconds == 0) Signal(wantTrayMenu ? TrayMenuEventName : SettingsEventName);
                    return 0;
                }

                // Anything that would end the process gets written down first, so a drawer that's gone says why.
                AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                    Log.Write("Crashed" + (Supervised ? " (the watchdog restarts it)" : "") + ": " + e.ExceptionObject);
                System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) => { Log.Write(e.Exception); e.SetObserved(); };

                var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
                var app = new Application();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                app.DispatcherUnhandledException += (s, e) => { Log.Write(e.Exception); e.Handled = true; };
                app.SessionEnding += (s, e) => Log.Write("Windows is " + (e.ReasonSessionEnding == ReasonSessionEnding.Shutdown ? "shutting down" : "signing out"));
                app.Exit += (s, e) => Log.Write("Exited" + (e.ApplicationExitCode == ExitRestart ? " to restart" : ""));

                var exitWatcher = new Thread(() =>
                {
                    exitEvent.WaitOne();
                    Log.Write("Asked to exit (--exit)");
                    app.Dispatcher.BeginInvoke(new Action(() => app.Shutdown()));
                });
                exitWatcher.IsBackground = true;
                exitWatcher.Start();

                if (previewSeconds == 0) FirstRun.Apply();
                var settings = Settings.Load();
                // WPF's GPU path loads the whole graphics driver into the process, about 150 MB for a small strip of
                // icons. The drawer is a layered window, so its frames get copied back from the GPU anyway.
                if (settings.SoftwareRendering) RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                var window = new DrawerWindow(settings);
                window.Start(previewSeconds, previewMenu, previewSplit, previewGroup);
                app.Exit += (s, e) => window.AppExiting();
                OnSignal(SettingsEventName, app, window.OpenSettings);
                OnSignal(TrayMenuEventName, app, window.ShowTrayMenu);
                if (wantSettings) window.OpenSettings();
                if (wantTrayMenu) window.ShowTrayMenu();
                if (welcome) window.Welcome();
                if (Supervised) StartHeartbeat(app);
                Log.Write("Started, process " + Process.GetCurrentProcess().Id + (Supervised ? " under the watchdog" : "") + (Basic ? ", in basic mode" : ""));
                int code = app.Run();
                GC.KeepAlive(mutex);
                return code;
            }
        }

        // Tells the watchdog the drawer's UI thread is still working. If these stop, it restarts the drawer.
        static void StartHeartbeat(Application app)
        {
            EventWaitHandle beat;
            if (!EventWaitHandle.TryOpenExisting(HeartbeatEventName, out beat)) return;
            var t = new DispatcherTimer(DispatcherPriority.Normal, app.Dispatcher) { Interval = TimeSpan.FromSeconds(2) };
            t.Tick += (o, e) => { try { beat.Set(); } catch (Exception) { } };
            t.Start();
            beat.Set();
        }

        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

        static void Signal(string name)
        {
            EventWaitHandle ev;
            if (!EventWaitHandle.TryOpenExisting(name, out ev)) return;
            AllowSetForegroundWindow(-1); // so the running copy can bring its window forward
            ev.Set();
            ev.Dispose();
        }

        static void OnSignal(string name, Application app, Action run)
        {
            var ev = new EventWaitHandle(false, EventResetMode.AutoReset, name);
            var t = new Thread(() =>
            {
                while (ev.WaitOne()) app.Dispatcher.BeginInvoke(run);
            });
            t.IsBackground = true;
            t.Start();
        }
    }

    // Keeps the drawer running. It starts the drawer as a child process and starts it again when it crashes,
    // is ended from Task Manager, or stops responding. Quitting from the drawer (exit code 0) ends both.
    // It never touches WPF, so it costs a few MB and no CPU while it waits.
    static class Watchdog
    {
        const string MutexName = @"Local\TaskbarDrawer.Watchdog";
        const int HangMs = 45000;          // no heartbeat for this long: the drawer is stuck
        const int FirstBeatMs = 90000;     // a slow sign-in can take a while before the first one
        const int StableMs = 120000;       // running this long counts as healthy again
        static readonly int[] BackoffSeconds = { 1, 2, 5, 15, 30, 60 };
        const int BasicAfter = 3;          // stopping this many times in a row means something it relies on has changed

        public static int Run(string firstArgs, Action signalRunning)
        {
            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created) { signalRunning(); return 0; } // already watched: opening it again means "show me"
                using (var beat = new EventWaitHandle(false, EventResetMode.AutoReset, Program.HeartbeatEventName))
                {
                    string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                    int failures = 0;
                    Log.Write("Watchdog started, process " + Process.GetCurrentProcess().Id);
                    while (true)
                    {
                        if (!File.Exists(exe)) { Log.Write("Watchdog: " + exe + " is gone, stopping"); return 1; }
                        Process p;
                        try
                        {
                            p = Process.Start(new ProcessStartInfo(exe, ("--child " + (failures >= BasicAfter ? "--basic " : "") + firstArgs).Trim())
                                { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
                        }
                        catch (Exception ex) { Log.Write("Watchdog could not start the drawer: " + ex.Message); p = null; }
                        firstArgs = "";

                        var up = Stopwatch.StartNew();
                        string why = p == null ? "could not start" : Watch(p, beat);
                        int code = p == null ? -1 : SafeExitCode(p);
                        if (p != null) p.Dispose();
                        if (why == null && code == 0) { Log.Write("Watchdog stopping: the drawer was quit"); return 0; }
                        if (why == null && code == Program.ExitRestart) { failures = 0; continue; }

                        if (up.ElapsedMilliseconds >= StableMs) failures = 0;
                        int wait = BackoffSeconds[Math.Min(failures, BackoffSeconds.Length - 1)];
                        failures++;
                        Log.Write("Watchdog: the drawer " + (why ?? "exited with code 0x" + code.ToString("X")) + " after "
                                  + (int)up.Elapsed.TotalSeconds + " s, restarting in " + wait + " s");
                        Thread.Sleep(wait * 1000);
                    }
                }
            }
        }

        // Waits for the drawer to exit. Returns null when it exits by itself, or why it had to be ended.
        static string Watch(Process p, EventWaitHandle beat)
        {
            var clock = Stopwatch.StartNew();
            long lastBeat = -1, startedAt = 0, lastLoop = 0;
            while (!p.WaitForExit(1000))
            {
                long now = clock.ElapsedMilliseconds;
                if (beat.WaitOne(0)) lastBeat = now;
                // The watchdog itself was paused (sleep, Modern Standby): give the drawer a fresh grace period.
                if (now - lastLoop > 5000) { if (lastBeat >= 0) lastBeat = now; else startedAt = now; }
                lastLoop = now;
                bool hung = lastBeat < 0 ? now - startedAt > FirstBeatMs : now - lastBeat > HangMs;
                if (!hung) continue;
                try { p.Kill(); p.WaitForExit(5000); } catch (Exception) { }
                return lastBeat < 0 ? "never finished starting" : "stopped responding";
            }
            return null;
        }

        static int SafeExitCode(Process p)
        {
            try { return p.ExitCode; } catch (Exception) { return -1; }
        }
    }

    // ------------------------------------------------------------------ settings

    sealed class Settings
    {
        public string BaseDir, SettingsPath, OrderPath, ItemsFolder, AppGroupFolder;
        public bool IncludeAppGroupGroups = true, ShowLabels = false, HideAfterLaunch = true, PreviewSplit = true, WallpaperBackground = false, WallpaperAuto = false, IconSizeAuto = true, SoftwareRendering = true;
        public bool DragFromTaskbar = true, UnpinOnMove = true, RemoveAfterPin = true, Badges = true, StartBadge = true;
        public int PreviewSplitMs = 30;
        public int HoverDelayMs = 50, AppsPadding = 44, HideDelayMs = 400, AnimationMs = 20, IconSize = 28, Gap = 13;
        public string Alignment = "auto", Theme = "auto";
        public HashSet<string> HideGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static Dictionary<string, string> lastRead;
        public static bool Stale; // the file couldn't be read, so these are the settings from before

        public static Settings Load()
        {
            var s = new Settings();
            s.BaseDir = AppDomain.CurrentDomain.BaseDirectory;
            s.SettingsPath = Path.Combine(s.BaseDir, "settings.ini");
            s.OrderPath = Path.Combine(s.BaseDir, "order.txt");
            Dictionary<string, string> d;
            try { d = lastRead = Ini.Read(s.SettingsPath); Stale = false; }
            catch (Exception ex)
            {
                Log.Write("settings.ini can't be read just now: " + ex.Message);
                d = lastRead ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Stale = true;
            }

            s.ItemsFolder = s.Resolve(Get(d, "ItemsFolder", "Items"));
            s.AppGroupFolder = s.Resolve(Get(d, "AppGroupFolder", @"%LOCALAPPDATA%\AppGroup\Groups"));
            s.IncludeAppGroupGroups = Bool(d, "IncludeAppGroupGroups", true);
            foreach (string g in SplitNames(Get(d, "HideGroups", ""))) s.HideGroups.Add(g);

            s.HoverDelayMs = Int(d, "HoverDelayMs", 50, 0, 5000);
            s.AppsPadding = Int(d, "AppsPadding", 44, 0, 1000);
            s.HideDelayMs = Int(d, "HideDelayMs", 400, 0, 10000);
            s.AnimationMs = Int(d, "AnimationMs", 20, 0, 2000);
            s.HideAfterLaunch = Bool(d, "HideAfterLaunch", true);
            s.WallpaperAuto = Get(d, "WallpaperBackground", "").ToLowerInvariant() == "auto";
            s.WallpaperBackground = s.WallpaperAuto || Bool(d, "WallpaperBackground", false);
            s.SoftwareRendering = Bool(d, "SoftwareRendering", true);
            s.PreviewSplit = Bool(d, "PreviewSplit", true);
            s.PreviewSplitMs = Int(d, "PreviewSplitMs", 30, 0, 1000);
            s.DragFromTaskbar = Bool(d, "DragFromTaskbar", true);
            s.UnpinOnMove = Bool(d, "UnpinOnMove", true);
            s.RemoveAfterPin = Bool(d, "RemoveAfterPin", true);

            s.IconSizeAuto = Get(d, "IconSize", "auto").ToLowerInvariant() == "auto";
            s.IconSize = Int(d, "IconSize", 28, 16, 96);
            s.ShowLabels = Bool(d, "ShowLabels", false);
            s.Badges = Bool(d, "Badges", true);
            s.StartBadge = Bool(d, "StartBadge", true);
            s.Alignment = Get(d, "Alignment", "auto").ToLowerInvariant();
            s.Theme = Get(d, "Theme", "auto").ToLowerInvariant();
            s.Gap = Int(d, "Gap", 13, 0, 200);
            Trace.On = Bool(d, "Trace", false);
            if (Program.Basic) s.Badges = s.StartBadge = s.PreviewSplit = s.DragFromTaskbar = s.WallpaperBackground = s.WallpaperAuto = false;

            try { Directory.CreateDirectory(s.ItemsFolder); } catch (Exception ex) { Log.Write(ex); }
            return s;
        }

        public void SaveHideGroups()
        {
            if (lastRead == null) return; // never managed to read it, so this list isn't the person's
            Ini.Write(SettingsPath, "HideGroups", JoinNames(HideGroups.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)));
        }

        // Separated by commas, with a name that has one of its own in quotes. No group's name can have a quote in it.
        static string JoinNames(IEnumerable<string> names)
        {
            return string.Join(", ", names.Select(n => n.Contains(",") ? "\"" + n + "\"" : n));
        }

        static IEnumerable<string> SplitNames(string list)
        {
            return Regex.Matches(list, "\"([^\"]*)\"|[^,\"]+").Cast<Match>()
                .Select(m => (m.Value[0] == '"' ? m.Groups[1].Value : m.Value).Trim()).Where(n => n.Length > 0);
        }

        string Resolve(string p)
        {
            p = Environment.ExpandEnvironmentVariables(p.Trim().Trim('"'));
            if (!Path.IsPathRooted(p)) p = Path.Combine(BaseDir, p);
            try { return Path.GetFullPath(p); } catch { return p; }
        }

        static string Get(Dictionary<string, string> d, string k, string def)
        {
            string v;
            return d.TryGetValue(k, out v) && v.Length > 0 ? v : def;
        }
        static bool Bool(Dictionary<string, string> d, string k, bool def)
        {
            string v = Get(d, k, def ? "true" : "false").ToLowerInvariant();
            return v == "true" || v == "1" || v == "yes" || v == "on";
        }
        static int Int(Dictionary<string, string> d, string k, int def, int min, int max)
        {
            int n;
            if (!int.TryParse(Get(d, k, ""), out n)) n = def;
            return Math.Max(min, Math.Min(max, n));
        }
    }

    // How long Windows waits before showing a taskbar app's window preview. There's no setting for just that: previews
    // follow the mouse hover time, which other apps' tooltips and menus can use too. So it's only touched when asked to,
    // and what it was before is kept in settings.ini for uninstalling to put back.
    static class PreviewDelay
    {
        public const string Key = "PreviewDelayMs";
        public const int Default = 600;
        const string BeforeKey = "PreviewDelayBefore";
        const uint SPI_GETMOUSEHOVERTIME = 0x66, SPI_SETMOUSEHOVERTIME = 0x67, SPIF_UPDATEINIFILE = 1;

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        static extern bool SpiGet(uint action, uint param, ref uint value, uint winIni);
        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        static extern bool SpiSet(uint action, uint param, IntPtr value, uint winIni);

        public static int Current
        {
            get { uint ms = 0; return SpiGet(SPI_GETMOUSEHOVERTIME, 0, ref ms, 0) ? (int)ms : 400; }
        }

        // A new settings.ini asks for a delay of its own; someone who already has a longer one keeps it.
        public static void ApplyDefault(string ini)
        {
            var d = Ini.Read(ini);
            string v;
            int ms;
            if (d.ContainsKey(BeforeKey) || !d.TryGetValue(Key, out v) || !int.TryParse(v, out ms)) return;
            ms = Math.Max(ms, Current);
            Set(ini, ms);
            Ini.Write(ini, Key, ms.ToString());
        }

        public static void Set(string ini, int ms)
        {
            if (!Ini.Read(ini).ContainsKey(BeforeKey)) Ini.Write(ini, BeforeKey, Current.ToString());
            if (!SpiSet(SPI_SETMOUSEHOVERTIME, (uint)ms, IntPtr.Zero, SPIF_UPDATEINIFILE)) Log.Write("could not set the preview delay");
        }

        // Puts back what was there, unless something else has changed it since.
        public static void Restore(string ini)
        {
            try
            {
                var d = Ini.Read(ini);
                string set, before;
                int ms;
                if (!d.TryGetValue(BeforeKey, out before) || !int.TryParse(before, out ms)) return;
                if (d.TryGetValue(Key, out set) && set == Current.ToString())
                    SpiSet(SPI_SETMOUSEHOVERTIME, (uint)ms, IntPtr.Zero, SPIF_UPDATEINIFILE);
                Ini.Remove(ini, Key, BeforeKey);
            }
            catch (Exception ex) { Log.Write(ex); }
        }
    }

    // Defaults that depend on the PC, settled when the drawer first starts. "auto" follows TranslucentTB from then on.
    static class FirstRun
    {
        public static void Apply()
        {
            try
            {
                string ini = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini"), v;
                if (Ini.Read(ini).TryGetValue("WallpaperBackground", out v) && v.Equals("auto", StringComparison.OrdinalIgnoreCase)
                    && !TranslucentLook.Installed) Ini.Write(ini, "WallpaperBackground", "false");
                PreviewDelay.ApplyDefault(ini);
            }
            catch (Exception ex) { Log.Write(ex); }
        }
    }

    static class Ini
    {
        public static Dictionary<string, string> Read(string path)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(path)) return d;
            foreach (string raw in Patiently(() => File.ReadAllLines(path)))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#' || line[0] == '[') continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                d[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
            }
            return d;
        }

        // An editor, a backup or a virus scanner can have the file for a moment. Throws if it's still in use after that.
        static T Patiently<T>(Func<T> use)
        {
            for (int i = 0; ; i++)
            {
                try { return use(); }
                catch (IOException) { if (i == 7) throw; }
                Thread.Sleep(30);
            }
        }

        static void WriteLines(string path, string[] lines)
        {
            Patiently(() => { File.WriteAllLines(path, lines); return true; });
        }

        public static void Remove(string path, params string[] keys)
        {
            WriteLines(path, Patiently(() => File.ReadAllLines(path)).Where(l =>
                !keys.Contains(l.Split('=')[0].Trim(), StringComparer.OrdinalIgnoreCase)).ToArray());
        }

        // Replace (or append) "key=value" while keeping comments and layout intact.
        public static void Write(string path, string key, string value)
        {
            var lines = File.Exists(path) ? Patiently(() => File.ReadAllLines(path)).ToList() : new List<string>();
            bool done = false;
            for (int i = 0; i < lines.Count; i++)
            {
                string t = lines[i].Trim();
                int eq = t.IndexOf('=');
                if (eq > 0 && t[0] != ';' && t[0] != '#' &&
                    string.Equals(t.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = key + "=" + value;
                    done = true;
                    break;
                }
            }
            if (!done) lines.Add(key + "=" + value);
            WriteLines(path, lines.ToArray());
        }
    }

    // Optional event trace (Trace=true in settings.ini) for diagnosing behaviour: TaskbarDrawer.trace.log
    static class Trace
    {
        public static bool On;
        static StreamWriter w;
        static readonly Stopwatch clock = Stopwatch.StartNew();
        public static void Write(string msg)
        {
            if (!On) return;
            try
            {
                if (w == null)
                {
                    w = new StreamWriter(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TaskbarDrawer.trace.log"), true);
                    w.AutoFlush = true;
                }
                w.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg);
            }
            catch { }
        }
    }

    static class Log
    {
        static readonly Dictionary<string, int> said = new Dictionary<string, int>();

        // Something that fails every time the cursor is checked would otherwise be written thirty times a second.
        static bool JustSaid(object o)
        {
            string s = Convert.ToString(o);
            if (s.Length > 200) s = s.Substring(0, 200);
            lock (said)
            {
                int at, now = Environment.TickCount;
                if (said.TryGetValue(s, out at) && now - at >= 0 && now - at < 60000) return true;
                if (said.Count > 200) said.Clear();
                said[s] = now;
                return false;
            }
        }

        public static void Write(object o)
        {
            try
            {
                if (JustSaid(o)) return;
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TaskbarDrawer.log");
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 256 * 1024)
                {
                    // Keep the previous log, so the reason for a stop isn't rotated away by later noise.
                    string old = path + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(path, old);
                }
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + o + Environment.NewLine;
                // The watchdog and the drawer share the file: retry if the other one is writing.
                for (int i = 0; i < 5; i++)
                {
                    try { File.AppendAllText(path, line); return; }
                    catch (IOException) { Thread.Sleep(15); }
                }
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ items & order

    sealed class DrawerItem
    {
        public string Name, Path;
        public bool IsAppGroup;
        public ImageSource Icon;
    }

    // The left button as the hand has it, for when Windows has been told otherwise: see EndNativeDrag.
    // It listens on a thread of its own: a hook on the drawer's thread would hold up the cursor whenever that's busy.
    static class PhysicalMouse
    {
        const int WH_MOUSE_LL = 14, WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202;
        const uint MOVE = 0x0001, LEFTUP = 0x0004, VIRTUALDESK = 0x4000, ABSOLUTE = 0x8000, WM_QUIT = 0x12;
        const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;
        static readonly UIntPtr Ours = (UIntPtr)0x54425244u; // marks our own injected events

        delegate IntPtr Proc(int code, IntPtr w, IntPtr l);
        static readonly Proc proc = Hook; // kept alive for the unmanaged side
        static IntPtr hook;
        static Thread thread;
        static uint threadId;
        static TaskbarPress press;
        static volatile bool taken;       // the press is ours: Windows has been told the button is up
        static volatile bool holding;     // the cursor is being held at the press's start
        static int handX, handY;          // where the hand has got to meanwhile
        public static volatile bool LeftHeld;
        public static long LastEvent;
        public static Action<TaskbarPress> Took;

        [StructLayout(LayoutKind.Sequential)]
        struct MSLLHOOKSTRUCT { public Native.POINT pt; public uint mouseData, flags, time; public UIntPtr extra; }
        [StructLayout(LayoutKind.Sequential)]
        struct MSG { public IntPtr hwnd; public uint message; public IntPtr w, l; public uint time; public Native.POINT pt; }

        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, Proc p, IntPtr module, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
        [DllImport("user32.dll")] static extern bool PostThreadMessage(uint id, uint msg, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
        [DllImport("user32.dll")] static extern void mouse_event(uint flags, int x, int y, int data, UIntPtr extra);
        [DllImport("magnification.dll")] static extern bool MagInitialize();
        [DllImport("magnification.dll")] static extern bool MagShowSystemCursor(bool show);

        // Follow a press on a taskbar app until Stop.
        public static bool Start(TaskbarPress d)
        {
            Stop();
            press = d;
            taken = holding = false;
            LeftHeld = true;
            LastEvent = Environment.TickCount;
            var ready = new ManualResetEvent(false);
            bool ok = false;
            thread = new Thread(() =>
            {
                threadId = GetCurrentThreadId();
                hook = SetWindowsHookEx(WH_MOUSE_LL, proc, GetModuleHandle(null), 0);
                ok = hook != IntPtr.Zero;
                ready.Set();
                if (!ok) return;
                MSG m;
                while (GetMessage(out m, IntPtr.Zero, 0, 0) > 0) { }
                UnhookWindowsHookEx(hook);
                hook = IntPtr.Zero;
            }) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "mouse" };
            thread.Start();
            ready.WaitOne(500);
            if (!ok) LeftHeld = false;
            return ok;
        }

        public static void Stop()
        {
            var t = thread;
            if (t != null)
                for (int i = 0; i < 20 && t.IsAlive; i++)
                {
                    PostThreadMessage(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                    t.Join(10);
                }
            thread = null;
            press = null;
            LeftHeld = false;
        }

        static IntPtr Hook(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                var info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT));
                if (info.extra != Ours)
                {
                    LastEvent = Environment.TickCount;
                    int msg = w.ToInt32();
                    if (msg == WM_LBUTTONUP && LeftHeld)
                    {
                        LeftHeld = false;
                        if (taken) return (IntPtr)1; // Windows has already seen a release; a second would land on what's underneath
                    }
                    else if (msg == WM_LBUTTONDOWN) LeftHeld = false; // we can't have missed the release by more than this
                    else if (msg == WM_MOUSEMOVE && holding)
                    {
                        Native.POINT at;
                        if (Native.GetCursorPos(out at)) { handX += info.pt.X - at.X; handY += info.pt.Y - at.Y; }
                        return (IntPtr)1;
                    }
                    else if (msg == WM_MOUSEMOVE && LeftHeld && !taken)
                    {
                        var d = press;
                        if (d != null && d.Crossed(info.pt))
                        {
                            Take(d, info.pt);
                            var took = Took;
                            if (took != null) took(d);
                        }
                    }
                }
            }
            return CallNextHookEx(hook, code, w, l);
        }

        // Where the hand is, even while the cursor is being held somewhere else.
        public static Native.POINT Hand
        {
            get { return new Native.POINT { X = handX, Y = handY }; }
        }

        // The press becomes the drawer's. The taskbar is dragging the same button, and puts it down wherever the cursor
        // is along the bar when it's told the press ended. Still over its own place, that's all it takes. Further along,
        // the cursor has to go back there first: the hand's movement meanwhile is kept aside, so it neither puts the
        // button down somewhere else nor makes the cursor jump afterwards.
        public static void Take(TaskbarPress d, Native.POINT cursor)
        {
            if (taken) return;
            taken = true;
            d.LastCursor = cursor;
            bool near = Math.Abs(cursor.X - d.Start.X) <= d.Slack;
            handX = cursor.X; handY = cursor.Y;
            if (!near) { d.Returning = true; holding = true; }
            d.NativeEnded = true;
            Trace.Write("ending native drag: " + (near ? "in place" : "from home") + ", start " + d.Start.X + "," + d.Start.Y + " cursor " + cursor.X + "," + cursor.Y);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (near) { LeftUp(); return; }
                bool hidden = false;
                try
                {
                    try { hidden = MagInitialize() && MagShowSystemCursor(false); } catch (Exception) { }
                    MoveTo(d.Start.X, d.Start.Y);
                    Thread.Sleep(16);
                    MoveTo(d.Start.X, d.Start.Y + 1);
                    Thread.Sleep(70); // the other buttons need a few frames to make way
                    LeftUp();
                    Thread.Sleep(16);
                    MoveTo(handX, handY);
                }
                catch (Exception ex) { Log.Write(ex); }
                finally
                {
                    holding = false;
                    if (hidden) MagShowSystemCursor(true);
                    d.Returning = false;
                }
            });
        }

        static void MoveTo(int x, int y)
        {
            int vl = GetSystemMetrics(SM_XVIRTUALSCREEN), vt = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN)), vh = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));
            mouse_event(ABSOLUTE | VIRTUALDESK | MOVE, (int)(((x - vl) * 65536L + 32768) / vw), (int)(((y - vt) * 65536L + 32768) / vh), 0, Ours);
        }

        static void LeftUp() { mouse_event(LEFTUP, 0, 0, 0, Ours); }
    }

    // Takes right-clicks the handler claims before the window under the cursor sees them.
    static class RightClickHook
    {
        const int WH_MOUSE_LL = 14, WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205;
        delegate IntPtr Proc(int code, IntPtr w, IntPtr l);
        static readonly Proc proc = Hook;
        static IntPtr hook;
        static Func<Native.POINT, bool> claim;
        static bool swallowUp;

        [StructLayout(LayoutKind.Sequential)]
        struct MSLLHOOKSTRUCT { public Native.POINT pt; public uint mouseData, flags, time; public UIntPtr extra; }

        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, Proc p, IntPtr module, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);

        public static void Start(Func<Native.POINT, bool> handler)
        {
            claim = handler;
            if (hook == IntPtr.Zero) hook = SetWindowsHookEx(WH_MOUSE_LL, proc, GetModuleHandle(null), 0);
        }

        public static void Stop()
        {
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
            claim = null;
            swallowUp = false;
        }

        static IntPtr Hook(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                int msg = w.ToInt32();
                if (msg == WM_RBUTTONDOWN && claim != null)
                {
                    var info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT));
                    if (claim(info.pt)) { swallowUp = true; return (IntPtr)1; }
                }
                else if (msg == WM_RBUTTONUP && swallowUp) { swallowUp = false; return (IntPtr)1; }
            }
            return CallNextHookEx(hook, code, w, l);
        }
    }

    static class ItemSource
    {
        // Two digits, as in "01 Work". Any number would also take the start of "7-Zip" or "2048 Game".
        static readonly Regex OrderPrefix = new Regex(@"^\d\d[\s._-]+");
        static readonly Regex AnyNumber = new Regex(@"^\d+[\s._-]+");

        // What a name was called up to 1.0.2, which is how an older order.txt has it.
        public static string OldName(string name)
        {
            string stripped = AnyNumber.Replace(name, "");
            return stripped.Length > 0 ? stripped : name;
        }
        static readonly string[] HiddenExtensions = { ".lnk", ".url", ".appref-ms" };

        // Items folder entries, then AppGroup groups, then reordered by order.txt. No icons yet.
        public static List<DrawerItem> Enumerate(Settings s)
        {
            var list = new List<DrawerItem>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // identities: the same app or group only once

            try
            {
                if (Directory.Exists(s.ItemsFolder))
                {
                    var entries = new DirectoryInfo(s.ItemsFolder).EnumerateFileSystemInfos()
                        .Where(fi => (fi.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                        .OrderBy(fi => System.IO.Path.GetFileNameWithoutExtension(fi.Name), StringComparer.OrdinalIgnoreCase); // "X" keeps its place ahead of "X (2)"
                    foreach (var fi in entries)
                    {
                        string name = DisplayName(fi);
                        if (names.Contains(name) || !seen.Add(KeyOf(fi.FullName))) continue;
                        bool group = fi.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) && ShellOps.OpensAppGroupGroup(fi.FullName);
                        list.Add(new DrawerItem { Name = name, Path = fi.FullName, IsAppGroup = group });
                        names.Add(name);
                    }
                }
            }
            catch (Exception ex) { Log.Write(ex); }

            try
            {
                if (s.IncludeAppGroupGroups && Directory.Exists(s.AppGroupFolder))
                {
                    foreach (string dir in Directory.GetDirectories(s.AppGroupFolder).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    {
                        string group = System.IO.Path.GetFileName(dir);
                        string lnk = System.IO.Path.Combine(dir, group + ".lnk");
                        if (!File.Exists(lnk) || names.Contains(group) || s.HideGroups.Contains(group)) continue;
                        if (!seen.Add(KeyOf(lnk))) continue;
                        list.Add(new DrawerItem { Name = group, Path = lnk, IsAppGroup = true });
                        names.Add(group);
                    }
                }
            }
            catch (Exception ex) { Log.Write(ex); }

            Order.Apply(s, list);
            return list;
        }

        // What makes two drawer entries "the same thing", however their shortcuts are named: the group for
        // an AppGroup group, the taskbar's own app identity for an app, otherwise what the entry opens.
        // Shortcuts that open something specific through a program (a folder, a document) stay distinct.
        public static string KeyOf(string path)
        {
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".exe") return "app:" + (JumpList.AppIdOf(path) ?? path); // a shortcut to it resolves to the same id
            if (ext != ".lnk") return "path:" + path;
            string target = ShellOps.ShortcutTarget(path) ?? "";
            string args = (ShellOps.ShortcutArguments(path) ?? "").Trim();
            if (args.Length > 0 && string.Equals(System.IO.Path.GetFileName(target), "AppGroup.exe", StringComparison.OrdinalIgnoreCase))
                return "group:" + args.Trim('"');
            if (target.Length > 0 && !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                return "path:" + target;
            string key = AppKey(path, target.Length > 0 ? target : path);
            if (args.Length == 0 || target.Length == 0) return key;
            // Arguments only tell two shortcuts apart when they don't have an app identity of their own
            // (two folders through explorer.exe, as opposed to two web apps through msedge.exe).
            return key.StartsWith("path:") || key == AppKey(target, target) ? key + "|" + args : key;
        }

        static string AppKey(string path, string fallback)
        {
            string id = JumpList.AppIdOf(path);
            return string.IsNullOrEmpty(id) ? "path:" + fallback : "app:" + id;
        }

        public static string DisplayName(FileSystemInfo fi)
        {
            string n = fi.Name;
            if (!(fi is DirectoryInfo))
            {
                string ext = System.IO.Path.GetExtension(n).ToLowerInvariant();
                if (HiddenExtensions.Contains(ext)) n = System.IO.Path.GetFileNameWithoutExtension(n);
            }
            string stripped = OrderPrefix.Replace(n, "");
            return stripped.Length > 0 ? stripped : n;
        }

        public static string DisplayNameOf(string path)
        {
            return DisplayName(Directory.Exists(path) ? (FileSystemInfo)new DirectoryInfo(path) : new FileInfo(path));
        }

        // Adds a dropped file/folder/shortcut to the Items folder. Returns the created path.
        public static string Add(Settings s, string src)
        {
            string name = System.IO.Path.GetFileName(src.TrimEnd('\\'));
            if (name.Length == 0) name = src.Replace(":", "").Replace("\\", "");
            string ext = System.IO.Path.GetExtension(src).ToLowerInvariant();
            if (File.Exists(src) && (ext == ".lnk" || ext == ".url"))
            {
                string dest = Unique(System.IO.Path.Combine(s.ItemsFolder, name));
                File.Copy(src, dest);
                return dest;
            }
            string target = Unique(System.IO.Path.Combine(s.ItemsFolder,
                (File.Exists(src) ? System.IO.Path.GetFileNameWithoutExtension(src) : name) + ".lnk"));
            ShellOps.CreateShortcut(target, src);
            return target;
        }

        public static string Unique(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            string dir = System.IO.Path.GetDirectoryName(path), stem = System.IO.Path.GetFileNameWithoutExtension(path), ext = System.IO.Path.GetExtension(path);
            for (int i = 2; ; i++)
            {
                string p = System.IO.Path.Combine(dir, stem + " (" + i + ")" + ext);
                if (!File.Exists(p) && !Directory.Exists(p)) return p;
            }
        }

        public static string SafeFileName(string name)
        {
            foreach (char c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c.ToString(), "");
            name = name.Trim().TrimEnd('.');
            return name.Length > 0 ? name : "App";
        }
    }

    static class Order
    {
        public static List<string> Load(Settings s)
        {
            try { if (File.Exists(s.OrderPath)) return File.ReadAllLines(s.OrderPath).Select(l => l.Trim()).Where(l => l.Length > 0).ToList(); }
            catch (Exception ex) { Log.Write(ex); }
            return new List<string>();
        }

        public static void Save(Settings s, IEnumerable<string> names)
        {
            try { File.WriteAllLines(s.OrderPath, names.ToArray()); } catch (Exception ex) { Log.Write(ex); }
        }

        // Listed names first in saved order; anything new keeps its natural place at the end.
        public static void Apply(Settings s, List<DrawerItem> list)
        {
            var names = Load(s);
            if (names.Count == 0) return;
            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < names.Count; i++) if (!rank.ContainsKey(names[i])) rank[names[i]] = i;
            Func<string, int> place = n => { int r; return rank.TryGetValue(n, out r) || rank.TryGetValue(ItemSource.OldName(n), out r) ? r : int.MaxValue; };
            var sorted = list.Select((it, i) => new { it, i, r = place(it.Name) })
                .OrderBy(x => x.r).ThenBy(x => x.i).Select(x => x.it).ToList();
            list.Clear();
            list.AddRange(sorted);
        }
    }

    // ------------------------------------------------------------------ shell helpers

    static class ShellOps
    {
        public static string PinnedFolder
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
            }
        }

        public static HashSet<string> PinnedSnapshot()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try { if (Directory.Exists(PinnedFolder)) foreach (string f in Directory.GetFiles(PinnedFolder, "*.lnk")) set.Add(f); }
            catch { }
            return set;
        }

        // Find the pinned-taskbar shortcut behind a taskbar button.
        public static string FindPinned(string buttonName, string cleanName, string appId)
        {
            try
            {
                if (!Directory.Exists(PinnedFolder)) return null;
                var files = Directory.GetFiles(PinnedFolder, "*.lnk");
                foreach (string f in files)
                    if (string.Equals(Path.GetFileNameWithoutExtension(f), cleanName, StringComparison.OrdinalIgnoreCase)) return f;

                // Localized button names still start with the app name ("Edge - 2 running windows…").
                string best = null;
                if (!string.IsNullOrEmpty(buttonName))
                    foreach (string f in files)
                    {
                        string n = Path.GetFileNameWithoutExtension(f);
                        if (buttonName.StartsWith(n, StringComparison.OrdinalIgnoreCase) &&
                            (buttonName.Length == n.Length || !char.IsLetterOrDigit(buttonName[n.Length])) &&
                            (best == null || n.Length > Path.GetFileNameWithoutExtension(best).Length))
                            best = f;
                    }
                if (best != null) return best;

                string exe = ExpandAppIdPath(appId);
                if (exe != null && File.Exists(exe))
                    foreach (string f in files)
                        if (string.Equals(ShortcutTarget(f), exe, StringComparison.OrdinalIgnoreCase)) return f;
            }
            catch (Exception ex) { Log.Write(ex); }
            return null;
        }

        // Taskbar app ids for plain desktop apps are paths, sometimes with a known-folder GUID prefix.
        public static string ExpandAppIdPath(string appId)
        {
            if (string.IsNullOrEmpty(appId)) return null;
            try
            {
                if (appId.Length > 39 && appId[0] == '{' && appId[37] == '}' && appId[38] == '\\')
                {
                    Guid g = new Guid(appId.Substring(0, 38));
                    IntPtr p;
                    if (SHGetKnownFolderPath(ref g, 0, IntPtr.Zero, out p) == 0)
                    {
                        string root = Marshal.PtrToStringUni(p);
                        Marshal.FreeCoTaskMem(p);
                        return Path.Combine(root, appId.Substring(39));
                    }
                }
                if (appId.Length > 2 && appId[1] == ':') return appId;
            }
            catch { }
            return null;
        }

        public static string ShortcutTarget(string lnk)
        {
            try
            {
                var link = (IShellLinkW)new ShellLink();
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(lnk, 0);
                var sb = new StringBuilder(1024);
                link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
                Marshal.FinalReleaseComObject(link);
                return sb.ToString();
            }
            catch { return null; }
        }

        public static string ShortcutArguments(string lnk)
        {
            try
            {
                var link = (IShellLinkW)new ShellLink();
                try
                {
                    ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(lnk, 0);
                    var sb = new StringBuilder(2048);
                    link.GetArguments(sb, sb.Capacity);
                    return sb.ToString();
                }
                finally { Marshal.FinalReleaseComObject(link); }
            }
            catch { return null; }
        }

        // The image file a shortcut explicitly uses for its icon (.ico / .png), or null.
        public static string ShortcutIconFile(string lnk)
        {
            if (!lnk.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                var link = (IShellLinkW)new ShellLink();
                try
                {
                    ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(lnk, 0);
                    var sb = new StringBuilder(1024);
                    int index;
                    link.GetIconLocation(sb, sb.Capacity, out index);
                    string file = Environment.ExpandEnvironmentVariables(sb.ToString());
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    return (ext == ".ico" || ext == ".png") && File.Exists(file) ? file : null;
                }
                finally { Marshal.FinalReleaseComObject(link); }
            }
            catch { return null; }
        }

        public static void CreateShortcut(string lnkPath, string target)
        {
            var link = (IShellLinkW)new ShellLink();
            try
            {
                link.SetPath(target);
                string wd = Directory.Exists(target) ? target : Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(wd)) link.SetWorkingDirectory(wd);
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(lnkPath, true);
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }

        // A shortcut for a taskbar app id: the exe if it's a desktop app, otherwise its Apps-folder entry
        // (works for Store/packaged apps and anything with a registered AppUserModelID).
        // A group's shortcut opens AppGroup.exe with the group's name. Without one it's just the AppGroup app.
        public static bool OpensAppGroupGroup(string lnk)
        {
            return string.Equals(Path.GetFileName(ShortcutTarget(lnk) ?? ""), "AppGroup.exe", StringComparison.OrdinalIgnoreCase)
                && (ShortcutArguments(lnk) ?? "").Trim().Length > 0;
        }

        public static string ShortcutForAppId(string appId, string lnkPath)
        {
            if (string.IsNullOrEmpty(appId)) return null;
            string exe = ExpandAppIdPath(appId);
            if (exe != null && File.Exists(exe)) { CreateShortcut(lnkPath, exe); return lnkPath; }

            IntPtr pidl; uint attrs;
            if (SHParseDisplayName(@"shell:AppsFolder\" + appId, IntPtr.Zero, out pidl, 0, out attrs) != 0 || pidl == IntPtr.Zero)
            {
                // An app can name itself something Windows' app list doesn't know. Its window still says what it is.
                string running = AppWindows.HandlesFor(appId).Select(AppWindows.ProcessPathOf).FirstOrDefault(x => !string.IsNullOrEmpty(x));
                if (running == null) return null;
                CreateShortcut(lnkPath, running);
                return lnkPath;
            }
            SaveLink(pidl, lnkPath);
            return lnkPath;
        }

        // A shortcut to an entry in Windows' list of apps, opening it exactly as Start does.
        public static bool ShortcutToListedApp(string appId, string lnkPath)
        {
            IntPtr pidl; uint attrs;
            if (SHParseDisplayName(@"shell:AppsFolder\" + appId, IntPtr.Zero, out pidl, 0, out attrs) != 0 || pidl == IntPtr.Zero) return false;
            SaveLink(pidl, lnkPath);
            return true;
        }

        static void SaveLink(IntPtr pidl, string lnkPath)
        {
            var link = (IShellLinkW)new ShellLink();
            try
            {
                link.SetIDList(pidl);
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(lnkPath, true);
            }
            finally { Marshal.FinalReleaseComObject(link); ILFree(pidl); }
        }

        // The apps in Start's "All apps" list, as name and app id. Call from an STA thread; takes a moment.
        public static List<KeyValuePair<string, string>> ListedApps()
        {
            var list = new List<KeyValuePair<string, string>>();
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
            foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items())
            {
                string name = item.Name, id = item.Path;
                // Start also lists apps' web pages, manuals and uninstallers.
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(id) || id.Contains("://")) continue;
                if (name.StartsWith("Uninstall ", StringComparison.OrdinalIgnoreCase)) continue;
                if (Regex.IsMatch(id, @"\\[^\\]*\.(chm|html?|pdf|txt|rtf|url|md)$", RegexOptions.IgnoreCase)) continue;
                list.Add(new KeyValuePair<string, string>(name, id));
            }
            return list.OrderBy(a => a.Key, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        public static void Unpin(string pinnedLnk)
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                dynamic folder = shell.NameSpace(Path.GetDirectoryName(pinnedLnk));
                dynamic item = folder.ParseName(Path.GetFileName(pinnedLnk));
                if (item == null) return;
                try { item.InvokeVerb("taskbarunpin"); } catch { }
                if (!File.Exists(pinnedLnk)) return;
                foreach (dynamic verb in item.Verbs())
                {
                    string n = ((string)verb.Name).Replace("&", "");
                    if (n.IndexOf("taskbar", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        n.IndexOf("unpin", StringComparison.OrdinalIgnoreCase) >= 0) { verb.DoIt(); break; }
                }
            }
            catch (Exception ex) { Log.Write("unpin: " + ex.Message); }
        }

        // Start a real shell drag (Shell IDList + file formats, with a drag image) so the taskbar,
        // Explorer and the desktop all accept it exactly as if it came from Explorer.
        public static int DoDragDrop(IntPtr hwnd, string path, BitmapSource icon, int iconPx)
        {
            IntPtr pidl; uint attrs;
            if (SHParseDisplayName(path, IntPtr.Zero, out pidl, 0, out attrs) != 0 || pidl == IntPtr.Zero) return 0;
            IntPtr parent = ILClone(pidl);
            ILRemoveLastID(parent);
            IntPtr child = ILFindLastID(pidl);
            try
            {
                object data;
                Guid iid = new Guid("0000010e-0000-0000-C000-000000000046");
                if (SHCreateDataObject(parent, 1, new[] { child }, IntPtr.Zero, ref iid, out data) != 0 || data == null) return 0;
                try
                {
                    SetDragImage((ComDataObject)data, icon, iconPx);
                    int effect;
                    SHDoDragDrop(hwnd, data, new PlainDrag(), DROPEFFECT_COPY | DROPEFFECT_LINK, out effect);
                    return effect;
                }
                finally { Marshal.ReleaseComObject(data); }
            }
            finally { ILFree(parent); ILFree(pidl); }
        }

        static void SetDragImage(ComDataObject data, BitmapSource icon, int px)
        {
            if (icon == null) return;
            IntPtr hbm = IntPtr.Zero;
            try
            {
                BitmapSource src = icon;
                if (src.PixelWidth != px)
                    src = new TransformedBitmap(src, new ScaleTransform((double)px / src.PixelWidth, (double)px / src.PixelHeight));
                if (src.Format != PixelFormats.Pbgra32) src = new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
                int w = src.PixelWidth, h = src.PixelHeight;
                var pixels = new byte[w * h * 4];
                src.CopyPixels(pixels, w * 4, 0);

                var bi = new Native.BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
                IntPtr bits;
                hbm = Native.CreateDIBSection(IntPtr.Zero, ref bi, 0, out bits, IntPtr.Zero, 0);
                if (hbm == IntPtr.Zero) return;
                Marshal.Copy(pixels, 0, bits, pixels.Length);

                var img = new SHDRAGIMAGE();
                img.sizeDragImage = new Native.SIZE { cx = w, cy = h };
                img.ptOffset = new Native.POINT { X = w / 2, Y = h / 2 };
                img.hbmpDragImage = hbm;
                img.crColorKey = 0xFFFFFFFF;
                var helper = (IDragSourceHelper)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_DragDropHelper));
                helper.InitializeFromBitmap(ref img, data); // the helper now owns the bitmap
                hbm = IntPtr.Zero;
                Marshal.ReleaseComObject(helper);
            }
            catch (Exception ex) { Log.Write("drag image: " + ex.Message); }
            finally { if (hbm != IntPtr.Zero) Native.DeleteObject(hbm); }
        }

        // Shows the shell drag image over our own window while something is dragged across it.
        static IDropTargetHelper dropHelper;
        // Returns false if the shell refused, so the caller knows no drag image is on screen / left over.
        public static bool DropHelper(int stage, IntPtr hwnd, object wpfData)
        {
            try
            {
                if (dropHelper == null) dropHelper = (IDropTargetHelper)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_DragDropHelper));
                Native.POINT p; Native.GetCursorPos(out p);
                var data = wpfData as ComDataObject;
                if (stage == 0) { if (data == null) return false; dropHelper.DragEnter(hwnd, data, ref p, DROPEFFECT_LINK); }
                else if (stage == 1) dropHelper.DragOver(ref p, DROPEFFECT_LINK);
                else if (stage == 2) dropHelper.DragLeave();
                else if (stage == 3)
                {
                    if (data == null) dropHelper.DragLeave();
                    else dropHelper.Drop(data, ref p, DROPEFFECT_LINK);
                }
                return true;
            }
            catch (Exception ex)
            {
                if (stage != 0) Log.Write("drop helper stage " + stage + ": " + ex.Message); // entering fails for any source without an image
                if (stage == 3) { try { dropHelper.DragLeave(); } catch { } } // never leave the image on screen
                return false;
            }
        }

        // Dragging an icon shows the ordinary arrow: Windows' own drag adds a shortcut arrow or a plus sign to it.
        [ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDropSource
        {
            [PreserveSig] int QueryContinueDrag(bool escape, uint keys);
            [PreserveSig] int GiveFeedback(uint effect);
        }

        [DllImport("user32.dll")] static extern IntPtr LoadCursor(IntPtr module, IntPtr id);
        [DllImport("user32.dll")] static extern IntPtr SetCursor(IntPtr cursor);

        [ComVisible(true)]
        sealed class PlainDrag : IDropSource
        {
            const int MK_LBUTTON = 1, DRAGDROP_S_DROP = 0x40100, DRAGDROP_S_CANCEL = 0x40101, IDC_ARROW = 32512;
            public int QueryContinueDrag(bool escape, uint keys)
            {
                return escape ? DRAGDROP_S_CANCEL : (keys & MK_LBUTTON) == 0 ? DRAGDROP_S_DROP : 0;
            }
            public int GiveFeedback(uint effect) { SetCursor(LoadCursor(IntPtr.Zero, (IntPtr)IDC_ARROW)); return 0; }
        }

        // The same for things dragged in from elsewhere: asks their drag not to show its shortcut arrow over the drawer.
        public static void PlainDropImage(object wpfData)
        {
            var data = wpfData as ComDataObject;
            if (data == null) return;
            IntPtr mem = IntPtr.Zero;
            try
            {
                const int Size = 4 + 2 * 260 * 2, DROPIMAGE_NOIMAGE = 8;
                const uint GHND = 0x42;
                mem = GlobalAlloc(GHND, (UIntPtr)Size);
                if (mem == IntPtr.Zero) return;
                IntPtr p = GlobalLock(mem);
                Marshal.WriteInt32(p, DROPIMAGE_NOIMAGE);
                GlobalUnlock(mem);
                var f = new System.Runtime.InteropServices.ComTypes.FORMATETC
                {
                    cfFormat = unchecked((short)RegisterClipboardFormat("DropDescription")), lindex = -1,
                    dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
                    tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL,
                };
                var m = new System.Runtime.InteropServices.ComTypes.STGMEDIUM { tymed = f.tymed, unionmember = mem };
                data.SetData(ref f, ref m, true);
                mem = IntPtr.Zero; // the data object owns it now
            }
            catch (Exception) { } // not every source takes it
            finally { if (mem != IntPtr.Zero) GlobalFree(mem); }
        }

        [DllImport("kernel32.dll")] static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);

        const int DROPEFFECT_COPY = 1, DROPEFFECT_LINK = 4;
        static readonly Guid CLSID_DragDropHelper = new Guid("4657278A-411B-11D2-839A-00C04FD918D0");

        [StructLayout(LayoutKind.Sequential)]
        struct SHDRAGIMAGE { public Native.SIZE sizeDragImage; public Native.POINT ptOffset; public IntPtr hbmpDragImage; public uint crColorKey; }

        [ComImport, Guid("DE5BF786-477A-11D2-839D-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDragSourceHelper
        {
            void InitializeFromBitmap(ref SHDRAGIMAGE img, ComDataObject data);
            void InitializeFromWindow(IntPtr hwnd, ref Native.POINT pt, ComDataObject data);
        }

        [ComImport, Guid("4657278B-411B-11D2-839A-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDropTargetHelper
        {
            void DragEnter(IntPtr hwnd, ComDataObject data, ref Native.POINT pt, int effect);
            void DragLeave();
            void DragOver(ref Native.POINT pt, int effect);
            void Drop(ComDataObject data, ref Native.POINT pt, int effect);
            void Show(bool show);
        }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch, IntPtr pfd, uint flags);
            void GetIDList(out IntPtr pidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int cch);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int cch);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int cch);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
            void GetHotkey(out short key);
            void SetHotkey(short key);
            void GetShowCmd(out int cmd);
            void SetShowCmd(int cmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int cch, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
            void Resolve(IntPtr hwnd, uint flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
        }

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        internal class ShellLink { }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHParseDisplayName(string name, IntPtr bindCtx, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);
        [DllImport("shell32.dll")] static extern IntPtr ILClone(IntPtr pidl);
        [DllImport("shell32.dll")] static extern bool ILRemoveLastID(IntPtr pidl);
        [DllImport("shell32.dll")] static extern IntPtr ILFindLastID(IntPtr pidl);
        [DllImport("shell32.dll")] static extern void ILFree(IntPtr pidl);
        [DllImport("shell32.dll")]
        static extern int SHCreateDataObject(IntPtr pidlFolder, uint cidl, IntPtr[] apidl, IntPtr inner, ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object ppv);
        [DllImport("shell32.dll")]
        static extern int SHDoDragDrop(IntPtr hwnd, [MarshalAs(UnmanagedType.Interface)] object data,
            [MarshalAs(UnmanagedType.Interface)] IDropSource dropSource, int effect, out int resultEffect);
        [DllImport("shell32.dll")]
        static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
    }

    // What taskbar button is under a point? (UI Automation exposes its name and AppUserModelID.)
    sealed class TaskbarPress
    {
        public Native.POINT Start;
        public IntPtr Taskbar;
        public string ButtonName, CleanName, AppId, PinnedLnk;
        public volatile bool Resolved;
        public bool Active;
        public volatile bool Returning;     // the cursor is briefly away ending the taskbar's own drag
        public volatile bool NativeEnded;   // Windows thinks the button is up: the hook has the real state
        public Native.POINT LastCursor;
        public volatile int Slack = 16;     // how far along the bar the button can be dragged and still be in its own place
        int edge, margin;                   // the taskbar's edge on the drawer's side, in pixels
        bool top;

        // Call first: the rest is asked from the mouse hook, which has no time to spare.
        public void Measure()
        {
            Native.RECT tr;
            if (!Native.GetWindowRect(Taskbar, out tr)) return;
            IntPtr mon = Native.MonitorFromWindow(Taskbar, Native.MONITOR_DEFAULTTONEAREST);
            var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            if (!Native.GetMonitorInfo(mon, ref mi)) return;
            top = (tr.Top - mi.rcMonitor.Top) < (mi.rcMonitor.Bottom - tr.Bottom);
            edge = top ? tr.Bottom : tr.Top;
            margin = (int)(10 * Native.DpiOfMonitor(mon) / 96.0);
        }

        // Dragged off the taskbar towards the drawer. Straight up counts at once, before the taskbar has shuffled its
        // buttons; sideways, which may only be reordering the taskbar, has to get clear of it.
        public bool Crossed(Native.POINT p)
        {
            if (!Resolved || margin == 0 || (AppId == null && string.IsNullOrEmpty(CleanName))) return false;
            int past = top ? p.Y - edge : edge - p.Y;
            if (past <= margin / 5) return false;
            return past > margin || Math.Abs(p.Y - Start.Y) > Math.Abs(p.X - Start.X);
        }
    }

    // How TranslucentTB is set to draw the taskbar, read from its own settings file. TranslucentTB can only restyle
    // taskbars, so the drawer copies its look rather than asking it for anything.
    sealed class TranslucentLook
    {
        public bool ShowsWallpaper = true, Line;
        static readonly Color WithoutIt = Color.FromArgb(0x8C, 0, 0, 0); // dim enough to keep icons readable
        public Color Tint = WithoutIt;

        Process process;
        bool Running()
        {
            try
            {
                if (process != null && !process.HasExited) return true;
                process = Process.GetProcessesByName("TranslucentTB").FirstOrDefault();
                return process != null;
            }
            catch (Exception) { return process != null; } // there, but not ours to ask
        }

        string file, read;

        [StructLayout(LayoutKind.Sequential)]
        struct PowerStatus { public byte Ac, Battery, Percent, Saver; public int Life, Full; }
        [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus s);

        public static bool Installed { get { return FindSettings() != null || Process.GetProcessesByName("TranslucentTB").Length > 0; } }

        static string FindSettings()
        {
            try
            {
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
                foreach (var d in Directory.GetDirectories(root, "*TranslucentTB*"))
                {
                    string f = Path.Combine(d, "RoamingState", "settings.json");
                    if (File.Exists(f)) return f;
                }
            }
            catch (Exception) { }
            string portable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TranslucentTB", "settings.json");
            return File.Exists(portable) ? portable : null;
        }

        // Light enough to need dark text on it.
        public bool IsBright { get { return Tint.A >= 128 && Tint.R * 0.3 + Tint.G * 0.59 + Tint.B * 0.11 > 150; } }

        // True if the look changed. Cheap enough to ask each time the drawer opens. With TranslucentTB closed or gone the
        // drawer looks like itself again; only someone who never had it and turned this on gets it without (follow false).
        public bool Refresh(bool follow)
        {
            try
            {
                if (file == null || !File.Exists(file)) file = FindSettings();
                bool on = Running() || (file == null && !follow);
                PowerStatus power;
                bool saver = GetSystemPowerStatus(out power) && power.Saver == 1;
                string stamp = (file == null ? 0 : File.GetLastWriteTimeUtc(file).Ticks) + "|" + saver + "|" + on;
                if (stamp == read) return false;
                read = stamp;
                if (!on || file == null)
                {
                    ShowsWallpaper = on;
                    Tint = WithoutIt;
                    Line = false;
                    return true;
                }

                string json = File.ReadAllText(file);
                string block = saver ? Block(json, "battery_saver_appearance") : null;
                if (block == null || Regex.IsMatch(block, "\"enabled\"\\s*:\\s*false")) block = Block(json, "desktop_appearance");
                if (block == null) { ShowsWallpaper = true; Tint = WithoutIt; return true; }

                string accent = Regex.Match(block, "\"accent\"\\s*:\\s*\"(\\w+)\"").Groups[1].Value;
                string hex = Regex.Match(block, "\"color\"\\s*:\\s*\"#([0-9a-fA-F]{6,8})\"").Groups[1].Value;
                byte cr = 0, cg = 0, cb = 0, ca = 0;
                if (hex.Length >= 6)
                {
                    cr = Convert.ToByte(hex.Substring(0, 2), 16);
                    cg = Convert.ToByte(hex.Substring(2, 2), 16);
                    cb = Convert.ToByte(hex.Substring(4, 2), 16);
                    ca = hex.Length == 8 ? Convert.ToByte(hex.Substring(6, 2), 16) : (byte)255;
                }
                // "normal" means the plain Windows look, and "opaque" ignores the color's alpha.
                ShowsWallpaper = accent != "normal";
                if (accent == "opaque") ca = 255;
                Tint = Color.FromArgb(ca, cr, cg, cb);
                Line = Regex.IsMatch(block, "\"show_line\"\\s*:\\s*true");
                return true;
            }
            catch (Exception ex) { Log.Write("TranslucentTB settings: " + ex.Message); return false; }
        }

        static string Block(string json, string name)
        {
            var m = Regex.Match(json, "\"" + name + "\"\\s*:\\s*\\{[^}]*\\}");
            return m.Success ? m.Value : null;
        }
    }

    // A plain window just under one of the drawer's cards, showing the desktop's own window through Windows' live
    // thumbnails: Windows composites it, so nothing here runs while it's up, and a closed drawer costs nothing because
    // the thumbnail only exists while it's open. It's a bare Win32 window so moving it never wakes WPF's renderer.
    // Tint is its background color with the thumbnail laid over it at (1 - alpha), so it never has to be redrawn.
    sealed class WallpaperCard
    {
        readonly IntPtr host;
        IntPtr thumb, brush;
        Native.RECT last;
        bool visible;
        Color lastTint;
        bool painted, lastLine;

        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2, DWMWA_BORDER_COLOR = 34;
        const int BorderNone = unchecked((int)0xFFFFFFFE), BorderDefault = unchecked((int)0xFFFFFFFF);
        const uint HasDest = 1, HasSource = 2, HasOpacity = 4, HasVisible = 8, HasClientOnly = 0x10;
        const uint GW_HWNDPREV = 3;
        const int WM_ERASEBKGND = 0x14;
        const string ClassName = "TaskbarDrawerWallpaper";

        static readonly List<IntPtr> all = new List<IntPtr>();
        static readonly Dictionary<IntPtr, WallpaperCard> byWindow = new Dictionary<IntPtr, WallpaperCard>();
        static WndProc proc; // held so the collector leaves it alone
        delegate IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l);

        [StructLayout(LayoutKind.Sequential)]
        struct Props
        {
            public uint Flags;
            public Native.RECT Dest, Source;
            public byte Opacity;
            public int Visible, ClientOnly;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WndClass
        {
            public int Size, Style;
            public WndProc Proc;
            public int ClassExtra, WindowExtra;
            public IntPtr Instance, Icon, Cursor, Background;
            public string Menu, Name;
            public IntPtr SmallIcon;
        }

        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr id);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr id);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr id, ref Props p);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassEx(ref WndClass c);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(int ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProc(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out Native.RECT r);
        [DllImport("user32.dll")] static extern int FillRect(IntPtr dc, ref Native.RECT r, IntPtr brush);
        [DllImport("user32.dll")] static extern bool InvalidateRect(IntPtr h, IntPtr r, bool erase);
        [DllImport("gdi32.dll")] static extern IntPtr CreateSolidBrush(int bgr);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);

        public WallpaperCard()
        {
            IntPtr inst = GetModuleHandle(null);
            if (proc == null)
            {
                proc = Paint;
                var c = new WndClass { Size = Marshal.SizeOf(typeof(WndClass)), Proc = proc, Instance = inst, Name = ClassName };
                RegisterClassEx(ref c);
            }
            host = CreateWindowEx(0x08000080 /* NOACTIVATE | TOOLWINDOW */, ClassName, "", 0x80000000 /* POPUP */, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
            byWindow[host] = this;
            all.Add(host);
            int round = DWMWCP_ROUND;
            DwmSetWindowAttribute(host, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
            Native.ExcludeFromPeek(host);
        }

        static IntPtr Paint(IntPtr h, int msg, IntPtr w, IntPtr l)
        {
            WallpaperCard card;
            if (msg == WM_ERASEBKGND && byWindow.TryGetValue(h, out card) && card.brush != IntPtr.Zero)
            {
                Native.RECT r;
                GetClientRect(h, out r);
                FillRect(w, ref r, card.brush);
                return (IntPtr)1;
            }
            return DefWindowProc(h, msg, w, l);
        }

        public void Hide()
        {
            if (visible) { ShowWindow(host, 0); visible = false; }
            if (thumb != IntPtr.Zero) { DwmUnregisterThumbnail(thumb); thumb = IntPtr.Zero; }
        }

        public void Show(IntPtr drawer, Native.RECT r, Color tint, bool line)
        {
            if (r.Right <= r.Left || r.Bottom <= r.Top) { Hide(); return; }
            if (!painted || tint != lastTint)
            {
                if (brush != IntPtr.Zero) Native.DeleteObject(brush);
                brush = CreateSolidBrush(tint.R | (tint.G << 8) | (tint.B << 16));
                InvalidateRect(host, IntPtr.Zero, true);
            }
            if (!painted || line != lastLine)
            {
                int border = line ? BorderDefault : BorderNone;
                DwmSetWindowAttribute(host, DWMWA_BORDER_COLOR, ref border, 4);
            }

            // Fully opaque hides the wallpaper anyway, so don't keep it composited.
            bool wantThumb = tint.A < 255;
            bool fresh = false;
            if (wantThumb && thumb == IntPtr.Zero)
            {
                IntPtr id, desktopWindow = WallpaperWindow();
                if (desktopWindow != IntPtr.Zero && DwmRegisterThumbnail(host, desktopWindow, out id) == 0) { thumb = id; fresh = true; source = desktopWindow; }
            }
            else if (!wantThumb && thumb != IntPtr.Zero) { DwmUnregisterThumbnail(thumb); thumb = IntPtr.Zero; }

            bool moved = Native.Unminimize(host) || !visible || r.Left != last.Left || r.Top != last.Top || r.Right != last.Right || r.Bottom != last.Bottom;
            Native.RECT desktop;
            if (thumb != IntPtr.Zero && (moved || fresh || tint != lastTint) && Native.GetWindowRect(source, out desktop))
            {
                var p = new Props
                {
                    Flags = HasDest | HasSource | HasOpacity | HasVisible | HasClientOnly,
                    Opacity = (byte)(255 - tint.A), Visible = 1, ClientOnly = 0,
                };
                p.Dest.Right = r.Right - r.Left;
                p.Dest.Bottom = r.Bottom - r.Top;
                p.Source.Left = r.Left - desktop.Left;
                p.Source.Top = r.Top - desktop.Top;
                p.Source.Right = r.Right - desktop.Left;
                p.Source.Bottom = r.Bottom - desktop.Top;
                DwmUpdateThumbnailProperties(thumb, ref p);
            }
            if (!visible) VirtualDesktops.KeepOnCurrent(host);
            IntPtr above = GetWindow(host, GW_HWNDPREV);
            if (moved || (above != drawer && !all.Contains(above)))
                Native.SetWindowPos(host, drawer, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            last = r;
            lastTint = tint;
            lastLine = line;
            painted = true;
            visible = true;
        }

        IntPtr source;

        // Windows 11 24H2 and later keep the wallpaper inside Progman. Earlier, a live wallpaper lives in a separate
        // top-level WorkerW just after the one holding the desktop icons; with none, Progman draws the wallpaper itself.
        static IntPtr WallpaperWindow()
        {
            IntPtr w = IntPtr.Zero;
            while ((w = Native.FindWindowEx(IntPtr.Zero, w, "WorkerW", null)) != IntPtr.Zero)
            {
                if (Native.FindWindowEx(w, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero) continue;
                IntPtr behind = Native.FindWindowEx(IntPtr.Zero, w, "WorkerW", null);
                if (behind != IntPtr.Zero && Native.IsWindowVisible(behind)) return behind;
                break;
            }
            return Native.FindWindow("Progman", null);
        }
    }

    static class TaskbarProbe
    {
        // The taskbar's app buttons. Their class name is Windows' own business, so if there are none by that name the
        // next thing is buttons that carry an app's id.
        public static List<AutomationElement> Buttons(AutomationElement bar)
        {
            var list = bar.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ClassNameProperty, "Taskbar.TaskListButtonAutomationPeer")).Cast<AutomationElement>().ToList();
            if (list.Count > 0) return list;
            return bar.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>().Where(b => (b.Current.AutomationId ?? "").StartsWith("Appid:", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        // Hit-testing doesn't reach into the taskbar's XAML island, so look through its app
        // buttons for the one whose bounds contain the press point.
        public static void Resolve(TaskbarPress d)
        {
            try
            {
                var bar = AutomationElement.FromHandle(d.Taskbar);
                foreach (AutomationElement el in Buttons(bar))
                {
                    Rect r = el.Current.BoundingRectangle;
                    if (r.IsEmpty || !r.Contains(new Point(d.Start.X, d.Start.Y))) continue;
                    d.ButtonName = el.Current.Name ?? "";
                    string id = el.Current.AutomationId ?? "";
                    if (id.StartsWith("Appid: ", StringComparison.OrdinalIgnoreCase)) id = id.Substring(7);
                    d.AppId = id.Length > 0 ? id : null;
                    d.CleanName = CleanName(d.ButtonName);
                    d.Slack = (int)(r.Width * 0.4);
                    break;
                }
            }
            catch (Exception ex) { Log.Write("probe: " + ex.Message); }
            d.Resolved = true;
        }

        static readonly Regex Pinned = new Regex(@"\s+pinned$", RegexOptions.IgnoreCase);
        static readonly Regex Running = new Regex(@"\s+-\s+\d+\s+\D+$");

        public static string CleanName(string n)
        {
            n = Pinned.Replace(n ?? "", "");
            n = Running.Replace(n, "");
            return n.Trim();
        }
    }

    // ------------------------------------------------------------------ icons

    static class ShellIcon
    {
        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(Native.SIZE size, int flags, out IntPtr phbm);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, [In] ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

        const int SIIGBF_BIGGERSIZEOK = 0x1, SIIGBF_ICONONLY = 0x4;

        static readonly Dictionary<string, ImageSource> cache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        public static ImageSource Cached(string path, int px)
        {
            string stamp = "";
            try
            {
                if (File.Exists(path)) stamp = File.GetLastWriteTimeUtc(path).Ticks.ToString();
                string art = ShellOps.ShortcutIconFile(path); // AppGroup rewrites this without touching the .lnk
                if (art != null) stamp += "|" + File.GetLastWriteTimeUtc(art).Ticks;
            }
            catch { }
            string key = path + "|" + px + "|" + stamp;
            ImageSource img;
            if (cache.TryGetValue(key, out img)) return img;
            img = Get(path, px);
            cache[key] = img;
            return img;
        }

        public static ImageSource Get(string path, int px)
        {
            try
            {
                string art = ShellOps.ShortcutIconFile(path);
                var b = art != null ? FromImageFile(art, px) : null;
                if (b == null) b = FromImageFactory(path, px);
                if (b != null) return Resample(b, px);
            }
            catch (Exception ex) { Log.Write("icon " + path + ": " + ex.Message); }
            try
            {
                if (File.Exists(path))
                    using (var ico = System.Drawing.Icon.ExtractAssociatedIcon(path))
                    {
                        var src = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                        src.Freeze();
                        return src;
                    }
            }
            catch { }
            return null;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHDefExtractIcon(string file, int index, uint flags, out IntPtr large, out IntPtr small, uint sizes);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);

        // A specific icon: an image file, or an icon resource inside a .dll / .exe. Null if unreadable.
        public static ImageSource FromFile(string file, int index, int px)
        {
            try
            {
                file = Environment.ExpandEnvironmentVariables(file ?? "");
                if (!File.Exists(file)) return null;
                string key = file + "|" + index + "|" + px + "|" + File.GetLastWriteTimeUtc(file).Ticks;
                ImageSource cached;
                if (cache.TryGetValue(key, out cached)) return cached;

                ImageSource img = null;
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext == ".png" || ext == ".jpg" || ext == ".bmp" || (ext == ".ico" && index == 0))
                {
                    var b = FromImageFile(file, px);
                    if (b != null) img = Resample(b, px);
                }
                else
                {
                    IntPtr large, small;
                    if (SHDefExtractIcon(file, index, 0, out large, out small, (uint)(px | (px << 16))) == 0 && large != IntPtr.Zero)
                    {
                        try { img = Resample(Imaging.CreateBitmapSourceFromHIcon(large, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()), px); }
                        finally
                        {
                            DestroyIcon(large);
                            if (small != IntPtr.Zero) DestroyIcon(small);
                        }
                    }
                }
                cache[key] = img;
                return img;
            }
            catch (Exception ex) { Log.Write("icon " + file + ": " + ex.Message); return null; }
        }

        // The .ico / .png frame drawn for this size, else the next larger one. The shell's icon cache would hand
        // back a small, already-scaled copy, which is what makes AppGroup's detailed grid icons look jagged.
        static BitmapSource FromImageFile(string file, int px)
        {
            try
            {
                using (var ms = new MemoryStream(File.ReadAllBytes(file)))
                {
                    var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    var big = decoder.Frames.Where(f => f.PixelWidth >= px).OrderBy(f => f.PixelWidth).FirstOrDefault();
                    return big ?? decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
                }
            }
            catch (Exception ex) { Log.Write("icon file " + file + ": " + ex.Message); return null; }
        }

        // Scale to exactly px device pixels on the long side (separable Catmull-Rom on premultiplied
        // pixels), so WPF draws the result 1:1 and never resamples it itself.
        static BitmapSource Resample(BitmapSource src, int px)
        {
            int sw = src.PixelWidth, sh = src.PixelHeight;
            int dw = sw >= sh ? px : Math.Max(1, (int)Math.Round((double)px * sw / sh));
            int dh = sh >= sw ? px : Math.Max(1, (int)Math.Round((double)px * sh / sw));
            if (src.Format != PixelFormats.Pbgra32) src = new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
            if (sw == dw && sh == dh) { if (src.CanFreeze) src.Freeze(); return src; }

            var input = new byte[sw * sh * 4];
            src.CopyPixels(input, sw * 4, 0);

            int[] xFrom, yFrom;
            float[][] xW = Kernel(sw, dw, out xFrom), yW = Kernel(sh, dh, out yFrom);
            var rows = new float[dw * sh * 4];
            for (int y = 0; y < sh; y++)
                for (int x = 0; x < dw; x++)
                    for (int c = 0; c < 4; c++)
                    {
                        float sum = 0;
                        float[] w = xW[x];
                        for (int k = 0; k < w.Length; k++) sum += w[k] * input[(y * sw + xFrom[x] + k) * 4 + c];
                        rows[(y * dw + x) * 4 + c] = sum;
                    }

            var output = new byte[dw * dh * 4];
            var v = new float[4];
            for (int y = 0; y < dh; y++)
                for (int x = 0; x < dw; x++)
                {
                    float[] w = yW[y];
                    for (int c = 0; c < 4; c++)
                    {
                        float sum = 0;
                        for (int k = 0; k < w.Length; k++) sum += w[k] * rows[((yFrom[y] + k) * dw + x) * 4 + c];
                        v[c] = sum;
                    }
                    // The kernel overshoots slightly; colour must stay within alpha to remain premultiplied.
                    float alpha = Math.Max(0f, Math.Min(255f, v[3]));
                    int o = (y * dw + x) * 4;
                    for (int c = 0; c < 3; c++) output[o + c] = (byte)(Math.Max(0f, Math.Min(alpha, v[c])) + 0.5f);
                    output[o + 3] = (byte)(alpha + 0.5f);
                }

            var result = BitmapSource.Create(dw, dh, 96, 96, PixelFormats.Pbgra32, null, output, dw * 4);
            result.Freeze();
            return result;
        }

        static float[][] Kernel(int from, int to, out int[] starts)
        {
            double ratio = (double)from / to, stretch = Math.Max(1.0, ratio), radius = 2 * stretch;
            var weights = new float[to][];
            starts = new int[to];
            for (int d = 0; d < to; d++)
            {
                double center = (d + 0.5) * ratio - 0.5;
                int lo = Math.Max(0, (int)Math.Ceiling(center - radius));
                int hi = Math.Min(from - 1, (int)Math.Floor(center + radius));
                var w = new float[hi - lo + 1];
                double total = 0;
                for (int i = lo; i <= hi; i++)
                {
                    double t = Math.Abs(i - center) / stretch;
                    double value = t < 1 ? 1.5 * t * t * t - 2.5 * t * t + 1
                                 : t < 2 ? -0.5 * t * t * t + 2.5 * t * t - 4 * t + 2 : 0;
                    w[i - lo] = (float)value;
                    total += value;
                }
                for (int i = 0; i < w.Length; i++) w[i] = (float)(w[i] / total);
                starts[d] = lo;
                weights[d] = w;
            }
            return weights;
        }

        static BitmapSource FromImageFactory(string path, int px)
        {
            IShellItemImageFactory f;
            Guid iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out f) != 0 || f == null) return null;
            try
            {
                IntPtr hbm;
                var size = new Native.SIZE { cx = px, cy = px };
                if (f.GetImage(size, SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK, out hbm) != 0 || hbm == IntPtr.Zero) return null;
                try { return FromHBitmap(hbm); }
                finally { Native.DeleteObject(hbm); }
            }
            finally { Marshal.ReleaseComObject(f); }
        }

        // Copy the 32-bit premultiplied DIB without losing alpha (CreateBitmapSourceFromHBitmap drops it).
        static BitmapSource FromHBitmap(IntPtr hbm)
        {
            var bm = new Native.BITMAP();
            if (Native.GetObject(hbm, Marshal.SizeOf(typeof(Native.BITMAP)), ref bm) == 0) return null;
            int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
            if (w <= 0 || h <= 0) return null;
            var bi = new Native.BITMAPINFOHEADER();
            bi.biSize = 40; bi.biWidth = w; bi.biHeight = -h; bi.biPlanes = 1; bi.biBitCount = 32;
            var pixels = new byte[w * h * 4];
            IntPtr hdc = Native.GetDC(IntPtr.Zero);
            try { if (Native.GetDIBits(hdc, hbm, 0, (uint)h, pixels, ref bi, 0) == 0) return null; }
            finally { Native.ReleaseDC(IntPtr.Zero, hdc); }

            bool anyAlpha = false;
            for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] != 0) { anyAlpha = true; break; }
            if (!anyAlpha) for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;

            // Some icons come back with straight alpha, despite what the docs imply. Drawn as premultiplied their
            // soft edges add light instead of fading, which reads as a bright outline. A color brighter than its
            // own alpha can't be premultiplied, so that gives it away.
            bool straight = false;
            for (int i = 0; i + 3 < pixels.Length && !straight; i += 4)
                if (pixels[i + 3] < 255 && Math.Max(pixels[i], Math.Max(pixels[i + 1], pixels[i + 2])) > pixels[i + 3]) straight = true;
            if (straight)
                for (int i = 0; i + 3 < pixels.Length; i += 4)
                {
                    int alpha = pixels[i + 3];
                    pixels[i] = (byte)(pixels[i] * alpha / 255);
                    pixels[i + 1] = (byte)(pixels[i + 1] * alpha / 255);
                    pixels[i + 2] = (byte)(pixels[i + 2] * alpha / 255);
                }

            var src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
            src.Freeze();
            return src;
        }
    }

    // ------------------------------------------------------------------ look

    sealed class Palette
    {
        public Brush Background, Border, Text, Accent, MenuBackground, MenuBorder, Separator, SubtleText, TipBackground, TipBorder, TipText;
        public Color Hover, Press, Clear;
        public double ShadowOpacity;

        public static Palette For(bool light)
        {
            var p = new Palette();
            if (light)
            {
                p.Background = Frozen(Color.FromArgb(0xF2, 0xF7, 0xF7, 0xF7));
                p.Border = Frozen(Color.FromArgb(0x1A, 0x00, 0x00, 0x00));
                p.Text = Frozen(Color.FromArgb(0xE6, 0x00, 0x00, 0x00));
                p.Hover = Color.FromArgb(0x12, 0x00, 0x00, 0x00);
                p.Press = Color.FromArgb(0x08, 0x00, 0x00, 0x00);
                p.Clear = Color.FromArgb(0x00, 0x00, 0x00, 0x00);
                p.ShadowOpacity = 0.22;
                p.MenuBackground = Frozen(Color.FromArgb(0xFF, 0xF9, 0xF9, 0xF9));
                p.MenuBorder = Frozen(Color.FromArgb(0x1F, 0x00, 0x00, 0x00));
                p.Separator = Frozen(Color.FromArgb(0x14, 0x00, 0x00, 0x00));
                p.SubtleText = Frozen(Color.FromArgb(0x9E, 0x00, 0x00, 0x00));
                p.TipBackground = Frozen(Color.FromRgb(0xF3, 0xF3, 0xF3));
                p.TipBorder = Frozen(Color.FromRgb(0xD9, 0xD9, 0xD9));
                p.TipText = Frozen(Color.FromRgb(0x1A, 0x1A, 0x1A));
            }
            else
            {
                p.Background = Frozen(Color.FromArgb(0xF2, 0x20, 0x20, 0x20));
                p.Border = Frozen(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
                p.Text = Frozen(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF));
                p.Hover = Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF);
                p.Press = Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF);
                p.Clear = Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF);
                p.ShadowOpacity = 0.45;
                p.MenuBackground = Frozen(Color.FromArgb(0xFF, 0x2C, 0x2C, 0x2C));
                p.MenuBorder = Frozen(Color.FromArgb(0x33, 0x00, 0x00, 0x00));
                p.Separator = Frozen(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
                p.SubtleText = Frozen(Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF));
                // Sampled from the native taskbar tooltip.
                p.TipBackground = Frozen(Color.FromRgb(0x2A, 0x2F, 0x33));
                p.TipBorder = Frozen(Color.FromRgb(0x16, 0x16, 0x16));
                p.TipText = Frozen(Colors.White);
            }
            p.Accent = Frozen(AccentColor(light));
            return p;
        }

        static Color AccentColor(bool light)
        {
            try
            {
                // Windows keeps a palette of accent shades; dark mode uses a lighter one, like the taskbar does.
                var bytes = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", "AccentPalette", null) as byte[];
                if (bytes != null && bytes.Length >= 32)
                {
                    int i = (light ? 4 : 1) * 4;
                    return Color.FromRgb(bytes[i], bytes[i + 1], bytes[i + 2]);
                }
                object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null);
                if (v is int)
                {
                    int c = (int)v;
                    return Color.FromRgb((byte)(c & 0xFF), (byte)((c >> 8) & 0xFF), (byte)((c >> 16) & 0xFF));
                }
            }
            catch { }
            return Color.FromRgb(0x4C, 0xC2, 0xFF);
        }

        static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    }

    // Windows' live picture of another window, drawn over part of one of ours.
    static class LiveThumbnail
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Props { public uint Flags; public Native.RECT Dest, Source; public byte Opacity; public int Visible, ClientOnly; }
        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr id);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr id);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr id, ref Props p);
        [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr id, out Native.SIZE size);

        public static IntPtr Of(IntPtr window, IntPtr on)
        {
            IntPtr id;
            return DwmRegisterThumbnail(on, window, out id) == 0 ? id : IntPtr.Zero;
        }

        public static Size SizeOf(IntPtr id)
        {
            Native.SIZE z;
            return DwmQueryThumbnailSourceSize(id, out z) == 0 && z.cx > 0 && z.cy > 0 ? new Size(z.cx, z.cy) : new Size(16, 10);
        }

        // As large as fits in the middle of a place, given in pixels of our window.
        public static void Fit(IntPtr id, Rect place)
        {
            Size size = SizeOf(id);
            double k = Math.Min(1, Math.Min(place.Width / size.Width, place.Height / size.Height));
            double w = size.Width * k, h = size.Height * k, x = place.X + (place.Width - w) / 2, y = place.Y + (place.Height - h) / 2;
            var p = new Props { Flags = 1 | 8, Visible = 1 };
            p.Dest.Left = (int)Math.Round(x); p.Dest.Top = (int)Math.Round(y);
            p.Dest.Right = (int)Math.Round(x + w); p.Dest.Bottom = (int)Math.Round(y + h);
            DwmUpdateThumbnailProperties(id, ref p);
        }

        public static void Drop(IntPtr id) { DwmUnregisterThumbnail(id); }
    }

    // The drawer's own window preview, which takes the place of Windows' once Windows has closed it: the same windows,
    // live, in the same spot. See DrawerWindow.KeepPreview.
    sealed class KeptPreview : Window
    {
        const double Inset = 8, TitleHeight = 32, NarrowestItem = 90;
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);

        readonly Canvas canvas = new Canvas();
        readonly List<IntPtr> thumbnails = new List<IntPtr>();
        readonly Action<IntPtr> open, close;
        IntPtr h;

        public KeptPreview(Action<IntPtr> open, Action<IntPtr> close)
        {
            this.open = open;
            this.close = close;
            Title = "TaskbarDrawer preview";
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; // not see-through: live thumbnails don't draw on one that is
            ShowInTaskbar = false; ShowActivated = false; Topmost = true; Focusable = false;
            Left = -20000; Top = -20000; Width = 100; Height = 100;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            UseLayoutRounding = true;
            Content = canvas;
            SourceInitialized += (o, e) =>
            {
                h = new WindowInteropHelper(this).Handle;
                int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                Native.SetWindowLong(h, Native.GWL_EXSTYLE, ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
                int round = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(h, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, 4);
                Native.ExcludeFromPeek(h);
                Native.KeepUnminimized(HwndSource.FromHwnd(h));
                HwndSource.FromHwnd(h).AddHook((IntPtr w, int msg, IntPtr a, IntPtr b, ref bool handled) =>
                {
                    if (msg != Native.WM_MOUSEACTIVATE) return IntPtr.Zero;
                    handled = true;
                    return (IntPtr)Native.MA_NOACTIVATE;
                });
            };
        }

        // r is in screen pixels. It starts out behind Windows' own preview, so there's nothing to see until that closes.
        public void ShowAt(Native.RECT r, double scale, List<IntPtr> windows, ImageSource icon, Palette p, IntPtr behind)
        {
            DropThumbnails();
            canvas.Children.Clear();
            Background = p.MenuBackground;
            Show();
            for (int i = 0; i < 2; i++) // twice: arriving on another monitor rescales it
                Native.SetWindowPos(h, behind != IntPtr.Zero ? behind : Native.HWND_TOPMOST, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);

            double width = (r.Right - r.Left) / scale - 2 * Inset, height = (r.Bottom - r.Top) / scale - 2 * Inset;
            bool list = width / windows.Count < NarrowestItem; // Windows lists them by name too when there are this many
            var shapes = new List<double>();
            foreach (IntPtr w in windows)
            {
                IntPtr id = list ? IntPtr.Zero : LiveThumbnail.Of(w, h);
                if (id != IntPtr.Zero) thumbnails.Add(id);
                Size size = id != IntPtr.Zero ? LiveThumbnail.SizeOf(id) : new Size(16, 10);
                shapes.Add(Math.Max(0.6, Math.Min(2, size.Width / size.Height)));
                if (!list) ids[w] = id;
            }
            double x = Inset, y = Inset, total = shapes.Sum(), row = Math.Min(TitleHeight + 4, height / windows.Count);
            for (int i = 0; i < windows.Count; i++)
            {
                double itemWidth = list ? width : width * shapes[i] / total, itemHeight = list ? row : height;
                Item(windows[i], x, y, itemWidth, itemHeight, list ? row : TitleHeight, icon, p);
                IntPtr id;
                if (!list && ids.TryGetValue(windows[i], out id) && id != IntPtr.Zero)
                    LiveThumbnail.Fit(id, new Rect((x + 4) * scale, (y + TitleHeight) * scale, Math.Max(1, (itemWidth - 8) * scale), Math.Max(1, (itemHeight - TitleHeight - 4) * scale)));
                if (list) y += row; else x += itemWidth;
            }
            ids.Clear();
        }

        readonly Dictionary<IntPtr, IntPtr> ids = new Dictionary<IntPtr, IntPtr>();

        void Item(IntPtr window, double x, double y, double w, double height, double titleHeight, ImageSource icon, Palette p)
        {
            var text = new StringBuilder(300);
            Native.GetWindowTextW(window, text, text.Capacity);

            var title = new Grid { Height = titleHeight, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 0, 0) };
            title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (icon != null)
            {
                var img = new Image { Source = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0) };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                title.Children.Add(img);
            }
            var name = new TextBlock { Text = text.ToString(), FontSize = 12, Foreground = p.Text, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(name, 1);
            title.Children.Add(name);

            var cross = new Border
            {
                Width = titleHeight, Background = Brushes.Transparent, CornerRadius = new CornerRadius(4), Visibility = Visibility.Hidden,
                Child = new TextBlock { Text = "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10, Foreground = p.Text,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            cross.MouseEnter += (o, e) => { cross.Background = new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C)); ((TextBlock)cross.Child).Foreground = Brushes.White; };
            cross.MouseLeave += (o, e) => { cross.Background = Brushes.Transparent; ((TextBlock)cross.Child).Foreground = p.Text; };
            cross.MouseLeftButtonUp += (o, e) => { e.Handled = true; close(window); };
            Grid.SetColumn(cross, 2);
            title.Children.Add(cross);

            var fill = new SolidColorBrush(p.Clear);
            var item = new Border { Width = Math.Max(1, w), Height = Math.Max(1, height), CornerRadius = new CornerRadius(4), Background = fill, Child = title };
            item.MouseEnter += (o, e) => { fill.Color = p.Hover; cross.Visibility = Visibility.Visible; };
            item.MouseLeave += (o, e) => { fill.Color = p.Clear; cross.Visibility = Visibility.Hidden; };
            item.MouseLeftButtonUp += (o, e) => open(window);
            item.MouseDown += (o, e) => { if (e.ChangedButton == MouseButton.Middle) { e.Handled = true; close(window); } };
            Canvas.SetLeft(item, x);
            Canvas.SetTop(item, y);
            canvas.Children.Add(item);
        }

        void DropThumbnails()
        {
            foreach (IntPtr id in thumbnails) LiveThumbnail.Drop(id);
            thumbnails.Clear();
        }

        public void PutAway()
        {
            DropThumbnails();
            Hide();
        }
    }

    // Icon that follows the cursor while an app is dragged up out of the taskbar.
    sealed class Ghost : Window
    {
        IntPtr h;
        readonly Border card;
        readonly ScaleTransform scale = new ScaleTransform(0.7, 0.7);
        bool dismissed, closed;

        public Ghost(ImageSource icon, int size, Palette p)
        {
            WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
            ShowInTaskbar = false; ShowActivated = false; Topmost = true; Focusable = false; IsHitTestVisible = false;
            SizeToContent = SizeToContent.WidthAndHeight; Left = -20000; Top = -20000;
            FrameworkElement body;
            if (icon != null)
            {
                var img = new Image { Source = icon, Width = size, Height = size };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                body = img;
            }
            else body = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(6), Background = p.Accent };
            card = new Border
            {
                Child = body, Padding = new Thickness(Math.Round(size * 0.3)), Margin = new Thickness(16),
                CornerRadius = new CornerRadius(8), Background = p.Background, BorderBrush = p.Border, BorderThickness = new Thickness(1),
                Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Direction = 270, Opacity = p.ShadowOpacity + 0.1 },
                Opacity = 0, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = scale,
            };
            Content = card;
            SourceInitialized += (o, e) =>
            {
                h = new WindowInteropHelper(this).Handle;
                int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                Native.SetWindowLong(h, Native.GWL_EXSTYLE, ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT);
            };
            Loaded += (o, e) =>
            {
                if (dismissed) return; // released before it finished appearing; don't undo the fade-out
                var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 };
                card.BeginAnimation(OpacityProperty, new DoubleAnimation(0.92, TimeSpan.FromMilliseconds(140)));
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
            };
        }

        public void MoveTo(Native.POINT p)
        {
            if (h == IntPtr.Zero) return;
            Native.RECT r;
            if (!Native.GetWindowRect(h, out r)) return;
            Native.SetWindowPos(h, Native.HWND_TOPMOST, p.X - (r.Right - r.Left) / 2, p.Y - (r.Bottom - r.Top) / 2, 0, 0,
                Native.SWP_NOACTIVATE | Native.SWP_NOSIZE);
        }

        public void Dismiss(bool accepted)
        {
            if (dismissed) return;
            dismissed = true;
            Closed += (o, e) => closed = true;
            Action finish = () => { if (!closed) { closed = true; Close(); } };
            var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(accepted ? 90 : 160));
            a.Completed += (o, e) => finish();
            card.BeginAnimation(OpacityProperty, a);
            // The animation is only cosmetic: the window goes away even if it never gets to finish.
            var backstop = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            backstop.Tick += (o, e) => { backstop.Stop(); finish(); };
            backstop.Start();
            double to = accepted ? 0.6 : 0.85;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(160)));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(160)));
        }
    }

    sealed class MenuEntry
    {
        public string Glyph, Text;
        public ImageSource Image;
        public Action Run;
        public bool IsLine, IsHeader;
        public static MenuEntry Line() { return new MenuEntry { IsLine = true }; }
        public static MenuEntry Header(string text) { return new MenuEntry { IsHeader = true, Text = text }; }
    }

    // A Windows 11 style context menu (rounded, shadowed, icon column) in a non-activating window,
    // so it never steals focus. It closes on any click outside it, Esc, or after a choice.
    sealed class FlyoutMenu : Window
    {
        const double Margin_ = 24; // transparent room for the shadow, in DIPs
        IntPtr h;
        readonly Border card;
        readonly TranslateTransform lift = new TranslateTransform();
        readonly DispatcherTimer watch;
        readonly Palette P;
        readonly int frameRate;
        bool prevButton = true, closing, liftUp;
        public event Action Dismissed;

        public FlyoutMenu(IList<MenuEntry> entries, Palette p, int frameRate)
        {
            P = p;
            this.frameRate = frameRate;
            WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
            ShowInTaskbar = false; ShowActivated = false; Topmost = true; Focusable = false; ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight; Left = -20000; Top = -20000;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            UseLayoutRounding = true;

            var stack = new StackPanel();
            foreach (var e in entries)
            {
                if (e.IsLine) stack.Children.Add(new Border { Height = 1, Margin = new Thickness(-4, 2, -4, 3), Background = p.Separator });
                else if (e.IsHeader) stack.Children.Add(new TextBlock { Text = e.Text, FontSize = 12, Foreground = p.SubtleText, Height = 30, Padding = new Thickness(12, 7, 12, 0), TextTrimming = TextTrimming.CharacterEllipsis });
                else stack.Children.Add(Row(e));
            }
            card = new Border
            {
                Child = stack,
                Padding = new Thickness(4),
                Width = 294, // same as the taskbar's menu
                CornerRadius = new CornerRadius(8),
                Background = p.MenuBackground,
                BorderBrush = p.MenuBorder,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(Margin_),
                Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Direction = 270, Opacity = p.ShadowOpacity + 0.05 },
                Opacity = 0,
                RenderTransform = lift,
                CacheMode = new BitmapCache { EnableClearType = false, SnapsToDevicePixels = true },
            };
            Content = card;

            SourceInitialized += (o, e) =>
            {
                h = new WindowInteropHelper(this).Handle;
                int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                Native.SetWindowLong(h, Native.GWL_EXSTYLE, (ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE) & ~Native.WS_EX_APPWINDOW);
                Native.ExcludeFromPeek(h);
                HwndSource.FromHwnd(h).AddHook((IntPtr hw, int msg, IntPtr w, IntPtr l, ref bool handled) =>
                {
                    if (msg == Native.WM_MOUSEACTIVATE) { handled = true; return (IntPtr)Native.MA_NOACTIVATE; }
                    return IntPtr.Zero;
                });
            };

            watch = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(25) };
            watch.Tick += (o, e) => Watch();
        }

        FrameworkElement Row(MenuEntry e)
        {
            FrameworkElement icon;
            if (e.Image != null)
            {
                var img = new Image { Source = e.Image, Width = 16, Height = 16 };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                icon = img;
            }
            else
            {
                icon = new TextBlock
                {
                    Text = e.Glyph ?? "", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 16, Foreground = P.Text, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
            }
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            icon.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(icon);
            var text = new TextBlock { Text = e.Text, FontSize = 14, Foreground = P.Text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            var fill = new SolidColorBrush(P.Clear);
            var row = new Border
            {
                Child = grid, Height = 32, Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(4), Background = fill,
            };
            Action<Color, int> to = (c, ms) =>
            {
                var a = new ColorAnimation(c, TimeSpan.FromMilliseconds(ms));
                Timeline.SetDesiredFrameRate(a, frameRate);
                fill.BeginAnimation(SolidColorBrush.ColorProperty, a);
            };
            row.MouseEnter += (o, a) => to(P.Hover, 80);
            row.MouseLeave += (o, a) => to(P.Clear, 140);
            row.MouseLeftButtonDown += (o, a) => { to(P.Press, 60); a.Handled = true; };
            row.MouseLeftButtonUp += (o, a) =>
            {
                a.Handled = true;
                Dismiss();
                if (e.Run != null)
                    Dispatcher.BeginInvoke(new Action(() => { try { e.Run(); } catch (Exception ex) { Log.Write(ex); } }));
            };
            row.MouseRightButtonUp += (o, a) => a.Handled = true;
            return row;
        }

        // x: horizontal center in screen px; edgeY: the bar edge to sit against; above: open upward.
        public void Open(double x, double edgeY, bool above)
        {
            liftUp = above;
            Show();
            // Move onto the right monitor first so the size reflects its DPI, then measure.
            Native.SetWindowPos(h, Native.HWND_TOPMOST, (int)x, (int)edgeY, 0, 0, Native.SWP_NOACTIVATE | Native.SWP_NOSIZE);
            UpdateLayout();
            Native.RECT r;
            Native.GetWindowRect(h, out r);
            int w = r.Right - r.Left, hh = r.Bottom - r.Top;
            double sc = Native.DpiOfWindow(h) / 96.0;
            int margin = (int)Math.Round(Margin_ * sc), gap = (int)Math.Round(13 * sc);

            int left = (int)x - w / 2;
            int top = above ? (int)edgeY - hh + margin - gap : (int)edgeY - margin + gap;

            // Keep the card itself inside the monitor's work area.
            var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            if (Native.GetMonitorInfo(Native.MonitorFromWindow(h, Native.MONITOR_DEFAULTTONEAREST), ref mi))
            {
                var wa = mi.rcMonitor;
                left = Math.Max(wa.Left - margin + gap, Math.Min(left, wa.Right - w + margin - gap));
                top = Math.Max(wa.Top - margin + gap, Math.Min(top, wa.Bottom - hh + margin - gap));
            }
            Native.SetWindowPos(h, Native.HWND_TOPMOST, left, top, 0, 0, Native.SWP_NOACTIVATE | Native.SWP_NOSIZE);

            // Rise (or drop) into place with a fade, the way Windows 11 menus do.
            lift.Y = above ? 10 : -10;
            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 6 };
            var slide = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease };
            var fade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(120));
            Timeline.SetDesiredFrameRate(slide, frameRate);
            Timeline.SetDesiredFrameRate(fade, frameRate);
            lift.BeginAnimation(TranslateTransform.YProperty, slide);
            card.BeginAnimation(OpacityProperty, fade);

            prevButton = AnyButton();
            watch.Start();
        }

        static bool AnyButton()
        {
            return Native.Down(Native.VK_LBUTTON) || Native.Down(Native.VK_RBUTTON) || Native.Down(Native.VK_MBUTTON);
        }

        void Watch()
        {
            if (Native.Down(Native.VK_ESCAPE)) { Dismiss(); return; }
            bool b = AnyButton();
            bool fresh = b && !prevButton;
            prevButton = b;
            if (!fresh) return;
            Native.POINT p;
            if (!Native.GetCursorPos(out p)) return;
            Point a = card.PointToScreen(new Point(0, 0));
            Point z = card.PointToScreen(new Point(card.ActualWidth, card.ActualHeight));
            if (p.X < a.X || p.X > z.X || p.Y < a.Y || p.Y > z.Y) Dismiss();
        }

        public void Dismiss()
        {
            if (closing) return;
            closing = true;
            watch.Stop();
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(90));
            fade.Completed += (o, e) => Close();
            card.BeginAnimation(OpacityProperty, fade);
            lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(liftUp ? 4 : -4, TimeSpan.FromMilliseconds(90)));
            var d = Dismissed;
            if (d != null) d();
        }
    }

    // ------------------------------------------------------------------ the drawer

    sealed class DrawerWindow : Window
    {
        const int PollMs = 30;
        const int IdlePollMs = 100;  // closed, with the cursor off the taskbar: only waiting for it to arrive
        const double Pad = 18;        // room around the panel for its shadow, in DIPs
        const double DragStartDip = 6; // movement before a press becomes a drag
        const int WelcomeMs = 10000;
        const int MinIcons = 3;        // never narrower than this many icons, so an almost empty drawer has room to drop more into
        const double CardInset = 5;    // card padding + border around the icons

        Settings S;
        Palette P;
        Palette C; // for what's on the cards: see Rebuild
        IntPtr hwnd;
        readonly Border panel;
        readonly WrapPanel wrap;
        readonly Canvas overlay;
        readonly Grid content;
        readonly Canvas cards;
        readonly Border leftCard, rightCard;
        readonly System.Windows.Shapes.Rectangle marker;
        readonly TextBlock emptyText, dropHint;
        readonly Canvas emptySpots;
        readonly TranslateTransform slide = new TranslateTransform();
        readonly DropShadowEffect shadow;
        readonly DispatcherTimer poll, reloadTimer;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        List<DrawerItem> items = new List<DrawerItem>();
        string signature = "";
        int frameRate = 60;

        bool shown, suppressed, prevButton, menuOpen, dirty = true, settingsChanged;
        bool lightTheme, atTop, markerVisible, dropHelperIn, dropImageRefused;
        string alignment = "center";
        IntPtr currentTaskbar;
        long hoverStart = -1, lastInside, previewUntil;
        Native.RECT hot;
        int winX;
        string lastTrace;
        int animGen;

        // dragging
        Tile pressTile;
        Point pressPoint;
        DrawerItem dragItem;            // a drawer item being dragged (OLE drag in progress)
        TaskbarPress tbPress;           // a press on a taskbar button that may become a drag
        Ghost ghost;
        FlyoutMenu menu;

        public DrawerWindow(Settings s)
        {
            S = s;
            Title = "TaskbarDrawer";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            Focusable = false;
            Left = 0; Top = 0; Width = 1; Height = 1;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            UseLayoutRounding = true;

            wrap = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(CardInset) };
            emptyText = new TextBlock
            {
                Text = "Drag apps here from the taskbar, Start or Explorer  ·  right-click for options",
                Margin = new Thickness(14, 10, 14, 10),
                FontSize = 12,
                Visibility = Visibility.Collapsed,
            };
            emptySpots = new Canvas { IsHitTestVisible = false, Margin = new Thickness(CardInset) };
            dropHint = new TextBlock { Text = "Drag apps here", FontSize = 12, Padding = new Thickness(8, 0, 10, 0) };
            marker = new System.Windows.Shapes.Rectangle { Width = 3, RadiusX = 1.5, RadiusY = 1.5, Opacity = 0, IsHitTestVisible = false };
            overlay = new Canvas { IsHitTestVisible = false };
            overlay.Children.Add(marker);
            // The bar's background is drawn as two cards so it can break apart around a window preview;
            // normally they render as one seamless card.
            leftCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), SnapsToDevicePixels = true };
            rightCard = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), SnapsToDevicePixels = true, Visibility = Visibility.Collapsed };
            cards = new Canvas { IsHitTestVisible = true };
            cards.Children.Add(leftCard);
            cards.Children.Add(rightCard);
            content = new Grid();
            content.Children.Add(cards);
            content.Children.Add(emptySpots);
            content.Children.Add(wrap);
            content.Children.Add(emptyText);
            content.Children.Add(overlay);

            shadow = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Direction = 270, Color = Colors.Black, Opacity = 0.4 };
            panel = new Border
            {
                Margin = new Thickness(Pad),
                Child = content,
                RenderTransform = slide,
                Effect = shadow,
                Visibility = Visibility.Hidden,
                Opacity = 0,
                AllowDrop = true,
                // Animate a GPU-cached bitmap of the panel instead of re-rendering it every frame.
                CacheMode = new BitmapCache { EnableClearType = false, SnapsToDevicePixels = true },
            };
            panel.MouseRightButtonUp += (o, e) => { OpenMenu(null); e.Handled = true; };
            panel.MouseLeftButtonDown += (o, e) => { if (menu != null) menu.Dismiss(); };
            panel.DragEnter += OnDragEnter;
            panel.DragOver += OnDragOver;
            panel.DragLeave += OnDragLeave;
            panel.Drop += OnDrop;

            var root = new Grid { ClipToBounds = true };
            root.Children.Add(panel);
            Content = root;

            SourceInitialized += (o, e) =>
            {
                hwnd = new WindowInteropHelper(this).Handle;
                int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                ex = (ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE) & ~Native.WS_EX_APPWINDOW;
                Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, ex);
                Native.ExcludeFromPeek(hwnd); // stay visible while a preview thumbnail peeks at a window
                HwndSource.FromHwnd(hwnd).AddHook(WndProc);
                Native.KeepUnminimized(HwndSource.FromHwnd(hwnd));
            };

            PhysicalMouse.Took = d => Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => { if (tbPress == d && !d.Active) BeginTaskbarDrag(d); }));

            poll = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(PollMs) };
            poll.Tick += (o, e) => { try { Tick(); } catch (Exception ex) { Log.Write(ex); } };

            reloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            reloadTimer.Tick += (o, e) => { reloadTimer.Stop(); Reload(); };
        }

        public void Start(int previewSeconds, bool previewMenu, bool previewSplit, bool previewGroup)
        {
            Show();
            frameRate = Native.RefreshRate();
            try { tray = new TrayIcon(ShowTrayMenu); } catch (Exception ex) { Log.Write(ex); }
            if (!Program.Basic) pings = new NotificationPings(S.BaseDir, Dispatcher, items ?? ItemSource.Enumerate(S), OnPings, OnStartSpots);
            pingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            pingTimer.Tick += (o, e) => { foreach (var b in startBadges.Values) b.KeepOnTop(); };
            Watch();
            if (Settings.Stale) RetrySettings();
            poll.Start();
            if (previewSeconds > 0)
            {
                IntPtr tb = Native.FindWindow("Shell_TrayWnd", null);
                if (tb != IntPtr.Zero)
                {
                    previewUntil = clock.ElapsedMilliseconds + previewSeconds * 1000L;
                    ShowOn(tb);
                    if (previewGroup)
                    {
                        var tg = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
                        tg.Tick += (o, e) => { tg.Stop(); var g = Tiles().FirstOrDefault(x => x.Item.IsAppGroup); if (g != null) Launch(g.Item, g); };
                        tg.Start();
                    }
                    if (previewSplit)
                    {
                        // Test: split around a fake 1-window preview at the screen center, then close it.
                        var t1 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Program.PreviewSplitDelayMs) };
                        t1.Tick += (o, e) =>
                        {
                            t1.Stop();
                            Native.RECT tr; Native.GetWindowRect(tb, out tr);
                            double sc = Native.DpiOfWindow(hwnd) / 96.0, cx = (tr.Left + tr.Right) / 2.0, half = 95 * sc;
                            OpenSplit(cx - half, cx + half, tr.Top - 220 * sc, false);
                            var t2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
                            t2.Tick += (o2, e2) => { t2.Stop(); ClosePreview("test"); };
                            t2.Start();
                        };
                        t1.Start();
                    }
                    if (previewMenu)
                    {
                        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
                        t.Tick += (o, e) =>
                        {
                            t.Stop();
                            OpenMenu(Tiles().FirstOrDefault(x => Program.PreviewMenuName == null ||
                                string.Equals(x.Item.Name, Program.PreviewMenuName, StringComparison.OrdinalIgnoreCase)));
                        };
                        t.Start();
                    }
                }
            }
        }

        // Just installed: open by itself for a while, so running it visibly does something and shows where the drawer is.
        public void Welcome()
        {
            IntPtr tb = Native.FindWindow("Shell_TrayWnd", null);
            if (tb == IntPtr.Zero) return;
            ShowOn(tb);
            lastInside = clock.ElapsedMilliseconds + WelcomeMs;
        }

        IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == Native.WM_MOUSEACTIVATE) { handled = true; return (IntPtr)Native.MA_NOACTIVATE; }
            if (msg == Native.WM_DISPLAYCHANGE) { Dispatcher.BeginInvoke(new Action(() => HidePanel(true, "display change"))); }
            return IntPtr.Zero;
        }

        // Icons are rendered for the drawer's current monitor, one source pixel per device pixel.
        long lookAt;
        double iconScale = 1;
        int IconPx { get { return (int)Math.Round(S.IconSize * iconScale); } }

        // -------------------------------------------------------------- hover logic

        const int NativeMenuWaitMs = 1500; // how long a right-click may take to bring up its menu
        bool wasOverTaskbar, nativeMenuPressed;
        long nativeMenuAt = -1;
        IntPtr nativeMenu;
        Native.RECT nativeMenuRect;

        void Tick()
        {
            long now = clock.ElapsedMilliseconds;
            if (shown && S.WallpaperBackground && now - lookAt > 1000)
            {
                lookAt = now;
                if (look.Refresh(S.WallpaperAuto) && !menuOpen && pressTile == null && dragItem == null) Relayout(null);
            }
            if (shown && WallpaperOn) SyncWallpaper(); // anything putting the drawer back on top leaves these behind
            if (now < previewUntil) return;

            Native.POINT p;
            if (!Native.GetCursorPos(out p)) return; // secure desktop, lock screen, etc.

            IntPtr at = Native.WindowFromPoint(p);
            IntPtr rootWnd = at == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(at, Native.GA_ROOT);
            bool overTaskbar = rootWnd != IntPtr.Zero && IsTaskbar(rootWnd) && !IsVertical(rootWnd);
            bool overDrawer = shown && (rootWnd == hwnd || hot.Contains(p));
            if (overTaskbar)
            {
                if (!wasOverTaskbar) buttonsAt = -10000; // apps may have come and gone since the last look
                RefreshButtons(rootWnd, now);
            }
            wasOverTaskbar = overTaskbar;
            bool overApps = !paused && overTaskbar && OverApps(rootWnd, p);

            bool button = Native.Down(Native.VK_LBUTTON) || Native.Down(Native.VK_RBUTTON) || Native.Down(Native.VK_MBUTTON);

            // The drag image over the drawer belongs to us until told otherwise, and that word doesn't always
            // come (a fast exit, the drawer hiding mid-drag). Left alone it would stay on screen for good.
            if (dropHelperIn && (!button || rootWnd != hwnd))
            {
                Trace.Write("drag image released: button=" + button + " root=" + Native.ClassOf(rootWnd));
                EndDropImage();
                HideMarker();
            }
            // Same for the taskbar drag's ghost: it can't outlive the press.
            if (ghost != null && (tbPress == null || !tbPress.Active)) AbandonGhost();

            bool freshPress = button && !prevButton;
            prevButton = button;

            // A press on a taskbar app that is dragged up past the taskbar becomes a move into the drawer.
            if (tbPress != null)
            {
                var d = tbPress;
                if (d.Returning) return; // the cursor is away for a moment; nothing it says now means anything
                if (d.NativeEnded && (p.X != d.LastCursor.X || p.Y != d.LastCursor.Y))
                {
                    // Windows can drop a hook it finds too slow. The cursor moving without it hearing means
                    // nothing will ever report the release, so end here rather than leave the ghost attached.
                    if (Environment.TickCount - PhysicalMouse.LastEvent > 1000) { Log.Write("mouse hook went quiet; ending drag"); PhysicalMouse.LeftHeld = false; }
                    d.LastCursor = p;
                }
                if (d.NativeEnded ? !PhysicalMouse.LeftHeld : !Native.Down(Native.VK_LBUTTON))
                {
                    tbPress = null;
                    PhysicalMouse.Stop();
                    if (d.Active) { EndTaskbarDrag(d, p); return; }
                }
                else if (!d.Active && d.Crossed(p)) BeginTaskbarDrag(d); // already that far when its name was found
                if (tbPress != null && tbPress.Active) return;
            }

            // A fresh click on the taskbar (launching an app, opening Start…) dismisses the drawer
            // until the cursor leaves. A button already held when arriving (a drag) does not.
            // A right-click on an app while the drawer is up opens that app's menu over the drawer instead.
            bool rightPress = freshPress && Native.Down(Native.VK_RBUTTON) && !Native.Down(Native.VK_LBUTTON);
            if (rightPress && overApps && shown)
            {
                nativeMenuAt = now;
                nativeMenu = IntPtr.Zero;
                nativeMenuPressed = false;
            }
            else if (freshPress && overTaskbar)
            {
                suppressed = true;
                if (overApps && Native.Down(Native.VK_LBUTTON))
                {
                    pressPending = true;
                    appPressAt = now;
                    pressReleasedAt = -1;
                    pressForeground = Native.GetForegroundWindow();
                }
                if (S.DragFromTaskbar && !paused && Native.Down(Native.VK_LBUTTON) && dragItem == null)
                {
                    var d = new TaskbarPress { Start = p, Taskbar = rootWnd };
                    d.Measure();
                    tbPress = d;
                    if (!PhysicalMouse.Start(d)) Log.Write("no mouse hook: the taskbar's own drag will keep running");
                    ThreadPool.QueueUserWorkItem(_ => TaskbarProbe.Resolve(d));
                }
            }
            if (!overApps && !overDrawer) suppressed = false;

            if (freshPress && overTaskbar) { Trace.Write("press on taskbar"); if (!pressPending) PreviewPressed(p); }
            TrackNativeMenu(p, freshPress, rightPress && overApps, now);
            TrackHeldPreview(overTaskbar ? rootWnd : currentTaskbar, p, overApps, overDrawer, now);
            bool blocked = suppressed || (ShellFlyoutOpen() && nativeMenuAt < 0 && !previewHeld);

            if (overApps && !blocked)
            {
                // The cursor got here some time during the last interval; a slow one shouldn't add to the hover delay.
                if (hoverStart < 0) hoverStart = now - Math.Max(0, (long)poll.Interval.TotalMilliseconds - PollMs);
                if ((!shown || currentTaskbar != rootWnd) && now - hoverStart >= S.HoverDelayMs) ShowOn(rootWnd);
                lastInside = now;
            }
            else
            {
                hoverStart = -1;
                if (overDrawer) lastInside = now;
            }

            if (Trace.On)
            {
                string st = "state cls=" + (rootWnd == IntPtr.Zero ? "-" : Native.ClassOf(rootWnd)) + " shown=" + shown + " overTb=" + overTaskbar + " overDrawer=" + overDrawer + " blocked=" + blocked + " supp=" + suppressed + " preview=" + previewOn + " fg=" + Native.ClassOf(Native.GetForegroundWindow());
                if (st != lastTrace) { lastTrace = st; Trace.Write(st + " @" + p.X + "," + p.Y); }
            }
            UpdatePreview(p, overTaskbar ? rootWnd : IntPtr.Zero, now);
            KeepPreview(p, overTaskbar, overDrawer && !overTaskbar, now);
            if (previewOn && previewZone.Contains(p)) { overDrawer = true; lastInside = now; }
            if (previewHeld) lastInside = now;

            if (shown && !menuOpen && pressTile == null && nativeMenuAt < 0 && !previewHeld)
            {
                bool leave = !overApps && !overDrawer && now - lastInside >= S.HideDelayMs;
                bool yield = blocked && !overDrawer && dragItem == null && !pressPending;
                if (leave || yield) HidePanel(false, leave ? "cursor left" : "blocked (suppressed/flyout)");
            }
        }

        // Clicking an app with several windows holds its previews open, and they take the foreground. The drawer
        // stays and stays parted until they go. Nothing says which way a click went until after it, so the drawer
        // waits to see: a preview taking the foreground, another window taking it, or PressDecideMs passing.
        const int PressDecideMs = 350;
        const int HeldAfterPressMs = 1500;  // how long after a click the preview taking the foreground is its doing
        bool pressPending, previewHeld;
        long appPressAt = -10000, pressReleasedAt = -1;
        IntPtr pressForeground;

        void TrackHeldPreview(IntPtr taskbar, Native.POINT p, bool overApps, bool overDrawer, long now)
        {
            IntPtr fg = Native.GetForegroundWindow();
            IntPtr host = Native.PreviewHost(taskbar);
            bool hostForeground = host != IntPtr.Zero && fg == host && !Native.Down(Native.VK_MENU); // Alt+Tab looks the same

            if (hostForeground && now - appPressAt < HeldAfterPressMs && !previewHeld)
            {
                previewHeld = true;
                Trace.Write("preview held");
            }
            if (previewHeld && !hostForeground)
            {
                previewHeld = false;
                Trace.Write("preview released");
                if (shown && !overApps && !overDrawer && !menuOpen) HidePanel(false, "held preview closed");
            }

            if (!pressPending) return;
            if (previewHeld) { pressPending = false; suppressed = false; return; }
            if (Native.Down(Native.VK_LBUTTON)) return;
            if (pressReleasedAt < 0) pressReleasedAt = now;
            if (now - pressReleasedAt >= PressDecideMs || (fg != pressForeground && fg != host && !IsTaskbar(fg)))
            {
                pressPending = false;
                PreviewPressed(p);
            }
        }

        // The stretch of the taskbar holding apps, plus a little. With nothing known about the buttons (an
        // Explorer restart, a Windows that doesn't expose them) the whole bar counts, so the drawer still works.
        bool OverApps(IntPtr taskbar, Native.POINT p)
        {
            if (taskbar != buttonsLoaded) return false; // still looking; the hover delay gives it time
            var list = buttons;
            if (list.Count == 0) return true;
            double pad = S.AppsPadding * Native.DpiOfWindow(taskbar) / 96.0;
            return p.X >= list.Min(b => b.R.Left) - pad && p.X <= list.Max(b => b.R.Right) + pad;
        }

        // Windows' own menu for a taskbar app. While it's up the drawer stays put wherever the cursor goes, just
        // underneath it. Choosing something closes the drawer too; Esc or clicking away just closes the menu.
        void TrackNativeMenu(Native.POINT p, bool freshPress, bool justOpening, long now)
        {
            if (nativeMenuAt < 0) return;
            IntPtr fg = Native.GetForegroundWindow();
            if (nativeMenu == IntPtr.Zero)
            {
                if (ShellFlyoutOpen())
                {
                    nativeMenu = fg;
                    Native.GetWindowRect(fg, out nativeMenuRect);
                    Trace.Write("native menu " + Native.ClassOf(fg) + " [" + nativeMenuRect.Left + "," + nativeMenuRect.Top + "," + nativeMenuRect.Right + "," + nativeMenuRect.Bottom + "]");
                    Native.SetWindowPos(hwnd, fg, 0, 0, 0, 0, Native.SWP_NOACTIVATE | Native.SWP_NOMOVE | Native.SWP_NOSIZE);
                }
                else if (now - nativeMenuAt > NativeMenuWaitMs) { nativeMenuAt = -1; return; }
                lastInside = now;
                return;
            }
            bool up = fg == nativeMenu && Native.IsWindowVisible(fg);
            if (up)
            {
                lastInside = now;
                if (freshPress && !justOpening && nativeMenuRect.Contains(p)) nativeMenuPressed = true;
                return;
            }
            Trace.Write("native menu closed, chosen=" + nativeMenuPressed);
            bool chosen = nativeMenuPressed;
            nativeMenuAt = -1;
            nativeMenu = IntPtr.Zero;
            if (shown) Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOACTIVATE | Native.SWP_NOMOVE | Native.SWP_NOSIZE);
            lastInside = now;
            if (chosen) { suppressed = true; HidePanel(false, "chose from taskbar menu"); }
        }

        // Along the side of the screen there's nowhere for a row of icons to go.
        static bool IsVertical(IntPtr taskbar)
        {
            Native.RECT r;
            return Native.GetWindowRect(taskbar, out r) && r.Bottom - r.Top > r.Right - r.Left;
        }

        static bool IsTaskbar(IntPtr h)
        {
            string c = Native.ClassOf(h);
            return c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd";
        }

        // Start, Search, Quick Settings, notification center and tray overflow sit where the drawer would.
        static readonly HashSet<string> FlyoutClasses = new HashSet<string>
        {
            "Windows.UI.Core.CoreWindow", "Xaml_WindowedPopupClass", "TopLevelWindowForOverflowXamlIsland",
            "Shell_InputSwitchTopLevelWindow", "NotifyIconOverflowWindow", "ControlCenterWindow",
        };

        static bool ShellFlyoutOpen()
        {
            IntPtr fg = Native.GetForegroundWindow();
            return fg != IntPtr.Zero && FlyoutClasses.Contains(Native.ClassOf(fg));
        }

        // -------------------------------------------------------------- show / hide

        // Sizes are at 100% and Windows' scaling is on top of them, so the same one looks the same on any screen that's
        // scaled as Windows recommends. What's left to allow for is how much room that leaves: a small laptop at a high
        // scaling has little, a 4K monitor at 100% has plenty. And smaller taskbar icons want smaller ones here.
        static int IconSizeFor(double screenHeight)
        {
            try
            {
                object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "IconSizePreference", null);
                if (v is int && (int)v == 0) return 20; // always small
            }
            catch (Exception) { }
            return screenHeight < 800 ? 24 : screenHeight < 1800 ? 28 : 32;
        }

        public int IconSizeNow { get { return S.IconSize; } }

        void ShowOn(IntPtr taskbar)
        {
            Native.RECT tr;
            if (IsVertical(taskbar) || !Native.GetWindowRect(taskbar, out tr)) return;
            IntPtr mon = Native.MonitorFromWindow(taskbar, Native.MONITOR_DEFAULTTONEAREST);
            var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            if (!Native.GetMonitorInfo(mon, ref mi)) return;
            Native.RECT m = mi.rcMonitor;
            double scale = Native.DpiOfMonitor(mon) / 96.0;

            bool light = ResolveLightTheme();
            if (light != lightTheme) { lightTheme = light; dirty = true; }
            if (scale != iconScale) { iconScale = scale; dirty = true; }
            atTop = (tr.Top - m.Top) < (m.Bottom - tr.Bottom);
            if (S.WallpaperBackground && look.Refresh(S.WallpaperAuto)) dirty = true;
            if (S.IconSizeAuto)
            {
                int size = IconSizeFor((m.Bottom - m.Top) / scale);
                if (size != S.IconSize) { S.IconSize = size; dirty = true; }
            }
            if (dirty) Rebuild();

            alignment = ResolveAlignment();
            bool wasVisible = panel.Visibility == Visibility.Visible;

            // Measure in DIPs, convert to the target monitor's pixels.
            double monWidthDip = (m.Right - m.Left) / scale;
            wrap.MaxWidth = Math.Max(120, monWidthDip - 2 * Pad - 48);
            wrap.MinWidth = Math.Min(wrap.MaxWidth, MinIcons * TileWidth + DropHintWidth());
            panel.Margin = atTop ? new Thickness(Pad, S.Gap, Pad, Pad) : new Thickness(Pad, Pad, Pad, S.Gap);
            panel.HorizontalAlignment = alignment == "left" ? HorizontalAlignment.Left
                : alignment == "right" ? HorizontalAlignment.Right : HorizontalAlignment.Center;
            panel.VerticalAlignment = atTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            panel.Visibility = Visibility.Visible;
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            // The window spans the monitor (transparent, click-through outside the cards) so the bar
            // has room to split apart around a window preview.
            int h = (int)Math.Ceiling(panel.DesiredSize.Height * scale);
            int w = m.Right - m.Left;
            int x = m.Left;
            int y = atTop ? Math.Max(tr.Bottom, m.Top) : Math.Min(tr.Top, m.Bottom) - h;

            VirtualDesktops.KeepOnCurrent(hwnd);
            Native.Unminimize(hwnd);
            // Twice: if the move crosses monitors, WPF rescales to its own suggested rect first.
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, w, h, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, w, h, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            UpdateLayout();

            // Hot zone: the panel plus the gap down to (or up to) the taskbar, in screen pixels.
            double sc = Native.DpiOfWindow(hwnd) / 96.0;
            Vector off = VisualTreeHelper.GetOffset(panel);
            hot.Left = x + (int)(off.X * sc) - 8;
            hot.Right = x + (int)((off.X + panel.ActualWidth) * sc) + 8;
            winX = x;
            ShowEmptySpots();
            ApplyCards();
            hot.Top = y + (int)(off.Y * sc) - 8;
            hot.Bottom = y + (int)((off.Y + panel.ActualHeight) * sc) + 8;
            if (atTop) hot.Top = Math.Min(hot.Top, tr.Bottom - 1);
            else hot.Bottom = Math.Max(hot.Bottom, tr.Top + 1);

            if (!shown) Trace.Write("SHOW x=" + x + " y=" + y + " w=" + w + " h=" + h + " hot=" + hot.Left + ".." + hot.Right);
            currentTaskbar = taskbar;
            lastInside = clock.ElapsedMilliseconds;
            if (!shown || !wasVisible) AnimateIn(!wasVisible);
            bool appearing = !shown;
            shown = true;
            SyncWallpaper();
            if (!appearing) return;
            if (sensedReal && S.PreviewSplit) OpenSplit(sensedL, sensedR, sensedFar, true);
            else if (Tiles().Any(t => t.SplitTarget != 0)) ResetSplit(); // opened again before it had finished closing
        }

        double OffscreenOffset()
        {
            double d = panel.ActualHeight + S.Gap + 2;
            return atTop ? -d : d;
        }

        void AnimateIn(bool fromHidden)
        {
            ++animGen;
            if (fromHidden)
            {
                Stop(slide, TranslateTransform.YProperty, OffscreenOffset());
                Stop(panel, UIElement.OpacityProperty, 0);
            }
            if (S.AnimationMs == 0)
            {
                Stop(slide, TranslateTransform.YProperty, 0);
                Stop(panel, UIElement.OpacityProperty, 1);
                return;
            }
            // Windows 11 style "fast out, slow settle" deceleration.
            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 6 };
            Animate(slide, TranslateTransform.YProperty, 0, S.AnimationMs + 60, ease, 0, null);
            Animate(panel, UIElement.OpacityProperty, 1, Math.Max(1, S.AnimationMs * 2 / 3), new QuadraticEase { EasingMode = EasingMode.EaseOut }, 0, null);

            // Icons rise into place in a quick left-to-right stagger.
            if (fromHidden)
            {
                int i = 0;
                double rise = atTop ? -10 : 10;
                foreach (UIElement e in wrap.Children)
                {
                    var t = TileOf(e);
                    if (t == null) continue;
                    int delay = Math.Min(i++ * 18, 160);
                    Stop(t.Rise, TranslateTransform.YProperty, rise);
                    Stop(t.Visual, UIElement.OpacityProperty, 0);
                    Animate(t.Rise, TranslateTransform.YProperty, 0, S.AnimationMs + 120, new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 }, delay, null);
                    Animate(t.Visual, UIElement.OpacityProperty, 1, S.AnimationMs, new QuadraticEase { EasingMode = EasingMode.EaseOut }, delay, null);
                }
            }
        }

        void HidePanel(bool instant, string why)
        {
            if (groupState != 0 && why != "group closed" && why != "display change" && GroupPopup() != IntPtr.Zero && why != "launched") return;
            if (groupState != 0) EndGroup(false);
            if (shown) Trace.Write("HIDE " + why);
            if (!shown && panel.Visibility != Visibility.Visible) return;
            shown = false;
            SyncWallpaper();
            currentTaskbar = IntPtr.Zero;
            hoverStart = -1;
            HideMarker();
            previewOn = false;
            sensedReal = false; hostUp = false;
            EndKeeping();
            int gen = ++animGen;
            if (instant || S.AnimationMs == 0)
            {
                Stop(slide, TranslateTransform.YProperty, OffscreenOffset());
                Stop(panel, UIElement.OpacityProperty, 0);
                panel.Visibility = Visibility.Hidden;
                ResetSplit();
                return;
            }
            int ms = Math.Max(1, S.AnimationMs * 3 / 4);
            Animate(slide, TranslateTransform.YProperty, OffscreenOffset(), ms, new CubicEase { EasingMode = EasingMode.EaseIn }, 0, null);
            Animate(panel, UIElement.OpacityProperty, 0, ms, new QuadraticEase { EasingMode = EasingMode.EaseIn }, 0,
                () => { if (gen == animGen) { panel.Visibility = Visibility.Hidden; ResetSplit(); } });
        }

        void Shake()
        {
            var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(360) };
            double[] xs = { -7, 6, -4, 3, -1, 0 };
            for (int i = 0; i < xs.Length; i++)
                a.KeyFrames.Add(new EasingDoubleKeyFrame(xs[i], KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(60 * (i + 1)))));
            Timeline.SetDesiredFrameRate(a, frameRate);
            slide.BeginAnimation(TranslateTransform.XProperty, a);
        }

        void Animate(DependencyObject target, DependencyProperty prop, double to, int ms, IEasingFunction ease, int delayMs, Action done)
        {
            var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(Math.Max(1, ms)))
            {
                EasingFunction = ease,
                BeginTime = TimeSpan.FromMilliseconds(delayMs),
                FillBehavior = FillBehavior.HoldEnd,
            };
            Timeline.SetDesiredFrameRate(a, frameRate);
            if (done != null) a.Completed += (o, e) => done();
            var anim = target as IAnimatable;
            if (anim != null) anim.BeginAnimation(prop, a, HandoffBehavior.SnapshotAndReplace);
        }

        static void Stop(DependencyObject target, DependencyProperty prop, double value)
        {
            var anim = target as IAnimatable;
            if (anim != null) anim.BeginAnimation(prop, null);
            target.SetValue(prop, value);
        }

        // -------------------------------------------------------------- split around window previews
        //
        // Windows hosts previews in a window of its own, shown exactly while one is up (Native.PreviewHost).
        // That window spans the monitor, but it's clipped to the preview, so its clip region says precisely
        // where the card is. Nothing is guessed, and nothing moves until a preview is really there. Positions
        // only ever set where the icons are heading: the motion itself is one continuous spring.
        // Older builds use a real TaskListThumbnailWnd; then its exact rectangle is used instead.

        sealed class TbButton { public Rect R; public int Windows; public string AppId, Name; }
        volatile List<TbButton> buttons = new List<TbButton>();
        IntPtr buttonsFor;
        volatile object buttonsLoadedBox;
        IntPtr buttonsLoaded { get { var b = buttonsLoadedBox; return b == null ? IntPtr.Zero : (IntPtr)b; } }
        long buttonsAt = -10000;
        int buttonsBusy;
        bool previewOn, splitHooked;
        Rect previewKey = Rect.Empty;
        Native.RECT previewZone;
        int splitGen;

        static readonly Regex WindowCount = new Regex(@"\s-\s(\d+)\s");

        void RefreshButtons(IntPtr taskbar, long now)
        {
            if (taskbar == IntPtr.Zero || (taskbar == buttonsFor && now - buttonsAt < 500)) return;
            if (Interlocked.Exchange(ref buttonsBusy, 1) == 1) return;
            buttonsFor = taskbar;
            buttonsAt = now;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var list = new List<TbButton>();
                try
                {
                    foreach (AutomationElement el in TaskbarProbe.Buttons(AutomationElement.FromHandle(taskbar)))
                    {
                        Rect r = el.Current.BoundingRectangle;
                        if (r.IsEmpty) continue;
                        var m = WindowCount.Match(el.Current.Name ?? "");
                        string id = el.Current.AutomationId ?? "";
                        if (id.StartsWith("Appid: ", StringComparison.OrdinalIgnoreCase)) id = id.Substring(7);
                        list.Add(new TbButton { R = r, Windows = m.Success ? int.Parse(m.Groups[1].Value) : 0, AppId = id, Name = TaskbarProbe.CleanName(el.Current.Name) });
                    }
                }
                catch { }
                buttons = list;
                buttonsLoadedBox = taskbar;
                Interlocked.Exchange(ref buttonsBusy, 0);
            });
        }

        // When the host appears its region still describes the last preview, for the 10-20 ms until it's
        // updated. A change means it's current; otherwise (the same preview again) waiting this long does.
        const int HostSettleMs = 50;
        const double HostMarginDip = 17;    // room the region keeps around the card, for its shadow
        const int PressQuietMs = 300;       // a click dismisses the preview; ignore it while it goes

        bool hostUp, sensedReal, legacyUp;
        long hostSince, pressedAt = -10000;
        Native.RECT hostFirst;
        int sensedL, sensedR, sensedFar, sensedNear;

        void SetPollRate(bool previewUp)
        {
            bool quiet = !shown && !wasOverTaskbar && tbPress == null && !pressPending && !previewHeld && !previewOn
                && nativeMenuAt < 0 && dragItem == null && !dropHelperIn && ghost == null && groupState == 0 && !menuOpen && pressTile == null;
            var want = TimeSpan.FromMilliseconds(previewUp ? 16 : quiet ? IdlePollMs : PollMs);
            if (poll.Interval != want) poll.Interval = want;
        }

        void UpdatePreview(Native.POINT p, IntPtr taskbar, long now)
        {
            if (!S.PreviewSplit) { if (previewOn) ClosePreview("disabled"); hostUp = sensedReal = false; SetPollRate(false); return; }

            // Older Windows: a real preview window with real bounds.
            Native.RECT legacy;
            if (Native.LegacyThumbnailRect(out legacy))
            {
                legacyUp = true;
                if (shown) OpenSplit(legacy.Left, legacy.Right, legacy.Top, false);
                return;
            }

            if (legacyUp) { legacyUp = false; ClosePreview("old-style preview closed"); }

            // Alt+Tab uses the same kind of host, but takes the foreground.
            IntPtr host = Native.PreviewHost(taskbar != IntPtr.Zero ? taskbar : currentTaskbar);
            Native.RECT card = new Native.RECT();
            bool up = host != IntPtr.Zero && (previewHeld || Native.GetForegroundWindow() != host) && now - pressedAt >= PressQuietMs;
            if (up) up = Native.PreviewBounds(host, out card);

            SetPollRate(up);

            if (!up)
            {
                hostUp = false;
                if (sensedReal) { sensedReal = false; if (!keeping) ClosePreview("host hidden"); }
                return;
            }
            if (!hostUp) { hostUp = true; hostSince = now; hostFirst = card; }
            bool current = now - hostSince >= HostSettleMs || card.Left != hostFirst.Left || card.Right != hostFirst.Right || card.Top != hostFirst.Top;
            if (!current) return;

            int margin = (int)Math.Round(HostMarginDip * Native.DpiOfWindow(host) / 96.0);
            int L = card.Left + margin, R = card.Right - margin;
            if (R <= L) return;
            sensedReal = true; sensedL = L; sensedR = R;
            sensedFar = atTop ? card.Bottom - margin : card.Top + margin;
            sensedNear = atTop ? card.Top : card.Bottom;

            if (!shown || menuOpen || ghost != null) return;
            OpenSplit(L, R, sensedFar, false);
        }

        // Windows closes a preview soon after the cursor leaves its app, and nothing can tell it not to. On the way into
        // the drawer that would close the gap under the cursor and move everything. So the drawer counts as more of the
        // same place: while the cursor is in it, a preview of the drawer's own takes over, live and in the same spot.
        const double PreviewGapDip = 13; // Windows leaves this between its previews and the taskbar
        bool keeping;
        KeptPreview kept;
        List<IntPtr> keptWindows = new List<IntPtr>();
        Rect notKept = Rect.Empty;       // a preview with no windows to show: don't keep asking
        TbButton previewButton;          // the app the preview belongs to

        void KeepPreview(Native.POINT p, bool overTaskbar, bool inDrawer, long now)
        {
            bool onPreview = previewZone.Contains(p);
            if (keeping)
            {
                bool onApp = overTaskbar && previewButton != null && previewButton.R.Contains(new Point(p.X, p.Y));
                if (sensedReal && (onPreview || onApp)) EndKeeping(); // the real one is there, and the cursor is back on it
                else if (!onPreview && !onApp && !inDrawer && !menuOpen && pressTile == null && dragItem == null)
                {
                    EndKeeping();
                    if (!sensedReal) ClosePreview("left the drawer");
                }
                return;
            }
            if (!shown || !previewOn || !sensedReal || previewHeld || ghost != null) return;
            if (overTaskbar) { previewButton = PreviewedApp(p) ?? previewButton; return; }
            if (!inDrawer || onPreview || previewButton == null || notKept == previewKey) return;

            keptWindows = AppWindows.HandlesFor(previewButton.AppId).OrderBy(h => h.ToInt64()).ToList();
            if (keptWindows.Count == 0) { notKept = previewKey; return; }
            notKept = Rect.Empty;
            keeping = true;
            ShowKept(Native.PreviewHost(currentTaskbar));
            Trace.Write("PREVIEW kept, windows=" + keptWindows.Count);
        }

        // Previews are centered over their app, unless that would take them off the screen. While the cursor is already
        // on the next app along, the one before's preview can still be up.
        TbButton PreviewedApp(Native.POINT p)
        {
            var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            double room = 20 * Native.DpiOfWindow(hwnd) / 96.0, middle = (sensedL + sensedR) / 2.0;
            bool centered = Native.GetMonitorInfo(Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST), ref mi)
                && sensedL - mi.rcMonitor.Left > room && mi.rcMonitor.Right - sensedR > room;
            if (!centered) return buttons.FirstOrDefault(b => b.R.Contains(new Point(p.X, p.Y)));
            return buttons.FirstOrDefault(b => Math.Abs(b.R.X + b.R.Width / 2 - middle) < b.R.Width / 2);
        }

        void ShowKept(IntPtr behind)
        {
            try
            {
                double sc = Native.DpiOfWindow(hwnd) / 96.0;
                int gap = (int)Math.Round(PreviewGapDip * sc);
                var r = new Native.RECT { Left = sensedL, Right = sensedR };
                r.Top = atTop ? sensedNear + gap : sensedFar;
                r.Bottom = atTop ? sensedFar : sensedNear - gap;
                int px = (int)Math.Round(16 * sc);
                ImageSource icon = ShellIcon.Cached(@"shell:AppsFolder\" + previewButton.AppId, px)
                    ?? ShellIcon.Cached(AppWindows.ProcessPathOf(keptWindows[0]) ?? "", px);
                if (kept == null) kept = new KeptPreview(OpenKept, CloseKept);
                kept.ShowAt(r, sc, keptWindows, icon, P, behind);
            }
            catch (Exception ex) { Log.Write("preview: " + ex); EndKeeping(); }
        }

        void EndKeeping()
        {
            if (!keeping) return;
            keeping = false;
            if (kept != null) kept.PutAway();
            Trace.Write("PREVIEW let go");
        }

        void OpenKept(IntPtr window)
        {
            Native.BringForward(window);
            HidePanel(false, "opened from preview");
        }

        void CloseKept(IntPtr window)
        {
            AppWindows.Close(new[] { window });
            keptWindows.Remove(window);
            if (keptWindows.Count > 0) { ShowKept(IntPtr.Zero); return; }
            EndKeeping();
            if (!sensedReal) ClosePreview("closed its last window");
        }

        // Called when a click on the taskbar dismisses Windows' preview.
        void PreviewPressed(Native.POINT p)
        {
            pressedAt = clock.ElapsedMilliseconds;
            hostUp = sensedReal = false;
            EndKeeping();
            ClosePreview("press");
        }

        // Break the bar apart under a preview spanning [left, right] screen px: icons left of the preview's
        // middle go left, the rest go right. If that would push a side off the monitor, the split point moves.
        void OpenSplit(double left, double right, double top, bool instant)
        {
            var key = new Rect(left, top, Math.Max(1, right - left), 1);
            if (previewOn && key == previewKey) return;
            previewOn = true;
            previewKey = key;

            var bar = TrayRect();
            previewZone.Left = (int)left; previewZone.Right = (int)right;
            previewZone.Top = atTop ? bar.Bottom : (int)top;
            previewZone.Bottom = atTop ? (int)top : bar.Top + 2;

            var slots = wrap.Children.Cast<FrameworkElement>().Select(fe => LayoutInformation.GetLayoutSlot(fe)).ToList();
            if (slots.Count == 0 || slots.Any(r => Math.Abs(r.Top - slots[0].Top) > 0.5)) { Trace.Write("SPLIT skipped: multi-row/empty"); return; } // single row only

            double pad = 10;
            double gl = content.PointFromScreen(new Point(left, 0)).X - pad;
            double gr = content.PointFromScreen(new Point(right, 0)).X + pad;
            double mid = (gl + gr) / 2;
            int n = slots.Count, k = 0;
            double end = slots[n - 1].Right + SpareWidth(slots);
            while (k < n && CardInset + slots[k].Left + slots[k].Width / 2 < mid) k++;

            Func<int, double> pushLeft = i => i > 0 ? Math.Max(0, CardInset + (i == n ? end : slots[i - 1].Right) + CardInset - gl) : 0;
            Func<int, double> pushRight = i => i < n ? Math.Max(0, gr - slots[i].Left) : 0;
            var mon = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            if (Native.GetMonitorInfo(Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST), ref mon))
            {
                double roomL = slots[0].Left - content.PointFromScreen(new Point(mon.rcMonitor.Left, 0)).X;
                double roomR = content.PointFromScreen(new Point(mon.rcMonitor.Right, 0)).X - (2 * CardInset + end);
                Func<int, bool> fits = i => pushLeft(i) <= roomL && pushRight(i) <= roomR;
                for (int d = 0; !fits(k) && d <= n; d++)
                {
                    if (k - d >= 0 && fits(k - d)) { k -= d; break; }
                    if (k + d <= n && fits(k + d)) { k += d; break; }
                }
            }
            double dl = pushLeft(k), dr = pushRight(k);
            Trace.Write(string.Format("SPLIT OPEN preview px {0:0}..{1:0}  gap dip {2:0}..{3:0}  k={4}/{5} dl={6:0} dr={7:0}", left, right, gl, gr, k, n, dl, dr));
            SplitTo(k, dl, dr, instant);
        }

        void ClosePreview(string why)
        {
            if (!previewOn) return;
            Trace.Write("SPLIT CLOSE " + why);
            previewOn = false;
            previewKey = Rect.Empty;
            SplitTo(0, 0, 0, false);
        }

        // Every icon follows the same spring toward its place. A new target just bends the path: nothing
        // restarts, so a preview that changes size or moves to another app never makes the icons stutter.
        void SplitTo(int k, double dl, double dr, bool instant)
        {
            int i = 0;
            foreach (var t in Tiles()) { t.SplitTarget = i < k ? -dl : dr; i++; }
            if (instant || S.PreviewSplitMs == 0 || S.AnimationMs == 0)
            {
                foreach (var t in Tiles()) { t.SplitPos = t.SplitTarget; t.SplitSpeed = 0; t.Split.X = t.SplitTarget; }
                FollowGroupTile();
                UnhookSplit();
                return;
            }
            if (!splitHooked)
            {
                splitHooked = true;
                splitClock = -1;
                // The panel's cached bitmap would be thrown away and redrawn every frame of this.
                panel.CacheMode = null;
                CompositionTarget.Rendering += OnSplitFrame;
            }
        }

        void UnhookSplit()
        {
            if (splitHooked)
            {
                CompositionTarget.Rendering -= OnSplitFrame;
                splitHooked = false;
                panel.CacheMode = new BitmapCache { EnableClearType = false, SnapsToDevicePixels = true };
            }
            ApplyCards();
        }

        void ResetSplit()
        {
            foreach (var t in Tiles()) { t.SplitTarget = t.SplitPos = t.SplitSpeed = 0; t.Split.X = 0; }
            previewOn = false;
            previewKey = Rect.Empty;
            UnhookSplit();
        }

        double splitClock = -1;

        void OnSplitFrame(object sender, EventArgs e)
        {
            double clockNow = ((RenderingEventArgs)e).RenderingTime.TotalSeconds;
            if (clockNow == splitClock) return; // the same frame reported twice
            double dt = splitClock < 0 ? 1.0 / Math.Max(30, frameRate) : Math.Min(0.05, clockNow - splitClock);
            splitClock = clockNow;

            // Critically damped: arrives without overshoot, about PreviewSplitMs to get within 1%.
            double w = 6.6 / (Math.Max(1, S.PreviewSplitMs) / 1000.0), decay = Math.Exp(-w * dt);
            // Whole device pixels, so icons and card edges move together rather than shimmering apart.
            double px = Native.DpiOfWindow(hwnd) / 96.0;
            bool moving = false;
            foreach (var t in Tiles())
            {
                double off = t.SplitPos - t.SplitTarget, carry = (t.SplitSpeed + w * off) * dt;
                t.SplitSpeed = (t.SplitSpeed - w * carry) * decay;
                t.SplitPos = t.SplitTarget + (off + carry) * decay;
                if (Math.Abs(t.SplitPos - t.SplitTarget) < 0.2 && Math.Abs(t.SplitSpeed) < 4) { t.SplitPos = t.SplitTarget; t.SplitSpeed = 0; }
                else moving = true;
                t.Split.X = t.SplitPos == t.SplitTarget ? t.SplitTarget : Math.Round(t.SplitPos * px) / px;
            }
            FollowGroupTile();
            if (moving) ApplyCards();
            else UnhookSplit();
        }

        // Size the two background cards around their icons' current (animated) positions. When they
        // touch they are drawn as one card, so the bar looks whole until it breaks apart.
        void ApplyCards()
        {
            double h = content.ActualHeight, w = content.ActualWidth;
            var tiles = Tiles().ToList();
            if (tiles.Count == 0 || h <= 0)
            {
                Place(leftCard, 0, w, h); rightCard.Visibility = Visibility.Collapsed;
                return;
            }
            double lMin = double.MaxValue, lMax = double.MinValue, rMin = double.MaxValue, rMax = double.MinValue;
            double spare = SpareWidth(tiles.Select(t => LayoutInformation.GetLayoutSlot(t.Visual)));
            for (int i = 0; i < tiles.Count; i++)
            {
                var t = tiles[i];
                Rect slot = LayoutInformation.GetLayoutSlot(t.Visual);
                double dx = t.Split.X;
                double a = CardInset + slot.Left + dx, b = CardInset + slot.Right + dx;
                if (i == tiles.Count - 1 && spare > 0.5) b += spare; // the empty room goes with the last icon
                if (dx < -0.01) { lMin = Math.Min(lMin, a); lMax = Math.Max(lMax, b); }
                else if (dx > 0.01) { rMin = Math.Min(rMin, a); rMax = Math.Max(rMax, b); }
                else { lMin = Math.Min(lMin, a); lMax = Math.Max(lMax, b); rMin = Math.Min(rMin, a); rMax = Math.Max(rMax, b); }
            }
            bool hasL = lMax > lMin, hasR = rMax > rMin;
            double L0 = lMin - CardInset, L1 = lMax + CardInset, R0 = rMin - CardInset, R1 = rMax + CardInset;
            if (!hasL || !hasR || R0 - L1 <= 0.5)
            {
                double a = hasL ? L0 : R0, b = hasR ? R1 : L1;
                if (hasL && hasR) { a = Math.Min(L0, R0); b = Math.Max(L1, R1); }
                Place(leftCard, a, b, h);
                rightCard.Visibility = Visibility.Collapsed;
            }
            else
            {
                Place(leftCard, L0, L1, h);
                Place(rightCard, R0, R1, h);
                rightCard.Visibility = Visibility.Visible;
            }

            // Keep the hover zone covering whatever is on screen now.
            try
            {
                double x0 = Math.Min(Canvas.GetLeft(leftCard), rightCard.Visibility == Visibility.Visible ? Canvas.GetLeft(rightCard) : double.MaxValue);
                double x1 = Math.Max(Canvas.GetLeft(leftCard) + leftCard.Width, rightCard.Visibility == Visibility.Visible ? Canvas.GetLeft(rightCard) + rightCard.Width : double.MinValue);
                Point s0 = content.PointToScreen(new Point(x0, 0)), s1 = content.PointToScreen(new Point(x1, 0));
                hot.Left = (int)s0.X - 8;
                hot.Right = (int)s1.X + 8;
            }
            catch { }
            SyncWallpaper();
        }

        static void Place(Border card, double x0, double x1, double h)
        {
            Canvas.SetLeft(card, x0);
            Canvas.SetTop(card, 0);
            card.Width = Math.Max(0, x1 - x0);
            card.Height = h;
            card.Visibility = Visibility.Visible;
        }

        Native.RECT TrayRect()
        {
            Native.RECT r = new Native.RECT();
            if (currentTaskbar != IntPtr.Zero) Native.GetWindowRect(currentTaskbar, out r);
            return r;
        }

        // -------------------------------------------------------------- content

        sealed class Tile
        {
            public DrawerItem Item;
            public Border Visual;
            public SolidColorBrush Fill;
            public TranslateTransform Rise, Shift, Split;
            public double SplitPos, SplitTarget, SplitSpeed;
            public Border Pill;
            public Border Badge;
            public ScaleTransform Scale;
        }

        static Tile TileOf(UIElement e)
        {
            var fe = e as FrameworkElement;
            return fe == null ? null : fe.Tag as Tile;
        }

        IEnumerable<Tile> Tiles()
        {
            foreach (UIElement e in wrap.Children) { var t = TileOf(e); if (t != null) yield return t; }
        }

        // -------------------------------------------------------------- the wallpaper behind the cards

        // Not fully clear: a pixel with no alpha at all would let clicks through to whatever is behind.
        readonly Brush WallpaperCardFill = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        readonly TranslucentLook look = new TranslucentLook();
        WallpaperCard leftWallpaper, rightWallpaper;

        bool WallpaperOn { get { return S.WallpaperBackground && look.ShowsWallpaper; } }

        // Called only when something moved: the drawer opening or closing, or the cards parting. Nothing follows the
        // slide, so opening costs what it costs without this. It snaps to the final place and the icons rise into it.
        void SyncWallpaper()
        {
            if (!shown || !WallpaperOn)
            {
                if (leftWallpaper != null) { leftWallpaper.Hide(); rightWallpaper.Hide(); }
                return;
            }
            if (leftWallpaper == null)
            {
                leftWallpaper = new WallpaperCard();
                rightWallpaper = new WallpaperCard();
            }
            leftWallpaper.Show(hwnd, ScreenRectOf(leftCard), look.Tint, look.Line);
            rightWallpaper.Show(hwnd, ScreenRectOf(rightCard), look.Tint, look.Line);
        }

        // Where the card sits once the slide has finished.
        Native.RECT ScreenRectOf(Border card)
        {
            var r = new Native.RECT();
            if (card.Visibility != Visibility.Visible || !(card.Width > 0)) return r;
            double left = Canvas.GetLeft(card), sc = Native.DpiOfWindow(hwnd) / 96.0;
            Point a = content.PointToScreen(new Point(left, 0)), b = content.PointToScreen(new Point(left + card.Width, card.Height));
            r.Left = (int)Math.Round(a.X - slide.X * sc);
            r.Right = (int)Math.Round(b.X - slide.X * sc);
            r.Top = (int)Math.Round(a.Y - slide.Y * sc);
            r.Bottom = (int)Math.Round(b.Y - slide.Y * sc);
            return r;
        }

        static string Signature(List<DrawerItem> list)
        {
            // The art's time too: AppGroup redraws a group's icon without touching its shortcut.
            return string.Join("\n", list.Select(i => i.Name + "|" + i.Path + "|" + ArtStamp(i.Path)));
        }

        static long ArtStamp(string path)
        {
            try
            {
                string art = ShellOps.ShortcutIconFile(path);
                return art != null ? File.GetLastWriteTimeUtc(art).Ticks : 0;
            }
            catch { return 0; }
        }

        void Rebuild()
        {
            Trace.Write("REBUILD scale=" + iconScale);
            dirty = false;
            P = Palette.For(lightTheme);
            // With the wallpaper showing through, Windows' light or dark mode says nothing about what's behind the icons
            // and names. TranslucentTB's color does.
            C = WallpaperOn ? Palette.For(look.IsBright) : P;
            leftCard.Background = rightCard.Background = WallpaperOn ? WallpaperCardFill : P.Background;
            leftCard.BorderBrush = rightCard.BorderBrush = WallpaperOn ? Brushes.Transparent : P.Border;
            panel.Effect = WallpaperOn ? null : shadow;
            SyncWallpaper();
            ResetSplit();
            shadow.Opacity = P.ShadowOpacity;
            emptyText.Foreground = C.Text;
            marker.Fill = C.Accent;
            marker.Height = S.IconSize;

            items = ItemSource.Enumerate(S);
            signature = Signature(items);
            foreach (var it in items) it.Icon = ShellIcon.Cached(it.Path, IconPx);

            wrap.Children.Clear();
            foreach (var item in items) wrap.Children.Add(MakeTile(item).Visual);
            if (pings != null) pings.SetItems(items);
            ApplyBadges();
            emptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // Apply a change and animate every tile from where it was to where it lands (FLIP),
        // so inserts, removals and reorders glide instead of jumping.
        void Relayout(Action change)
        {
            var before = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
            bool visible = shown && panel.Visibility == Visibility.Visible && currentTaskbar != IntPtr.Zero;
            if (visible)
                foreach (var t in Tiles())
                    try { before[t.Item.Name] = t.Visual.PointToScreen(new Point(0, 0)); } catch { }

            if (change != null) { try { change(); } catch (Exception ex) { Log.Write(ex); } }
            dirty = true;
            if (!visible) { Rebuild(); return; }
            ShowOn(currentTaskbar);

            double sc = Native.DpiOfWindow(hwnd) / 96.0;
            int ms = Math.Max(1, S.AnimationMs + 80);
            foreach (var t in Tiles())
            {
                Point was;
                if (before.TryGetValue(t.Item.Name, out was))
                {
                    Point now = t.Visual.PointToScreen(new Point(0, 0));
                    double dx = (was.X - now.X) / sc, dy = (was.Y - now.Y) / sc;
                    if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5) continue;
                    Stop(t.Shift, TranslateTransform.XProperty, dx);
                    Stop(t.Shift, TranslateTransform.YProperty, dy);
                    var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
                    Animate(t.Shift, TranslateTransform.XProperty, 0, ms, ease, 0, null);
                    Animate(t.Shift, TranslateTransform.YProperty, 0, ms, ease, 0, null);
                }
                else
                {
                    // Newcomer pops in.
                    Stop(t.Visual, UIElement.OpacityProperty, 0);
                    Stop(t.Scale, ScaleTransform.ScaleXProperty, 0.5);
                    Stop(t.Scale, ScaleTransform.ScaleYProperty, 0.5);
                    var back = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 };
                    Animate(t.Visual, UIElement.OpacityProperty, 1, ms, new QuadraticEase { EasingMode = EasingMode.EaseOut }, 60, null);
                    Animate(t.Scale, ScaleTransform.ScaleXProperty, 1, ms + 60, back, 60, null);
                    Animate(t.Scale, ScaleTransform.ScaleYProperty, 1, ms + 60, back, 60, null);
                }
            }
        }

        // How wide one icon's tile is, with its padding and margin; with names shown, the widest it gets.
        double TileWidth
        {
            get { return S.ShowLabels ? LabelWidth + 2 * 8 + 4 : S.IconSize + 2 * Math.Round(S.IconSize / 3.0) + 4; }
        }

        double LabelWidth { get { return Math.Max(64, S.IconSize + 28); } }

        // Empty room after the last icon, when there are too few icons to fill the drawer's minimum width.
        double SpareWidth(IEnumerable<Rect> slots)
        {
            return Math.Max(0, wrap.ActualWidth - slots.Max(r => r.Right));
        }

        // Until the first app is added (only the icons that came with TaskbarDrawer are there), the empty spots say what they're for.
        double DropHintWidth()
        {
            if (items.Count == 0 || items.Count >= MinIcons || !items.All(CameWithIt)) return 0;
            dropHint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return dropHint.DesiredSize.Width;
        }

        static bool CameWithIt(DrawerItem i)
        {
            if (i.IsAppGroup) return false; // a group someone made
            string target = ShellOps.ShortcutTarget(i.Path) ?? "";
            return string.Equals(target, System.Reflection.Assembly.GetExecutingAssembly().Location, StringComparison.OrdinalIgnoreCase)
                || target.EndsWith(@"\AppGroup.exe", StringComparison.OrdinalIgnoreCase);
        }

        // Faint outlines in the room an almost empty drawer has left, where dropped apps will go.
        void ShowEmptySpots()
        {
            emptySpots.Children.Clear();
            var last = Tiles().LastOrDefault();
            int spots = MinIcons - wrap.Children.Count;
            if (last == null || spots <= 0) return;
            emptySpots.RenderTransform = last.Split; // when the drawer parts, the empty room goes with the last icon
            Rect slot = LayoutInformation.GetLayoutSlot(last.Visual);
            for (int i = 0; i < spots; i++)
            {
                var spot = new System.Windows.Shapes.Rectangle
                {
                    Width = TileWidth - 8, Height = Math.Max(0, slot.Height - 8), RadiusX = 5, RadiusY = 5,
                    Stroke = C.SubtleText, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 }, Opacity = 0.5,
                };
                Canvas.SetLeft(spot, slot.Right + i * TileWidth + 4);
                Canvas.SetTop(spot, slot.Top + 4);
                emptySpots.Children.Add(spot);
            }
            if (DropHintWidth() <= 0) return;
            dropHint.Foreground = C.Text;
            Canvas.SetLeft(dropHint, slot.Right + spots * TileWidth);
            Canvas.SetTop(dropHint, slot.Top + (slot.Height - dropHint.DesiredSize.Height) / 2);
            emptySpots.Children.Add(dropHint);
        }

        Tile MakeTile(DrawerItem item)
        {
            var t = new Tile { Item = item };
            FrameworkElement icon;
            if (item.Icon != null)
            {
                var img = new Image { Source = item.Icon, Width = S.IconSize, Height = S.IconSize, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                icon = img;
            }
            else
            {
                icon = new Border
                {
                    Width = S.IconSize, Height = S.IconSize, CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(C.Hover),
                    Child = new TextBlock
                    {
                        Text = item.Name.Length > 0 ? item.Name.Substring(0, 1).ToUpperInvariant() : "?",
                        Foreground = C.Text, FontSize = S.IconSize * 0.5, FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    },
                };
            }

            FrameworkElement body = icon;
            if (S.ShowLabels)
            {
                var sp = new StackPanel();
                sp.Children.Add(icon);
                sp.Children.Add(new TextBlock
                {
                    Effect = !WallpaperOn ? null : new DropShadowEffect // readable over any picture
                        { BlurRadius = 4, ShadowDepth = 0, Opacity = 0.9, Color = look.IsBright ? Colors.White : Colors.Black },
                    Text = item.Name, FontSize = 11, Foreground = C.Text, TextAlignment = TextAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = LabelWidth,
                    Margin = new Thickness(0, 4, 0, 0),
                });
                body = sp;
            }

            t.Fill = new SolidColorBrush(C.Clear);
            t.Rise = new TranslateTransform();
            t.Shift = new TranslateTransform();
            t.Split = new TranslateTransform();
            var outer = new TransformGroup();
            outer.Children.Add(t.Shift);
            outer.Children.Add(t.Split);
            t.Scale = new ScaleTransform(1, 1);
            var group = new TransformGroup();
            group.Children.Add(t.Scale);
            group.Children.Add(t.Rise);

            // A third of the icon on each side: at 24 that's the taskbar's own 44 DIP button pitch.
            double padX = S.ShowLabels ? 8 : Math.Round(S.IconSize / 3.0);
            double padY = S.ShowLabels ? 6 : Math.Round(S.IconSize / 3.0);
            body.RenderTransformOrigin = new Point(0.5, 0.5);
            body.RenderTransform = group;

            // "Open" indicator under the icon (like the taskbar's), shown while a group's popup is up.
            t.Pill = new Border
            {
                Height = 3, Width = 6, CornerRadius = new CornerRadius(1.5), Background = C.Accent, Opacity = 0,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = atTop ? VerticalAlignment.Top : VerticalAlignment.Bottom,
                Margin = atTop ? new Thickness(0, -(padY - 1), 0, 0) : new Thickness(0, 0, 0, -(padY - 1)), IsHitTestVisible = false,
            };
            var holder = new Grid();
            holder.Children.Add(body);
            holder.Children.Add(t.Pill);
            t.Badge = Ping.Make();
            t.Badge.HorizontalAlignment = HorizontalAlignment.Right;
            t.Badge.VerticalAlignment = VerticalAlignment.Top;
            t.Badge.Margin = new Thickness(0, -Ping.Overhang, -Ping.Overhang, 0);
            holder.Children.Add(t.Badge);

            t.Visual = new Border
            {
                Child = holder,
                Padding = new Thickness(padX, padY, padX, padY),
                Margin = new Thickness(2),
                CornerRadius = new CornerRadius(6),
                Background = t.Fill,
                RenderTransform = outer,
                Tag = t,
            };
            if (!S.ShowLabels)
            {
                t.Visual.ToolTip = MakeToolTip(t);
                t.Visual.ToolTipOpening += (o, e) => { if (ghost != null) e.Handled = true; }; // mid-drag, the button looks up
                t.Visual.ToolTipOpening += (o, e) => Trace.Write("TIP opening " + item.Name);
                t.Visual.ToolTipClosing += (o, e) => Trace.Write("TIP closing " + item.Name);
                ((ToolTip)t.Visual.ToolTip).Opened += (o, e) => Trace.Write("TIP opened " + item.Name);
                ((ToolTip)t.Visual.ToolTip).Closed += (o, e) => Trace.Write("TIP closed " + item.Name);
                ToolTipService.SetInitialShowDelay(t.Visual, 450);
                ToolTipService.SetShowDuration(t.Visual, 600000);
                ToolTipService.SetPlacement(t.Visual, PlacementMode.Custom);
            }

            t.Visual.MouseEnter += (o, e) => Trace.Write("TILE enter " + item.Name);
            t.Visual.MouseLeave += (o, e) => Trace.Write("TILE leave " + item.Name);
            t.Visual.MouseEnter += (o, e) => { if (dragItem == null && ghost == null) Fade(t, C.Hover, 1.0, 140); };
            t.Visual.MouseLeave += (o, e) => { if (pressTile != t) Fade(t, groupTile == t ? C.Hover : C.Clear, 1.0, 200); };
            t.Visual.MouseLeftButtonDown += (o, e) =>
            {
                pressTile = t;
                pressPoint = e.GetPosition(this);
                t.Visual.CaptureMouse();
                Fade(t, C.Press, 0.92, 90);
                e.Handled = true;
            };
            t.Visual.MouseMove += (o, e) =>
            {
                if (pressTile != t || e.LeftButton != MouseButtonState.Pressed) return;
                Vector moved = e.GetPosition(this) - pressPoint;
                if (Math.Abs(moved.X) < DragStartDip && Math.Abs(moved.Y) < DragStartDip) return;
                pressTile = null;
                t.Visual.ReleaseMouseCapture();
                Fade(t, C.Clear, 1.0, 120);
                StartDrag(t);
            };
            t.Visual.MouseLeftButtonUp += (o, e) =>
            {
                e.Handled = true;
                if (pressTile != t) return;
                pressTile = null;
                t.Visual.ReleaseMouseCapture();
                Point pos = e.GetPosition(t.Visual);
                bool inside = pos.X >= 0 && pos.Y >= 0 && pos.X <= t.Visual.ActualWidth && pos.Y <= t.Visual.ActualHeight;
                Fade(t, inside ? C.Hover : C.Clear, 1.0, 120);
                if (inside) Launch(item, t);
            };
            t.Visual.MouseRightButtonUp += (o, e) => { OpenMenu(t); e.Handled = true; };
            return t;
        }

        // Matches the native taskbar tooltip: a small rounded card centered over the button.
        ToolTip MakeToolTip(Tile t)
        {
            const double ShadowRoom = 14, TipGap = 8;
            var template = new ControlTemplate(typeof(ToolTip));
            template.VisualTree = new FrameworkElementFactory(typeof(ContentPresenter));
            bool below = atTop;
            return new ToolTip
            {
                Template = template,
                HasDropShadow = false,
                Placement = PlacementMode.Custom,
                CustomPopupPlacementCallback = (popup, target, offset) =>
                {
                    // These sizes arrive in device pixels; the target's layout width gives the scale.
                    double sc = t.Visual.ActualWidth > 0 ? target.Width / t.Visual.ActualWidth : 1;
                    double y = below ? target.Height + (TipGap - ShadowRoom) * sc : -popup.Height + (ShadowRoom - TipGap) * sc;
                    return new[] { new CustomPopupPlacement(new Point((target.Width - popup.Width) / 2, y), PopupPrimaryAxis.Horizontal) };
                },
                Content = new Border
                {
                    Margin = new Thickness(ShadowRoom),
                    Padding = new Thickness(9, 6, 9, 6),
                    CornerRadius = new CornerRadius(4),
                    Background = P.TipBackground,
                    BorderBrush = P.TipBorder,
                    BorderThickness = new Thickness(1),
                    UseLayoutRounding = true,
                    Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Direction = 270, Opacity = P.ShadowOpacity },
                    Child = new TextBlock
                    {
                        Text = t.Item.Name,
                        FontFamily = FontFamily,
                        FontSize = 12,
                        Foreground = P.TipText,
                    },
                },
            };
        }

        void Fade(Tile t, Color fill, double scale, int ms)
        {
            var c = new ColorAnimation(fill, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
            Timeline.SetDesiredFrameRate(c, frameRate);
            t.Fill.BeginAnimation(SolidColorBrush.ColorProperty, c);
            var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = scale > 1 ? 0.6 : 0.2 };
            Animate(t.Scale, ScaleTransform.ScaleXProperty, scale, ms + 60, ease, 0, null);
            Animate(t.Scale, ScaleTransform.ScaleYProperty, scale, ms + 60, ease, 0, null);
        }

        // -------------------------------------------------------------- insertion marker

        int InsertIndexAt(Point p)
        {
            var slots = wrap.Children.Cast<FrameworkElement>().Select(fe => LayoutInformation.GetLayoutSlot(fe)).ToList();
            if (slots.Count == 0) return 0;
            // Pick the row under the point (clamped to first/last row).
            double rowTop = slots[0].Top;
            foreach (var r in slots) if (p.Y >= r.Top) rowTop = r.Top;
            int lastInRow = -1;
            for (int i = 0; i < slots.Count; i++)
            {
                if (Math.Abs(slots[i].Top - rowTop) > 0.5) continue;
                if (p.X < slots[i].Left + slots[i].Width / 2) return i;
                lastInRow = i;
            }
            return lastInRow + 1;
        }

        void ShowMarker(int index)
        {
            var slots = wrap.Children.Cast<FrameworkElement>().Select(fe => LayoutInformation.GetLayoutSlot(fe)).ToList();
            double x, y, h;
            if (slots.Count == 0) { x = 4; y = 4; h = S.IconSize; }
            else
            {
                Rect r = index < slots.Count ? slots[index] : slots[slots.Count - 1];
                x = (index < slots.Count ? r.Left : r.Right) - marker.Width / 2;
                y = r.Top + r.Height * 0.15;
                h = r.Height * 0.7;
            }
            marker.Height = h;
            if (!markerVisible)
            {
                Stop(marker, Canvas.LeftProperty, x);
                Stop(marker, Canvas.TopProperty, y);
                Animate(marker, UIElement.OpacityProperty, 1, 120, null, 0, null);
                markerVisible = true;
            }
            else
            {
                var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
                if (Math.Abs((double)marker.GetValue(Canvas.LeftProperty) - x) > 0.5) Animate(marker, Canvas.LeftProperty, x, 140, ease, 0, null);
                if (Math.Abs((double)marker.GetValue(Canvas.TopProperty) - y) > 0.5) Animate(marker, Canvas.TopProperty, y, 140, ease, 0, null);
            }
        }

        void HideMarker()
        {
            if (!markerVisible) return;
            markerVisible = false;
            Animate(marker, UIElement.OpacityProperty, 0, 120, null, 0, null);
        }

        List<string> CurrentNames() { return items.Select(i => i.Name).ToList(); }

        void InsertName(string name, int index)
        {
            var names = CurrentNames();
            int old = names.FindIndex(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (old >= 0) { names.RemoveAt(old); if (old < index) index--; }
            names.Insert(Math.Max(0, Math.Min(index, names.Count)), name);
            Order.Save(S, names);
        }

        // -------------------------------------------------------------- drawer -> anywhere (OLE drag)

        void StartDrag(Tile t)
        {
            dragItem = t.Item;
            Animate(t.Visual, UIElement.OpacityProperty, 0.35, 120, null, 0, null);
            var pinnedBefore = ShellOps.PinnedSnapshot();
            int px = (int)Math.Round(S.IconSize * Native.DpiOfWindow(hwnd) / 96.0);
            try { ShellOps.DoDragDrop(hwnd, t.Item.Path, t.Item.Icon as BitmapSource, px); }
            catch (Exception ex) { Log.Write(ex); }
            var item = dragItem;
            dragItem = null;
            HideMarker();
            Animate(t.Visual, UIElement.OpacityProperty, 1, 160, null, 0, null);

            // Dropped on the taskbar? Wait for Windows to pin it, then take it out of the drawer.
            Native.POINT p;
            if (item != null && S.RemoveAfterPin && Native.GetCursorPos(out p))
            {
                IntPtr at = Native.WindowFromPoint(p);
                if (at != IntPtr.Zero && IsTaskbar(Native.GetAncestor(at, Native.GA_ROOT))) WaitForPin(pinnedBefore, item);
            }
        }

        void WaitForPin(HashSet<string> before, DrawerItem item)
        {
            int tries = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            timer.Tick += (o, e) =>
            {
                tries++;
                if (ShellOps.PinnedSnapshot().Any(f => !before.Contains(f))) { timer.Stop(); RemoveItem(item); }
                else if (tries > 20) { timer.Stop(); Log.Write("Taskbar did not pin " + item.Path); }
            };
            timer.Start();
        }

        void RemoveItem(DrawerItem item)
        {
            Action remove = () =>
            {
                // A group is listed by AppGroup too, so it's hidden as well as having its shortcut removed.
                string key = ItemSource.KeyOf(item.Path);
                if (item.IsAppGroup)
                {
                    S.HideGroups.Add(key.StartsWith("group:") ? key.Substring(6) : item.Name);
                    S.SaveHideGroups();
                }
                // Every copy goes, not just the one on show: a hidden duplicate would step in and take its place.
                if (!Directory.Exists(S.ItemsFolder)) return;
                foreach (string entry in Directory.GetFileSystemEntries(S.ItemsFolder))
                {
                    if (!string.Equals(entry, item.Path, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(ItemSource.KeyOf(entry), key, StringComparison.OrdinalIgnoreCase)) continue;
                    if (Directory.Exists(entry))
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(entry,
                            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    else
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(entry,
                            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
            };
            var tile = Tiles().FirstOrDefault(x => x.Item.Name == item.Name);
            if (tile == null || !shown) { Relayout(remove); return; }
            // Shrink away, then let the rest close the gap.
            Animate(tile.Scale, ScaleTransform.ScaleXProperty, 0.4, 140, new CubicEase { EasingMode = EasingMode.EaseIn }, 0, null);
            Animate(tile.Scale, ScaleTransform.ScaleYProperty, 0.4, 140, new CubicEase { EasingMode = EasingMode.EaseIn }, 0, null);
            Animate(tile.Visual, UIElement.OpacityProperty, 0, 140, null, 0, () => Relayout(remove));
        }

        // -------------------------------------------------------------- anywhere -> drawer (drop target)

        void OnDragEnter(object sender, DragEventArgs e)
        {
            dropImageRefused = false;
            if (dragItem == null) ShellOps.PlainDropImage(e.Data);
            OnDragOver(sender, e);
        }

        void OnDragOver(object sender, DragEventArgs e)
        {
            bool ok = dragItem != null || e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effects = ok ? (e.AllowedEffects & DragDropEffects.Link) != 0 ? DragDropEffects.Link : DragDropEffects.Copy : DragDropEffects.None;
            // Entered here rather than only in DragEnter, so the image comes back after the watchdog removed it.
            if (dropHelperIn) ShellOps.DropHelper(1, hwnd, null);
            else if (!dropImageRefused)
            {
                dropHelperIn = ShellOps.DropHelper(0, hwnd, e.Data);
                dropImageRefused = !dropHelperIn; // some sources have no image to show; once per drag is enough to learn that
            }
            if (ok) ShowMarker(InsertIndexAt(e.GetPosition(wrap)));
            lastInside = clock.ElapsedMilliseconds;
            e.Handled = true;
        }

        void OnDragLeave(object sender, DragEventArgs e)
        {
            // WPF raises DragLeave when crossing child elements too; only react when really leaving.
            Native.POINT p;
            if (Native.GetCursorPos(out p) && hot.Contains(p) && Native.GetAncestor(Native.WindowFromPoint(p), Native.GA_ROOT) == hwnd) return;
            EndDropImage();
            HideMarker();
        }

        void EndDropImage()
        {
            if (!dropHelperIn) return;
            dropHelperIn = false;
            ShellOps.DropHelper(2, hwnd, null);
        }

        void OnDrop(object sender, DragEventArgs e)
        {
            e.Handled = true;
            if (dropHelperIn) { ShellOps.DropHelper(3, hwnd, e.Data); dropHelperIn = false; }
            int index = InsertIndexAt(e.GetPosition(wrap));
            HideMarker();

            if (dragItem != null) // reorder within the drawer
            {
                string name = dragItem.Name;
                dragItem = null; // handled here; not a taskbar drop
                Relayout(() => InsertName(name, index));
                return;
            }

            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null) return;
            // Things already in the drawer are moved, not added again.
            var fresh = new List<string>();
            foreach (string f in files)
            {
                var existing = TileWithKey(ItemSource.KeyOf(f));
                if (existing != null) { MoveExisting(existing, index); continue; }
                fresh.Add(f);
            }
            if (fresh.Count == 0) return;
            Relayout(() =>
            {
                var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string f in fresh)
                {
                    try
                    {
                        if (!added.Add(ItemSource.KeyOf(f))) continue; // the same app twice in one drop
                        string created = ItemSource.Add(S, f);
                        string name = ItemSource.DisplayNameOf(created);
                        items.Add(new DrawerItem { Name = name, Path = created }); // so CurrentNames() sees it
                        InsertName(name, index++);
                    }
                    catch (Exception ex) { Log.Write(ex); }
                }
            });
        }

        // -------------------------------------------------------------- taskbar -> drawer (polled drag)

        void BeginTaskbarDrag(TaskbarPress d)
        {
            d.Active = true;
            suppressed = false;
            Native.POINT at;
            Native.GetCursorPos(out at);
            if (!d.NativeEnded && PhysicalMouse.LeftHeld) PhysicalMouse.Take(d, at);
            d.PinnedLnk = ShellOps.FindPinned(d.ButtonName, d.CleanName, d.AppId);
            string iconSource = d.PinnedLnk ?? (d.AppId != null ? @"shell:AppsFolder\" + d.AppId : null);
            ImageSource icon = iconSource != null ? ShellIcon.Get(iconSource, IconPx) : null;

            ShowOn(d.Taskbar);
            if (P == null) P = Palette.For(lightTheme);
            ghost = new Ghost(icon, S.IconSize, P);
            ghost.Show();
            if (d.Returning) at = PhysicalMouse.Hand; else Native.GetCursorPos(out at);
            ghost.MoveTo(at);
            CompositionTarget.Rendering += OnTaskbarDragFrame;
        }

        void OnTaskbarDragFrame(object sender, EventArgs e)
        {
            Native.POINT p;
            if (!Native.GetCursorPos(out p)) return;
            if (tbPress != null && tbPress.Returning) p = PhysicalMouse.Hand; // the cursor is away ending the taskbar's drag
            if (ghost != null) ghost.MoveTo(p);
            if (shown && hot.Contains(p)) ShowMarker(InsertIndexAt(wrap.PointFromScreen(new Point(p.X, p.Y))));
            else HideMarker();
        }

        void EndTaskbarDrag(TaskbarPress d, Native.POINT p)
        {
            bool accepted = false;
            int index = 0;
            // Whatever goes wrong working out the drop, the ghost must not stay behind.
            try
            {
                accepted = shown && hot.Contains(p);
                if (accepted) index = InsertIndexAt(wrap.PointFromScreen(new Point(p.X, p.Y)));
            }
            catch (Exception ex) { accepted = false; Log.Write(ex); }
            CompositionTarget.Rendering -= OnTaskbarDragFrame;
            try { HideMarker(); } catch (Exception ex) { Log.Write(ex); }
            if (ghost != null) { ghost.Dismiss(accepted); ghost = null; }
            lastInside = clock.ElapsedMilliseconds;
            if (accepted) CommitFromTaskbar(d, index);
        }

        void AbandonGhost()
        {
            CompositionTarget.Rendering -= OnTaskbarDragFrame;
            HideMarker();
            if (ghost != null) { ghost.Dismiss(false); ghost = null; }
        }

        // The tile already showing this app or group, if any. Only the drawer's own row counts: an app
        // inside a group is not a duplicate of the app on its own.
        Tile TileWithKey(params string[] keys)
        {
            foreach (var t in Tiles())
            {
                string k = ItemSource.KeyOf(t.Item.Path);
                if (keys.Any(x => x != null && string.Equals(x, k, StringComparison.OrdinalIgnoreCase))) return t;
            }
            return null;
        }

        // No second copy: the tile that's already there moves to where this one was dropped and bounces,
        // so it's clear what happened.
        void MoveExisting(Tile t, int index)
        {
            string name = t.Item.Name;
            Trace.Write("duplicate refused, moving " + name + " to " + index);
            Relayout(() => InsertName(name, index));
            var now = Tiles().FirstOrDefault(x => string.Equals(x.Item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (now == null) return;
            foreach (var prop in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
            {
                var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(420) };
                a.KeyFrames.Add(new EasingDoubleKeyFrame(1.28, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(130)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                a.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420)), new BounceEase { Bounces = 1, Bounciness = 3, EasingMode = EasingMode.EaseOut }));
                Timeline.SetDesiredFrameRate(a, frameRate);
                now.Scale.BeginAnimation(prop, a);
            }
        }

        void CommitFromTaskbar(TaskbarPress d, int index)
        {
            string pinnedKey = d.PinnedLnk != null ? ItemSource.KeyOf(d.PinnedLnk) : null;
            string appKey = d.AppId != null ? "app:" + d.AppId : null;
            // A group's button may not be pinned (or not findable); its name still says which group it is.
            string groupKey = pinnedKey != null && pinnedKey.StartsWith("group:") ? pinnedKey
                : !string.IsNullOrEmpty(d.CleanName) && Directory.Exists(Path.Combine(S.AppGroupFolder, d.CleanName)) ? "group:" + d.CleanName : null;
            var existing = TileWithKey(pinnedKey, appKey, groupKey);
            if (existing != null) { MoveExisting(existing, index); return; }

            // A hidden AppGroup group comes back as itself rather than as a copy of its shortcut.
            if (groupKey != null)
            {
                string group = groupKey.Substring(6);
                if (S.HideGroups.Remove(group))
                {
                    S.SaveHideGroups();
                    if (ItemSource.Enumerate(S).Any(x => string.Equals(x.Name, group, StringComparison.OrdinalIgnoreCase)))
                    {
                        Relayout(() => InsertName(group, index));
                        return;
                    }
                }
            }

            string name = d.CleanName;
            if (string.IsNullOrEmpty(name) && d.PinnedLnk != null) name = Path.GetFileNameWithoutExtension(d.PinnedLnk);
            if (string.IsNullOrEmpty(name) && d.AppId != null) name = d.AppId.Split('\\', '!').Last();
            name = ItemSource.SafeFileName(name ?? "App");

            string created = null;
            try
            {
                string target = ItemSource.Unique(Path.Combine(S.ItemsFolder, name + ".lnk"));
                if (d.PinnedLnk != null && File.Exists(d.PinnedLnk)) { File.Copy(d.PinnedLnk, target); created = target; }
                else created = ShellOps.ShortcutForAppId(d.AppId, target);
            }
            catch (Exception ex) { Log.Write(ex); }
            if (created == null) { Shake(); Log.Write("Could not resolve taskbar app '" + d.ButtonName + "' (" + d.AppId + ")"); return; }

            // Only now is it known what this opens, when the app's id alone didn't say.
            var same = TileWithKey(ItemSource.KeyOf(created));
            if (same != null)
            {
                try { File.Delete(created); } catch (Exception ex) { Log.Write(ex); }
                MoveExisting(same, index);
                return;
            }

            string display = ItemSource.DisplayNameOf(created);
            if (S.HideGroups.Remove(display)) S.SaveHideGroups();
            Relayout(() => InsertName(display, index));

            // Normally a copy: the taskbar keeps its button, and each bar keeps its own order.
            if (d.PinnedLnk != null && S.UnpinOnMove)
            {
                string lnk = d.PinnedLnk;
                var later = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                later.Tick += (o, e) => { later.Stop(); ShellOps.Unpin(lnk); };
                later.Start();
            }
        }

        // -------------------------------------------------------------- actions

        void Launch(DrawerItem item) { Launch(item, Tiles().FirstOrDefault(x => x.Item.Name == item.Name)); }

        void Launch(DrawerItem item, Tile tile)
        {
            if (item.IsAppGroup && tile != null) { OpenGroup(item, tile); return; }
            try
            {
                Native.AllowSetForegroundWindow(Native.ASFW_ANY); // let the launched app (or AppGroup's popup) come to front
                Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true });
            }
            catch (Exception ex) { Log.Write(ex); }
            if (S.HideAfterLaunch) HidePanel(false, "launched");
        }

        // -------------------------------------------------------------- AppGroup groups
        //
        // Clicking a group asks AppGroup (single instance) to show its "Popup Window". Like a taskbar
        // jump list, the drawer stays up while it's open, the popup is placed centered above the
        // group's icon, and the icon shows an "open" indicator. When the popup closes the drawer
        // goes away unless the cursor is still on it.

        const double GroupPopupGapDip = 4;   // between the popup's card and the drawer
        const int GroupPopupMarginPx = 11;   // AppGroup's window extends this far below its card
        const double AppGroupSpacingDip = 6; // AppGroup leaves this between its click point and its window

        Tile groupTile;
        int groupState;            // 0 none, 1 waiting for the popup, 2 popup open
        long groupAt;
        DispatcherTimer groupTimer;
        bool groupOldPopup;

        void OpenGroup(DrawerItem item, Tile t)
        {
            EndGroup(false);
            groupTile = t;
            groupState = 1;
            groupOldPopup = GroupPopup() != IntPtr.Zero; // another group's: AppGroup is about to replace it
            groupAt = clock.ElapsedMilliseconds;
            groupRects = new List<Rect>();
            groupRectsAt = -10000;
            groupMembers = GroupMembers(item);
            groupId = NotificationPings.GroupIdOf(GroupNameFor(item));
            groupExe = ShellOps.ShortcutTarget(item.Path);
            SetOpenIndicator(t, true);
            Trace.Write("GROUP open " + item.Name);
            try
            {
                Native.AllowSetForegroundWindow(Native.ASFW_ANY);
                Process.Start(GroupLaunch(item, t));
            }
            catch (Exception ex) { Log.Write(ex); EndGroup(false); return; }
            if (groupTimer == null)
            {
                groupTimer = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(8) };
                groupTimer.Tick += (o, e) => { try { GroupTick(); } catch (Exception ex) { Log.Write(ex); } };
            }
            groupTimer.Interval = TimeSpan.FromMilliseconds(8);
            groupTimer.Start();
        }

        // AppGroup's fork can open the popup at a given point instead of at the mouse, so it appears in its set
        // place rather than appearing under the cursor and then jumping there. A build that can't still works:
        // PlaceGroupPopup moves it. A popup under a top taskbar is also placed that way, as its height isn't known yet.
        ProcessStartInfo GroupLaunch(DrawerItem item, Tile t)
        {
            string exe = ShellOps.ShortcutTarget(item.Path), args = ShellOps.ShortcutArguments(item.Path);
            if (atTop || string.IsNullOrEmpty(exe) || string.IsNullOrEmpty(args)
                || !string.Equals(Path.GetFileName(exe), "AppGroup.exe", StringComparison.OrdinalIgnoreCase))
                return new ProcessStartInfo(item.Path) { UseShellExecute = true };
            double sc = Native.DpiOfWindow(hwnd) / 96.0;
            int x = (int)Math.Round(TileCenterX(t));
            int y = GroupPopupBottom(sc) + (int)Math.Round(AppGroupSpacingDip * sc);
            return new ProcessStartInfo(exe, args + " --anchor=" + x + "," + y) { UseShellExecute = true };
        }

        double TileCenterX(Tile t)
        {
            return (t.Visual.PointToScreen(new Point(0, 0)).X + t.Visual.PointToScreen(new Point(t.Visual.ActualWidth, 0)).X) / 2;
        }

        // Where the popup window's bottom edge goes. The window is a little larger than the card it draws.
        int GroupPopupBottom(double sc)
        {
            return (int)Math.Round(content.PointToScreen(new Point(0, 0)).Y) - (int)Math.Round(GroupPopupGapDip * sc) + GroupPopupMarginPx;
        }

        static IntPtr GroupPopup()
        {
            IntPtr h = Native.FindWindow("WinUIDesktopWin32WindowClass", "Popup Window");
            return h != IntPtr.Zero && Native.IsVisibleUncloaked(h) ? h : IntPtr.Zero;
        }

        void GroupTick()
        {
            long now = clock.ElapsedMilliseconds;
            IntPtr h = GroupPopup();
            if (groupTile == null || (!shown && groupState == 1)) { EndGroup(false); return; }
            if (groupState == 1)
            {
                // Don't take the popup still on screen for the new one, or it's dragged over with the old apps in it.
                if (groupOldPopup && (h == IntPtr.Zero || now - groupAt > 600)) groupOldPopup = false;
                if (!groupOldPopup && h != IntPtr.Zero && now - groupAt > 20)
                {
                    groupState = 2;
                    PlaceGroupPopup(h);
                    RightClickHook.Start(OnPopupRightClick);
                    groupTimer.Interval = TimeSpan.FromMilliseconds(30);
                    Trace.Write("GROUP popup shown");
                }
                else if (now - groupAt > 3000) { Trace.Write("GROUP popup never appeared"); EndGroup(true); }
                lastInside = now;
                return;
            }
            if (h == IntPtr.Zero) { Trace.Write("GROUP popup closed"); EndGroup(true); return; }
            RefreshGroupRects(h, now);
            if (shown && now - groupAt < 1500) PlaceGroupPopup(h); // keep it put if AppGroup re-positions it
            lastInside = now;                              // the drawer stays while the popup is open
        }

        // An open group's popup moves with its icon when the drawer parts around a window preview.
        void FollowGroupTile()
        {
            if (groupState != 2 || groupTile == null) return;
            IntPtr h = GroupPopup();
            if (h == IntPtr.Zero) return;
            PlaceGroupPopup(h);
            groupRectsAt = -10000; // its apps have moved too
        }

        // While parted, keeps the popup's card over the icons' side rather than over the preview.
        int KeepOverOwnSide(int x, int w, double sc)
        {
            double dx = groupTile.Split.X;
            if (Math.Abs(dx) < 0.01) return x;
            var side = Tiles().Where(t => dx < 0 ? t.Split.X < -0.01 : t.Split.X > 0.01).ToList();
            if (side.Count == 0) return x;
            double origin = content.PointToScreen(new Point(0, 0)).X;
            if (dx < 0)
            {
                double right = side.Max(t => LayoutInformation.GetLayoutSlot(t.Visual).Right + t.Split.X) + 2 * CardInset;
                return Math.Min(x, (int)Math.Round(origin + right * sc) - w + GroupPopupMarginPx);
            }
            double left = side.Min(t => LayoutInformation.GetLayoutSlot(t.Visual).Left + t.Split.X);
            return Math.Max(x, (int)Math.Round(origin + left * sc) - GroupPopupMarginPx);
        }

        void PlaceGroupPopup(IntPtr h)
        {
            Native.RECT r;
            if (!Native.GetWindowRect(h, out r) || groupTile == null) return;
            int w = r.Right - r.Left, hh = r.Bottom - r.Top;
            double sc = Native.DpiOfWindow(hwnd) / 96.0;
            double bottom = content.PointToScreen(new Point(0, content.ActualHeight)).Y;
            int gap = (int)Math.Round(8 * sc);
            // Rounds as AppGroup does for a popup opened at this point, so one opened that way isn't moved.
            int x = KeepOverOwnSide((int)Math.Round(TileCenterX(groupTile)) - w / 2, w, sc);
            int y = atTop ? (int)Math.Round(bottom) + gap : GroupPopupBottom(sc) - hh;
            var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
            if (Native.GetMonitorInfo(Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST), ref mi))
            {
                x = Math.Max(mi.rcWork.Left + gap, Math.Min(x, mi.rcWork.Right - w - gap));
                y = Math.Max(mi.rcWork.Top + gap, Math.Min(y, mi.rcWork.Bottom - hh));
            }
            if (Math.Abs(r.Left - x) > 1 || Math.Abs(r.Top - y) > 1)
                Native.SetWindowPos(h, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }

        void EndGroup(bool hideIfAway)
        {
            if (groupTimer != null) groupTimer.Stop();
            RightClickHook.Stop();
            if (groupState != 0 && menu != null) menu.Dismiss(); // an app's menu doesn't outlive its popup
            var t = groupTile;
            groupTile = null;
            groupState = 0;
            if (t != null)
            {
                SetOpenIndicator(t, false);
                if (!t.Visual.IsMouseOver) Fade(t, C.Clear, 1.0, 200);
            }
            if (!hideIfAway || !shown) return;
            Native.POINT p;
            if (Native.GetCursorPos(out p) && hot.Contains(p)) { lastInside = clock.ElapsedMilliseconds; return; }
            HidePanel(false, "group closed");
        }

        // The apps in a group's popup get the same menu as a drawer icon, from the same place the taskbar's
        // would be: just above the popup, centered on the app. AppGroup's own menu is one Shift away.
        List<string> groupMembers = new List<string>();
        volatile List<Rect> groupRects = new List<Rect>();
        long groupRectsAt;
        int groupRectsBusy;

        string groupId, groupExe;

        static string GroupNameFor(DrawerItem item)
        {
            string key = ItemSource.KeyOf(item.Path);
            return key.StartsWith("group:") ? key.Substring(6) : item.Name;
        }

        static List<string> GroupMembers(DrawerItem item)
        {
            List<string> members;
            return NotificationPings.ReadGroups().TryGetValue(GroupNameFor(item), out members) ? members : new List<string>();
        }

        // The options AppGroup's own menu has that the taskbar's doesn't.
        void AddGroupAppOptions(List<MenuEntry> entries, DrawerItem item)
        {
            entries.Add(new MenuEntry { Glyph = "\uE7EF", Text = "Run as administrator", Run = () =>
            {
                try
                {
                    Native.AllowSetForegroundWindow(Native.ASFW_ANY);
                    Process.Start(new ProcessStartInfo(item.Path) { UseShellExecute = true, Verb = "runas" });
                    if (S.HideAfterLaunch) HidePanel(false, "launched");
                }
                catch (System.ComponentModel.Win32Exception) { } // said no to the prompt
                catch (Exception ex) { Log.Write(ex); }
            } });
            entries.Add(new MenuEntry { Glyph = "\uE8DA", Text = "Open file location", Run = () =>
            {
                string target = item.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShellOps.ShortcutTarget(item.Path) : item.Path;
                if (string.IsNullOrEmpty(target) || !File.Exists(target) || Path.GetFileName(target).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) target = item.Path;
                Native.AllowSetForegroundWindow(Native.ASFW_ANY);
                Run("explorer.exe", "/select,\"" + target + "\"");
                if (S.HideAfterLaunch) HidePanel(false, "launched");
            } });
            string id = groupId, exe = groupExe;
            if (id != null && !string.IsNullOrEmpty(exe))
                entries.Add(new MenuEntry { Glyph = "\uE70F", Text = "Edit this group", Run = () =>
                {
                    Native.AllowSetForegroundWindow(Native.ASFW_ANY);
                    Run(exe, "EditGroupWindow --id=" + id);
                    if (S.HideAfterLaunch) HidePanel(false, "launched");
                } });
        }

        void RefreshGroupRects(IntPtr popup, long now)
        {
            if (now - groupRectsAt < 300 || Interlocked.Exchange(ref groupRectsBusy, 1) == 1) return;
            groupRectsAt = now;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var found = AutomationElement.FromHandle(popup).FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ClassNameProperty, "GridViewItem"));
                    var list = new List<Rect>();
                    foreach (AutomationElement el in found) list.Add(el.Current.BoundingRectangle);
                    groupRects = list;
                }
                catch { }
                Interlocked.Exchange(ref groupRectsBusy, 0);
            });
        }

        // Runs inside the mouse hook, so it only decides; the menu opens just after.
        bool OnPopupRightClick(Native.POINT p)
        {
            if (Native.Down(Native.VK_SHIFT)) return false;
            var rects = groupRects;
            var members = groupMembers;
            Trace.Write("popup right-click at " + p.X + "," + p.Y + ": " + rects.Count + " items, " + members.Count + " apps, shown=" + shown);
            // The items only say "AppGroup.PopupItem": their order is all that ties them to the group's apps,
            // so if the counts disagree, leave the click to AppGroup rather than risk the wrong app's menu.
            if (rects.Count == 0 || rects.Count != members.Count) return false;
            for (int i = 0; i < rects.Count; i++)
            {
                if (!rects[i].Contains(new Point(p.X, p.Y))) continue;
                string path = members[i];
                Rect at = rects[i];
                Dispatcher.BeginInvoke(new Action(() => OpenGroupAppMenu(path, at)));
                return true;
            }
            return false;
        }

        void OpenGroupAppMenu(string path, Rect at)
        {
            IntPtr popup = GroupPopup();
            Native.RECT r;
            if (popup == IntPtr.Zero || !Native.GetWindowRect(popup, out r)) return;
            if (menu != null) menu.Dismiss();
            var item = new DrawerItem { Name = GroupAppName(path), Path = path };
            ShowMenu(TileMenu(item, false), at.Left + at.Width / 2, atTop ? r.Bottom : r.Top, !atTop);
        }

        static string GroupAppName(string path)
        {
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    string description = FileVersionInfo.GetVersionInfo(path).FileDescription;
                    if (!string.IsNullOrWhiteSpace(description)) return description.Trim();
                }
                catch { }
            }
            return Path.GetFileNameWithoutExtension(path);
        }

        void SetOpenIndicator(Tile t, bool on)
        {
            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
            Animate(t.Pill, FrameworkElement.WidthProperty, on ? 16 : 6, 220, ease, 0, null);
            Animate(t.Pill, UIElement.OpacityProperty, on ? 1 : 0, 160, null, 0, null);
            if (on) Fade(t, C.Hover, 1.0, 120);
        }

        void OpenMenu(Tile tile)
        {
            if (menu != null) menu.Dismiss();
            DrawerItem item = tile == null ? null : tile.Item;
            var entries = item != null ? TileMenu(item) : DrawerMenu();

            // Anchor like the taskbar's menus: just above the bar (below it for a top taskbar),
            // centered on the icon that was right-clicked, or on the cursor for the background.
            Native.POINT cur;
            Native.GetCursorPos(out cur);
            double cx = cur.X;
            if (tile != null)
            {
                Point a = tile.Visual.PointToScreen(new Point(0, 0));
                Point b = tile.Visual.PointToScreen(new Point(tile.Visual.ActualWidth, tile.Visual.ActualHeight));
                cx = (a.X + b.X) / 2;
            }
            Point pt = panel.PointToScreen(new Point(0, 0));
            Point pb = panel.PointToScreen(new Point(panel.ActualWidth, panel.ActualHeight));

            ShowMenu(entries, cx, atTop ? pb.Y : pt.Y, !atTop);
        }

        void ShowMenu(List<MenuEntry> entries, double cx, double edgeY, bool above)
        {
            P = P ?? Palette.For(lightTheme);
            menu = new FlyoutMenu(entries, P, frameRate);
            menuOpen = true;
            var m = menu;
            m.Dismissed += () =>
            {
                if (menu == m) menu = null;
                menuOpen = false;
                lastInside = clock.ElapsedMilliseconds;
            };
            m.Open(cx, edgeY, above);
        }

        // -------------------------------------------------------------- notification pings

        NotificationPings pings;
        DispatcherTimer pingTimer;
        Dictionary<string, int> pingCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int pingTotal;
        List<StartSpot> startSpots = new List<StartSpot>();
        readonly Dictionary<IntPtr, StartBadgeWindow> startBadges = new Dictionary<IntPtr, StartBadgeWindow>();

        void OnPings(Dictionary<string, int> counts, int total)
        {
            pingCounts = counts;
            pingTotal = total;
            ApplyBadges();
            ApplyStartBadges();
        }

        void OnStartSpots(List<StartSpot> spots)
        {
            startSpots = spots;
            ApplyStartBadges();
        }

        void ApplyBadges()
        {
            foreach (var t in Tiles())
            {
                int n;
                pingCounts.TryGetValue(t.Item.Name, out n);
                Ping.Set(t.Badge, S.Badges ? n : 0);
            }
        }

        void ApplyStartBadges()
        {
            int total = S.Badges && S.StartBadge ? pingTotal : 0;
            var live = new HashSet<IntPtr>();
            foreach (var spot in startSpots)
            {
                live.Add(spot.Taskbar);
                StartBadgeWindow w;
                if (!startBadges.TryGetValue(spot.Taskbar, out w))
                {
                    if (total == 0) continue;
                    w = new StartBadgeWindow();
                    startBadges[spot.Taskbar] = w;
                }
                w.Place(spot, total);
            }
            foreach (var gone in startBadges.Keys.Where(k => !live.Contains(k)).ToList())
            {
                startBadges[gone].Close();
                startBadges.Remove(gone);
            }
            if (pingTimer != null) pingTimer.IsEnabled = total > 0 && startBadges.Count > 0;
        }

        // Exactly what the taskbar shows for this app, with "Unpin from taskbar" meaning the drawer.
        List<MenuEntry> TileMenu(DrawerItem item, bool inDrawer = true)
        {
            int px = (int)Math.Round(16 * iconScale);
            string appId = JumpList.AppIdOf(item.Path);
            string storeApp = JumpList.AppIdFromExplorerLink(item.Path); // its own icon would be Explorer's
            ImageSource icon = ShellIcon.Cached(storeApp != null ? @"shell:AppsFolder\" + storeApp : item.Path, px);
            Action launched = () => { if (S.HideAfterLaunch) HidePanel(false, "launched"); };

            var entries = JumpList.Read(appId, item.Path, px, icon, launched);
            if (entries.Count > 0) entries.Add(MenuEntry.Line());
            entries.Add(new MenuEntry { Image = icon, Text = item.Name, Run = () => { if (inDrawer) Launch(item); else Launch(item, null); } });
            if (inDrawer) entries.Add(new MenuEntry { Glyph = "\uE77A", Text = "Unpin from drawer", Run = () => RemoveItem(item) });
            else AddGroupAppOptions(entries, item);

            List<IntPtr> windows = AppWindows.HandlesFor(appId);
            if (windows.Count > 0)
            {
                if (JumpList.EndTaskEnabled())
                    entries.Add(new MenuEntry { Glyph = "\uE733", Text = "End task", Run = () => AppWindows.EndTask(windows) });
                entries.Add(new MenuEntry
                {
                    Glyph = "\uE711",
                    Text = windows.Count > 1 ? "Close all windows" : "Close window",
                    Run = () => AppWindows.Close(windows),
                });
            }
            return entries;
        }

        // Right-click on the drawer's background: the drawer's own options.
        List<MenuEntry> DrawerMenu()
        {
            var entries = new List<MenuEntry>();
            entries.Add(new MenuEntry { Glyph = "\uE8B7", Text = "Open drawer folder", Run = () => Run("explorer.exe", "\"" + S.ItemsFolder + "\"") });
            if (S.HideGroups.Count > 0)
                entries.Add(new MenuEntry { Glyph = "\uE7B3", Text = "Show hidden groups", Run = () => Relayout(() => { S.HideGroups.Clear(); S.SaveHideGroups(); }) });
            entries.Add(new MenuEntry { Glyph = "\uE713", Text = "Settings", Run = OpenSettings });
            entries.Add(new MenuEntry { Glyph = "\uE72C", Text = "Reload", Run = () => { settingsChanged = true; Reload(); } });
            entries.Add(new MenuEntry { Glyph = "\uE711", Text = "Quit TaskbarDrawer", Run = QuitApp });
            return entries;
        }

        // -------------------------------------------------------------- hidden icon & settings window

        TrayIcon tray;
        SettingsWindow settingsWindow;
        long trayMenuClosedAt = -10000;
        bool paused;

        public bool Paused
        {
            get { return paused; }
            set
            {
                paused = value;
                if (tray != null) tray.Text = paused ? "TaskbarDrawer (paused)" : "TaskbarDrawer";
                if (settingsWindow != null) settingsWindow.Refresh();
            }
        }

        public void ShowTrayMenu()
        {
            long now = clock.ElapsedMilliseconds;
            if (now - trayMenuClosedAt < 300) return; // that click was to close the menu, not to reopen it
            if (menu != null) menu.Dismiss();

            bool light = ResolveLightTheme();
            if (light != lightTheme || P == null) { lightTheme = light; dirty = true; P = Palette.For(light); }

            var entries = new List<MenuEntry>();
            entries.Add(new MenuEntry { Glyph = "\uE713", Text = "Settings", Run = OpenSettings });
            entries.Add(new MenuEntry { Glyph = "\uE8B7", Text = "Open drawer folder", Run = () => Run("explorer.exe", "\"" + S.ItemsFolder + "\"") });
            entries.Add(MenuEntry.Line());
            entries.Add(paused
                ? new MenuEntry { Glyph = "\uE768", Text = "Resume drawer", Run = () => Paused = false }
                : new MenuEntry { Glyph = "\uE769", Text = "Pause drawer", Run = () => Paused = true });
            entries.Add(new MenuEntry { Glyph = "\uE72C", Text = "Restart", Run = RestartApp });
            entries.Add(new MenuEntry { Glyph = "\uE711", Text = "Quit", Run = QuitApp });

            // Against the bar when opened from the bar; otherwise just above the cursor (the hidden icons flyout).
            Native.POINT cur;
            Native.GetCursorPos(out cur);
            Native.RECT tr;
            bool haveBar = Native.GetWindowRect(Native.FindWindow("Shell_TrayWnd", null), out tr);
            bool top = haveBar && tr.Top <= 0 && tr.Bottom - tr.Top < tr.Right - tr.Left;
            bool onBar = haveBar && tr.Contains(cur);
            double edge = onBar ? (top ? tr.Bottom : tr.Top) : cur.Y;
            ShowMenu(entries, cur.X, edge, !top);
            if (menu != null) menu.Dismissed += () => trayMenuClosedAt = clock.ElapsedMilliseconds;
        }

        public void OpenSettings()
        {
            if (settingsWindow == null)
            {
                settingsWindow = new SettingsWindow(this);
                settingsWindow.Closed += (o, e) => settingsWindow = null;
                settingsWindow.Show();
            }
            if (settingsWindow.WindowState == WindowState.Minimized) settingsWindow.WindowState = WindowState.Normal;
            settingsWindow.Activate();
            // Windows may refuse to bring a window forward; this gets it seen regardless.
            settingsWindow.Topmost = true;
            settingsWindow.Topmost = false;
        }

        public void AppExiting()
        {
            if (settingsWindow != null) settingsWindow.Flush();
            if (tray != null) { tray.Dispose(); tray = null; }
        }

        public void QuitApp() { Log.Write("Quit from the menu"); Application.Current.Shutdown(); }

        public void RestartApp()
        {
            Log.Write("Restart from the menu");
            if (Program.Supervised) { Application.Current.Shutdown(Program.ExitRestart); return; } // the watchdog starts it again
            try
            {
                string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                Process.Start(new ProcessStartInfo(exe, "--after=" + Process.GetCurrentProcess().Id) { UseShellExecute = false, WorkingDirectory = S.BaseDir });
            }
            catch (Exception ex) { Log.Write(ex); return; }
            Application.Current.Shutdown();
        }

        // Every AppGroup group, hidden or not.
        public List<string> AllGroups()
        {
            var list = new List<string>();
            try
            {
                if (!Directory.Exists(S.AppGroupFolder)) return list;
                foreach (string dir in Directory.GetDirectories(S.AppGroupFolder).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    string name = System.IO.Path.GetFileName(dir);
                    if (File.Exists(System.IO.Path.Combine(dir, name + ".lnk"))) list.Add(name);
                }
            }
            catch (Exception ex) { Log.Write(ex); }
            return list;
        }

        public void SetGroupShown(string name, bool shownInDrawer)
        {
            if (shownInDrawer)
            {
                Relayout(() => { S.HideGroups.Remove(name); S.SaveHideGroups(); });
                return;
            }
            var item = ItemSource.Enumerate(S).FirstOrDefault(i => i.IsAppGroup && string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
            if (item != null) RemoveItem(item);
            else Relayout(() => { S.HideGroups.Add(name); S.SaveHideGroups(); });
        }

        public void RemoveFromDrawer(DrawerItem item) { RemoveItem(item); }

        // Add an app from Windows' list, or a file, to the end of the drawer. False if it couldn't be added.
        public bool AddListedApp(string name, string appId)
        {
            return AddToEnd(() =>
            {
                string lnk = ItemSource.Unique(Path.Combine(S.ItemsFolder, ItemSource.SafeFileName(name) + ".lnk"));
                return ShellOps.ShortcutToListedApp(appId, lnk) ? lnk : null;
            });
        }

        public bool AddFile(string file) { return AddToEnd(() => ItemSource.Add(S, file)); }

        bool AddToEnd(Func<string> create)
        {
            if (dirty) Rebuild(); // not opened since something changed: know what's in it first
            string created = null;
            try { created = create(); } catch (Exception ex) { Log.Write(ex); }
            if (created == null) return false;
            if (TileWithKey(ItemSource.KeyOf(created)) != null) // already there
            {
                try { File.Delete(created); } catch (Exception ex) { Log.Write(ex); }
                return true;
            }
            string name = ItemSource.DisplayNameOf(created);
            Relayout(() => InsertName(name, items.Count));
            return true;
        }

        static void Run(string exe, string args)
        {
            try { Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Write(ex); }
        }

        // -------------------------------------------------------------- reload on change

        void Watch()
        {
            foreach (var w in watchers) w.Dispose();
            watchers.Clear();
            AddWatcher(S.ItemsFolder, "*", false, false);
            if (S.IncludeAppGroupGroups) AddWatcher(S.AppGroupFolder, "*", true, false);
            AddWatcher(S.BaseDir, "settings.ini", false, true);
            AddWatcher(S.BaseDir, "order.txt", false, false);
        }

        void AddWatcher(string dir, string filter, bool recursive, bool isSettings)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                var w = new FileSystemWatcher(dir, filter) { IncludeSubdirectories = recursive };
                w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite;
                FileSystemEventHandler h = (o, e) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (isSettings) settingsChanged = true;
                    reloadTimer.Stop();
                    reloadTimer.Start();
                }));
                w.Created += h; w.Changed += h; w.Deleted += h;
                w.Renamed += (o, e) => h(o, e);
                w.EnableRaisingEvents = true;
                watchers.Add(w);
            }
            catch (Exception ex) { Log.Write(ex); }
        }

        // Nothing will say when a settings.ini that was in use becomes free, so look again shortly.
        void RetrySettings()
        {
            var later = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            later.Tick += (o, e) => { later.Stop(); settingsChanged = true; Reload(); };
            later.Start();
        }

        void Reload()
        {
            if (settingsChanged)
            {
                settingsChanged = false;
                var fresh = Settings.Load();
                if (Settings.Stale) RetrySettings();
                else
                {
                    S = fresh;
                    Watch();
                    dirty = true;
                }
            }
            if (settingsWindow != null) settingsWindow.HostReloaded();
            // Our own edits already re-rendered; skip if nothing actually changed.
            if (!dirty && Signature(ItemSource.Enumerate(S)) == signature) return;
            Relayout(null);
        }

        // -------------------------------------------------------------- system settings

        bool ResolveLightTheme()
        {
            if (S.Theme == "light") return true;
            if (S.Theme == "dark") return false;
            try
            {
                object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0);
                return v is int && (int)v == 1;
            }
            catch { return false; }
        }

        string ResolveAlignment()
        {
            if (S.Alignment == "left" || S.Alignment == "right" || S.Alignment == "center") return S.Alignment;
            try
            {
                object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAl", 1);
                return v is int && (int)v == 0 ? "left" : "center";
            }
            catch { return "center"; }
        }
    }

    // Which top-level windows belong to a taskbar button (by AppUserModelID), and their shapes.
    static class AppWindows
    {
        // The app's taskbar windows, identified the way the taskbar itself does it.
        public static List<IntPtr> HandlesFor(string appId)
        {
            var result = new List<IntPtr>();
            if (string.IsNullOrEmpty(appId)) return result;
            Native.EnumWindows((h, l) =>
            {
                try
                {
                    if (Native.IsTaskbarWindow(h) && string.Equals(JumpList.AppIdOfWindow(h), appId, StringComparison.OrdinalIgnoreCase))
                        result.Add(h);
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            return result;
        }

        public static void Close(IEnumerable<IntPtr> windows)
        {
            foreach (IntPtr h in windows) Native.PostMessage(h, Native.WM_SYSCOMMAND, (IntPtr)Native.SC_CLOSE, IntPtr.Zero);
        }

        // Force-quit the processes behind these windows. Shared hosts (Explorer, and the frame that
        // hosts Store apps) serve other windows too, so they're never killed.
        public static void EndTask(IEnumerable<IntPtr> windows)
        {
            var done = new HashSet<uint>();
            foreach (IntPtr h in windows)
            {
                try
                {
                    uint pid;
                    Native.GetWindowThreadProcessId(h, out pid);
                    string name = Process.GetProcessById((int)pid).ProcessName;
                    if (string.Equals(name, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                    {
                        uint host = pid, inner = 0;
                        Native.EnumChildWindows(h, (c, l) =>
                        {
                            uint p;
                            Native.GetWindowThreadProcessId(c, out p);
                            if (p != host) { inner = p; return false; }
                            return true;
                        }, IntPtr.Zero);
                        pid = inner;
                    }
                    if (pid == 0 || string.Equals(name, "explorer", StringComparison.OrdinalIgnoreCase))
                    {
                        Close(new[] { h });
                        continue;
                    }
                    if (pid != (uint)Process.GetCurrentProcess().Id && done.Add(pid)) Process.GetProcessById((int)pid).Kill();
                }
                catch (Exception ex) { Log.Write("end task: " + ex.Message); }
            }
        }

        static readonly Guid IID_IPropertyStore = new Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");

        public static string ProcessPathOf(IntPtr h)
        {
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            IntPtr proc = OpenProcess(0x1000, false, pid);
            if (proc == IntPtr.Zero) return null;
            try
            {
                int len = 1024;
                var sb = new StringBuilder(len);
                return QueryFullProcessImageName(proc, 0, sb, ref len) ? sb.ToString() : null;
            }
            finally { CloseHandle(proc); }
        }

        static string ExeOf(IntPtr h)
        {
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            IntPtr proc = OpenProcess(0x1000, false, pid);
            if (proc == IntPtr.Zero) return null;
            try
            {
                int len = 1024;
                var sb = new StringBuilder(len);
                return QueryFullProcessImageName(proc, 0, sb, ref len) ? Path.GetFileNameWithoutExtension(sb.ToString()) : null;
            }
            finally { CloseHandle(proc); }
        }

        [StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid fmtid; public uint pid; }
        [StructLayout(LayoutKind.Sequential)] struct PROPVARIANT { public ushort vt; public ushort r1, r2, r3; public IntPtr p; public IntPtr p2; }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint c);
            [PreserveSig] int GetAt(uint i, out PROPERTYKEY k);
            [PreserveSig] int GetValue(ref PROPERTYKEY k, out PROPVARIANT v);
            [PreserveSig] int SetValue(ref PROPERTYKEY k, ref PROPVARIANT v);
            [PreserveSig] int Commit();
        }

        [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(IntPtr h, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);
        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT pv);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetApplicationUserModelId(IntPtr proc, ref int len, StringBuilder id);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr proc, int flags, StringBuilder name, ref int len);
    }

    // ------------------------------------------------------------------ notification pings
    //
    // The same counts AppGroup's badges use: toast and badge rows in the Windows notification store
    // that arrived after the app was last in the foreground, plus unread counts in window titles
    // like "(3) Inbox". A ping clears when the app is opened or the notification is dismissed.

    // The red counter itself, shared by drawer tiles and the Start button overlay.
    static class Ping
    {
        public const double Overhang = 6;
        static readonly Brush Fill = Frozen(Color.FromRgb(0xE2, 0x23, 0x34));
        static readonly Brush Edge = Frozen(Color.FromArgb(0x70, 0, 0, 0));

        static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        public static Border Make()
        {
            return new Border
            {
                Height = 16, MinWidth = 16, CornerRadius = new CornerRadius(8),
                Padding = new Thickness(3, 0, 3, 0),
                Background = Fill, BorderBrush = Edge, BorderThickness = new Thickness(1),
                IsHitTestVisible = false, Visibility = Visibility.Collapsed,
                Child = new TextBlock
                {
                    FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                    FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
        }

        public static void Set(Border badge, int count)
        {
            badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (count > 0) ((TextBlock)badge.Child).Text = count > 99 ? "99+" : count.ToString();
        }
    }

    sealed class StartSpot
    {
        public IntPtr Taskbar;
        public Rect Button;   // screen pixels
        public bool Visible;
        public double Scale;
    }

    // The ping over a taskbar's Start button: click-through, and never takes focus.
    sealed class StartBadgeWindow : Window
    {
        IntPtr h;
        double placedScale;
        readonly Border badge = Ping.Make();

        public StartBadgeWindow()
        {
            WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
            ShowInTaskbar = false; ShowActivated = false; Topmost = true; Focusable = false; IsHitTestVisible = false;
            ResizeMode = ResizeMode.NoResize; UseLayoutRounding = true;
            SizeToContent = SizeToContent.WidthAndHeight; Left = -20000; Top = -20000;
            Content = badge;
            SourceInitialized += (o, e) =>
            {
                h = new WindowInteropHelper(this).Handle;
                int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                Native.SetWindowLong(h, Native.GWL_EXSTYLE, (ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT) & ~Native.WS_EX_APPWINDOW);
                Native.ExcludeFromPeek(h);
                Native.KeepUnminimized(HwndSource.FromHwnd(h));
            };
        }

        public void Place(StartSpot spot, int count)
        {
            Ping.Set(badge, count);
            if (count == 0 || !spot.Visible) { if (IsVisible) Hide(); return; }
            bool first = !IsVisible;
            if (first) Show();
            int cx = (int)(spot.Button.Left + spot.Button.Width / 2), cy = (int)(spot.Button.Top + spot.Button.Height / 2);
            // Only a new monitor needs the extra hop (so WPF sizes it for that DPI); doing it on every
            // move would flash the ping in the wrong place as Start shifts.
            if (first || spot.Scale != placedScale)
            {
                placedScale = spot.Scale;
                Native.SetWindowPos(h, Native.HWND_TOPMOST, cx, cy, 0, 0, Native.SWP_NOACTIVATE | Native.SWP_NOSIZE);
            }
            UpdateLayout();
            Native.RECT r;
            if (!Native.GetWindowRect(h, out r)) return;
            int icon = (int)Math.Round(12 * spot.Scale), over = (int)Math.Round(Ping.Overhang * spot.Scale);
            Native.SetWindowPos(h, Native.HWND_TOPMOST, cx + icon + over - (r.Right - r.Left), cy - icon - over, 0, 0, Native.SWP_NOACTIVATE | Native.SWP_NOSIZE);
            VirtualDesktops.KeepOnCurrent(h);
        }

        // Clicking the taskbar raises it over other topmost windows.
        public void KeepOnTop()
        {
            if (h != IntPtr.Zero && IsVisible)
                Native.SetWindowPos(h, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOACTIVATE | Native.SWP_NOSIZE | Native.SWP_NOMOVE);
        }
    }

    // Who a drawer app is, in every form Windows might name it.
    sealed class AppIdentity
    {
        public readonly HashSet<string> Aumids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Exes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public const string EdgeFamily = "Microsoft.MicrosoftEdge.Stable_8wekyb3d8bbwe";

        // Same key format as AppGroup's seen.json.
        public string Key
        {
            get
            {
                if (Families.Count > 0) return "pkg:" + Families.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).First();
                if (Exes.Count > 0) return "exe:" + Exes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).First();
                return Aumids.Count > 0 ? "aumid:" + Aumids.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).First() : null;
            }
        }

        public void AddAumid(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            Aumids.Add(id);
            int bang = id.IndexOf('!');
            if (bang > 0) Families.Add(id.Substring(0, bang));
            string path = ShellOps.ExpandAppIdPath(id);
            if (path != null) AddExe(path);
        }

        public void AddExe(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            Exes.Add(path);
            string family = FamilyOfPath(path);
            if (family != null) Families.Add(family);
            if (Path.GetFileName(path).Equals("msedge.exe", StringComparison.OrdinalIgnoreCase))
            {
                Families.Add(EdgeFamily); // web app notifications arrive under Edge's package
                Aumids.Add("MSEdge");
            }
        }

        // C:\Program Files\WindowsApps\Name_1.2.3.4_x64__publisher\app.exe -> Name_publisher
        static readonly Regex AppsDir = new Regex(@"\\WindowsApps\\([^\\]+)\\", RegexOptions.IgnoreCase);
        public static string FamilyOfPath(string path)
        {
            Match m = AppsDir.Match(path ?? "");
            if (!m.Success) return null;
            string[] parts = m.Groups[1].Value.Split('_');
            return parts.Length >= 2 ? parts[0] + "_" + parts[parts.Length - 1] : null;
        }

        public bool Matches(string appId)
        {
            if (string.IsNullOrEmpty(appId)) return false;
            if (Aumids.Contains(appId)) return true;
            int bang = appId.IndexOf('!');
            if (bang > 0 && Families.Contains(appId.Substring(0, bang))) return true;
            string path = ShellOps.ExpandAppIdPath(appId);
            return path != null && Exes.Contains(path);
        }

        public bool MatchesWindow(string appId, string exe)
        {
            if (Matches(appId)) return true;
            if (string.IsNullOrEmpty(exe)) return false;
            if (Exes.Contains(exe)) return true;
            string family = FamilyOfPath(exe);
            return family != null && Families.Contains(family);
        }

        static readonly Regex AppsFolderArg = new Regex(@"shell:AppsFolder\\(\S+)", RegexOptions.IgnoreCase);

        public static AppIdentity For(string path)
        {
            var id = new AppIdentity();
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".lnk")
            {
                string target = ShellOps.ShortcutTarget(path);
                Match m = AppsFolderArg.Match(ShellOps.ShortcutArguments(path) ?? "");
                if (m.Success) id.AddAumid(m.Groups[1].Value.Trim('"'));
                else id.AddAumid(JumpList.AppIdOf(path));
                if (!string.IsNullOrEmpty(target) && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    !Path.GetFileName(target).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
                    id.AddExe(target);
            }
            else if (ext == ".exe") id.AddExe(path);
            return id.Key != null ? id : null;
        }
    }

    // Reads the notification store with the SQLite that's part of Windows. Read-only; never the contents
    // of a toast, and for badge rows only the count.
    static class NotificationStore
    {
        public sealed class Row { public string AppId; public bool IsBadge; public long Arrival, Expiry; public int Value; }

        const int SQLITE_OPEN_READONLY = 1, SQLITE_ROW = 100;
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2")] static extern int Open(byte[] path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close")] static extern int Close(IntPtr db);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_busy_timeout")] static extern int BusyTimeout(IntPtr db, int ms);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2")] static extern int Prepare(IntPtr db, byte[] sql, int length, out IntPtr stmt, IntPtr tail);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step")] static extern int Step(IntPtr stmt);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize")] static extern int Finalize(IntPtr stmt);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_text16")] static extern IntPtr ColumnText(IntPtr stmt, int col);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_int64")] static extern long ColumnLong(IntPtr stmt, int col);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_blob")] static extern IntPtr ColumnBlob(IntPtr stmt, int col);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_bytes")] static extern int ColumnBytes(IntPtr stmt, int col);

        const string Query = "SELECT h.PrimaryId, n.Type, n.ArrivalTime, n.ExpiryTime, CASE n.Type WHEN 'badge' THEN n.Payload END " +
                             "FROM Notification n JOIN NotificationHandler h ON h.RecordId = n.HandlerId WHERE n.Type IN ('toast','badge')";
        static readonly Regex BadgeValue = new Regex(@"value\s*=\s*[""']([^""']*)[""']");

        static byte[] Utf8(string s) { return Encoding.UTF8.GetBytes(s + "\0"); }

        public static List<Row> Read()
        {
            var rows = new List<Row>();
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Windows\Notifications\wpndatabase.db");
            IntPtr db;
            if (Open(Utf8(path), out db, SQLITE_OPEN_READONLY, IntPtr.Zero) != 0) { if (db != IntPtr.Zero) Close(db); return null; }
            try
            {
                BusyTimeout(db, 500);
                IntPtr stmt;
                if (Prepare(db, Utf8(Query), -1, out stmt, IntPtr.Zero) != 0) return null;
                try
                {
                    while (Step(stmt) == SQLITE_ROW)
                    {
                        var row = new Row { AppId = Marshal.PtrToStringUni(ColumnText(stmt, 0)), Arrival = ColumnLong(stmt, 2), Expiry = ColumnLong(stmt, 3) };
                        row.IsBadge = Marshal.PtrToStringUni(ColumnText(stmt, 1)) == "badge";
                        if (row.IsBadge) row.Value = ParseBadge(stmt);
                        if (!string.IsNullOrEmpty(row.AppId)) rows.Add(row);
                    }
                }
                finally { Finalize(stmt); }
            }
            finally { Close(db); }
            return rows;
        }

        static int ParseBadge(IntPtr stmt)
        {
            int size = ColumnBytes(stmt, 4);
            IntPtr blob = ColumnBlob(stmt, 4);
            if (size <= 0 || blob == IntPtr.Zero) return 0;
            var bytes = new byte[size];
            Marshal.Copy(blob, bytes, 0, size);
            Match m = BadgeValue.Match(Encoding.UTF8.GetString(bytes));
            if (!m.Success) return 0;
            int n;
            if (int.TryParse(m.Groups[1].Value, out n)) return Math.Max(0, n);
            return m.Groups[1].Value.Equals("none", StringComparison.OrdinalIgnoreCase) ? 0 : 1; // a glyph ("attention", "newMessage"...)
        }
    }

    // Works out the counts on a background thread so hovering the drawer never stutters.
    sealed class NotificationPings
    {
        // Start snaps to its new place when apps open and close. While a ping is on it we look a few times a second,
        // and every frame for a moment after it moves, so the badge keeps up with the move without reading the taskbar
        // 60 times a second all day. With no ping we don't look at it at all.
        const int IdleMs = 1000, SettledMs = 300, TrackMs = 16, TrackAfterMoveMs = 1000, CountMs = 2500;
        static readonly Regex TitleLeading = new Regex(@"^\s*\((\d{1,4})\+?\)\s");
        static readonly Regex TitleWords = new Regex(@"\b(\d{1,4})\+?\s+(?:new|unread)\s+(?:items?|messages?|notifications?|mentions?|alerts?)\b", RegexOptions.IgnoreCase);

        sealed class Target { public string Name; public List<AppIdentity> Apps; }
        sealed class Win { public string AppId, Exe; public int TitleCount; public bool Foreground; }

        readonly string seenPath;
        readonly Dispatcher ui;
        readonly Action<Dictionary<string, int>, int> onCounts;
        readonly Action<List<StartSpot>> onSpots;
        readonly Dictionary<string, long> seen = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<IntPtr, AutomationElement> startButtons = new Dictionary<IntPtr, AutomationElement>();
        volatile List<DrawerItem> pendingItems;
        List<Target> targets = new List<Target>();
        string lastCounts, lastSpots;
        int total;
        bool seenDirty, newBaseline;
        long lastSave, groupsStamp;
        List<DrawerItem> currentItems;

        public NotificationPings(string baseDir, Dispatcher ui, List<DrawerItem> items, Action<Dictionary<string, int>, int> onCounts, Action<List<StartSpot>> onSpots)
        {
            SetItems(items);
            seenPath = Path.Combine(baseDir, "seen.txt");
            this.ui = ui;
            this.onCounts = onCounts;
            this.onSpots = onSpots;
            var t = new Thread(Loop) { IsBackground = true, Name = "NotificationPings" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        public void SetItems(List<DrawerItem> items) { pendingItems = items.ToList(); }

        void Loop()
        {
            try { LoadSeen(); } catch (Exception ex) { Log.Write("pings: " + ex.Message); }
            long nextCount = 0, trackUntil = 0;
            var clock = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    if (clock.ElapsedMilliseconds >= nextCount)
                    {
                        nextCount = clock.ElapsedMilliseconds + CountMs;
                        Count();
                    }
                    // Only chase the Start button while there's a ping to put on it.
                    if (UpdateSpots(total > 0)) trackUntil = clock.ElapsedMilliseconds + TrackAfterMoveMs;
                }
                catch (Exception ex) { Log.Write("pings: " + ex.Message); }
                Thread.Sleep(total <= 0 ? IdleMs : clock.ElapsedMilliseconds < trackUntil ? TrackMs : SettledMs);
            }
        }

        // -------------------------------------------------------------- what's in the drawer

        static string GroupsPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"AppGroup\appgroups.json"); }
        }

        void RefreshTargets()
        {
            var incoming = pendingItems;
            long stamp = 0;
            try { if (File.Exists(GroupsPath)) stamp = File.GetLastWriteTimeUtc(GroupsPath).Ticks; } catch { }
            if (incoming == null && stamp == groupsStamp) return;
            if (incoming != null) { currentItems = incoming; pendingItems = null; }
            groupsStamp = stamp;
            if (currentItems == null) return;

            var groups = ReadGroups();
            var cache = new Dictionary<string, AppIdentity>(StringComparer.OrdinalIgnoreCase);
            var list = new List<Target>();
            foreach (var item in currentItems)
            {
                var t = new Target { Name = item.Name, Apps = new List<AppIdentity>() };
                if (item.IsAppGroup) AddGroup(t, GroupNameOf(item), groups, cache, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                else AddApp(t, item.Path, cache);
                list.Add(t);
            }
            targets = list;
        }

        static string GroupNameOf(DrawerItem item)
        {
            string args = (ShellOps.ShortcutArguments(item.Path) ?? "").Trim().Trim('"');
            return args.Length > 0 ? args : item.Name;
        }

        static void AddApp(Target t, string path, Dictionary<string, AppIdentity> cache)
        {
            AppIdentity id;
            if (!cache.TryGetValue(path, out id)) { id = AppIdentity.For(path); cache[path] = id; }
            if (id != null && !t.Apps.Any(a => a.Key == id.Key)) t.Apps.Add(id);
        }

        static void AddGroup(Target t, string name, Dictionary<string, List<string>> groups, Dictionary<string, AppIdentity> cache, HashSet<string> visited)
        {
            List<string> members;
            if (!visited.Add(name) || !groups.TryGetValue(name, out members)) return;
            foreach (string path in members)
            {
                bool nested = path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Path.GetFileName(ShellOps.ShortcutTarget(path) ?? ""), "AppGroup.exe", StringComparison.OrdinalIgnoreCase);
                string args = nested ? (ShellOps.ShortcutArguments(path) ?? "").Trim().Trim('"') : "";
                if (nested && args.Length > 0) AddGroup(t, args, groups, cache, visited);
                else AddApp(t, path, cache);
            }
        }

        public static string GroupIdOf(string name)
        {
            try
            {
                var root = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                    .DeserializeObject(File.ReadAllText(GroupsPath)) as Dictionary<string, object>;
                foreach (var entry in root)
                {
                    var group = entry.Value as Dictionary<string, object>;
                    object n;
                    if (group != null && group.TryGetValue("groupName", out n) && string.Equals(n as string, name, StringComparison.OrdinalIgnoreCase)) return entry.Key;
                }
            }
            catch (Exception ex) { Log.Write("group id: " + ex.Message); }
            return null;
        }

        public static Dictionary<string, List<string>> ReadGroups()
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(GroupsPath)) return result;
                var root = new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue }
                    .DeserializeObject(File.ReadAllText(GroupsPath)) as Dictionary<string, object>;
                if (root == null) return result;
                foreach (var entry in root.Values.OfType<Dictionary<string, object>>())
                {
                    object name, paths;
                    if (!entry.TryGetValue("groupName", out name) || !entry.TryGetValue("path", out paths)) continue;
                    var map = paths as Dictionary<string, object>;
                    if (name != null && map != null) result[name.ToString()] = map.Keys.ToList();
                }
            }
            catch (Exception ex) { Log.Write("groups: " + ex.Message); }
            return result;
        }

        // -------------------------------------------------------------- the counts

        void Count()
        {
            RefreshTargets();
            var rows = NotificationStore.Read();
            if (rows == null) return; // store busy: keep what's showing
            var windows = ReadWindows();
            long now = DateTime.UtcNow.ToFileTimeUtc();

            var perApp = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in targets.SelectMany(t => t.Apps))
            {
                string key = app.Key;
                if (perApp.ContainsKey(key)) continue;
                var mine = windows.Where(w => app.MatchesWindow(w.AppId, w.Exe)).ToList();
                if (mine.Any(w => w.Foreground)) { seen[key] = now; seenDirty = true; perApp[key] = 0; continue; }

                long since;
                if (!seen.TryGetValue(key, out since)) { since = now; seen[key] = now; seenDirty = true; newBaseline = true; }
                int toasts = 0, badge = 0;
                foreach (var r in rows)
                {
                    if (r.Arrival <= since || (r.Expiry != 0 && r.Expiry <= now) || !app.Matches(r.AppId)) continue;
                    if (r.IsBadge) badge = Math.Max(badge, r.Value); else toasts++;
                }
                perApp[key] = Math.Max(Math.Max(toasts, badge), mine.Count == 0 ? 0 : mine.Max(w => w.TitleCount));
            }

            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in targets) counts[t.Name] = t.Apps.Sum(a => perApp[a.Key]);
            int sum = perApp.Values.Sum(); // an app in two groups is still one app
            total = sum;

            string state = sum + "|" + string.Join(",", counts.Where(c => c.Value > 0).Select(c => c.Key + "=" + c.Value));
            if (state != lastCounts)
            {
                lastCounts = state;
                Trace.Write("PINGS " + state);
                ui.BeginInvoke(new Action(() => onCounts(counts, sum)));
            }
            // A new app's starting point can't wait: losing it would hide a ping after a restart.
            if (newBaseline || (seenDirty && Environment.TickCount - lastSave > 30000)) SaveSeen();
        }

        static List<Win> ReadWindows()
        {
            var list = new List<Win>();
            IntPtr foreground = Native.GetForegroundWindow();
            var title = new StringBuilder(512);
            Native.EnumWindows((h, l) =>
            {
                try
                {
                    if (!Native.IsTaskbarWindow(h)) return true;
                    var w = new Win { AppId = JumpList.AppIdOfWindow(h), Exe = AppWindows.ProcessPathOf(h), Foreground = h == foreground };
                    title.Length = 0;
                    Native.GetWindowTextW(h, title, title.Capacity);
                    w.TitleCount = TitleCount(title.ToString());
                    list.Add(w);
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        static int TitleCount(string title)
        {
            Match m = TitleLeading.Match(title);
            if (!m.Success) m = TitleWords.Match(title);
            int n;
            return m.Success && int.TryParse(m.Groups[1].Value, out n) ? n : 0;
        }

        // Last-seen times survive restarts. AppGroup's own record covers the time before this existed.
        void LoadSeen()
        {
            if (File.Exists(seenPath))
                foreach (string line in File.ReadAllLines(seenPath))
                {
                    int tab = line.LastIndexOf('\t');
                    long v;
                    if (tab > 0 && long.TryParse(line.Substring(tab + 1), out v)) seen[line.Substring(0, tab)] = v;
                }
            string appGroup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"AppGroup\Badges\seen.json");
            if (!File.Exists(appGroup)) return;
            var map = new System.Web.Script.Serialization.JavaScriptSerializer().DeserializeObject(File.ReadAllText(appGroup)) as Dictionary<string, object>;
            if (map == null) return;
            foreach (var kv in map)
            {
                long theirs = Convert.ToInt64(kv.Value), ours;
                if (!seen.TryGetValue(kv.Key, out ours) || theirs > ours) { seen[kv.Key] = theirs; seenDirty = true; }
            }
        }

        void SaveSeen()
        {
            lastSave = Environment.TickCount;
            seenDirty = newBaseline = false;
            try { File.WriteAllLines(seenPath, seen.Select(kv => kv.Key + "\t" + kv.Value).ToArray()); }
            catch (Exception ex) { Log.Write("seen: " + ex.Message); }
        }

        // -------------------------------------------------------------- the Start buttons

        // True if anything moved.
        bool UpdateSpots(bool active)
        {
            var spots = new List<StartSpot>();
            if (active)
            {
                IntPtr foreground = Native.GetForegroundWindow();
                foreach (IntPtr bar in Taskbars())
                {
                    Rect? button = StartButton(bar);
                    if (button == null) continue;
                    IntPtr mon = Native.MonitorFromWindow(bar, Native.MONITOR_DEFAULTTONEAREST);
                    var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
                    if (!Native.GetMonitorInfo(mon, ref mi)) continue;
                    Rect b = button.Value;
                    // An auto-hidden taskbar slides off the monitor; a fullscreen app covers it.
                    bool onScreen = b.Top >= mi.rcMonitor.Top && b.Bottom <= mi.rcMonitor.Bottom && b.Left >= mi.rcMonitor.Left && b.Right <= mi.rcMonitor.Right;
                    spots.Add(new StartSpot { Taskbar = bar, Button = b, Scale = Native.DpiOfMonitor(mon) / 96.0, Visible = onScreen && !CoversMonitor(foreground, mi.rcMonitor) });
                }
            }
            string state = string.Join(";", spots.Select(s => s.Taskbar + ":" + s.Button + ":" + s.Visible + ":" + s.Scale));
            if (state == lastSpots) return false;
            lastSpots = state;
            ui.BeginInvoke(DispatcherPriority.Send, new Action(() => onSpots(spots)));
            return true;
        }

        static IEnumerable<IntPtr> Taskbars()
        {
            IntPtr main = Native.FindWindow("Shell_TrayWnd", null);
            if (main != IntPtr.Zero) yield return main;
            IntPtr next = IntPtr.Zero;
            while ((next = Native.FindWindowEx(IntPtr.Zero, next, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero) yield return next;
        }

        Rect? StartButton(IntPtr bar)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    AutomationElement button;
                    if (!startButtons.TryGetValue(bar, out button) || button == null)
                    {
                        button = AutomationElement.FromHandle(bar).FindFirst(TreeScope.Descendants,
                            new PropertyCondition(AutomationElement.AutomationIdProperty, "StartButton"));
                        if (button == null) return null;
                        startButtons[bar] = button;
                    }
                    Rect r = button.Current.BoundingRectangle;
                    if (!r.IsEmpty && r.Width > 0) return r;
                    startButtons.Remove(bar);
                }
                catch { startButtons.Remove(bar); } // Explorer restarted, or the taskbar was rebuilt
            }
            return null;
        }

        static bool CoversMonitor(IntPtr window, Native.RECT monitor)
        {
            if (window == IntPtr.Zero) return false;
            string c = Native.ClassOf(window);
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return false;
            Native.RECT r;
            return Native.GetWindowRect(window, out r) && r.Left <= monitor.Left && r.Top <= monitor.Top && r.Right >= monitor.Right && r.Bottom >= monitor.Bottom;
        }
    }

    // ------------------------------------------------------------------ jump lists
    //
    // Reads an app's jump list the way the taskbar does, through the shell's own (undocumented)
    // interfaces, so the drawer shows the same entries in the same order. If a Windows update
    // changes them the menu just loses these sections; the app's own rows keep working.

    static class JumpList
    {
        [StructLayout(LayoutKind.Sequential)]
        struct APPDESTCATEGORY
        {
            public int Type;       // 0 custom, 1 known, 2 tasks
            public IntPtr NameOrSubType;
            public int Count;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 10)] public int[] Padding;
        }

        [ComImport, Guid("507101CD-F6AD-46C8-8E20-EEB9E6BAC47F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IInternalCustomDestinationList
        {
            [PreserveSig] int SetMinItems(uint n);
            [PreserveSig] int SetApplicationID([MarshalAs(UnmanagedType.LPWStr)] string id);
            [PreserveSig] int GetSlotCount(out uint n);
            [PreserveSig] int GetCategoryCount(out uint n);
            [PreserveSig] int GetCategory(uint index, int flags, out APPDESTCATEGORY category);
            [PreserveSig] int DeleteCategory(uint index, int permanently);
            [PreserveSig] int EnumerateCategoryDestinations(uint index, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object list);
        }

        [ComImport, Guid("E9C5EF8D-FD41-4F72-BA87-EB03BAD5817C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAutomaticDestinationList
        {
            [PreserveSig] int Initialize([MarshalAs(UnmanagedType.LPWStr)] string id, [MarshalAs(UnmanagedType.LPWStr)] string a, [MarshalAs(UnmanagedType.LPWStr)] string b);
            [PreserveSig] int HasList(out int has);
            [PreserveSig] int GetList(int type, int max, int flags, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object list);
        }

        [ComImport, Guid("92CA9DCD-5622-4bba-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IObjectArray
        {
            [PreserveSig] int GetCount(out uint n);
            [PreserveSig] int GetAt(uint index, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object item);
        }

        [ComImport, Guid("de25675a-72de-44b4-9373-05170450c140"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IApplicationResolver
        {
            [PreserveSig] int GetAppIDForShortcut([MarshalAs(UnmanagedType.Interface)] IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetAppIDForShortcutObject(IntPtr link, IntPtr item, [MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetAppIDForWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] out string id, IntPtr a, IntPtr b, IntPtr c);
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr ctx, ref Guid handler, ref Guid iid, out IntPtr result);
            [PreserveSig] int GetParent(out IShellItem parent);
            [PreserveSig] int GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        }

        [StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid Format; public uint Id; }
        [StructLayout(LayoutKind.Sequential)] struct PROPVARIANT { public ushort vt, r1, r2, r3; public IntPtr p, p2; }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint n);
            [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
            [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHCreateItemFromParsingName(string path, IntPtr ctx, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
        [DllImport("shell32.dll")] static extern int SHGetNameFromIDList(IntPtr pidl, uint form, out IntPtr name);
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int SHLoadIndirectString(string source, StringBuilder output, int size, IntPtr reserved);
        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT value);
        [DllImport("ole32.dll")] static extern void CoTaskMemFree(IntPtr p);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetPackagesByPackageFamily(string family, ref uint count, [Out] IntPtr[] names, ref uint length, IntPtr buffer);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetPackagePathByFullName(string fullName, ref uint length, StringBuilder path);

        const string AppModelProps = "9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3", SummaryProps = "F29F85E0-4FF9-1068-AB91-08002B27B3D9";
        const string AppsFolderPrefix = "::{4234D49B-0245-4DF3-B780-3893943456E1}\\";
        const uint SIGDN_NORMAL = 0, SIGDN_DESKTOPABSOLUTEPARSING = 0x80028000, SIGDN_FILESYSPATH = 0x80058000;
        const int KnownFrequent = 1, KnownRecent = 2;
        const int ListPinned = 0, ListRecent = 1, ListFrequent = 2;
        const string ExplorerAdvanced = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

        [ThreadStatic] static IApplicationResolver resolver;
        static IApplicationResolver Resolver
        {
            get
            {
                if (resolver == null)
                    resolver = (IApplicationResolver)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("660b90c8-73a9-4b58-8cae-355b7f55341b")));
                return resolver;
            }
        }

        public static bool EndTaskEnabled()
        {
            try { object v = Registry.GetValue(ExplorerAdvanced + @"\TaskbarDeveloperSettings", "TaskbarEndTask", 0); return v is int && (int)v != 0; }
            catch { return false; }
        }

        static int ExplorerSetting(string name, int def)
        {
            try { object v = Registry.GetValue(ExplorerAdvanced, name, def); return v is int ? (int)v : def; }
            catch { return def; }
        }

        public static string AppIdOfWindow(IntPtr hwnd)
        {
            try
            {
                string id;
                if (!Program.Basic && Resolver.GetAppIDForWindow(hwnd, out id, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) == 0 && !string.IsNullOrEmpty(id)) return id;
            }
            catch (Exception ex) { Log.Write("app id of a window: " + ex.Message); }
            return AppWindows.ProcessPathOf(hwnd); // what the taskbar goes by for a plain program
        }

        // The AppUserModelID the taskbar would group this shortcut under, or null.
        public static string AppIdOf(string path)
        {
            try
            {
                string direct = AppIdFromExplorerLink(path) ?? AppIdOfExe(path);
                if (direct != null) return direct;
                string id = null;
                IShellItem item;
                Guid iid = typeof(IShellItem).GUID;
                if (!Program.Basic && SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item) == 0 && item != null)
                {
                    try { if (Resolver.GetAppIDForShortcut(item, out id) == 0 && !string.IsNullOrEmpty(id)) return id; }
                    finally { Marshal.ReleaseComObject(item); }
                }
                return AppIdFromAppsFolderLink(path);
            }
            catch (Exception ex) { Log.Write("app id " + path + ": " + ex.Message); return null; }
        }

        // AppGroup's shortcuts to Store apps run "explorer.exe shell:AppsFolder\<id>", so the id is in the arguments.
        static readonly Regex ExplorerAppArg = new Regex(@"shell:AppsFolder\\(\S+)", RegexOptions.IgnoreCase);
        public static string AppIdFromExplorerLink(string path)
        {
            if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
            if (!string.Equals(Path.GetFileName(ShellOps.ShortcutTarget(path) ?? ""), "explorer.exe", StringComparison.OrdinalIgnoreCase)) return null;
            Match m = ExplorerAppArg.Match(ShellOps.ShortcutArguments(path) ?? "");
            return m.Success ? m.Groups[1].Value.Trim('"') : null;
        }

        // A bare program has no shortcut to ask about. Windows names it by its path, with the standard
        // folders written as their ids, and that form is what its windows report.
        static string AppIdOfExe(string path)
        {
            if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
            string family = AppIdentity.FamilyOfPath(path); // a Store app's program: nearly all are "!App"
            if (family != null) return family + "!App";
            var folders = new[]
            {
                new[] { Environment.GetFolderPath(Environment.SpecialFolder.System), "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}" },
                new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}" },
                new[] { Environment.ExpandEnvironmentVariables("%ProgramW6432%"), "{6D809377-6AF0-444B-8957-A3773F02200E}" },
            };
            foreach (var f in folders)
                if (f[0].Length > 3 && path.StartsWith(f[0] + "\\", StringComparison.OrdinalIgnoreCase)) return f[1] + path.Substring(f[0].Length);
            return path;
        }

        // Shortcuts to a Store app point into the Apps folder, where the item's name is its AppUserModelID.
        static string AppIdFromAppsFolderLink(string path)
        {
            if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
            var link = (ShellOps.IShellLinkW)new ShellOps.ShellLink();
            try
            {
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(path, 0);
                IntPtr pidl, name;
                link.GetIDList(out pidl);
                if (pidl == IntPtr.Zero) return null;
                try
                {
                    if (SHGetNameFromIDList(pidl, SIGDN_FILESYSPATH, out name) == 0) { CoTaskMemFree(name); return null; } // a plain file
                    if (SHGetNameFromIDList(pidl, SIGDN_DESKTOPABSOLUTEPARSING, out name) != 0) return null;
                    string full = Marshal.PtrToStringUni(name);
                    CoTaskMemFree(name);
                    if (string.IsNullOrEmpty(full)) return null;
                    if (full.StartsWith(AppsFolderPrefix, StringComparison.OrdinalIgnoreCase)) return full.Substring(AppsFolderPrefix.Length);
                    return full.StartsWith("::") ? null : full; // other virtual items (Control Panel...) aren't apps
                }
                finally { CoTaskMemFree(pidl); }
            }
            finally { Marshal.FinalReleaseComObject(link); }
        }

        // The sections above the app's own rows: Pinned, then the app's categories in its order.
        public static List<MenuEntry> Read(string appId, string appPath, int px, ImageSource appIcon, Action launched)
        {
            if (Program.Basic) return new List<MenuEntry>();
            var entries = new List<MenuEntry>();
            if (string.IsNullOrEmpty(appId)) return entries;
            var timer = Stopwatch.StartNew();
            try
            {
                var auto = (IAutomaticDestinationList)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("f0ae1542-f497-484b-a175-a20db09144ba")));
                bool hasAuto = auto.Initialize(appId, null, null) == 0;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (hasAuto) AddSection(entries, "Pinned", AutoList(auto, ListPinned, -1), appId, appPath, px, appIcon, launched, seen, int.MaxValue);

                var custom = (IInternalCustomDestinationList)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("77f10cf0-3db5-4966-b520-b7c54fd35ed6")));
                if (custom.SetApplicationID(appId) != 0) return entries;
                uint categories;
                if (custom.GetCategoryCount(out categories) != 0) return entries;

                var cats = new List<APPDESTCATEGORY>();
                int used = 0;
                for (uint i = 0; i < categories; i++)
                {
                    APPDESTCATEGORY c;
                    if (custom.GetCategory(i, 1, out c) != 0) { c = new APPDESTCATEGORY { Type = -1 }; }
                    if (c.Type == 0 || c.Type == 2) used += c.Count;
                    cats.Add(c);
                }

                // The built-in lists share what's left of the user's jump list length.
                int room = Math.Max(0, ExplorerSetting("JumpListItems_Maximum", 10) - used);
                bool trackDocs = ExplorerSetting("Start_TrackDocs", 1) != 0;
                Guid arrayId = typeof(IObjectArray).GUID;
                for (uint i = 0; i < categories; i++)
                {
                    APPDESTCATEGORY c = cats[(int)i];
                    if (c.Type == 1)
                    {
                        int known = (int)c.NameOrSubType.ToInt64();
                        if (!hasAuto || !trackDocs || (known != KnownRecent && known != KnownFrequent)) continue;
                        room -= AddSection(entries, known == KnownRecent ? "Recent" : "Frequent",
                            AutoList(auto, known == KnownRecent ? ListRecent : ListFrequent, room + seen.Count),
                            appId, appPath, px, appIcon, launched, seen, room);
                    }
                    else if (c.Type == 0 || c.Type == 2)
                    {
                        object list;
                        if (custom.EnumerateCategoryDestinations(i, ref arrayId, out list) != 0) continue;
                        string title = c.Type == 2 ? "Tasks" : Indirect(c.NameOrSubType != IntPtr.Zero ? Marshal.PtrToStringUni(c.NameOrSubType) : "");
                        AddSection(entries, title, list as IObjectArray, appId, appPath, px, appIcon, launched, seen, int.MaxValue);
                    }
                }
            }
            catch (Exception ex) { Log.Write("jump list " + appId + ": " + ex.Message); }
            Trace.Write("JUMP " + appId + " rows=" + entries.Count + " in " + timer.ElapsedMilliseconds + " ms");
            return entries;
        }

        static IObjectArray AutoList(IAutomaticDestinationList auto, int type, int max)
        {
            object list;
            Guid iid = typeof(IObjectArray).GUID;
            return auto.GetList(type, max, 1, ref iid, out list) == 0 ? list as IObjectArray : null;
        }

        static int AddSection(List<MenuEntry> entries, string title, IObjectArray list, string appId, string appPath, int px,
            ImageSource appIcon, Action launched, HashSet<string> seen, int limit)
        {
            uint count;
            if (list == null || limit <= 0 || list.GetCount(out count) != 0 || count == 0) return 0;
            Guid unknown = new Guid("00000000-0000-0000-C000-000000000046");
            var rows = new List<MenuEntry>();
            for (uint i = 0; i < count && rows.Count(r => !r.IsLine) < limit; i++)
            {
                object com;
                if (list.GetAt(i, ref unknown, out com) != 0 || com == null) continue;
                if (BoolProp(com, AppModelProps, 6)) { rows.Add(MenuEntry.Line()); continue; } // task separator

                object held = com;
                string name, key;
                ImageSource icon;
                Describe(com, appId, px, appIcon, out name, out key, out icon);
                if (string.IsNullOrEmpty(name) || (key != null && !seen.Add(key))) continue;
                rows.Add(new MenuEntry { Image = icon, Text = name, Run = () => { Invoke(held, appPath); if (launched != null) launched(); } });
            }
            if (rows.Count == 0) return 0;
            if (!string.IsNullOrEmpty(title)) entries.Add(MenuEntry.Header(title));
            entries.AddRange(rows);
            return rows.Count(r => !r.IsLine);
        }

        static void Describe(object com, string appId, int px, ImageSource appIcon, out string name, out string key, out ImageSource icon)
        {
            name = key = null;
            icon = null;
            var link = com as ShellOps.IShellLinkW;
            var item = com as IShellItem;
            if (link != null)
            {
                // Classic lists store the title in System.Title; WinRT JumpList items in their own property.
                name = Indirect(StringProp(com, SummaryProps, 2));
                if (string.IsNullOrEmpty(name)) name = Indirect(StringProp(com, AppModelProps, 27));
                var target = new StringBuilder(1024);
                try { link.GetPath(target, target.Capacity, IntPtr.Zero, 0); } catch { }
                string path = target.ToString();
                if (string.IsNullOrEmpty(name) && path.Length > 0) name = Path.GetFileNameWithoutExtension(path);

                icon = IconFromSpec(StringProp(com, AppModelProps, 29), appId, px);
                if (icon == null)
                {
                    var location = new StringBuilder(1024);
                    int index = 0;
                    try { link.GetIconLocation(location, location.Capacity, out index); } catch { }
                    if (location.Length > 0) icon = ShellIcon.FromFile(location.ToString(), index, px);
                }
                if (icon == null && path.Length > 0) icon = ShellIcon.Cached(path, px);
            }
            else if (item != null)
            {
                item.GetDisplayName(SIGDN_NORMAL, out name);
                string parsing;
                if (item.GetDisplayName(SIGDN_DESKTOPABSOLUTEPARSING, out parsing) == 0 && !string.IsNullOrEmpty(parsing))
                {
                    key = parsing; // an item can be both pinned and recent; it's only listed once
                    icon = ShellIcon.Cached(parsing, px);
                }
            }
            if (icon == null) icon = appIcon;
        }

        // A path, or an ms-appx:/// address inside the app's package (with its scale variants).
        static ImageSource IconFromSpec(string spec, string appId, int px)
        {
            if (string.IsNullOrEmpty(spec)) return null;
            const string appx = "ms-appx:///";
            if (!spec.StartsWith(appx, StringComparison.OrdinalIgnoreCase)) return ShellIcon.FromFile(spec, 0, px);
            string root = PackagePath(appId);
            if (root == null) return null;
            string file = Path.Combine(root, spec.Substring(appx.Length).Replace('/', '\\'));
            if (File.Exists(file)) return ShellIcon.FromFile(file, 0, px);
            string dir = Path.GetDirectoryName(file);
            if (!Directory.Exists(dir)) return null;
            string best = Directory.GetFiles(dir, Path.GetFileNameWithoutExtension(file) + ".*" + Path.GetExtension(file))
                .OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
            return best != null ? ShellIcon.FromFile(best, 0, px) : null;
        }

        static string PackagePath(string appId)
        {
            int bang = appId.IndexOf('!');
            if (bang <= 0) return null;
            string family = appId.Substring(0, bang);
            uint count = 0, length = 0;
            GetPackagesByPackageFamily(family, ref count, null, ref length, IntPtr.Zero);
            if (count == 0 || length == 0) return null;
            var names = new IntPtr[count];
            IntPtr buffer = Marshal.AllocHGlobal((int)length * 2);
            try
            {
                if (GetPackagesByPackageFamily(family, ref count, names, ref length, buffer) != 0) return null;
                string full = Marshal.PtrToStringUni(names[0]);
                uint size = 1024;
                var path = new StringBuilder((int)size);
                return GetPackagePathByFullName(full, ref size, path) == 0 ? path.ToString() : null;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        static void Invoke(object com, string appPath)
        {
            Native.AllowSetForegroundWindow(Native.ASFW_ANY);
            var link = com as ShellOps.IShellLinkW;
            if (link != null)
            {
                // Run a saved copy, so everything the entry carries (arguments, activation, app id) applies.
                string dir = Path.Combine(Path.GetTempPath(), "TaskbarDrawer");
                Directory.CreateDirectory(dir);
                foreach (string old in Directory.GetFiles(dir, "*.lnk"))
                    try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(old) > TimeSpan.FromMinutes(1)) File.Delete(old); } catch { }
                string temp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".lnk");
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Save(temp, true);
                Process.Start(new ProcessStartInfo(temp) { UseShellExecute = true });
                return;
            }
            var item = com as IShellItem;
            if (item == null) return;
            string file;
            if (item.GetDisplayName(SIGDN_FILESYSPATH, out file) == 0 && !string.IsNullOrEmpty(file))
            {
                // A document opens in the app whose list it came from, not just the default for its type.
                string exe = ShellOps.ShortcutTarget(appPath);
                bool byApp = File.Exists(file) && !string.IsNullOrEmpty(exe) && exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe);
                Process.Start(byApp
                    ? new ProcessStartInfo(exe, "\"" + file + "\"") { UseShellExecute = true }
                    : new ProcessStartInfo(file) { UseShellExecute = true });
                return;
            }
            string parsing;
            if (item.GetDisplayName(SIGDN_DESKTOPABSOLUTEPARSING, out parsing) == 0 && !string.IsNullOrEmpty(parsing))
                Process.Start(new ProcessStartInfo(parsing) { UseShellExecute = true });
        }

        static string Indirect(string text)
        {
            if (string.IsNullOrEmpty(text) || text[0] != '@') return text;
            var sb = new StringBuilder(1024);
            return SHLoadIndirectString(text, sb, sb.Capacity, IntPtr.Zero) == 0 ? sb.ToString() : text;
        }

        static string StringProp(object com, string format, uint id)
        {
            var store = com as IPropertyStore;
            if (store == null) return null;
            var key = new PROPERTYKEY { Format = new Guid(format), Id = id };
            PROPVARIANT value;
            if (store.GetValue(ref key, out value) != 0) return null;
            try
            {
                if (value.p == IntPtr.Zero) return null;
                return value.vt == 31 ? Marshal.PtrToStringUni(value.p) : value.vt == 8 ? Marshal.PtrToStringBSTR(value.p) : null;
            }
            finally { PropVariantClear(ref value); }
        }

        static bool BoolProp(object com, string format, uint id)
        {
            var store = com as IPropertyStore;
            if (store == null) return false;
            var key = new PROPERTYKEY { Format = new Guid(format), Id = id };
            PROPVARIANT value;
            if (store.GetValue(ref key, out value) != 0) return false;
            bool on = value.vt == 11 && (value.p.ToInt64() & 0xFFFF) != 0;
            PropVariantClear(ref value);
            return on;
        }
    }

    // ------------------------------------------------------------------ virtual desktops

    static class VirtualDesktops
    {
        [ComImport, Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IVirtualDesktopManager
        {
            [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr hwnd, out int onCurrent);
            [PreserveSig] int GetWindowDesktopId(IntPtr hwnd, out Guid id);
            [PreserveSig] int MoveWindowToDesktop(IntPtr hwnd, [In] ref Guid id);
        }

        static IVirtualDesktopManager vdm;
        static bool failed;

        // Make sure the drawer is on the desktop the user is looking at.
        public static void KeepOnCurrent(IntPtr hwnd)
        {
            if (failed || hwnd == IntPtr.Zero) return;
            try
            {
                if (vdm == null)
                    vdm = (IVirtualDesktopManager)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a")));
                int on;
                if (vdm.IsWindowOnCurrentVirtualDesktop(hwnd, out on) != 0 || on != 0) return;
                IntPtr fg = Native.GetForegroundWindow();
                Guid id;
                if (fg != IntPtr.Zero && vdm.GetWindowDesktopId(fg, out id) == 0 && id != Guid.Empty)
                    vdm.MoveWindowToDesktop(hwnd, ref id);
            }
            catch (Exception ex) { failed = true; Log.Write(ex); }
        }
    }

    // ------------------------------------------------------------------ Win32

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx, cy; }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left, Top, Right, Bottom;
            public bool Contains(POINT p) { return p.X >= Left && p.X < Right && p.Y >= Top && p.Y < Bottom; }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAP
        {
            public int bmType, bmWidth, bmHeight, bmWidthBytes;
            public ushort bmPlanes, bmBitsPixel;
            public IntPtr bmBits;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth, biHeight;
            public ushort biPlanes, biBitCount;
            public uint biCompression, biSizeImage;
            public int biXPelsPerMeter, biYPelsPerMeter;
            public uint biClrUsed, biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }

        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_EX_APPWINDOW = 0x40000, WS_EX_TRANSPARENT = 0x20;
        public const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3, WM_DISPLAYCHANGE = 0x7E;
        public const uint GA_ROOT = 2, MONITOR_DEFAULTTONEAREST = 2;
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const int VK_LBUTTON = 1, VK_RBUTTON = 2, VK_MBUTTON = 4, VK_SHIFT = 0x10, VK_ESCAPE = 0x1B, ASFW_ANY = -1;
        public const int VK_MENU = 0x12;

        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO mi);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr m, int type, out uint x, out uint y);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int idx);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int idx, int v);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string dev, int mode, ref DEVMODE dm);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll", EntryPoint = "GetObjectW")] public static extern int GetObject(IntPtr h, int size, ref BITMAP bm);
        [DllImport("gdi32.dll")] public static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, [Out] byte[] bits, ref BITMAPINFOHEADER bi, uint usage);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr h);

        public static bool Down(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

        public static bool IsVisibleUncloaked(IntPtr h)
        {
            if (!IsWindowVisible(h)) return false;
            int cloaked;
            return !(DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0);
        }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
        // Keep a window on screen during Aero Peek (hovering a preview thumbnail hides all other windows).
        public static void ExcludeFromPeek(IntPtr h)
        {
            try { int on = 1; DwmSetWindowAttribute(h, 12 /* DWMWA_EXCLUDED_FROM_PEEK */, ref on, 4); } catch { }
        }

        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);

        [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
        public static string ClassOf(IntPtr h)
        {
            var sb = new StringBuilder(128);
            return GetClassName(h, sb, sb.Capacity) > 0 ? sb.ToString() : "";
        }

        public static uint DpiOfMonitor(IntPtr mon)
        {
            uint x, y;
            try { if (GetDpiForMonitor(mon, 0, out x, out y) == 0 && x > 0) return x; } catch { }
            return 96;
        }

        public static uint DpiOfWindow(IntPtr h)
        {
            try { uint d = GetDpiForWindow(h); if (d > 0) return d; } catch { }
            return 96;
        }

        // Highest refresh rate of the primary display, so animations aren't capped at 60 fps.
        public static int RefreshRate()
        {
            try
            {
                var dm = new DEVMODE();
                dm.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
                if (EnumDisplaySettings(null, -1, ref dm) && dm.dmDisplayFrequency > 1)
                    return Math.Max(60, Math.Min(360, dm.dmDisplayFrequency));
            }
            catch { }
            return 60;
        }

        public delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumProc p, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder text, int size);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        public const int WM_SYSCOMMAND = 0x112, SC_CLOSE = 0xF060;
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT wp);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);

        // Minimizing everything, which Windows can also do when a monitor is unplugged, takes the drawer's windows with
        // it. They have no taskbar button to bring them back, and a minimized window can be moved but not sized, so it
        // would stay a sliver in the corner with its icons cut off. True if it was minimized.
        public static bool Unminimize(IntPtr h)
        {
            if (h == IntPtr.Zero || !IsIconic(h)) return false;
            ShowWindow(h, 4 /* SW_SHOWNOACTIVATE */);
            return true;
        }

        // Undoes it as soon as it happens, for a window that's always there.
        public static void KeepUnminimized(System.Windows.Interop.HwndSource source)
        {
            source.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg == 0x5 /* WM_SIZE */ && w == (IntPtr)1 /* SIZE_MINIMIZED */)
                    source.Dispatcher.BeginInvoke(new Action(() => Unminimize(h)));
                return IntPtr.Zero;
            });
        }

        public static void BringForward(IntPtr h)
        {
            if (IsIconic(h)) ShowWindowAsync(h, 9 /* SW_RESTORE */);
            SetForegroundWindow(h);
        }
        [StructLayout(LayoutKind.Sequential)]
        struct WINDOWPLACEMENT { public int length, flags, showCmd; public POINT min, max; public RECT normal; }

        // A window that gets a taskbar button / preview: visible, uncloaked, unowned, not a tool window.
        public static bool IsTaskbarWindow(IntPtr h)
        {
            if (!IsWindowVisible(h) || GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero) return false;
            int ex = GetWindowLong(h, GWL_EXSTYLE);
            if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0) return false;
            int cloaked;
            if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return false;
            return true;
        }

        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT v, int size);

        // The window Windows 11 hosts taskbar previews in, on the taskbar's monitor, while one is showing.
        public static IntPtr PreviewHost(IntPtr taskbar)
        {
            if (taskbar == IntPtr.Zero) return IntPtr.Zero;
            IntPtr mon = MonitorFromWindow(taskbar, MONITOR_DEFAULTTONEAREST), t = IntPtr.Zero;
            while ((t = FindWindowEx(IntPtr.Zero, t, "XamlExplorerHostIslandWindow", null)) != IntPtr.Zero)
            {
                if (!IsWindowVisible(t) || MonitorFromWindow(t, MONITOR_DEFAULTTONEAREST) != mon) continue;
                int cloaked;
                if (DwmGetWindowAttribute(t, 14 /* DWMWA_CLOAKED */, out cloaked, 4) == 0 && cloaked != 0) continue;
                return t;
            }
            // Never by that name on this PC? Then perhaps Windows calls it something else now.
            if (knownHost || FindWindowEx(IntPtr.Zero, IntPtr.Zero, "XamlExplorerHostIslandWindow", null) != IntPtr.Zero) { knownHost = true; return IntPtr.Zero; }
            return LikelyPreview(taskbar, mon);
        }

        static bool knownHost;

        // Something of the taskbar's own, standing on it, with the cursor's column in it: wide and tall enough to be a preview.
        static IntPtr LikelyPreview(IntPtr taskbar, IntPtr mon)
        {
            uint shell;
            RECT bar;
            POINT p;
            if (GetWindowThreadProcessId(taskbar, out shell) == 0 || !GetWindowRect(taskbar, out bar) || !GetCursorPos(out p)) return IntPtr.Zero;
            double sc = DpiOfMonitor(mon) / 96.0;
            IntPtr found = IntPtr.Zero;
            EnumWindows((h, l) =>
            {
                uint pid;
                RECT r;
                if (!IsVisibleUncloaked(h) || GetWindowThreadProcessId(h, out pid) == 0 || pid != shell || h == taskbar) return true;
                if ((GetWindowLong(h, GWL_EXSTYLE) & 8 /* WS_EX_TOPMOST */) == 0 || !PreviewBounds(h, out r)) return true;
                int w = r.Right - r.Left, ht = r.Bottom - r.Top;
                bool onBar = Math.Abs(r.Bottom - bar.Top) < 40 * sc || Math.Abs(r.Top - bar.Bottom) < 40 * sc;
                if (!onBar || w < 100 * sc || ht < 80 * sc || w > (bar.Right - bar.Left) * 0.95 || p.X < r.Left || p.X > r.Right) return true;
                found = h;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        [DllImport("user32.dll")] static extern int GetWindowRgnBox(IntPtr h, out RECT r);

        // The preview host's clip region, in screen pixels: the preview plus a margin.
        public static bool PreviewBounds(IntPtr host, out RECT bounds)
        {
            bounds = new RECT();
            RECT box, win;
            int kind = GetWindowRgnBox(host, out box); // 2 = simple, 3 = complex; anything else isn't a clip
            if (!GetWindowRect(host, out win)) return false;
            if (kind == 0) // not clipped at all: then it would be as big as the preview itself
            {
                MONITORINFO mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                if (!GetMonitorInfo(MonitorFromWindow(host, MONITOR_DEFAULTTONEAREST), ref mi)
                    || win.Right - win.Left >= (mi.rcMonitor.Right - mi.rcMonitor.Left) * 0.95 || win.Right - win.Left < 16) return false;
                bounds = win;
                return true;
            }
            if ((kind != 2 && kind != 3) || box.Right - box.Left < 16) return false;
            bounds.Left = win.Left + box.Left; bounds.Right = win.Left + box.Right;
            bounds.Top = win.Top + box.Top; bounds.Bottom = win.Top + box.Bottom;
            return true;
        }

        // Older builds show previews in a real TaskListThumbnailWnd; return its rectangle if one is up.
        public static bool LegacyThumbnailRect(out RECT rect)
        {
            rect = new RECT();
            IntPtr t = IntPtr.Zero;
            while ((t = FindWindowEx(IntPtr.Zero, t, "TaskListThumbnailWnd", null)) != IntPtr.Zero)
            {
                if (!IsWindowVisible(t)) continue;
                int cloaked;
                if (DwmGetWindowAttribute(t, 14 /* DWMWA_CLOAKED */, out cloaked, 4) == 0 && cloaked != 0) continue;
                RECT r;
                if (GetWindowRect(t, out r) && r.Right - r.Left > 8 && r.Bottom - r.Top > 8) { rect = r; return true; }
            }
            return false;
        }
    }
}
