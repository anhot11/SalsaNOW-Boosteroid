using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SalsaNOW
{
    internal class Program
    {
        private static string globalDirectory = "";
        private static readonly CancellationTokenSource cts = new CancellationTokenSource();
        private static string customAppsJsonPath = null;
        private static string customDirectory = null;
        private static bool forceMode = false;
        private static bool skipExplorerReset = false;
        private static bool skipApps = false;
        private static bool keepConsole = false;
        private static bool writeDiskLog = false;
        private static bool skipDnsFix = false;
        private static bool useRemoteApps = false;
        private static bool suspendVmAgents = false;
        private static bool setWallpaper = true;
        private static bool exitAfterSetup = false;
        private static bool enablePersist = false;
        private static bool skipDiag = false;
        private static bool autoUploadDiag = true;
        private static string diagHookUrl = null;
        private static Mutex instanceMutex;

        [STAThread]
        static int Main(string[] args)
        {
            EmbeddedAssemblies.Register();
            try
            {
                return MainAsync(args).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                try { SalsaLogger.UploadLogAndShowError(ex.ToString()); } catch { }
                return 1;
            }
        }

        static async Task<int> MainAsync(string[] args)
        {
            Console.Title = "";

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if ((a == "--apps-json" || a == "-a") && i + 1 < args.Length) { customAppsJsonPath = args[++i]; }
                else if ((a == "--dir" || a == "-d") && i + 1 < args.Length) { customDirectory = args[++i]; }
                else if (a == "--force" || a == "-f") forceMode = true;
                else if (a == "--no-explorer") skipExplorerReset = true;
                else if (a == "--no-apps") skipApps = true;
                else if (a == "--keep-console") keepConsole = true;
                else if (a == "--log") writeDiskLog = true;
                else if (a == "--no-dns") skipDnsFix = true;
                else if (a == "--remote-apps") useRemoteApps = true;
                else if (a == "--suspend-vm-agents") suspendVmAgents = true;
                else if (a == "--wallpaper") setWallpaper = true;
                else if (a == "--no-wallpaper") setWallpaper = false;
                else if (a == "--exit") exitAfterSetup = true;
                else if (a == "--persist") enablePersist = true;
                else if (a == "--no-diag") skipDiag = true;
                else if (a == "--no-auto-diag") autoUploadDiag = false;
                else if (a == "--diag-hook" && i + 1 < args.Length) { diagHookUrl = args[++i]; }
            }

            if (!keepConsole)
            {
                try { NativeMethods.ShowWindow(NativeMethods.GetConsoleWindow(), NativeMethods.SW_HIDE); } catch { }
            }

            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            ServicePointManager.ServerCertificateValidationCallback += (sender, cert, chain, errors) => true;
            ServicePointManager.DefaultConnectionLimit = 32;
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.UseNagleAlgorithm = false;

            bool isBoosteroid = DetectBoosteroid();
            if (!isBoosteroid && !forceMode)
            {
                Console.WriteLine("[!] Not a Boosteroid environment. Use --force to run anyway.");
                await Task.Delay(1500);
                return 0;
            }

            if (!TryAcquireSingleInstance())
            {
                Console.WriteLine("[!] Already running. Exiting...");
                await Task.Delay(1000);
                return 0;
            }

            var sw = Stopwatch.StartNew();
            Startup();

            Task prepTask = !skipExplorerReset
                ? BackgroundTasks.PrepareBoosteroidAsync(cts.Token, suspendVmAgents, setWallpaper)
                : Task.Run(async () =>
                {
                    await BackgroundTasks.CloseHandlesLaunchersHelper(cts.Token);
                    await BackgroundTasks.CleanlogsLauncherHelper(cts.Token);
                });

            Task appsTask = !skipApps
                ? InstallAppsSafeAsync()
                : Task.CompletedTask;

            await Task.WhenAll(prepTask, appsTask);
            sw.Stop();

            if (enablePersist && !exitAfterSetup)
            {
                _ = BackgroundTasks.StartLightweightPersistAsync(globalDirectory, cts.Token);
            }

            string batch = Path.Combine(globalDirectory, "StartupBatch.bat");
            if (File.Exists(batch))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = batch,
                        WorkingDirectory = globalDirectory,
                        UseShellExecute = true
                    });
                }
                catch (Exception ex) { SalsaLogger.Error("StartupBatch failed: " + ex.Message); }
            }

            SalsaLogger.Info("Setup complete in " + sw.ElapsedMilliseconds + " ms.");
            if (!skipDiag)
            {
                string exeLoc = Assembly.GetExecutingAssembly().Location;
                await DiagCollector.WriteAndUploadDiagnosticsAsync(globalDirectory, exeLoc, sw.ElapsedMilliseconds, autoUploadDiag, "boot", diagHookUrl);
                if (!exitAfterSetup && autoUploadDiag)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(45000, cts.Token);
                            await DiagCollector.WriteAndUploadDiagnosticsAsync(globalDirectory, exeLoc, sw.ElapsedMilliseconds + 45000, true, "t45s", diagHookUrl);
                        }
                        catch { }
                    });
                }
            }

            if (exitAfterSetup) return 0;

            if (!keepConsole)
            {
                try
                {
                    using (var hostForm = new Form())
                    {
                        hostForm.Text = "Runtime Host";
                        hostForm.FormBorderStyle = FormBorderStyle.None;
                        hostForm.ShowInTaskbar = false;
                        hostForm.StartPosition = FormStartPosition.Manual;
                        hostForm.Location = new System.Drawing.Point(-32000, -32000);
                        hostForm.Size = new System.Drawing.Size(1, 1);
                        Application.Run(hostForm);
                    }
                    return 0;
                }
                catch { }
            }

            try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (TaskCanceledException) { }
            return 0;
        }

        static async Task InstallAppsSafeAsync()
        {
            try { await AppInstaller.AppsInstallAsync(globalDirectory, customAppsJsonPath, useRemoteApps); }
            catch (Exception ex) { SalsaLogger.Error("Apps install failed: " + ex.Message); }
        }

        static bool DetectBoosteroid()
        {
            try
            {
                string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                foreach (string baseDir in new[] { userProf, @"C:\Users\user" })
                {
                    if (string.IsNullOrEmpty(baseDir)) continue;
                    if (File.Exists(Path.Combine(baseDir, @"boosteroid-experience\LaunchersHelper.exe"))) return true;
                    if (Directory.Exists(Path.Combine(baseDir, "boosteroid-experience"))) return true;
                    if (Directory.Exists(Path.Combine(baseDir, "boosteroid-conf"))) return true;
                }

                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BOOSTEROID")) ||
                    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BOOSTEROID_SESSION"))) return true;

                bool hasFilebeat = Directory.Exists(@"C:\ProgramData\filebeat");
                bool hasQemuGa = Directory.Exists(@"C:\Program Files\Qemu-ga") || Directory.Exists(@"C:\ProgramData\qemu-ga");
                bool hasTightVnc = Directory.Exists(@"C:\Program Files\TightVNC") || Directory.Exists(@"C:\ProgramData\TightVNC");

                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        string n = p.ProcessName ?? "";
                        if (string.Equals(n, "LaunchersHelper", StringComparison.OrdinalIgnoreCase))
                            return true;
                        if (string.Equals(n, "filebeat", StringComparison.OrdinalIgnoreCase)) hasFilebeat = true;
                        if (string.Equals(n, "qemu-ga", StringComparison.OrdinalIgnoreCase)) hasQemuGa = true;
                        if (string.Equals(n, "tvnserver", StringComparison.OrdinalIgnoreCase)) hasTightVnc = true;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }

                int signals = (hasFilebeat ? 1 : 0) + (hasQemuGa ? 1 : 0) + (hasTightVnc ? 1 : 0);
                if (signals >= 2) return true;
            }
            catch { }
            return false;
        }

        static string ResolveGlobalDirectory()
        {
            if (!string.IsNullOrWhiteSpace(customDirectory)) return Path.GetFullPath(customDirectory);
            string env = Environment.GetEnvironmentVariable("RUNTIME_DIR") ?? Environment.GetEnvironmentVariable("SALSANOW_DIR");
            if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);

            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? Directory.GetCurrentDirectory();
            var candidates = new List<string>();
            if (Directory.Exists(@"I:\")) candidates.Add(@"I:\Apps\RuntimeData");

            // Reuse existing SalsaNOWData if already populated, otherwise prefer neutral RuntimeData.
            string legacyLocal = Path.Combine(exeDir, "SalsaNOWData");
            if (Directory.Exists(legacyLocal)) candidates.Add(legacyLocal);
            candidates.Add(Path.Combine(exeDir, "RuntimeData"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamCache"));
            candidates.Add(Path.Combine(Path.GetTempPath(), "WinRtCache"));

            foreach (string candidate in candidates)
            {
                if (IsWritableDirectory(candidate)) return candidate;
            }
            return Path.Combine(Path.GetTempPath(), "WinRtCache");
        }

        static bool IsWritableDirectory(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                string probe = Path.Combine(path, ".wt_" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }

        static void Startup()
        {
            globalDirectory = ResolveGlobalDirectory();
            Directory.CreateDirectory(globalDirectory);

            SalsaLogger.Initialize(globalDirectory, writeDiskLog);
            SalsaLogger.Info("Runtime started. Data directory: " + globalDirectory);

            if (!skipDnsFix)
                NetUtils.EnsureSystemDnsBypassed(!exitAfterSetup);
        }

        private const string InstanceMutexName = @"Local\WinRtHost.Session.Lock";

        static bool TryAcquireSingleInstance()
        {
            try
            {
                instanceMutex = new Mutex(false, InstanceMutexName);
                return instanceMutex.WaitOne(0);
            }
            catch (AbandonedMutexException) { return true; }
            catch { return true; }
        }
    }
}
