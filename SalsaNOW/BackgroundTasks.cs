using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        // Full Boosteroid preparation: disable telemetry/security helpers, remove Boosteroid
        // folders, reset policy/registry, restart Explorer with taskbar and wallpaper.
        public static async Task PrepareBoosteroidAsync(CancellationToken token)
        {
            await Task.Run(() => DisableSecurityAndCleanup(token), token);
            if (token.IsCancellationRequested) return;
            await ResetPoliciesAndExplorerAsync(token);
        }

        static void DisableSecurityAndCleanup(CancellationToken token)
        {
            if (token.IsCancellationRequested) return;
            try
            {
                // Suspend Boosteroid telemetry/remote helper processes.
                foreach (string name in new[] { "filebeat", "qemu-ga", "tvnserver" })
                {
                    int n = NativeMethods.SuspendProcessesByName(name);
                    if (n > 0) SalsaLogger.Info(name + ".exe suspended (" + n + ").");
                    else SalsaLogger.Info(name + ".exe not running or could not be suspended.");
                }

                // Close all handles in LaunchersHelper.exe and filebeat.exe.
                int lh = NativeMethods.CloseAllHandlesForProcessName("LaunchersHelper");
                if (lh > 0) SalsaLogger.Info("Closed " + lh + " handle(s) in LaunchersHelper.exe.");
                else SalsaLogger.Info("LaunchersHelper.exe not running (skipping).");

                int fb = NativeMethods.CloseAllHandlesForProcessName("filebeat");
                if (fb > 0) SalsaLogger.Info("Closed " + fb + " handle(s) in filebeat.exe.");
                else SalsaLogger.Warn("filebeat.exe not running or 0 handles closed.");

                // Remove Boosteroid logs/folders to prevent detection/bans.
                var userBases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string prof = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(prof)) userBases.Add(prof);
                userBases.Add(@"C:\Users\user");

                foreach (string b in userBases)
                {
                    string expDir = Path.Combine(b, "boosteroid-experience");
                    DeleteFolderWithFallback(expDir);
                    if (Directory.Exists(expDir))
                    {
                        foreach (var p in Process.GetProcessesByName("LaunchersHelper"))
                        {
                            try
                            {
                                if (!p.HasExited) { p.Kill(); p.WaitForExit(3000); SalsaLogger.Info("Killed LaunchersHelper.exe (PID " + p.Id + ")."); }
                            }
                            catch { }
                            finally { try { p.Dispose(); } catch { } }
                        }
                        DeleteFolderWithFallback(expDir);
                    }
                    DeleteFolderWithFallback(Path.Combine(b, "boosteroid-conf"));
                }
                DeleteFolderWithFallback(@"C:\ProgramData\filebeat");
                if (Directory.Exists(@"C:\ProgramData\filebeat"))
                {
                    foreach (var p in Process.GetProcessesByName("filebeat"))
                    {
                        try
                        {
                            if (!p.HasExited) { p.Kill(); p.WaitForExit(2000); SalsaLogger.Info("Killed filebeat.exe (PID " + p.Id + ")."); }
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                    DeleteFolderWithFallback(@"C:\ProgramData\filebeat");
                }
            }
            catch (Exception ex) { SalsaLogger.Error("DisableSecurityAndCleanup: " + ex.Message); }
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
                        SalsaLogger.Warn("Restored missing core component: " + name);
                        new Thread(() => MessageBox.Show(Path.GetFileNameWithoutExtension(name) + " is a core component and cannot be removed.", "SalsaNOW", MessageBoxButtons.OK, MessageBoxIcon.Information)).Start();
                    }
                    catch { }
                }
            }
        }

        public static async Task ResetPoliciesAndExplorerAsync(CancellationToken token)
        {
            await Task.Run(() =>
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
                    SalsaLogger.Info("Removed Local Group Policy cache folders (System32\\GroupPolicy, GroupPolicyUsers).");

                    string gpupdate = Path.Combine(sys32, "gpupdate.exe");
                    if (File.Exists(gpupdate))
                    {
                        using (var gp = Process.Start(new ProcessStartInfo
                        {
                            FileName = gpupdate,
                            Arguments = "/force",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        }))
                        {
                            if (gp != null) gp.WaitForExit(120000);
                        }
                        SalsaLogger.Info("Ran gpupdate /force.");
                    }
                }
                catch (Exception ex)
                {
                    SalsaLogger.Error("Failed to reset local Group Policy cache or gpupdate: " + ex.Message);
                }

                if (token.IsCancellationRequested) return;

                FixWinlogonRegistry();

                try
                {
                    const string explorerAdvanced = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
                    using (var adv = Registry.CurrentUser.CreateSubKey(explorerAdvanced, true))
                    {
                        if (adv != null)
                        {
                            adv.SetValue("TaskbarAutoHide", 0, RegistryValueKind.DWord);
                            adv.SetValue("TaskbarAutoHideInTabletMode", 0, RegistryValueKind.DWord);
                        }
                    }

                    byte hideOffByte = GetStuckRectsAlwaysShowByte();
                    TryPatchStuckRectsSettings(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StuckRects3", hideOffByte);
                    TryPatchStuckRectsSettings(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StuckRects2", hideOffByte);

                    SalsaLogger.Info("Taskbar: Advanced DWORDs + StuckRects Settings[8]=0x" + hideOffByte.ToString("X2") + " (Explorer restart applies).");
                }
                catch (Exception ex)
                {
                    SalsaLogger.Error("Failed to apply taskbar visibility registry: " + ex.Message);
                }

                if (token.IsCancellationRequested) return;

                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string explorerPath = Path.Combine(winDir, "explorer.exe");
                if (!File.Exists(explorerPath))
                    explorerPath = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "explorer.exe");

                try
                {
                    foreach (var process in Process.GetProcessesByName("explorer"))
                    {
                        try { process.Kill(); process.WaitForExit(5000); } catch { }
                    }
                    SalsaLogger.Info("Terminated explorer.exe.");
                }
                catch (Exception ex) { SalsaLogger.Error("Failed to terminate explorer.exe: " + ex.Message); }

                Thread.Sleep(500);
                if (token.IsCancellationRequested) return;

                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = explorerPath,
                        WorkingDirectory = winDir,
                        UseShellExecute = true
                    });
                    SalsaLogger.Info("Restarted explorer.exe.");
                }
                catch (Exception ex) { SalsaLogger.Error("Failed to restart explorer.exe: " + ex.Message); }

                if (token.IsCancellationRequested) return;
                Thread.Sleep(2000);
                if (token.IsCancellationRequested) return;

                try
                {
                    const string wallpaperUrl = "https://salsanowfiles.work/Boosteroid/boosteroid_wp.png";
                    string localWallpaper = Path.Combine(Path.GetTempPath(), "salsanow_boosteroid_wp.png");
                    NetUtils.DownloadFileAsync(wallpaperUrl, localWallpaper, 15000).GetAwaiter().GetResult();
                    if (NativeMethods.SetDesktopWallpaper(localWallpaper))
                        SalsaLogger.Info("Desktop wallpaper set (Boosteroid).");
                    else
                        SalsaLogger.Warn("Desktop wallpaper API returned false.");
                }
                catch (Exception ex)
                {
                    SalsaLogger.Warn("Failed to set desktop wallpaper: " + NetUtils.DescribeError(ex));
                }
            }, token);
        }

        static bool TryGetWindowsBuildNumber(out int build)
        {
            build = 0;
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    if (k == null) return false;
                    object v = k.GetValue("CurrentBuild");
                    if (v is int i) { build = i; return true; }
                    if (v is string s && int.TryParse(s, out int b)) { build = b; return true; }
                    v = k.GetValue("CurrentBuildNumber");
                    if (v is string s2 && int.TryParse(s2, out int b2)) { build = b2; return true; }
                }
            }
            catch { }
            return false;
        }

        static byte GetStuckRectsAlwaysShowByte()
        {
            if (TryGetWindowsBuildNumber(out int build) && build >= 22000)
                return 0x22;
            return 0x02;
        }

        static void TryPatchStuckRectsSettings(string explorerSubKey, byte byteAtOffset8)
        {
            try
            {
                using (var stuck = Registry.CurrentUser.OpenSubKey(explorerSubKey, true))
                {
                    if (stuck == null) return;
                    var settings = stuck.GetValue("Settings") as byte[];
                    if (settings == null || settings.Length <= 8) return;
                    byte[] copy = (byte[])settings.Clone();
                    copy[8] = byteAtOffset8;
                    stuck.SetValue("Settings", copy, RegistryValueKind.Binary);
                }
            }
            catch { }
        }
    }
}
