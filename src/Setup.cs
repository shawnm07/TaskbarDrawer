// Makes TaskbarDrawer.exe its own installer: run from anywhere (a Downloads folder, say), it puts itself in
// %LOCALAPPDATA%\TaskbarDrawer, starts at sign-in and opens the drawer. Run again, a newer one upgrades the installed
// one and keeps its settings and icons. Windows Settings > Apps uninstalls it.
// Language level: C# 5.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace TaskbarDrawer
{
    static class Setup
    {
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\TaskbarDrawer";
        const string MutexName = @"Local\TaskbarDrawer.Setup";
        const int MinBuild = 17763; // Windows 10 1809

        static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskbarDrawer");
        static readonly string Exe = Path.Combine(Dir, "TaskbarDrawer.exe");
        public static readonly string Items = Path.Combine(Dir, "Items");
        static readonly string StartupLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "TaskbarDrawer.lnk");
        static readonly string Self = Assembly.GetExecutingAssembly().Location;

        // By its full path: by name alone, a file called the same beside the installer (in Downloads, say) would run instead.
        public static string Windows(string program) { return Path.Combine(Environment.SystemDirectory, program); }

        // A copy that has been running from its own folder keeps its settings and icons there, so it's left alone.
        public static bool IsNeeded()
        {
            string here = Path.GetDirectoryName(Self);
            if (string.Equals(here.TrimEnd('\\'), Dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
            return !(File.Exists(Path.Combine(here, "settings.ini")) && Directory.Exists(Path.Combine(here, "Items")));
        }

        public static int Install()
        {
            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created) return 0; // double-clicked twice
                try
                {
                    if (Environment.OSVersion.Version.Build < MinBuild)
                    {
                        Say("TaskbarDrawer needs Windows 11, or Windows 10 version 1809 or later.", Forms.MessageBoxIcon.Information);
                        return 1;
                    }
                    bool first = !File.Exists(Exe);
                    if (first || VersionOf(Exe) <= VersionOf(Self)) CopyIn(first); // the same version again repairs it
                    if (AppGroupSetup.Included) AppGroupSetup.Prepare();
                    Process.Start(new ProcessStartInfo(Exe, "--welcome") { UseShellExecute = false, WorkingDirectory = Dir });
                    if (AppGroupSetup.Included) AppGroupSetup.Install(Exe, first);
                    GC.KeepAlive(mutex);
                    return 0;
                }
                catch (Exception ex)
                {
                    Say("TaskbarDrawer couldn't be installed.\n\n" + ex.Message, Forms.MessageBoxIcon.Error);
                    return 1;
                }
            }
        }

        static void CopyIn(bool first)
        {
            string ini = Path.Combine(Dir, "settings.ini");
            Directory.CreateDirectory(Items);
            StopRunning();
            // Run from inside a zip, Windows makes it read-only. The installed one mustn't be, or it couldn't be replaced or removed.
            if (File.Exists(Exe)) File.SetAttributes(Exe, FileAttributes.Normal);
            for (int i = 0; ; i++)
            {
                try { WriteExe(); File.SetAttributes(Exe, FileAttributes.Normal); break; }
                catch (Exception ex) // the old one may take a moment to let go
                {
                    if (i == 9 || !(ex is IOException || ex is UnauthorizedAccessException)) throw;
                    Thread.Sleep(300);
                }
            }
            if (!File.Exists(ini))
                using (var from = Assembly.GetExecutingAssembly().GetManifestResourceStream("settings.ini"))
                using (var to = File.Create(ini)) from.CopyTo(to);

            if (first && !Ini.Read(ini).ContainsKey(PreviewDelay.Key)) Ini.Write(ini, PreviewDelay.Key, PreviewDelay.Default.ToString());

            // The same choices as install.ps1: an upgrade doesn't bring back what you've removed or turned off.
            if (first) ShellOps.CreateShortcut(Path.Combine(Items, "TaskbarDrawer.lnk"), Exe);
            if (first && AppGroupSetup.Included) AppGroupSetup.OrderDrawer(Path.Combine(Dir, "order.txt"));
            if (first || File.Exists(StartupLink)) ShellOps.CreateShortcut(StartupLink, Exe);
            Register();
        }

        // The package with AppGroup carries the plain program inside it, so what's installed isn't as big as the package.
        static void WriteExe()
        {
            using (var from = Assembly.GetExecutingAssembly().GetManifestResourceStream("TaskbarDrawer.exe") ?? File.OpenRead(Self))
            using (var to = File.Create(Exe)) from.CopyTo(to);
        }

        // A running program can't delete itself, but it can be moved, and Windows clears out the temporary folder.
        public static void MoveAway(string exe)
        {
            try { File.Move(exe, Path.Combine(Path.GetTempPath(), "TaskbarDrawer-removed-" + Guid.NewGuid().ToString("N") + ".exe")); }
            catch (Exception ex) { Log.Write(ex); } // the temporary folder is on another drive: the file stays, and does nothing
        }

        // The entry in Windows Settings > Apps > Installed apps.
        static void Register()
        {
            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                var v = VersionOf(Exe);
                k.SetValue("DisplayName", "TaskbarDrawer");
                k.SetValue("DisplayVersion", v.Major + "." + v.Minor + "." + v.Build);
                k.SetValue("DisplayIcon", Exe);
                k.SetValue("Publisher", "shawnm07");
                k.SetValue("URLInfoAbout", "https://github.com/shawnm07/TaskbarDrawer");
                k.SetValue("InstallLocation", Dir);
                k.SetValue("UninstallString", "\"" + Exe + "\" --uninstall");
                k.SetValue("QuietUninstallString", "\"" + Exe + "\" --uninstall --quiet");
                k.SetValue("EstimatedSize", (int)(new FileInfo(Exe).Length / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        // Settings and icons stay, so nothing put in the drawer's folder is ever lost and reinstalling picks up from there.
        public static int Uninstall(bool quiet)
        {
            if (!quiet && Forms.MessageBox.Show("Uninstall TaskbarDrawer?\n\nYour settings and drawer icons are kept in\n" + Dir,
                "TaskbarDrawer", Forms.MessageBoxButtons.OKCancel, Forms.MessageBoxIcon.Question) != Forms.DialogResult.OK) return 1;
            try
            {
                StopRunning();
                RestorePreviewDelay();
                File.Delete(StartupLink);
                File.Delete(Path.Combine(Items, "TaskbarDrawer.lnk"));
                Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
                File.SetAttributes(Exe, FileAttributes.Normal);
                File.Delete(Exe + ".config");
                if (string.Equals(Self, Exe, StringComparison.OrdinalIgnoreCase)) MoveAway(Exe); else File.Delete(Exe);
                return 0;
            }
            catch (Exception ex)
            {
                if (!quiet) Say("TaskbarDrawer couldn't be uninstalled.\n\n" + ex.Message, Forms.MessageBoxIcon.Error);
                return 1;
            }
        }

        public static void RestorePreviewDelay() { PreviewDelay.Restore(Path.Combine(Dir, "settings.ini")); }

        static void StopRunning()
        {
            Program.SignalExit();
            for (int i = 0; i < 50 && Running().Count > 0; i++) Thread.Sleep(100);
            foreach (var p in Running()) try { p.Kill(); p.WaitForExit(3000); } catch (Exception) { }
        }

        // The drawer and its watchdog, not counting this process. Wherever they run from, since only one can run at a time.
        static List<Process> Running()
        {
            int me = Process.GetCurrentProcess().Id, session = Process.GetCurrentProcess().SessionId;
            return Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Exe)).Where(p =>
            {
                try { return p.Id != me && p.SessionId == session; }
                catch (Exception) { return false; } // gone already, or someone else's
            }).ToList();
        }

        static Version VersionOf(string exe)
        {
            try { return AssemblyName.GetAssemblyName(exe).Version; } catch (Exception) { return new Version(0, 0); }
        }

        public static void Say(string text, Forms.MessageBoxIcon icon)
        {
            Forms.MessageBox.Show(text, "TaskbarDrawer", Forms.MessageBoxButtons.OK, icon);
        }
    }

    // The package with AppGroup in it: groups of apps that show up in the drawer. Whoever has AppGroup already keeps it
    // and their groups, which are in %LOCALAPPDATA%\AppGroup whichever AppGroup it is.
    static class AppGroupSetup
    {
        const string Resource = "AppGroup.zip";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\TaskbarDrawer.AppGroup";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static readonly Version Bundled = new Version(1, 6, 7, 0); // keep in step with appgroup.ps1

        static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        static readonly string Dir = Path.Combine(Local, "Programs", "App Group");
        static readonly string Data = Path.Combine(Local, "AppGroup");
        static readonly string StartLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "App Group.lnk");

        const string Name = "App Group";
        static readonly string DrawerLink = Path.Combine(Setup.Items, Name + ".lnk");

        // TaskbarDrawer's own icon stays the first one.
        public static void OrderDrawer(string orderFile)
        {
            if (!File.Exists(orderFile)) File.WriteAllLines(orderFile, new[] { "TaskbarDrawer", Name });
        }

        public static bool Included { get { return Assembly.GetExecutingAssembly().GetManifestResourceInfo(Resource) != null; } }

        // Before the drawer starts, so it's already watching for the first group.
        public static void Prepare() { Directory.CreateDirectory(Path.Combine(Data, "Groups")); }

        public static void Install(string drawerExe, bool firstInstall)
        {
            try
            {
                string have = Find();
                bool isNew = have == null;
                if (have == null)
                {
                    Extract(Dir);
                    have = Path.Combine(Dir, "AppGroup.exe");
                    File.Copy(drawerExe, Path.Combine(Dir, "Uninstall.exe"), true);
                    ShellOps.CreateShortcut(StartLink, have);
                    Register(have);
                }
                else if (VersionOf(have) < Bundled && !IsPortable(have)) Upgrade(have);
                Start(have);
                // In the drawer from the start, to make groups with. An upgrade doesn't bring it back after it's been removed.
                if ((firstInstall || isNew) && !File.Exists(DrawerLink)) ShellOps.CreateShortcut(DrawerLink, have);
            }
            catch (Exception ex)
            {
                Setup.Say("TaskbarDrawer is installed, but AppGroup couldn't be.\n\n" + ex.Message, Forms.MessageBoxIcon.Warning);
            }
        }

        // The AppGroup this PC already has, or null.
        static string Find()
        {
            var places = new List<string>();
            foreach (var p in Process.GetProcessesByName("AppGroup"))
                try { places.Add(p.MainModule.FileName); } catch (Exception) { } // running as someone else
            foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
                foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                    try
                    {
                        using (var root = RegistryKey.OpenBaseKey(hive, view))
                        using (var all = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall"))
                            foreach (string name in all.GetSubKeyNames())
                                using (var k = all.OpenSubKey(name))
                                {
                                    string title = k.GetValue("DisplayName") as string, where = k.GetValue("InstallLocation") as string;
                                    if (title != null && where != null && title.StartsWith("App Group", StringComparison.OrdinalIgnoreCase))
                                        places.Add(Path.Combine(where.Trim('"'), "AppGroup.exe"));
                                }
                    }
                    catch (Exception) { }
            // Copied somewhere rather than installed: its groups' shortcuts say where.
            try
            {
                places.AddRange(Directory.GetFiles(Path.Combine(Data, "Groups"), "*.lnk", SearchOption.AllDirectories)
                    .Select(ShellOps.ShortcutTarget).Where(t => t != null && t.EndsWith(@"\AppGroup.exe", StringComparison.OrdinalIgnoreCase)));
            }
            catch (Exception) { }
            places.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "App Group", "AppGroup.exe"));
            places.Add(Path.Combine(Dir, "AppGroup.exe"));
            return places.FirstOrDefault(File.Exists);
        }

        // A portable AppGroup keeps its groups beside it, where the one in the package wouldn't look for them.
        static bool IsPortable(string exe) { return Directory.Exists(Path.Combine(Path.GetDirectoryName(exe), "config")); }

        static Version VersionOf(string exe)
        {
            Version v;
            return Version.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion, out v) ? v : new Version(0, 0);
        }

        // In place, so the groups' shortcuts and taskbar pins still lead to it.
        static void Upgrade(string exe)
        {
            string dir = Path.GetDirectoryName(exe);
            bool mine = dir.StartsWith(Local + "\\", StringComparison.OrdinalIgnoreCase);
            if (Forms.MessageBox.Show("You already have AppGroup. Update it to the version that comes with TaskbarDrawer?\n\nYour groups stay as they are."
                + (mine ? "" : " Windows will ask for permission.") + "\n\nIf you choose No, TaskbarDrawer works with the one you have.",
                "TaskbarDrawer", Forms.MessageBoxButtons.YesNo, Forms.MessageBoxIcon.Question) != Forms.DialogResult.Yes) return;
            if (mine) { Stop(exe); Extract(dir); return; }

            string temp = Path.Combine(Path.GetTempPath(), "TaskbarDrawer-AppGroup-" + Process.GetCurrentProcess().Id);
            try
            {
                Extract(temp);
                Stop(exe);
                using (var p = Process.Start(new ProcessStartInfo(Setup.Windows("robocopy.exe"), "\"" + temp + "\" \"" + dir + "\" /E /R:3 /W:1")
                    { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Environment.SystemDirectory }))
                {
                    p.WaitForExit();
                    if (p.ExitCode >= 8) throw new IOException("Windows couldn't copy its files (" + p.ExitCode + ").");
                }
            }
            catch (System.ComponentModel.Win32Exception) { } // permission declined: keep the one that's there
            finally { try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception) { } }
        }

        static void Extract(string to)
        {
            using (var res = Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource))
            using (var zip = new System.IO.Compression.ZipArchive(res))
                foreach (var e in zip.Entries)
                {
                    if (e.Name.Length == 0) continue; // a folder
                    string path = Path.Combine(to, e.FullName.Replace('/', '\\'));
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    using (var from = e.Open())
                    using (var file = File.Create(path)) from.CopyTo(file);
                }
        }

        static void Start(string exe)
        {
            if (Process.GetProcessesByName("AppGroup").Length > 0) return;
            Process.Start(new ProcessStartInfo(exe, "--silent") { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
        }

        static void Stop(string exe)
        {
            foreach (var p in Process.GetProcessesByName("AppGroup"))
                try
                {
                    if (!string.Equals(p.MainModule.FileName, exe, StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill();
                    p.WaitForExit(5000);
                }
                catch (Exception) { }
        }

        static void Register(string exe)
        {
            string uninstall = "\"" + Path.Combine(Dir, "Uninstall.exe") + "\" --uninstall-appgroup";
            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "App Group (with TaskbarDrawer)");
                k.SetValue("DisplayVersion", Bundled.ToString(3));
                k.SetValue("DisplayIcon", exe);
                k.SetValue("Publisher", "IanDiv, shawnm07");
                k.SetValue("URLInfoAbout", "https://github.com/shawnm07/AppGroup/tree/notification-badges");
                k.SetValue("InstallLocation", Dir);
                k.SetValue("UninstallString", uninstall);
                k.SetValue("QuietUninstallString", uninstall + " --quiet");
                k.SetValue("EstimatedSize", (int)(Directory.GetFiles(Dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }

        static void RemoveFromDrawer()
        {
            for (int i = 0; i < 5; i++)
                try
                {
                    string target = File.Exists(DrawerLink) ? ShellOps.ShortcutTarget(DrawerLink) : null;
                    if (target != null && target.StartsWith(Dir + "\\", StringComparison.OrdinalIgnoreCase)) File.Delete(DrawerLink);
                    return;
                }
                catch (Exception) { Thread.Sleep(200); } // the drawer is reading it; not worth failing over
        }

        // Only ever the one this package installed.
        public static int Uninstall(bool quiet)
        {
            if (!quiet && Forms.MessageBox.Show("Uninstall AppGroup?\n\nYour groups are kept in\n" + Data,
                "AppGroup", Forms.MessageBoxButtons.OKCancel, Forms.MessageBoxIcon.Question) != Forms.DialogResult.OK) return 1;
            try
            {
                Stop(Path.Combine(Dir, "AppGroup.exe"));
                File.Delete(StartLink);
                RemoveFromDrawer();
                using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    string cmd = run == null ? null : run.GetValue("AppGroup") as string;
                    if (cmd != null && cmd.IndexOf(Dir + "\\", StringComparison.OrdinalIgnoreCase) >= 0) run.DeleteValue("AppGroup", false);
                }
                Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
                Environment.CurrentDirectory = Environment.SystemDirectory; // a folder that's in use can't be removed
                string self = Assembly.GetExecutingAssembly().Location;
                if (self.StartsWith(Dir + "\\", StringComparison.OrdinalIgnoreCase)) Setup.MoveAway(self);
                for (int i = 0; Directory.Exists(Dir); i++)
                {
                    try { Directory.Delete(Dir, true); }
                    catch (Exception ex) // AppGroup may take a moment to let go
                    {
                        if (i == 9 || !(ex is IOException || ex is UnauthorizedAccessException)) throw;
                        Thread.Sleep(300);
                    }
                }
                return 0;
            }
            catch (Exception ex)
            {
                if (!quiet) Setup.Say("AppGroup couldn't be uninstalled.\n\n" + ex.Message, Forms.MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}
