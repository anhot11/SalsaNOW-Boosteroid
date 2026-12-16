using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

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
        private static bool skipDnsFix = false;
        private static Mutex instanceMutex;

        [STAThread]
        static int Main(string[] args)
        {
            // Must run before any method that uses Newtonsoft.Json is JIT-compiled.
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
            Console.Title = ""; // Hidden due to Boosteroid detection

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if ((a == "--apps-json" || a == "-a") && i + 1 < args.Length) { customAppsJsonPath = args[++i]; }
                else if ((a == "--dir" || a == "-d") && i + 1 < args.Length) { customDirectory = args[++i]; }
                else if (a == "--force" || a == "-f") forceMode = true;
                else if (a == "--no-explorer") skipExplorerReset = true;
                else if (a == "--no-apps") skipApps = true;
                else if (a == "--keep-console") keepConsole = true;
                else if (a == "--no-dns") skipDnsFix = true;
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
                await Task.Delay(3000);
                return 0;
            }

            if (!TryAcquireSingleInstance())
            {
                Console.WriteLine("[!] SalsaNOW Boosteroid is already running. Exiting...");
                await Task.Delay(2000);
                return 0;
            }

            await Startup();
            SalsaSettings.Load(globalDirectory);

            // Fire and forget non-blocking background services
            if (!skipExplorerReset)
                _ = BackgroundTasks.PrepareBoosteroidAsync(cts.Token);
            else
            {
                _ = BackgroundTasks.CloseHandlesLaunchersHelper(cts.Token);
                _ = BackgroundTasks.CleanlogsLauncherHelper(cts.Token);
            }

            if (!keepConsole)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2000);
                    try { NativeMethods.ShowWindow(NativeMethods.GetConsoleWindow(), NativeMethods.SW_HIDE); } catch { }
                });
            }

            if (!skipApps)
            {
                try { await AppInstaller.AppsInstallAsync(globalDirectory, customAppsJsonPath); }
                catch (Exception ex) { SalsaLogger.Error("Apps install failed: " + ex.Message); }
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

            try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (TaskCanceledException) { }
            return 0;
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
                        // Do NOT match "boosteroid" alone: the client viewer Boosteroid.exe runs on the user's home PC.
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
            string env = Environment.GetEnvironmentVariable("SALSANOW_DIR");
            if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);

            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? Directory.GetCurrentDirectory();
            var candidates = new List<string>();
            if (Directory.Exists(@"I:\")) candidates.Add(@"I:\Apps\SalsaNOW");
            candidates.Add(Path.Combine(exeDir, "SalsaNOWData"));
            candidates.Add(@"C:\Users\user\SalsaNOW");
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SalsaNOW"));
            candidates.Add(Path.Combine(Path.GetTempPath(), "SalsaNOW"));

            foreach (string candidate in candidates)
            {
                if (IsWritableDirectory(candidate)) return candidate;
            }
            return Path.Combine(Path.GetTempPath(), "SalsaNOW");
        }

        static bool IsWritableDirectory(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                string probe = Path.Combine(path, ".write_test_" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }

        static async Task Startup()
        {
            try
            {
                globalDirectory = ResolveGlobalDirectory();
                Directory.CreateDirectory(globalDirectory);

                // Initialize Logger here so it knows the global directory path
                SalsaLogger.Initialize(globalDirectory);
                SalsaLogger.Info("SalsaNOW Boosteroid starting. Data directory: " + globalDirectory);

                if (!skipDnsFix)
                    NetUtils.EnsureSystemDnsBypassed();

                string cfg = Path.Combine(globalDirectory, "SalsaNOWConfig.ini");
                if (!File.Exists(cfg))
                {
                    try
                    {
                        await NetUtils.DownloadFileAsync("https://salsanowfiles.work/jsons/SalsaNOWConfig.ini", cfg, 15000);
                    }
                    catch (Exception ex)
                    {
                        try { if (File.Exists(cfg)) File.Delete(cfg); } catch { }
                        SalsaLogger.Warn("Could not download SalsaNOWConfig.ini: " + NetUtils.DescribeError(ex));
                    }
                }
            }
            catch (Exception ex)
            {
                SalsaLogger.UploadLogAndShowError(ex.Message);
                Environment.Exit(0);
            }
        }

        private const string InstanceMutexName = @"Local\SalsaNOW.Boosteroid.SingleInstance";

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
