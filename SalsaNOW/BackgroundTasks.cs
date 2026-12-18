using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace SalsaNOW
{
    internal static class BackgroundTasks
    {
        // Fast Boosteroid preparation: disable telemetry/launcher helpers, clean Boosteroid logs,
        // reset policy/registry, and restart Explorer without blocking on gpupdate.
        public static async Task PrepareBoosteroidAsync(
            CancellationToken token,
            bool suspendVmAgents,
            bool setWallpaper,
            bool runCleanup = true,
            bool closeHandles = true,
            bool resetExplorer = true,
            bool darkTheme = true,
            string globalDirectory = null)
        {
            if (!string.IsNullOrEmpty(globalDirectory))
            {
                CleanStaleRuntimeArtifacts(globalDirectory);
                EnsureUserPathIncludesTools(globalDirectory);
            }
            DisablePowerTimeouts();
            if (runCleanup)
                await Task.Run(() => DisableSecurityAndCleanup(token, suspendVmAgents, closeHandles), token);
            if (token.IsCancellationRequested) return;
            await ResetPoliciesAndExplorerAsync(token, setWallpaper, resetExplorer, darkTheme);
        }

        static void DisableSecurityAndCleanup(CancellationToken token, bool suspendVmAgents, bool closeHandles)
        {
            if (token.IsCancellationRequested) return;
            try
            {
                // Suspend telemetry/log shipper; leave qemu-ga/tvnserver alive by default to avoid hypervisor heartbeat disconnects.
                var targets = new List<string> { "filebeat" };
                if (suspendVmAgents)
                {
                    targets.Add("qemu-ga");
                    targets.Add("tvnserver");
                }

                foreach (string name in targets)
                {
                    int n = NativeMethods.SuspendProcessesByName(name);
                    if (n > 0) SalsaLogger.Info(name + ".exe suspended (" + n + ").");
                }

                var userBases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string prof = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(prof)) userBases.Add(prof);
                userBases.Add(@"C:\Users\user");

                var lockPaths = new List<string> { @"C:\ProgramData\filebeat" };
                foreach (string b in userBases)
                {
                    lockPaths.Add(Path.Combine(b, "boosteroid-experience"));
                    lockPaths.Add(Path.Combine(b, "boosteroid-conf"));
                }

                // Close ONLY disk file handles under Boosteroid/filebeat folders to prevent WerFault crashes in LaunchersHelper.
                if (closeHandles)
                {
                    int lh = NativeMethods.CloseFileHandlesUnderPaths("LaunchersHelper", lockPaths);
                    if (lh > 0) SalsaLogger.Info("Closed " + lh + " disk file handle(s) in LaunchersHelper.exe.");

                    int fb = NativeMethods.CloseFileHandlesUnderPaths("filebeat", lockPaths);
                    if (fb > 0) SalsaLogger.Info("Closed " + fb + " disk file handle(s) in filebeat.exe.");
                }

                foreach (string b in userBases)
                {
                    string expDir = Path.Combine(b, "boosteroid-experience");
                    DeleteFolderWithFallback(expDir);
                    if (Directory.Exists(expDir) && closeHandles)
                    {
                        foreach (var p in Process.GetProcessesByName("LaunchersHelper"))
                        {
                            try
                            {
                                if (!p.HasExited) { p.Kill(); p.WaitForExit(1500); }
                            }
                            catch { }
                            finally { try { p.Dispose(); } catch { } }
                        }
                        DeleteFolderWithFallback(expDir);
                    }
                    DeleteFolderWithFallback(Path.Combine(b, "boosteroid-conf"));
                }

                DeleteMatchingSubdirs(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "boosteroid");
                DeleteMatchingSubdirs(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "boosteroid");
                DeleteMatchingSubdirs(Path.GetTempPath(), "boosteroid");

                DeleteFolderWithFallback(@"C:\ProgramData\filebeat");
                if (Directory.Exists(@"C:\ProgramData\filebeat"))
                {
                    foreach (var p in Process.GetProcessesByName("filebeat"))
                    {
                        try
                        {
                            if (!p.HasExited) { p.Kill(); p.WaitForExit(1500); }
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                    DeleteFolderWithFallback(@"C:\ProgramData\filebeat");
                    TruncateLogsInFolder(@"C:\ProgramData\filebeat");
                }
            }
            catch (Exception ex) { SalsaLogger.Error("DisableSecurityAndCleanup: " + ex.Message); }
        }

        static void DeleteMatchingSubdirs(string parent, string contains)
        {
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;
            try
            {
                foreach (string dir in Directory.GetDirectories(parent))
                {
                    string name = Path.GetFileName(dir) ?? "";
                    if (name.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0)
                        DeleteFolderWithFallback(dir);
                }
            }
            catch { }
        }

        static void TruncateLogsInFolder(string root)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;
            try
            {
                foreach (string f in Directory.GetFiles(root, "*.*", SearchOption.AllDirectories))
                {
                    if (f.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    {
                        try { using (var fs = new FileStream(f, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite)) { } }
                        catch { }
                    }
                }
            }
            catch { }
        }

        static void DeleteFolderWithFallback(string path)
        {
            if (!Directory.Exists(path)) return;
            try
            {
                Directory.Delete(path, true);
                SalsaLogger.Info("Deleted folder: " + path);
                return;
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Standard deletion failed for " + path + ": " + ex.Message + ". Trying rd /s /q fallback.");
            }

            try
            {
                var psi = new ProcessStartInfo("cmd.exe", "/c rd /s /q \"" + path + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(15000);
                }
                if (!Directory.Exists(path)) SalsaLogger.Info("Successfully deleted with rd /s /q: " + path);
                else SalsaLogger.Warn("Folder still exists after rd /s /q: " + path);
            }
            catch (Exception ex) { SalsaLogger.Error("Fallback deletion failed for " + path + ": " + ex.Message); }
        }

        static void FixWinlogonRegistry()
        {
            string userinit = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "system32", "userinit.exe") + ",";
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Winlogon"))
                {
                    if (k != null)
                    {
                        k.SetValue("Shell", "explorer.exe", RegistryValueKind.String);
                        k.SetValue("Userinit", userinit, RegistryValueKind.String);
                        SalsaLogger.Info("Fixed HKCU Winlogon Shell/Userinit registry entries.");
                    }
                }
            }
            catch (Exception ex) { SalsaLogger.Warn("Could not fix HKCU Winlogon: " + ex.Message); }

            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", true))
                {
                    if (k != null)
                    {
                        k.SetValue("Shell", "explorer.exe", RegistryValueKind.String);
                        k.SetValue("Userinit", userinit, RegistryValueKind.String);
                        SalsaLogger.Info("Fixed HKLM Winlogon Shell/Userinit registry entries.");
                    }
                }
            }
            catch (Exception ex) { SalsaLogger.Warn("Could not fix HKLM Winlogon: " + ex.Message); }
        }

        static void ClearExplorerPolicyRestrictions()
        {
            foreach (string subKey in new[]
            {
                @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\DisallowRun",
                @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer",
                @"Software\Microsoft\Windows\CurrentVersion\Policies\System"
            })
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(subKey, false); } catch { }
            }
            try
            {
                using (var hklmExp = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", true))
                {
                    if (hklmExp != null)
                    {
                        foreach (string valName in new[] { "NoDesktop", "NoRun", "DisallowRun", "NoDrives", "NoControlPanel", "NoClose", "NoFolderOptions", "HideClock" })
                        {
                            try { hklmExp.DeleteValue(valName, false); } catch { }
                        }
                    }
                }
            }
            catch { }
            try
            {
                using (var hklmSys = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", true))
                {
                    if (hklmSys != null)
                    {
                        foreach (string valName in new[] { "DisableTaskMgr", "DisableRegistryTools", "DisableCMD" })
                        {
                            try { hklmSys.DeleteValue(valName, false); } catch { }
                        }
                    }
                }
            }
            catch { }
            SalsaLogger.Info("Cleared HKCU/HKLM Explorer & System policy restrictions.");
        }

        public static async Task CloseHandlesLaunchersHelper(CancellationToken token)
        {
            await Task.Run(() =>
            {
                if (token.IsCancellationRequested) return;
                try
                {
                    var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    const string defaultPath = @"C:\Users\user\boosteroid-experience\LaunchersHelper.exe";
                    if (File.Exists(defaultPath)) paths.Add(defaultPath);

                    foreach (var process in Process.GetProcessesByName("LaunchersHelper"))
                    {
                        try
                        {
                            string path = null;
                            if (NativeMethods.TryGetProcessImagePath(process.Id, out path) && !string.IsNullOrEmpty(path))
                                paths.Add(path);
                            else
                            {
                                try
                                {
                                    path = process.MainModule.FileName;
                                    if (!string.IsNullOrEmpty(path)) paths.Add(path);
                                }
                                catch { }
                            }
                        }
                        catch { }
                        finally { try { process.Dispose(); } catch { } }
                    }

                    if (paths.Count == 0)
                    {
                        SalsaLogger.Warn("CloseHandlesLaunchersHelper: LaunchersHelper.exe not found; skipping.");
                        return;
                    }

                    foreach (string path in paths)
                    {
                        int n = NativeMethods.CloseAllHandlesForProcessImagePath(path);
                        if (n == 0)
                            SalsaLogger.Warn("CloseHandlesLaunchersHelper: 0 handles closed for " + path + " (process not running, path mismatch, or elevated).");
                        else
                            SalsaLogger.Info("Closed " + n + " handle(s) in LaunchersHelper (" + path + ").");
                    }
                }
                catch (Exception ex)
                {
                    SalsaLogger.Error("CloseHandlesLaunchersHelper: " + ex.Message);
                }
            }, token);
        }

        public static Task CleanlogsLauncherHelper(CancellationToken token)
        {
            if (token.IsCancellationRequested) return Task.CompletedTask;

            string[] logPaths =
            {
                @"C:\Users\user\boosteroid-experience\logs\LaunchersHelperLog.txt",
                @"C:\Users\user\boosteroid-experience\logs\launchershelper.log"
            };

            foreach (string logPath in logPaths)
            {
                try
                {
                    string logDirectory = Path.GetDirectoryName(logPath);
                    if (!string.IsNullOrEmpty(logDirectory) && !Directory.Exists(logDirectory))
                        Directory.CreateDirectory(logDirectory);

                    using (var stream = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)) { }
                    SalsaLogger.Info("Cleared " + logPath);
                }
                catch (Exception ex)
                {
                    SalsaLogger.Warn("Failed to clear " + logPath + ": " + ex.Message);
                }
            }

            return Task.CompletedTask;
        }

        // Monitors Desktop and Start Menu shortcuts, syncing them to the persistent SalsaNOW directory
        public static async Task StartShortcutsSavingAsync(string globalDirectory, CancellationToken token)
        {
            string desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string startMenuPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Start Menu\Programs");
            string shortcutsDir = Path.Combine(globalDirectory, "Shortcuts");
            string backupDir = Path.Combine(globalDirectory, "Backup Shortcuts");

            Directory.CreateDirectory(shortcutsDir);
            Directory.CreateDirectory(backupDir);

            try
            {
                var allFiles = Directory.GetFiles(shortcutsDir, "*.lnk", SearchOption.AllDirectories);
                foreach (string shortcut in allFiles)
                {
                    File.Copy(shortcut, Path.Combine(desktopPath, Path.GetFileName(shortcut)), true);
                }
                SalsaLogger.Info("Initial Desktop shortcut sync completed.");
            }
            catch (Exception ex) { SalsaLogger.Error("Initial shortcut sync failed: " + ex.Message); }

            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(5000, token);

                    RestoreShortcut(desktopPath, shortcutsDir, backupDir, "PeaZip File Explorer Archiver.lnk");
                    RestoreShortcut(desktopPath, shortcutsDir, backupDir, "System Informer.lnk");

                    try
                    {
                        var lnkFilesDesktop = Directory.GetFiles(desktopPath, "*.lnk", SearchOption.AllDirectories);
                        foreach (var file in lnkFilesDesktop)
                        {
                            string destPath = Path.Combine(shortcutsDir, Path.GetFileName(file));
                            if (!File.Exists(destPath))
                            {
                                try
                                {
                                    File.Copy(file, destPath, false);
                                    SalsaLogger.Info("Backed up new shortcut: " + Path.GetFileName(file));
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }

                    try
                    {
                        var lnkFilesStart = Directory.GetFiles(shortcutsDir, "*.lnk", SearchOption.AllDirectories);
                        foreach (var file in lnkFilesStart)
                        {
                            string destPath = Path.Combine(startMenuPath, Path.GetFileName(file));
                            if (!File.Exists(destPath))
                            {
                                try
                                {
                                    if (!Directory.Exists(startMenuPath)) Directory.CreateDirectory(startMenuPath);
                                    File.Copy(file, destPath, false);
                                    SalsaLogger.Info("Copied shortcut over to Start Menu: " + Path.GetFileName(file));
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }

                    try
                    {
                        var lnkFilesBackup = Directory.GetFiles(shortcutsDir, "*.lnk", SearchOption.AllDirectories);
                        foreach (var backupFile in lnkFilesBackup)
                        {
                            string fileName = Path.GetFileName(backupFile);
                            string originalPath = Path.Combine(desktopPath, fileName);

                            if (!File.Exists(originalPath))
                            {
                                if (File.Exists(Path.Combine(backupDir, fileName)))
                                {
                                    File.Delete(backupFile);
                                }
                                else
                                {
                                    File.Move(backupFile, Path.Combine(backupDir, fileName));
                                    SalsaLogger.Info("Moved deleted shortcut to long-term backup: " + fileName);
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            catch (TaskCanceledException) { }
        }

        private static void RestoreShortcut(string desktop, string shortcuts, string backup, string name)
        {
            string targetDesktopPath = Path.Combine(desktop, name);
            if (!File.Exists(targetDesktopPath))
            {
                string sourcePath = Path.Combine(shortcuts, name);
                if (!File.Exists(sourcePath)) sourcePath = Path.Combine(backup, name);

                if (File.Exists(sourcePath))
                {
                    try
                    {
                        File.Copy(sourcePath, targetDesktopPath);
                        SalsaLogger.Info("Restored shortcut: " + name);
                    }
                    catch { }
                }
            }
        }

        public static async Task ResetPoliciesAndExplorerAsync(CancellationToken token, bool setWallpaper, bool resetExplorer = true, bool darkTheme = true)
        {
            await Task.Run(() =>
            {
                if (resetExplorer)
                {
                    try
                    {
                        string sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
                        foreach (string name in new[] { "GroupPolicy", "GroupPolicyUsers" })
                        {
                            string dir = Path.Combine(sys32, name);
                            try
                            {
                                if (Directory.Exists(dir))
                                    Directory.Delete(dir, true);
                            }
                            catch { }
                        }
                        SalsaLogger.Info("Removed Local Group Policy cache folders.");

                        // Run gpupdate asynchronously so it does not stall Explorer restart.
                        string gpupdate = Path.Combine(sys32, "gpupdate.exe");
                        if (File.Exists(gpupdate))
                        {
                            try
                            {
                                Process.Start(new ProcessStartInfo
                                {
                                    FileName = gpupdate,
                                    Arguments = "/force",
                                    UseShellExecute = false,
                                    CreateNoWindow = true,
                                    WindowStyle = ProcessWindowStyle.Hidden
                                });
                            }
                            catch { }
                        }
                    }
                    catch (Exception ex)
                    {
                        SalsaLogger.Warn("Group Policy reset warning: " + ex.Message);
                    }

                    if (token.IsCancellationRequested) return;

                    FixWinlogonRegistry();
                    ClearExplorerPolicyRestrictions();

                    var deniedUx = new System.Collections.Generic.List<string>();
                    TrySetHkcuDwords(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", deniedUx,
                        new System.Collections.Generic.KeyValuePair<string, int>("TaskbarAl", 0),
                        new System.Collections.Generic.KeyValuePair<string, int>("TaskbarAutoHide", 0),
                        new System.Collections.Generic.KeyValuePair<string, int>("TaskbarAutoHideInTabletMode", 0),
                        new System.Collections.Generic.KeyValuePair<string, int>("HideFileExt", 0),
                        new System.Collections.Generic.KeyValuePair<string, int>("Hidden", 1),
                        new System.Collections.Generic.KeyValuePair<string, int>("LaunchTo", 1),
                        new System.Collections.Generic.KeyValuePair<string, int>("TaskbarDa", 0),
                        new System.Collections.Generic.KeyValuePair<string, int>("TaskbarMn", 0));

                    if (darkTheme)
                    {
                        TrySetHkcuDwords(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", deniedUx,
                            new System.Collections.Generic.KeyValuePair<string, int>("AppsUseLightTheme", 0),
                            new System.Collections.Generic.KeyValuePair<string, int>("SystemUsesLightTheme", 0),
                            new System.Collections.Generic.KeyValuePair<string, int>("EnableTransparency", 1));
                    }

                    TrySetHkcuDwords(@"Software\Policies\Microsoft\Dsh", deniedUx,
                        new System.Collections.Generic.KeyValuePair<string, int>("AllowWidgets", 0));
                    TrySetHkcuDwords(@"Software\Policies\Microsoft\Windows\Windows Feeds", deniedUx,
                        new System.Collections.Generic.KeyValuePair<string, int>("EnableFeeds", 0));

                    string patchLog = TryPatchStuckRectsSettings(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StuckRects3");
                    TryPatchStuckRectsSettings(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StuckRects2");

                    NativeMethods.BroadcastSettingChange("ImmersiveColorSet");
                    NativeMethods.BroadcastSettingChange("TraySettings");

                    SalsaLogger.Info("Taskbar & Explorer UX applied (Dark=" + darkTheme + ", Left=on, Widgets=off)" +
                        (string.IsNullOrEmpty(patchLog) ? "" : " + StuckRects3=" + patchLog) +
                        (deniedUx.Count > 0 ? " [partial skipped: " + string.Join(", ", deniedUx) + "]" : ""));

                    EnsureStartMenuStatus();

                    if (token.IsCancellationRequested) return;

                    string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    string explorerPath = Path.Combine(winDir, "explorer.exe");
                    if (!File.Exists(explorerPath))
                        explorerPath = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "explorer.exe");

                    try
                    {
                        foreach (var process in Process.GetProcessesByName("explorer"))
                        {
                            try { process.Kill(); process.WaitForExit(3000); } catch { }
                        }
                        SalsaLogger.Info("Terminated explorer.exe.");
                    }
                    catch (Exception ex) { SalsaLogger.Error("Failed to terminate explorer.exe: " + ex.Message); }

                    Thread.Sleep(250);
                    if (token.IsCancellationRequested) return;

                    try
                    {
                        bool startedUnelevated = false;
                        RunHidden("schtasks.exe", "/run /tn \"CreateExplorerShellUnelevatedTask\"");
                        for (int w = 0; w < 25; w++)
                        {
                            if (NativeMethods.FindWindow("Shell_TrayWnd", null) != IntPtr.Zero)
                            {
                                startedUnelevated = true;
                                break;
                            }
                            Thread.Sleep(100);
                        }

                        if (startedUnelevated)
                        {
                            SalsaLogger.Info("Restarted explorer.exe (unelevated shell task).");
                        }
                        else
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = explorerPath,
                                WorkingDirectory = winDir,
                                UseShellExecute = true
                            });
                            Thread.Sleep(500);
                            SalsaLogger.Info("Restarted explorer.exe (direct fallback).");
                        }

                        if (NativeMethods.EnsureTaskbarVisible(out string tbAction) && !string.IsNullOrEmpty(tbAction))
                            SalsaLogger.Info("Taskbar visibility enforced: " + tbAction);
                    }
                    catch (Exception ex) { SalsaLogger.Error("Failed to restart explorer.exe: " + ex.Message); }
                }

                if (!setWallpaper || token.IsCancellationRequested) return;
                Thread.Sleep(300);
                if (token.IsCancellationRequested) return;

                try
                {
                    string localWallpaper = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "desktop_bg.png");
                    GenerateDarkAbstractWallpaper(localWallpaper);
                    string preferred = _preferredWallpaperPath;
                    string targetWp = (!string.IsNullOrEmpty(preferred) && File.Exists(preferred)) ? preferred : localWallpaper;
                    if (NativeMethods.SetDesktopWallpaper(targetWp))
                        SalsaLogger.Info("Desktop wallpaper set (" + Path.GetFileName(targetWp) + ").");
                }
                catch (Exception ex)
                {
                    SalsaLogger.Warn("Failed to set desktop wallpaper: " + ex.Message);
                }
            }, token);
        }

        // Generates a clean Win11-style dark-mode abstract wallpaper offline (zero external HTTP / Cloudflare issues).
        static void GenerateDarkAbstractWallpaper(string path)
        {
            int w = 1920, h = 1080;
            try
            {
                var bounds = Screen.PrimaryScreen.Bounds;
                if (bounds.Width >= 800 && bounds.Height >= 600)
                {
                    w = bounds.Width;
                    h = bounds.Height;
                }
            }
            catch { }

            using (var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var bg = new LinearGradientBrush(new Rectangle(0, 0, w, h),
                    Color.FromArgb(6, 8, 14), Color.FromArgb(12, 18, 34), 35f))
                {
                    g.FillRectangle(bg, 0, 0, w, h);
                }

                // Subtle layered abstract dark-blue waves
                for (int i = 0; i < 4; i++)
                {
                    using (var gp = new GraphicsPath())
                    {
                        int yOff = (int)(h * (0.28 + i * 0.14));
                        gp.AddBezier(
                            new Point(-w / 8, yOff + 80),
                            new Point(w / 3, yOff - 190 + i * 35),
                            new Point((w * 2) / 3, yOff + 210 - i * 30),
                            new Point(w + w / 8, yOff - 60));
                        gp.AddLine(w + w / 8, h + 10, -w / 8, h + 10);
                        gp.CloseFigure();

                        int alpha = 28 + i * 14;
                        using (var br = new LinearGradientBrush(
                            new Point(0, Math.Max(0, yOff - 200)),
                            new Point(w, h),
                            Color.FromArgb(alpha, 38 + i * 16, 98 + i * 24, 210 + i * 10),
                            Color.FromArgb(10, 8, 12, 24)))
                        {
                            g.FillPath(br, gp);
                        }
                    }
                }

                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                bmp.Save(path, ImageFormat.Png);
            }
        }

        private static volatile string _preferredWallpaperPath = null;

        internal static readonly string[] RegBackupTargets = new[]
        {
            @"HKCU\Software\Explorer++|explorerpp.reg",
            @"HKCU\Software\OpenShell|openshell.reg",
            @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband|taskband.reg"
        };

        internal static void SetPreferredWallpaperPath(string path)
        {
            if (!string.IsNullOrWhiteSpace(path)) _preferredWallpaperPath = path;
        }

        internal static bool ReapplyWallpaper()
        {
            try
            {
                string wp = _preferredWallpaperPath;
                if (string.IsNullOrEmpty(wp) || !File.Exists(wp))
                {
                    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    string fallback = Path.Combine(local, "desktop_bg.png");
                    if (File.Exists(fallback)) wp = fallback;
                }
                if (!string.IsNullOrEmpty(wp) && File.Exists(wp))
                    return NativeMethods.SetDesktopWallpaper(wp);
            }
            catch { }
            return false;
        }

        internal static void ExportRegBackupFiles(string globalDirectory)
        {
            if (string.IsNullOrEmpty(globalDirectory)) return;
            try
            {
                string regDir = Path.Combine(globalDirectory, "RegBackup");
                Directory.CreateDirectory(regDir);
                foreach (string item in RegBackupTargets)
                {
                    string[] parts = item.Split('|');
                    string file = Path.Combine(regDir, parts[1]);
                    RunHidden("reg.exe", "export \"" + parts[0] + "\" \"" + file + "\" /y");
                }
            }
            catch { }
        }

        internal static int ImportRegBackupFiles(string globalDirectory)
        {
            if (string.IsNullOrEmpty(globalDirectory)) return 0;
            int imported = 0;
            try
            {
                string regDir = Path.Combine(globalDirectory, "RegBackup");
                if (!Directory.Exists(regDir)) return 0;
                foreach (string item in RegBackupTargets)
                {
                    string[] parts = item.Split('|');
                    string file = Path.Combine(regDir, parts[1]);
                    if (!File.Exists(file)) continue;
                    RunHidden("reg.exe", "import \"" + file + "\"");
                    imported++;
                }
                if (imported > 0)
                    NativeMethods.BroadcastSettingChange("TraySettings");
            }
            catch { }
            return imported;
        }

        public static async Task StartLightweightPersistAsync(string globalDirectory, CancellationToken token)
        {
            string regDir = Path.Combine(globalDirectory, "RegBackup");
            try
            {
                Directory.CreateDirectory(regDir);
                ImportRegBackupFiles(globalDirectory);
            }
            catch { }

            _ = Task.Run(async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        await Task.Delay(15000, token);
                        ExportRegBackupFiles(globalDirectory);
                    }
                }
                catch (TaskCanceledException) { }
                catch { }
            }, token);

            await StartShortcutsSavingAsync(globalDirectory, token);
        }

        static void RunHidden(string exe, string args)
        {
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    if (p != null) p.WaitForExit(5000);
                }
            }
            catch { }
        }

        public static void DisablePowerTimeouts()
        {
            try
            {
                string pcfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "powercfg.exe");
                if (!File.Exists(pcfg)) pcfg = "powercfg.exe";
                Process.Start(new ProcessStartInfo(pcfg, "/change monitor-timeout-ac 0") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden })?.Dispose();
                Process.Start(new ProcessStartInfo(pcfg, "/change standby-timeout-ac 0") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden })?.Dispose();
            }
            catch { }
        }

        public static bool EnsureUserPathIncludesTools(string globalDirectory)
        {
            if (string.IsNullOrWhiteSpace(globalDirectory)) return false;
            try
            {
                using (var envKey = Registry.CurrentUser.CreateSubKey("Environment", true))
                {
                    if (envKey == null) return false;
                    string cur = Convert.ToString(envKey.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames)) ?? "";
                    var parts = cur.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim())
                        .Where(s => s.Length > 0)
                        .ToList();
                    bool changed = false;
                    foreach (string dir in new[] { globalDirectory, Path.Combine(globalDirectory, "7-Zip") })
                    {
                        if (!parts.Any(p => string.Equals(p.TrimEnd('\\'), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                        {
                            parts.Add(dir);
                            changed = true;
                        }
                    }
                    if (changed)
                    {
                        envKey.SetValue("Path", string.Join(";", parts), RegistryValueKind.ExpandString);
                        NativeMethods.BroadcastSettingChange("Environment");
                        SalsaLogger.Info("Added RuntimeData tools to HKCU PATH.");
                    }
                    return changed;
                }
            }
            catch { return false; }
        }

        public static int CleanStaleRuntimeArtifacts(string globalDirectory)
        {
            if (string.IsNullOrWhiteSpace(globalDirectory) || !Directory.Exists(globalDirectory)) return 0;
            int removed = 0;
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddDays(-7);
                foreach (string f in Directory.GetFiles(globalDirectory))
                {
                    string name = Path.GetFileName(f) ?? "";
                    bool staleArchive = name.EndsWith(".download", StringComparison.OrdinalIgnoreCase) ||
                                        name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                                        name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(name, "Waterfox.exe", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(name, "7-Zip.exe", StringComparison.OrdinalIgnoreCase);
                    bool oldDiag = name.StartsWith("vm_diag_", StringComparison.OrdinalIgnoreCase) &&
                                   File.GetLastWriteTimeUtc(f) < cutoff;
                    if (staleArchive || oldDiag)
                    {
                        try { File.Delete(f); removed++; } catch { }
                    }
                }
            }
            catch { }
            if (removed > 0) SalsaLogger.Info("Cleaned " + removed + " stale temp/diag file(s) from RuntimeData.");
            return removed;
        }

        static void EnsureStartMenuStatus()
        {
            try
            {
                string sysApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SystemApps");
                string manifest = Directory.Exists(sysApps)
                    ? Directory.GetDirectories(sysApps, "Microsoft.Windows.StartMenuExperienceHost_*")
                        .Select(d => Path.Combine(d, "AppxManifest.xml"))
                        .FirstOrDefault(File.Exists)
                    : null;
                if (!string.IsNullOrEmpty(manifest))
                {
                    RunHidden("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"Add-AppxPackage -DisableDevelopmentMode -Register '" + manifest.Replace("'", "''") + "'\"");
                    SalsaLogger.Info("Re-registered StartMenuExperienceHost AppX manifest.");
                }
                else
                {
                    SalsaLogger.Info("StartMenuExperienceHost absent from VM image; created desktop/tools shortcuts as Start replacement.");
                }
            }
            catch { }
        }

        static void TrySetHkcuDwords(string subKey, System.Collections.Generic.List<string> failedNames, params System.Collections.Generic.KeyValuePair<string, int>[] entries)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(subKey, true))
                {
                    if (key == null)
                    {
                        failedNames?.Add(subKey + "(null)");
                        return;
                    }
                    foreach (var kv in entries)
                    {
                        try { key.SetValue(kv.Key, kv.Value, RegistryValueKind.DWord); }
                        catch (Exception ex) { failedNames?.Add(kv.Key + ":" + ex.GetType().Name); }
                    }
                }
            }
            catch (Exception ex)
            {
                failedNames?.Add(subKey + ":" + ex.GetType().Name);
            }
        }

        static string TryPatchStuckRectsSettings(string explorerSubKey)
        {
            try
            {
                using (var stuck = Registry.CurrentUser.OpenSubKey(explorerSubKey, true))
                {
                    if (stuck == null) return "";
                    var settings = stuck.GetValue("Settings") as byte[];
                    if (settings == null || settings.Length <= 8) return "";
                    byte[] copy = (byte[])settings.Clone();
                    byte updated = (byte)((copy[8] & ~0x01) | 0x02);
                    copy[8] = updated;
                    stuck.SetValue("Settings", copy, RegistryValueKind.Binary);
                    return "0x" + updated.ToString("X2");
                }
            }
            catch { return ""; }
        }
    }
}
