using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SalsaNOW
{
    internal static class DiagCollector
    {
        private static readonly Regex JwtRx = new Regex(@"eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{4,}", RegexOptions.Compiled);
        private static readonly Regex SteamIdRx = new Regex(@"\b7656119\d{10}\b", RegexOptions.Compiled);
        private static readonly Regex EmailRx = new Regex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);
        private static readonly Regex KeySecretRx = new Regex(
            @"(?i)([""']?(?:password|passwd|pwd|secret|token|refresh[_-]?token|access[_-]?token|webapi[_-]?key|apikey|api[_-]?key|auth|bearer|cookie|session[_-]?key|sentinel|guard[_-]?data|connect[_-]?cache|autologinuser|accountname|personaname|lastowner|steamappuser|steamuser|email)[""']?(?:\s*[:=]\s*|\s+))(""[^""\r\n]*""|\S+)",
            RegexOptions.Compiled);
        private static readonly Regex LongBlobRx = new Regex(@"\b[A-Fa-f0-9]{48,}\b|[A-Za-z0-9+/]{64,}={0,2}", RegexOptions.Compiled);
        private static readonly Regex CtrlCharRx = new Regex(@"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]", RegexOptions.Compiled);

        public static string SanitizeText(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            string s = JwtRx.Replace(input, "[REDACTED_JWT]");
            s = SteamIdRx.Replace(s, "[STEAMID]");
            s = KeySecretRx.Replace(s, m => m.Groups[1].Value + "[REDACTED]");
            s = EmailRx.Replace(s, "[REDACTED_EMAIL]");
            s = LongBlobRx.Replace(s, m => m.Value.Length > 48 ? "[REDACTED_BLOB_" + m.Value.Length + "]" : m.Value);
            s = CtrlCharRx.Replace(s, "");
            return s;
        }

        public static async Task WriteAndUploadDiagnosticsAsync(
            string globalDirectory,
            string exePath,
            long elapsedMs,
            bool autoUpload,
            string stageTag = "boot",
            string explicitWebhookUrl = null,
            string activeFlags = null,
            string prebuiltReport = null)
        {
            string text = prebuiltReport ?? BuildReport(globalDirectory, exePath, elapsedMs, stageTag, activeFlags);
            await UploadReportAsync(globalDirectory, text, elapsedMs, autoUpload, stageTag, explicitWebhookUrl);
        }

        public static async Task UploadReportAsync(
            string globalDirectory,
            string text,
            long elapsedMs,
            bool autoUpload,
            string stageTag,
            string explicitWebhookUrl = null)
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string diagDesktop = Path.Combine(desktop, "vm_diag.txt");
            string stageFile = "vm_diag_" + stageTag + ".txt";
            string diagStageData = Path.Combine(globalDirectory, stageFile);

            try { File.WriteAllText(diagStageData, text, Encoding.UTF8); } catch { }
            try { File.WriteAllText(Path.Combine(globalDirectory, "vm_diag.txt"), text, Encoding.UTF8); } catch { }
            try { File.WriteAllText(diagDesktop, text, Encoding.UTF8); } catch { }

            string batPath = Path.Combine(desktop, "Subir_Diag.bat");
            string bat =
                "@echo off\r\n" +
                "echo Subiendo diagnostico...\r\n" +
                "curl.exe -sS --upload-file \"%USERPROFILE%\\Desktop\\vm_diag.txt\" https://sendit.sh\r\n" +
                "echo.\r\n" +
                "pause\r\n";
            try { File.WriteAllText(batPath, bat, Encoding.ASCII); } catch { }

            if (!autoUpload) return;

            try
            {
                string fileName = string.Equals(stageTag, "boot", StringComparison.OrdinalIgnoreCase)
                    ? "vm_diag.txt"
                    : stageFile;
                string resp = await NetUtils.UploadPutAsync("https://sendit.sh/" + fileName, text, 12000);
                var m = Regex.Match(resp ?? "", @"https?://sendit\.sh/[^\s""'<>]+", RegexOptions.IgnoreCase);
                string link = m.Success ? m.Value.Trim() : (resp ?? "").Trim();
                if (!string.IsNullOrEmpty(link))
                {
                    string linkFile = Path.Combine(desktop, "DIAG_LINK.txt");
                    string entry = "[" + stageTag + "] " + link + Environment.NewLine;
                    try { File.AppendAllText(linkFile, entry, Encoding.UTF8); } catch { }
                    try { File.AppendAllText(Path.Combine(globalDirectory, "DIAG_LINK.txt"), entry, Encoding.UTF8); } catch { }
                    SalsaLogger.Info("Diag uploaded (" + stageTag + ") -> " + link);

                    string webhookUrl = ResolveWebhookUrl(explicitWebhookUrl);
                    if (!string.IsNullOrEmpty(webhookUrl))
                    {
                        try
                        {
                            string summary = string.Format(
                                "[{0}] {1} | admin={2} | ms={3} | bytes={4} | idleMs={5}",
                                stageTag, link, IsAdministrator(), elapsedMs, text.Length, NativeMethods.GetLastInputIdleMs());
                            await NetUtils.UploadPostAsync(webhookUrl, summary, 8000);
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Auto-upload diag failed (" + stageTag + "): " + NetUtils.DescribeError(ex));
            }
        }

        public static void PrewarmWebhookHost(string explicitWebhookUrl = null)
        {
            try
            {
                string webhookUrl = ResolveWebhookUrl(explicitWebhookUrl);
                if (string.IsNullOrEmpty(webhookUrl)) return;
                var uri = new Uri(webhookUrl);
                NetUtils.PrewarmHostViaDoh(uri.Host);
            }
            catch { }
        }

        public static void SendUrgentAlertSync(string message, string explicitWebhookUrl = null)
        {
            try
            {
                string webhookUrl = ResolveWebhookUrl(explicitWebhookUrl);
                if (string.IsNullOrEmpty(webhookUrl)) return;
                var sendTask = NetUtils.UploadPostAsync(webhookUrl, SanitizeText(message), 1800);
                Task.WhenAny(sendTask, Task.Delay(2000)).GetAwaiter().GetResult();
            }
            catch { }
        }

        internal static string ResolveWebhookUrl(string explicitUrl)
        {
            if (!string.IsNullOrWhiteSpace(explicitUrl)) return explicitUrl.Trim();
            string env = Environment.GetEnvironmentVariable("DIAG_WEBHOOK_URL");
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();

            try
            {
                using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("diag_webhook.txt"))
                {
                    if (stream != null)
                    {
                        using (var sr = new StreamReader(stream))
                        {
                            string val = (sr.ReadToEnd() ?? "").Trim();
                            if (!string.IsNullOrEmpty(val)) return val;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        public static string BuildReport(string globalDirectory, string exePath, long elapsedMs, string stageTag = "boot", string activeFlags = null)
        {
            var sb = new StringBuilder(32768);
            bool isPre = string.Equals(stageTag, "pre", StringComparison.OrdinalIgnoreCase);
            bool isBoot = string.Equals(stageTag, "boot", StringComparison.OrdinalIgnoreCase);
            bool isForensics = string.Equals(stageTag, "forensics", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(stageTag, "manual", StringComparison.OrdinalIgnoreCase);
            bool deepSnapshot = isBoot || isForensics;

            AppendSystemHeader(sb, globalDirectory, exePath, elapsedMs, stageTag, activeFlags);
            if (isForensics)
            {
                AppendPrivilegesAndProbes(sb, globalDirectory, exePath);
                AppendDrivesAndFolders(sb, globalDirectory);
            }
            else if (isBoot)
            {
                AppendPrivilegesAndProbes(sb, globalDirectory, exePath);
                AppendDrivesOnly(sb);
            }
            else
            {
                AppendDrivesOnly(sb);
            }

            if (isPre || isForensics)
                AppendBoosteroidState(sb);
            else
                AppendBoosteroidLogsTail(sb);

            AppendSessionLockTelemetry(sb);

            // Heavy 24MB binary scan runs in background [forensics] (or in [pre] only if --cleanup will delete binaries)
            if (isForensics || (isPre && activeFlags != null && activeFlags.IndexOf("--cleanup", StringComparison.OrdinalIgnoreCase) >= 0))
                AppendBoosteroidBinaryStrings(sb);

            AppendSteamTelemetry(sb, isPre || deepSnapshot, exePath);
            AppendWaterfoxState(sb, globalDirectory);
            AppendNetworkTelemetry(sb, stageTag);
            AppendProcessesWithCommandLines(sb);

            if (isForensics)
            {
                AppendKeyProcessDetails(sb);
                AppendEnvironmentAndPolicies(sb);
                AppendEventLogs(sb);
                AppendAutorunsAndTasks(sb);
                AppendInterestingServices(sb);
            }
            else if (isPre || isBoot)
            {
                AppendFastPoliciesSnapshot(sb);
            }

            sb.AppendLine("\n=== TIMELINE WATCH LOG ===");
            sb.AppendLine(TimelineMonitor.GetHistory());

            sb.AppendLine("\n=== RUNTIME LOG ===");
            sb.AppendLine(SalsaLogger.GetHistory());
            return SanitizeText(sb.ToString());
        }

        static void AppendFastPoliciesSnapshot(StringBuilder sb)
        {
            sb.AppendLine("\n=== WINLOGON & POLICIES (FAST) ===");
            AppendRegVal(sb, Registry.CurrentUser, @"Software\Microsoft\Windows NT\CurrentVersion\Winlogon", "HKCU\\Winlogon");
            AppendRegVal(sb, Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "HKLM\\Winlogon");
            AppendRunKey(sb, Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "HKCU\\Policies\\Explorer");
            AppendRunKey(sb, Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\DisallowRun", "HKCU\\Policies\\DisallowRun");
            AppendRunKey(sb, Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Policies\System", "HKCU\\Policies\\System");
        }

        static void AppendSystemHeader(StringBuilder sb, string globalDirectory, string exePath, long elapsedMs, string stageTag, string activeFlags)
        {
            sb.AppendLine("=== RUNTIME DIAGNOSTICS (SANITIZED, STAGE=" + stageTag + ") ===");
            sb.AppendLine("TimestampUtc: " + DateTime.UtcNow.ToString("o"));
            sb.AppendLine("ElapsedSetupMs: " + elapsedMs + " | Flags: " + (string.IsNullOrEmpty(activeFlags) ? "(default)" : activeFlags));
            sb.AppendLine("OsReal: " + GetRealWindowsVersion() + " | ClrOS=" + Environment.OSVersion + " | 64Bit=" + Environment.Is64BitOperatingSystem);
            sb.AppendLine("User: " + Environment.UserName + " | IsAdmin=" + IsAdministrator() + " | UptimeMs=" + NativeMethods.GetTickCount64());
            sb.AppendLine("LastInputIdleMs: " + NativeMethods.GetLastInputIdleMs() + " | Foreground: " + NativeMethods.GetForegroundWindowSummary());
            sb.AppendLine("Display: " + NativeMethods.GetDisplayModeSummary() + " | GPU: " + GetGpuSummary());
            sb.AppendLine("Taskbar: " + NativeMethods.GetTaskbarSummary());
            sb.AppendLine("ExeDir: " + (Path.GetDirectoryName(exePath) ?? ""));
            sb.AppendLine("DataDir: " + globalDirectory);
            sb.AppendLine("UserProfile: " + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            sb.AppendLine("PowerScheme: " + RunText("powercfg.exe", "/getactivescheme", 2500));
            sb.AppendLine("SessionQuery: " + RunText("quser.exe", "", 2500).Replace("\r\n", " | ").Replace("\n", " | "));
        }

        static void AppendPrivilegesAndProbes(StringBuilder sb, string globalDirectory, string exePath)
        {
            sb.AppendLine("\n=== PRIVILEGES & INTEGRITY ===");
            sb.AppendLine(RunText("whoami.exe", "/priv", 3000));
            sb.AppendLine("--- GROUPS (filtered) ---");
            string groups = RunText("whoami.exe", "/groups", 3000);
            foreach (string line in groups.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.IndexOf("Mandatory", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("Administrators", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    line.IndexOf("Users", StringComparison.OrdinalIgnoreCase) >= 0)
                    sb.AppendLine(line.Trim());
            }

            sb.AppendLine("\n=== WRITABILITY & PERMISSION PROBES ===");
            string[] probeDirs = new[]
            {
                globalDirectory,
                Path.GetDirectoryName(exePath) ?? "",
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"C:\Users\Public\Documents",
                @"C:\ProgramData",
                @"C:\ProgramData\filebeat",
                @"C:\Program Files (x86)\Steam",
                @"C:\Program Files (x86)\Steam\config",
                @"C:\Program Files (x86)\Steam\userdata",
                @"C:\Program Files (x86)\Steam\logs",
                @"C:\Program Files (x86)\Steam\steamapps\common",
                @"C:\Program Files (x86)\SteamLibrary\steamapps\common",
                @"S:\",
                @"C:\Windows\System32\GroupPolicy"
            };
            foreach (string d in probeDirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(d)) continue;
                sb.AppendLine(d + " -> exists=" + Directory.Exists(d) + ", writable=" + ProbeWritable(d));
            }
            sb.AppendLine("JunctionProbe -> " + ProbeJunction());
            sb.AppendLine("HKCU\\Winlogon writable=" + ProbeRegWritable(Registry.CurrentUser, @"Software\Microsoft\Windows NT\CurrentVersion\Winlogon"));
            sb.AppendLine("HKLM\\Winlogon writable=" + ProbeRegWritable(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon"));
        }

        static void AppendDrivesOnly(StringBuilder sb)
        {
            sb.AppendLine("\n=== DRIVES ===");
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) { sb.AppendLine(d.Name + " (not ready)"); continue; }
                    double freeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    double totalGb = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                    sb.AppendLine(string.Format("{0} [{1}/{2}] {3:F1}/{4:F1} GB free | {5}", d.Name, d.DriveType, d.DriveFormat, freeGb, totalGb, d.VolumeLabel));
                }
                catch { }
            }
        }

        static void AppendDrivesAndFolders(StringBuilder sb, string globalDirectory)
        {
            AppendDrivesOnly(sb);
            sb.AppendLine("\n=== KEY FOLDERS & NON-ZERO SIZES ===");
            string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            AppendFolderBreakdown(sb, @"C:\", "C:\\", 20);
            AppendFolderBreakdown(sb, @"S:\", "S:\\", 20);
            AppendFolderBreakdown(sb, @"C:\Program Files", "Program Files", 20);
            AppendFolderBreakdown(sb, @"C:\Program Files (x86)", "Program Files (x86)", 20);
            AppendFolderBreakdown(sb, @"C:\ProgramData", "C:\\ProgramData", 25);
            AppendFolderBreakdown(sb, userProf, "%USERPROFILE%", 20);
            AppendFolderBreakdown(sb, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%", 25);
            AppendFolderBreakdown(sb, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%", 20);
            AppendFolderBreakdown(sb, globalDirectory, "DataDir", 30);
        }

        static void AppendBoosteroidState(StringBuilder sb)
        {
            sb.AppendLine("\n=== BOOSTEROID INTERNAL FILES & CONFIGS ===");
            string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var rootCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.Combine(userProf, "boosteroid-experience"),
                Path.Combine(userProf, "boosteroid-conf"),
                @"C:\Users\user\boosteroid-experience",
                @"C:\Users\user\boosteroid-conf",
                @"C:\ProgramData\filebeat"
            };

            foreach (string envRoot in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Path.GetTempPath(),
                @"C:\ProgramData"
            })
            {
                if (string.IsNullOrEmpty(envRoot) || !Directory.Exists(envRoot)) continue;
                try
                {
                    foreach (string dir in Directory.GetDirectories(envRoot))
                    {
                        string n = Path.GetFileName(dir) ?? "";
                        if (n.IndexOf("boosteroid", StringComparison.OrdinalIgnoreCase) >= 0)
                            rootCandidates.Add(dir);
                    }
                }
                catch { }
            }

            foreach (string root in rootCandidates)
            {
                if (!Directory.Exists(root))
                {
                    sb.AppendLine("[MISSING] " + root);
                    continue;
                }

                sb.AppendLine("[DIR] " + root);
                try
                {
                    var files = EnumerateFilesSafe(root, 200);
                    foreach (string f in files)
                    {
                        try
                        {
                            var fi = new FileInfo(f);
                            string rel = f.Substring(root.Length).TrimStart('\\');
                            sb.AppendLine(string.Format("  FILE: {0} ({1}, utc={2:HH:mm:ss})", rel, FormatBytes(fi.Length), fi.LastWriteTimeUtc));
                        }
                        catch { }
                    }

                    foreach (string f in files)
                    {
                        string ext = Path.GetExtension(f).ToLowerInvariant();
                        string rel = f.Substring(root.Length).TrimStart('\\');
                        if (rel.IndexOf("node_modules", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        if (ext == ".yml" || ext == ".yaml" || ext == ".json" || ext == ".ini" ||
                            ext == ".conf" || ext == ".xml" || ext == ".cfg" || ext == ".bat" ||
                            ext == ".cmd" || ext == ".ps1")
                        {
                            string content = ReadHeadSafe(f, 4500);
                            if (!string.IsNullOrEmpty(content))
                            {
                                sb.AppendLine("  --- CONFIG: " + rel + " ---");
                                sb.AppendLine(content);
                            }
                        }
                        else if ((ext == ".log" || ext == ".txt" || ext == ".ndjson") &&
                                 (rel.IndexOf("log", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  rel.IndexOf("filebeat", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  rel.IndexOf("helper", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  rel.IndexOf("node", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  rel.IndexOf("vdd", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  rel.IndexOf("main", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            string tail = ReadTailLinesSafe(f, 35, 3500);
                            if (!string.IsNullOrEmpty(tail))
                            {
                                sb.AppendLine("  --- LOG TAIL: " + rel + " ---");
                                sb.AppendLine(tail);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    sb.AppendLine("  ERR enumerating " + root + ": " + ex.Message);
                }
            }
        }

        static void AppendSessionLockTelemetry(StringBuilder sb)
        {
            try
            {
                sb.AppendLine("\n=== SESSIONLOCK SCAN ===");
                sb.AppendLine(SessionLock.GetScanLog());
                sb.AppendLine("\n=== SESSIONLOCK KEEPALIVE CAPTURE ===");
                sb.AppendLine(SessionLock.GetCaptureLog());
            }
            catch (Exception ex) { sb.AppendLine("SessionLock telemetry error: " + ex.Message); }
        }

        static void AppendBoosteroidLogsTail(StringBuilder sb)
        {
            sb.AppendLine("\n=== BOOSTEROID LIVE LOGS TAIL ===");
            string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string logDir in new[]
            {
                Path.Combine(userProf, @"boosteroid-experience\logs"),
                @"C:\Users\user\boosteroid-experience\logs"
            }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(logDir)) continue;
                foreach (string f in EnumerateFilesSafe(logDir, 40))
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext != ".txt" && ext != ".log" && ext != ".ndjson") continue;
                    string rel = f.Substring(logDir.Length).TrimStart('\\');
                    string tail = ReadTailLinesSafe(f, 60, 6000);
                    if (!string.IsNullOrEmpty(tail))
                    {
                        sb.AppendLine("  --- " + rel + " ---");
                        sb.AppendLine(tail);
                    }
                }
            }
        }

        static List<string> EnumerateFilesSafe(string root, int maxFiles)
        {
            var result = new List<string>();
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0 && result.Count < maxFiles)
            {
                string dir = stack.Pop();
                string name = Path.GetFileName(dir) ?? "";
                if (name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("taskbarX", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    foreach (string f in Directory.GetFiles(dir))
                    {
                        result.Add(f);
                        if (result.Count >= maxFiles) break;
                    }
                    foreach (string sub in Directory.GetDirectories(dir))
                        stack.Push(sub);
                }
                catch { }
            }
            return result;
        }

        static void AppendSteamTelemetry(StringBuilder sb, bool deepSnapshot, string exePath)
        {
            sb.AppendLine("\n=== STEAM TELEMETRY (SANITIZED) ===");
            string exeDir = Path.GetDirectoryName(exePath) ?? "";
            if (!string.IsNullOrEmpty(exeDir) && Directory.Exists(exeDir))
            {
                try
                {
                    var items = new List<string>();
                    foreach (string f in Directory.GetFiles(exeDir).Take(30))
                    {
                        var fi = new FileInfo(f);
                        items.Add(string.Format("{0}({1}, utc={2:HH:mm:ss})", fi.Name, FormatBytes(fi.Length), fi.LastWriteTimeUtc));
                    }
                    sb.AppendLine("GameExeDir files: " + string.Join(", ", items));
                }
                catch { }
            }

            const string steamRoot = @"C:\Program Files (x86)\Steam";
            if (!Directory.Exists(steamRoot))
            {
                sb.AppendLine("Steam dir missing: " + steamRoot);
                return;
            }

            AppendFolderBreakdown(sb, steamRoot, "SteamRoot", 25);

            // Non-zero games only across C:\Steam, C:\SteamLibrary, and S:\
            foreach (string lib in new[]
            {
                @"C:\Program Files (x86)\Steam\steamapps\common",
                @"C:\Program Files (x86)\SteamLibrary\steamapps\common",
                @"S:\steamapps\common",
                @"S:\SteamLibrary\steamapps\common",
                @"S:\steam_cache\steamapps\common"
            })
            {
                if (!Directory.Exists(lib)) continue;
                AppendNonZeroGames(sb, lib);
            }

            // App manifests (.acf)
            var steamAppsDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                @"C:\Program Files (x86)\Steam\steamapps",
                @"C:\Program Files (x86)\SteamLibrary\steamapps",
                @"S:\steamapps",
                @"S:\SteamLibrary\steamapps"
            };
            try
            {
                if (Directory.Exists(@"S:\"))
                {
                    foreach (string sub in Directory.GetDirectories(@"S:\"))
                    {
                        string cand = Path.Combine(sub, "steamapps");
                        if (Directory.Exists(cand)) steamAppsDirs.Add(cand);
                    }
                }
            }
            catch { }

            foreach (string sa in steamAppsDirs)
            {
                if (!Directory.Exists(sa)) continue;
                try
                {
                    var allAcfs = Directory.GetFiles(sa, "appmanifest_*.acf");
                    var realAcfs = new List<FileInfo>();
                    int emptyAcfs = 0;
                    foreach (string acf in allAcfs)
                    {
                        try
                        {
                            var fi = new FileInfo(acf);
                            if (fi.Length == 0) emptyAcfs++;
                            else realAcfs.Add(fi);
                        }
                        catch { }
                    }
                    sb.AppendLine(string.Format("ACF dir {0}: total={1}, nonZero={2}, zeroStubs={3}", sa, allAcfs.Length, realAcfs.Count, emptyAcfs));
                    foreach (FileInfo fi in realAcfs.OrderByDescending(x => x.LastWriteTimeUtc).Take(30))
                        sb.AppendLine("  " + ParseAcfSummary(fi.FullName));
                }
                catch { }
            }

            // Steam config folder listing + reparse points (check for Boosteroid hooks/symlinks)
            string cfgDir = Path.Combine(steamRoot, "config");
            if (Directory.Exists(cfgDir))
            {
                try
                {
                    var cfgs = Directory.GetFiles(cfgDir).Take(30).Select(f =>
                    {
                        var fi = new FileInfo(f);
                        bool isLink = (fi.Attributes & FileAttributes.ReparsePoint) != 0;
                        return fi.Name + "(" + FormatBytes(fi.Length) + (isLink ? ",LINK" : "") + ")";
                    });
                    sb.AppendLine("Steam\\config files: " + string.Join(", ", cfgs));
                }
                catch { }
            }

            string steamCfg = Path.Combine(steamRoot, "steam.cfg");
            if (File.Exists(steamCfg))
            {
                sb.AppendLine("--- steam.cfg ---");
                sb.AppendLine(ReadHeadSafe(steamCfg, 1500));
            }

            // libraryfolders.vdf
            string libVdf = Path.Combine(steamRoot, @"config\libraryfolders.vdf");
            if (File.Exists(libVdf))
            {
                sb.AppendLine("--- config\\libraryfolders.vdf ---");
                sb.AppendLine(ReadHeadSafe(libVdf, 2500));
            }

            // loginusers.vdf structural telemetry (sanitized!)
            string loginUsers = Path.Combine(steamRoot, @"config\loginusers.vdf");
            if (File.Exists(loginUsers))
            {
                var fi = new FileInfo(loginUsers);
                sb.AppendLine("--- config\\loginusers.vdf (bytes=" + fi.Length + ", utc=" + fi.LastWriteTimeUtc.ToString("o") + ") ---");
                sb.AppendLine(ReadHeadSafe(loginUsers, 2500));
            }
            else
            {
                sb.AppendLine("config\\loginusers.vdf: (missing)");
            }

            // config.vdf sections only
            string cfgVdf = Path.Combine(steamRoot, @"config\config.vdf");
            if (File.Exists(cfgVdf))
            {
                var fi = new FileInfo(cfgVdf);
                sb.AppendLine("config\\config.vdf: bytes=" + fi.Length + ", utc=" + fi.LastWriteTimeUtc.ToString("o"));
                try
                {
                    int lines = 0;
                    var keys = new List<string>();
                    foreach (string l in File.ReadLines(cfgVdf))
                    {
                        lines++;
                        if (keys.Count < 35 && l.StartsWith("\t\"") && l.IndexOf('"', 2) > 2)
                            keys.Add(l.Trim());
                    }
                    sb.AppendLine("  lines=" + lines + " | topKeysSample: " + string.Join(" | ", keys.Take(20)));
                }
                catch { }
            }

            // userdata summary
            string userDataDir = Path.Combine(steamRoot, "userdata");
            if (Directory.Exists(userDataDir))
            {
                try
                {
                    var dirs = Directory.GetDirectories(userDataDir);
                    sb.AppendLine("userdata dirs=" + dirs.Length);
                    int idx = 0;
                    foreach (string d in dirs.Take(10))
                    {
                        long sz = EstimateDirSize(d, 300);
                        string localCfg = Path.Combine(d, @"config\localconfig.vdf");
                        sb.AppendLine(string.Format("  user[{0}]: size={1}, localconfigExists={2}, subdirs={3}",
                            idx, FormatBytes(sz), File.Exists(localCfg),
                            string.Join(",", Directory.GetDirectories(d).Select(Path.GetFileName).Take(12))));
                        idx++;
                    }
                }
                catch { }
            }

            // Steam Registry
            AppendSteamRegistry(sb);

            // Running/Updating Steam AppID flags
            try
            {
                using (var appsKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\Apps", false))
                {
                    if (appsKey != null)
                    {
                        var activeApps = new List<string>();
                        foreach (string sub in appsKey.GetSubKeyNames().Take(80))
                        {
                            try
                            {
                                using (var ak = appsKey.OpenSubKey(sub, false))
                                {
                                    if (ak == null) continue;
                                    int run = Convert.ToInt32(ak.GetValue("Running") ?? 0);
                                    int upd = Convert.ToInt32(ak.GetValue("Updating") ?? 0);
                                    if (run != 0 || upd != 0)
                                        activeApps.Add(sub + "(Running=" + run + ",Updating=" + upd + ",Name=" + ak.GetValue("Name") + ")");
                                }
                            }
                            catch { }
                        }
                        sb.AppendLine("HKCU\\Steam\\Apps active: " + (activeApps.Count == 0 ? "(none)" : string.Join(" | ", activeApps)));
                    }
                }
            }
            catch { }

            string dumpsDir = Path.Combine(steamRoot, "dumps");
            if (Directory.Exists(dumpsDir))
            {
                try
                {
                    var dmps = Directory.GetFiles(dumpsDir).OrderByDescending(f => File.GetLastWriteTimeUtc(f)).Take(12)
                        .Select(f => { var fi = new FileInfo(f); return fi.Name + "(" + FormatBytes(fi.Length) + "," + fi.LastWriteTimeUtc.ToString("HH:mm:ss") + ")"; });
                    sb.AppendLine("Steam\\dumps: " + string.Join(", ", dmps));
                }
                catch { }
            }

            // Steam Logs (list + tail of key logs)
            string logsDir = Path.Combine(steamRoot, "logs");
            if (Directory.Exists(logsDir))
            {
                try
                {
                    var logFiles = Directory.GetFiles(logsDir).OrderByDescending(f => File.GetLastWriteTimeUtc(f)).ToArray();
                    sb.AppendLine("--- Steam\\logs (" + logFiles.Length + " files) ---");
                    foreach (string lf in logFiles.Take(25))
                    {
                        var fi = new FileInfo(lf);
                        sb.AppendLine(string.Format("  {0} ({1}, utc={2:HH:mm:ss})", fi.Name, FormatBytes(fi.Length), fi.LastWriteTimeUtc));
                    }

                    string[] keyLogs = deepSnapshot
                        ? new[] { "bootstrap_log.txt", "connection_log.txt", "content_log.txt", "gameprocess_log.txt", "cloud_log.txt", "parent_log.txt", "service_log.txt" }
                        : new[] { "connection_log.txt", "gameprocess_log.txt" };

                    foreach (string name in keyLogs)
                    {
                        string p = Path.Combine(logsDir, name);
                        if (!File.Exists(p)) continue;
                        string tail = ReadTailLinesSafe(p, 22, 2400);
                        if (!string.IsNullOrEmpty(tail))
                        {
                            sb.AppendLine("  --- tail: " + name + " ---");
                            sb.AppendLine(tail);
                        }
                    }
                }
                catch { }
            }
        }

        static void AppendWaterfoxState(StringBuilder sb, string globalDirectory)
        {
            sb.AppendLine("\n=== WATERFOX STATE ===");
            string polCore = Path.Combine(globalDirectory, @"Waterfox\core\distribution\policies.json");
            string polRoot = Path.Combine(globalDirectory, @"Waterfox\distribution\policies.json");
            string pol = File.Exists(polCore) ? polCore : (File.Exists(polRoot) ? polRoot : polCore);
            if (File.Exists(pol))
            {
                sb.AppendLine("policies.json (" + pol + "):\n" + ReadHeadSafe(pol, 2000));
            }
            else
            {
                sb.AppendLine("policies.json: (missing at " + polCore + ")");
            }

            string wfProfiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Waterfox\Profiles");
            if (Directory.Exists(wfProfiles))
            {
                try
                {
                    foreach (string p in Directory.GetDirectories(wfProfiles).Take(5))
                    {
                        sb.AppendLine("Profile: " + Path.GetFileName(p));
                        string prefs = Path.Combine(p, "prefs.js");
                        if (File.Exists(prefs))
                        {
                            var trrLines = File.ReadLines(prefs).Where(l =>
                                l.IndexOf("trr", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                l.IndexOf("doh", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                l.IndexOf("proxy", StringComparison.OrdinalIgnoreCase) >= 0).Take(20);
                            foreach (string tl in trrLines)
                                sb.AppendLine("  " + tl);
                        }
                    }
                }
                catch { }
            }
        }

        static void AppendNetworkTelemetry(StringBuilder sb, string stageTag)
        {
            sb.AppendLine("\n=== NETWORK / DNS / PROXY / FIREWALL ===");
            sb.AppendLine("LocalDohProxy(127.0.0.1:53)=" + NetUtils.IsLocalDnsProxyRunning +
                          " | Udp53(1.1.1.1)=" + NetUtils.CanReachUdpDns("1.1.1.1", 800) +
                          " | Udp53(8.8.8.8)=" + NetUtils.CanReachUdpDns("8.8.8.8", 800));

            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    var ipProps = nic.GetIPProperties();
                    var dns = ipProps.DnsAddresses.Select(x => x.ToString()).ToArray();
                    var gw = ipProps.GatewayAddresses.Select(x => x.Address.ToString()).ToArray();
                    var uni = ipProps.UnicastAddresses
                        .Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(x => x.Address.ToString()).ToArray();
                    if (uni.Length == 0 && dns.Length == 0 && gw.Length == 0) continue;
                    sb.AppendLine(string.Format("NIC: {0} ({1}) IPv4={2} GW={3} DNS={4}",
                        nic.Name, nic.NetworkInterfaceType, string.Join(",", uni), string.Join(",", gw), string.Join(",", dns)));
                }
            }
            catch (Exception ex) { sb.AppendLine("NIC err: " + ex.Message); }

            // Proxy / NRPT / Hosts
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", false))
                {
                    if (k != null)
                        sb.AppendLine("IEProxy: Enable=" + k.GetValue("ProxyEnable") + " Server=" + k.GetValue("ProxyServer") + " AutoConfig=" + k.GetValue("AutoConfigURL"));
                }
            }
            catch { }

            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient", false))
                {
                    if (k != null)
                    {
                        var names = k.GetValueNames();
                        sb.AppendLine("DNSClientGPO: " + (names.Length == 0 ? "(empty)" : string.Join(", ", names.Select(n => n + "=" + k.GetValue(n)))));
                    }
                }
            }
            catch { }

            string hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
            if (File.Exists(hostsPath))
            {
                try
                {
                    var hLines = File.ReadLines(hostsPath).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("#")).Take(30).ToArray();
                    sb.AppendLine("Hosts(non-comment): " + (hLines.Length == 0 ? "(none)" : string.Join(" | ", hLines)));
                }
                catch { }
            }

            foreach (string host in new[] { "vm.auto", "log.auto", "github.com", "api.github.com", "cdn.waterfox.com", "www.7-zip.org", "ntfy.sh" })
            {
                try
                {
                    IPAddress[] ips = Dns.GetHostAddresses(host);
                    sb.AppendLine("DNS " + host + " -> " + string.Join(", ", ips.Select(x => x.ToString())));
                }
                catch (Exception ex)
                {
                    sb.AppendLine("DNS " + host + " -> ERR: " + ex.Message);
                }
            }

            if (string.Equals(stageTag, "pre", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(stageTag, "boot", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine("WinHTTP Proxy: " + RunText("netsh.exe", "winhttp show proxy", 2500).Replace("\r\n", " | "));
                sb.AppendLine("Firewall Profiles: " + RunText("netsh.exe", "advfirewall show allprofiles state", 3000).Replace("\r\n", " | "));
            }

            sb.AppendLine("\n=== ACTIVE TCP LISTENERS & REMOTE CONNECTIONS ===");
            try
            {
                var ipProps = IPGlobalProperties.GetIPGlobalProperties();
                foreach (var ep in ipProps.GetActiveTcpListeners().Take(30))
                    sb.AppendLine("LISTEN " + ep.Address + ":" + ep.Port);
                foreach (var c in ipProps.GetActiveTcpConnections().Take(45))
                    sb.AppendLine("TCP " + c.LocalEndPoint + " -> " + c.RemoteEndPoint + " [" + c.State + "]");
            }
            catch (Exception ex) { sb.AppendLine("Netstat err: " + ex.Message); }
        }

        static void AppendProcessesWithCommandLines(StringBuilder sb)
        {
            sb.AppendLine("\n=== PROCESSES WITH COMMAND LINES (sanitized) ===");
            var wmiMap = new Dictionary<int, string>();
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, CommandLine FROM Win32_Process"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        int pid = Convert.ToInt32(obj["ProcessId"]);
                        int ppid = Convert.ToInt32(obj["ParentProcessId"]);
                        string cmd = Convert.ToString(obj["CommandLine"]) ?? "";
                        if (cmd.Length > 260) cmd = cmd.Substring(0, 260) + "...";
                        wmiMap[pid] = "ppid=" + ppid + (string.IsNullOrWhiteSpace(cmd) ? "" : " | cmd=" + cmd);
                    }
                }
            }
            catch { }

            try
            {
                foreach (Process p in Process.GetProcesses().OrderBy(x => x.ProcessName))
                {
                    try
                    {
                        double mb = 0;
                        try { mb = p.WorkingSet64 / (1024.0 * 1024.0); } catch { }
                        string title = "";
                        try { title = string.IsNullOrWhiteSpace(p.MainWindowTitle) ? "" : " | title=" + p.MainWindowTitle; } catch { }
                        string path = "";
                        try { path = " | " + p.MainModule.FileName; } catch { }
                        string wmiInfo;
                        wmiMap.TryGetValue(p.Id, out wmiInfo);
                        sb.AppendLine(string.Format("{0} (PID {1}, sess {2}, {3:F1}MB, {4}){5}{6}",
                            p.ProcessName, p.Id, p.SessionId, mb, wmiInfo ?? "ppid=?", path, title));
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch (Exception ex) { sb.AppendLine("Proc err: " + ex.Message); }
        }

        static void AppendBoosteroidBinaryStrings(StringBuilder sb)
        {
            sb.AppendLine("\n=== BOOSTEROID BINARY STRINGS (FILTERED) ===");
            string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var bins = new List<string>();
            foreach (string root in new[] { Path.Combine(userProf, "boosteroid-experience"), @"C:\Users\user\boosteroid-experience" }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (string name in new[] { "main.exe", "LaunchersHelper.exe", "DXGCap.exe", "sp.js" })
                    {
                        string p = Path.Combine(root, name);
                        if (File.Exists(p)) bins.Add(p);
                    }
                    foreach (string f in Directory.GetFiles(root, "*.dll").Take(5))
                        bins.Add(f);
                }
                catch { }
            }

            foreach (string bin in bins.Distinct(StringComparer.OrdinalIgnoreCase).Take(6))
            {
                string fileName = Path.GetFileName(bin);
                sb.AppendLine("--- BIN: " + fileName + " (" + FormatBytes(new FileInfo(bin).Length) + ") ---");
                try
                {
                    byte[] raw;
                    using (var fs = new FileStream(bin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        // For pkg/Node binaries (like main.exe ~39MB), Boosteroid's app JS is packed near the end.
                        int maxRead = fileName.Equals("main.exe", StringComparison.OrdinalIgnoreCase) ? (10 * 1024 * 1024) : (24 * 1024 * 1024);
                        if (fs.Length > maxRead && (fileName.Equals("main.exe", StringComparison.OrdinalIgnoreCase) || fileName.Equals("sp.js", StringComparison.OrdinalIgnoreCase)))
                            fs.Seek(fs.Length - maxRead, SeekOrigin.Begin);
                        int cap = (int)Math.Min(fs.Length - fs.Position, maxRead);
                        raw = new byte[cap];
                        int off = 0;
                        while (off < cap)
                        {
                            int n = fs.Read(raw, off, cap - off);
                            if (n <= 0) break;
                            off += n;
                        }
                    }

                    if (fileName.Equals("main.exe", StringComparison.OrdinalIgnoreCase) || fileName.Equals("sp.js", StringComparison.OrdinalIgnoreCase))
                    {
                        AppendKeywordSnippets(sb, raw, new[] { "keepalive_vm", "close_vm", "vmauto", "inactivity", "closing session", "ending session", "tested_vm", "HideTaskbar", "LaunchersHelper" }, 18);
                    }

                    var hits = new HashSet<string>(StringComparer.Ordinal);
                    ExtractFilteredAsciiStrings(raw, hits, 180);
                    ExtractFilteredUtf16Strings(raw, hits, 240);
                    foreach (string h in hits.Take(160))
                        sb.AppendLine("  " + h);
                }
                catch (Exception ex) { sb.AppendLine("  ERR: " + ex.Message); }
            }

            try
            {
                var pipes = Directory.GetFiles(@"\\.\pipe\").Where(p =>
                {
                    string l = p.ToLowerInvariant();
                    return l.Contains("bstr") || l.Contains("boost") || l.Contains("steam") ||
                           l.Contains("qemu") || l.Contains("filebeat") || l.Contains("launch") ||
                           l.Contains("dxg") || l.Contains("vdd") || l.Contains("xbox");
                }).Take(40).ToArray();
                sb.AppendLine("PIPES(filtered): " + (pipes.Length == 0 ? "(none)" : string.Join(" | ", pipes)));
            }
            catch { }
        }

        static void AppendKeywordSnippets(StringBuilder sb, byte[] raw, string[] keywords, int maxSnippets)
        {
            if (raw == null || raw.Length == 0) return;
            try
            {
                string text = Encoding.ASCII.GetString(raw);
                int added = 0;
                foreach (string kw in keywords)
                {
                    int idx = 0;
                    int perKw = 0;
                    while (added < maxSnippets && perKw < 3)
                    {
                        idx = text.IndexOf(kw, idx, StringComparison.OrdinalIgnoreCase);
                        if (idx < 0) break;
                        int start = Math.Max(0, idx - 80);
                        int len = Math.Min(text.Length - start, kw.Length + 180);
                        string snip = text.Substring(start, len);
                        snip = Regex.Replace(snip, @"[^\x20-\x7E]+", " ").Trim();
                        sb.AppendLine("  [KW:" + kw + "] " + snip);
                        added++;
                        perKw++;
                        idx += kw.Length;
                    }
                }
            }
            catch { }
        }

        static bool IsInterestingBinaryString(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 6 || s.Length > 220) return false;
            string trim = s.TrimStart();
            if (trim.StartsWith("//") || trim.StartsWith("*")) return false;
            string l = trim.ToLowerInvariant();
            if (l.Contains("w3.org/") || l.Contains("oasis-open") || l.Contains("relaxng") || l.Contains("purl.org") ||
                l.Contains("sectigo.com") || l.Contains("digicert.com") || l.Contains("comodoca.com"))
                return false;
            return l.Contains("http://") || l.Contains("https://") || l.Contains("ws://") || l.Contains("wss://") ||
                   l.Contains(@"\\.\pipe\") || l.Contains("bstr-") || l.Contains("idle") || l.Contains("timeout") ||
                   l.Contains("heartbeat") || l.Contains("session") || l.Contains("terminat") || l.Contains("shutdown") ||
                   l.Contains("disconnect") || l.Contains("ending session") || l.Contains("process scan") ||
                   l.Contains("disallow") || l.Contains("taskbar") || l.Contains("steam") || l.Contains("launcher") ||
                   l.Contains("blacklist") || l.Contains("whitelist") || l.Contains("filebeat") || l.Contains("boosteroid") ||
                   l.Contains("dxgcap") || l.Contains("qemu") || l.Contains("tvn") || l.Contains(".exe") ||
                   l.Contains("hklm") || l.Contains("hkcu") || l.Contains("software\\") || l.Contains("dns") ||
                   l.Contains("kill") || l.Contains("suspend");
        }

        static void ExtractFilteredAsciiStrings(byte[] data, HashSet<string> hits, int maxHits)
        {
            var cur = new StringBuilder(128);
            for (int i = 0; i < data.Length && hits.Count < maxHits; i++)
            {
                byte b = data[i];
                if (b >= 32 && b < 127)
                {
                    if (cur.Length < 220) cur.Append((char)b);
                }
                else
                {
                    if (cur.Length >= 6)
                    {
                        string s = cur.ToString().Trim();
                        if (IsInterestingBinaryString(s)) hits.Add(s);
                    }
                    cur.Clear();
                }
            }
        }

        static void ExtractFilteredUtf16Strings(byte[] data, HashSet<string> hits, int maxHits)
        {
            var cur = new StringBuilder(128);
            for (int i = 0; i + 1 < data.Length && hits.Count < maxHits; i += 2)
            {
                byte lo = data[i], hi = data[i + 1];
                if (hi == 0 && lo >= 32 && lo < 127)
                {
                    if (cur.Length < 220) cur.Append((char)lo);
                }
                else
                {
                    if (cur.Length >= 6)
                    {
                        string s = cur.ToString().Trim();
                        if (IsInterestingBinaryString(s)) hits.Add(s);
                    }
                    cur.Clear();
                }
            }
        }

        static void AppendKeyProcessDetails(StringBuilder sb)
        {
            sb.AppendLine("\n=== KEY PROCESS MODULES (NON-SYSTEM) & WINDOWS ===");
            var interestingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "main", "DXGCap", "LaunchersHelper", "filebeat", "steam", "steamservice", "Brawlhalla", "guest-agent", "tvnserver"
            };
            var windowPids = new HashSet<int>();
            string sysRoot = (Environment.GetFolderPath(Environment.SpecialFolder.Windows) ?? @"C:\Windows").ToLowerInvariant();

            foreach (var p in Process.GetProcesses().Where(x => interestingNames.Contains(x.ProcessName)))
            {
                try
                {
                    windowPids.Add(p.Id);
                    var mods = new List<string>();
                    try
                    {
                        foreach (ProcessModule m in p.Modules)
                        {
                            string fn = m.FileName ?? "";
                            if (fn.ToLowerInvariant().StartsWith(sysRoot + @"\system32") ||
                                fn.ToLowerInvariant().StartsWith(sysRoot + @"\syswow64") ||
                                fn.ToLowerInvariant().StartsWith(sysRoot + @"\winsxs"))
                                continue;
                            mods.Add(Path.GetFileName(fn) + " (" + fn + ")");
                        }
                    }
                    catch (Exception ex) { mods.Add("modsERR:" + ex.Message); }
                    sb.AppendLine(string.Format("MODS {0} (PID {1}): {2}", p.ProcessName, p.Id, mods.Count == 0 ? "(only OS DLLs)" : string.Join(" | ", mods.Take(35))));
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }

            try
            {
                windowPids.Add(Process.GetCurrentProcess().Id);
                foreach (string w in NativeMethods.GetWindowsSummaryForPids(windowPids))
                    sb.AppendLine("WIN " + w);
            }
            catch { }
        }

        static void AppendEnvironmentAndPolicies(StringBuilder sb)
        {
            sb.AppendLine("\n=== SERVICE CONFIGS, POLICIES, ENV & FIREWALL RULES ===");
            foreach (string svc in new[] { "filebeat", "QEMU-GA", "tvnserver", "spice-agent", "Steam Client Service" })
            {
                try
                {
                    using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + svc, false))
                    {
                        if (k == null) continue;
                        sb.AppendLine(string.Format("SVC_REG {0}: Start={1} Type={2} ImagePath={3} HasFailureActions={4}",
                            svc, k.GetValue("Start"), k.GetValue("Type"), k.GetValue("ImagePath"), k.GetValue("FailureActions") != null));
                    }
                }
                catch { }
            }

            foreach (var spec in new[]
            {
                Tuple.Create(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "HKLM\\Policies\\System"),
                Tuple.Create(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "HKCU\\Policies\\Explorer"),
                Tuple.Create(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\DisallowRun", "HKCU\\Policies\\DisallowRun"),
                Tuple.Create(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Policies\System", "HKCU\\Policies\\System"),
                Tuple.Create(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows Defender", "HKLM\\Policies\\Defender"),
                Tuple.Create(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "HKLM\\Policies\\WinSystem")
            })
            {
                AppendRunKey(sb, spec.Item1, spec.Item2, spec.Item3);
            }

            // Environment variables matching interesting prefixes
            try
            {
                var envList = new List<string>();
                foreach (System.Collections.DictionaryEntry de in Environment.GetEnvironmentVariables())
                {
                    string k = Convert.ToString(de.Key) ?? "";
                    string kl = k.ToLowerInvariant();
                    if (kl.Contains("steam") || kl.Contains("boost") || kl.Contains("qemu") || kl.Contains("proxy") || kl.Contains("dns") || kl.Contains("user") || kl.Contains("temp"))
                        envList.Add(k + "=" + Convert.ToString(de.Value));
                }
                sb.AppendLine("ENV: " + string.Join(" | ", envList.OrderBy(x => x).Take(25)));
            }
            catch { }

            // Filtered firewall block/DNS/Steam/Boosteroid rules
            try
            {
                string fwOut = RunText("netsh.exe", "advfirewall firewall show rule name=all", 5000);
                var blocks = fwOut.Split(new[] { "\r\n\r\n", "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
                int fwShown = 0;
                foreach (string b in blocks)
                {
                    if (fwShown >= 25) break;
                    string bl = b.ToLowerInvariant();
                    if ((bl.Contains("block") || bl.Contains("bloquear")) &&
                        (bl.Contains("53") || bl.Contains("dns") || bl.Contains("udp") || bl.Contains("tcp") ||
                         bl.Contains("boost") || bl.Contains("steam") || bl.Contains("waterfox") || bl.Contains("edge")))
                    {
                        sb.AppendLine("FW_RULE: " + b.Replace("\r", " ").Replace("\n", " | ").Trim());
                        fwShown++;
                    }
                }
                if (fwShown == 0) sb.AppendLine("FW_RULE: (no matching block rules)");
            }
            catch { }
        }

        static void AppendEventLogs(StringBuilder sb)
        {
            sb.AppendLine("\n=== RECENT WINDOWS EVENT LOGS (<=2h) ===");
            AppendChannelEvents(sb, "Application", "*[System[TimeCreated[timediff(@SystemTime) <= 7200000] and (Level=1 or Level=2 or Level=3)]]", 20);
            AppendChannelEvents(sb, "System", "*[System[TimeCreated[timediff(@SystemTime) <= 7200000] and (Level=1 or Level=2 or Level=3 or EventID=1074 or EventID=6005 or EventID=6006 or EventID=6008 or EventID=41 or EventID=42 or EventID=107 or EventID=7031 or EventID=7034)]]", 25);
            AppendChannelEvents(sb, "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational", "*[System[TimeCreated[timediff(@SystemTime) <= 7200000]]]", 15);
            AppendChannelEvents(sb, "Microsoft-Windows-DNS-Client/Operational", "*[System[TimeCreated[timediff(@SystemTime) <= 7200000] and (Level=1 or Level=2 or Level=3 or EventID=1014 or EventID=3008)]]", 15);
        }

        static void AppendChannelEvents(StringBuilder sb, string channel, string xpath, int maxEntries)
        {
            try
            {
                var q = new EventLogQuery(channel, PathType.LogName, xpath) { ReverseDirection = true };
                using (var reader = new EventLogReader(q))
                {
                    int shown = 0;
                    EventRecord rec;
                    while ((rec = reader.ReadEvent()) != null && shown < maxEntries)
                    {
                        using (rec)
                        {
                            string msg = "";
                            try { msg = rec.FormatDescription() ?? ""; } catch { }
                            msg = msg.Replace("\r", " ").Replace("\n", " ").Trim();
                            if (msg.Length > 260) msg = msg.Substring(0, 260) + "...";
                            sb.AppendLine(string.Format("[{0} {1:HH:mm:ss}] {2} ID={3} Src={4}: {5}",
                                channel, (rec.TimeCreated ?? DateTime.MinValue).ToUniversalTime(), rec.LevelDisplayName ?? rec.Level.ToString(), rec.Id, rec.ProviderName, msg));
                            shown++;
                        }
                    }
                    if (shown == 0) sb.AppendLine("[" + channel + "] (no matching recent entries)");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("[" + channel + "] EventLogReader ERR (" + ex.Message + "), trying wevtutil...");
                try
                {
                    string wt = RunText("wevtutil.exe", "qe \"" + channel + "\" /c:8 /rd:true /f:text", 3500);
                    if (!string.IsNullOrWhiteSpace(wt))
                    {
                        var lines = wt.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Take(25);
                        foreach (string wl in lines) sb.AppendLine("  " + wl);
                    }
                }
                catch { }
            }
        }

        static void AppendAutorunsAndTasks(StringBuilder sb)
        {
            sb.AppendLine("\n=== WINLOGON & AUTORUNS ===");
            AppendRegVal(sb, Registry.CurrentUser, @"Software\Microsoft\Windows NT\CurrentVersion\Winlogon", "HKCU\\Winlogon");
            AppendRegVal(sb, Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "HKLM\\Winlogon");
            AppendRunKey(sb, Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "HKCU\\Run");
            AppendRunKey(sb, Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", "HKLM\\Run");
            AppendRunKey(sb, Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "HKLM32\\Run");

            sb.AppendLine("\n=== NON-MICROSOFT / INTERESTING SCHEDULED TASKS (VERBOSE) ===");
            try
            {
                string tasksOut = RunText("schtasks.exe", "/query /fo LIST /v", 6000);
                string curName = "", curToRun = "", curState = "", curSched = "";
                Action flushTask = () =>
                {
                    if (string.IsNullOrEmpty(curName)) return;
                    if (!curName.StartsWith("\\Microsoft\\Windows\\", StringComparison.OrdinalIgnoreCase) ||
                        MatchesInteresting(curName) || MatchesInteresting(curToRun))
                    {
                        sb.AppendLine(string.Format("TASK: {0} | State={1} | Sched={2} | Run={3}",
                            curName, curState, curSched, curToRun));
                    }
                };
                foreach (string raw in tasksOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string line = raw.Trim();
                    int colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    string k = line.Substring(0, colon).Trim();
                    string v = line.Substring(colon + 1).Trim();
                    if (k.Equals("TaskName", StringComparison.OrdinalIgnoreCase))
                    {
                        flushTask();
                        curName = v; curToRun = ""; curState = ""; curSched = "";
                    }
                    else if (k.StartsWith("Task To Run", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Tarefa a Ser Executada", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Ejecutar", StringComparison.OrdinalIgnoreCase))
                        curToRun = v;
                    else if (k.Equals("Status", StringComparison.OrdinalIgnoreCase) || k.Equals("Estado", StringComparison.OrdinalIgnoreCase))
                        curState = v;
                    else if (k.StartsWith("Schedule Type", StringComparison.OrdinalIgnoreCase) || k.StartsWith("Tipo de Agendamento", StringComparison.OrdinalIgnoreCase))
                        curSched = v;
                }
                flushTask();
            }
            catch (Exception ex) { sb.AppendLine("Task err: " + ex.Message); }
        }

        static void AppendInterestingServices(StringBuilder sb)
        {
            sb.AppendLine("\n=== INTERESTING SERVICES ===");
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT Name, State, StartMode, ProcessId, StartName, PathName FROM Win32_Service"))
                {
                    foreach (ManagementObject svc in searcher.Get())
                    {
                        string name = Convert.ToString(svc["Name"]) ?? "";
                        string path = Convert.ToString(svc["PathName"]) ?? "";
                        string state = Convert.ToString(svc["State"]) ?? "";
                        string mode = Convert.ToString(svc["StartMode"]) ?? "";
                        string acct = Convert.ToString(svc["StartName"]) ?? "";
                        string pid = Convert.ToString(svc["ProcessId"]) ?? "0";
                        if (MatchesInteresting(name) || MatchesInteresting(path))
                            sb.AppendLine(string.Format("{0} [{1}/{2}] PID={3} As={4} -> {5}", name, state, mode, pid, acct, path));
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine("Svc err: " + ex.Message); }
        }

        static void AppendNonZeroGames(StringBuilder sb, string commonDir)
        {
            try
            {
                var nonZero = new List<string>();
                int zeroCount = 0;
                foreach (string d in Directory.GetDirectories(commonDir))
                {
                    bool hasEntries = false;
                    try { hasEntries = Directory.EnumerateFileSystemEntries(d).Any(); } catch { }
                    if (!hasEntries)
                    {
                        zeroCount++;
                        continue;
                    }
                    long sz = EstimateDirSize(d, 80);
                    if (sz > 0) nonZero.Add(Path.GetFileName(d) + "/ (" + FormatBytes(sz) + ")");
                    else zeroCount++;
                }
                sb.AppendLine(string.Format("Games in {0}: nonZero={1}, emptyStubs={2} -> {3}",
                    commonDir, nonZero.Count, zeroCount, nonZero.Count == 0 ? "(none)" : string.Join(", ", nonZero.Take(25))));
            }
            catch { }
        }

        static string ParseAcfSummary(string acfPath)
        {
            try
            {
                string appid = "?", name = "?", flags = "?", size = "?", build = "?";
                foreach (string raw in File.ReadLines(acfPath).Take(50))
                {
                    string l = raw.Trim();
                    if (l.StartsWith("\"appid\"", StringComparison.OrdinalIgnoreCase)) appid = ExtractVdfVal(l);
                    else if (l.StartsWith("\"name\"", StringComparison.OrdinalIgnoreCase)) name = ExtractVdfVal(l);
                    else if (l.StartsWith("\"StateFlags\"", StringComparison.OrdinalIgnoreCase)) flags = ExtractVdfVal(l);
                    else if (l.StartsWith("\"SizeOnDisk\"", StringComparison.OrdinalIgnoreCase)) size = FormatBytes(TryLong(ExtractVdfVal(l)));
                    else if (l.StartsWith("\"buildid\"", StringComparison.OrdinalIgnoreCase)) build = ExtractVdfVal(l);
                }
                return string.Format("app {0} ({1}) State={2} Size={3} Build={4}", appid, name, flags, size, build);
            }
            catch { return Path.GetFileName(acfPath); }
        }

        static string ExtractVdfVal(string line)
        {
            var matches = Regex.Matches(line, @"""([^""]*)""");
            return matches.Count >= 2 ? matches[1].Groups[1].Value : "?";
        }

        static long TryLong(string s) => long.TryParse(s, out long v) ? v : 0;

        static void AppendSteamRegistry(StringBuilder sb)
        {
            foreach (var spec in new[]
            {
                Tuple.Create(Registry.CurrentUser, @"Software\Valve\Steam", "HKCU\\Steam"),
                Tuple.Create(Registry.CurrentUser, @"Software\Valve\Steam\ActiveProcess", "HKCU\\Steam\\ActiveProcess"),
                Tuple.Create(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "HKLM32\\Steam")
            })
            {
                try
                {
                    using (var k = spec.Item1.OpenSubKey(spec.Item2, false))
                    {
                        if (k == null) { sb.AppendLine(spec.Item3 + ": (missing)"); continue; }
                        var pairs = new List<string>();
                        foreach (string vn in k.GetValueNames().Take(25))
                        {
                            string v = Convert.ToString(k.GetValue(vn)) ?? "";
                            if (vn.IndexOf("user", StringComparison.OrdinalIgnoreCase) >= 0 && !vn.Equals("ActiveUser", StringComparison.OrdinalIgnoreCase))
                                v = string.IsNullOrEmpty(v) ? "" : "[REDACTED]";
                            pairs.Add(vn + "=" + v);
                        }
                        sb.AppendLine(spec.Item3 + ": " + string.Join(" | ", pairs));
                    }
                }
                catch { }
            }
        }

        static string GetRealWindowsVersion()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false))
                {
                    if (k == null) return "(unknown)";
                    return string.Format("{0} {1} (Build {2}.{3})",
                        k.GetValue("ProductName"), k.GetValue("DisplayVersion") ?? k.GetValue("ReleaseId"),
                        k.GetValue("CurrentBuild") ?? k.GetValue("CurrentBuildNumber"), k.GetValue("UBR"));
                }
            }
            catch { return "(unknown)"; }
        }

        static string GetGpuSummary()
        {
            try
            {
                var list = new List<string>();
                using (var s = new ManagementObjectSearcher("SELECT Name, DriverVersion, CurrentRefreshRate FROM Win32_VideoController"))
                {
                    foreach (ManagementObject o in s.Get())
                        list.Add(string.Format("{0} drv={1} hz={2}", o["Name"], o["DriverVersion"], o["CurrentRefreshRate"]));
                }
                return list.Count == 0 ? "(none)" : string.Join(" ; ", list);
            }
            catch { return "(err)"; }
        }

        static string ReadHeadSafe(string path, int maxChars)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                {
                    char[] buf = new char[maxChars];
                    int n = sr.Read(buf, 0, maxChars);
                    string text = new string(buf, 0, n);
                    if (!sr.EndOfStream) text += "\n... [truncated]";
                    return text;
                }
            }
            catch { return ""; }
        }

        static string ReadTailLinesSafe(string path, int maxLines, int maxChars)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long start = Math.Max(0, fs.Length - 24576);
                    fs.Seek(start, SeekOrigin.Begin);
                    using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                    {
                        string chunk = sr.ReadToEnd();
                        var lines = chunk.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        int take = Math.Min(maxLines, lines.Length);
                        string joined = string.Join("\n", lines.Skip(lines.Length - take));
                        if (joined.Length > maxChars) joined = joined.Substring(joined.Length - maxChars);
                        return joined;
                    }
                }
            }
            catch { return ""; }
        }

        static void AppendRunKey(StringBuilder sb, RegistryKey root, string subKey, string label)
        {
            try
            {
                using (var k = root.OpenSubKey(subKey, false))
                {
                    if (k == null) { sb.AppendLine(label + ": (missing)"); return; }
                    var items = k.GetValueNames().Select(n => n + "=" + k.GetValue(n)).ToArray();
                    sb.AppendLine(label + ": " + (items.Length == 0 ? "(empty)" : string.Join(" | ", items)));
                }
            }
            catch { }
        }

        static string RunText(string exe, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage),
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return "(null)";
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(timeoutMs);
                    return (output ?? "").Trim();
                }
            }
            catch (Exception ex) { return "ERR: " + ex.Message; }
        }

        static bool ProbeWritable(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return false;
                string f = Path.Combine(dir, ".wp_" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(f, "1");
                File.Delete(f);
                return true;
            }
            catch { return false; }
        }

        static bool ProbeJunction()
        {
            string tmp = Path.GetTempPath();
            string target = Path.Combine(tmp, "j_tgt_" + Guid.NewGuid().ToString("N"));
            string link = Path.Combine(tmp, "j_lnk_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(target);
                RunText("cmd.exe", "/c mklink /J \"" + link + "\" \"" + target + "\"", 3000);
                return Directory.Exists(link);
            }
            catch { return false; }
            finally
            {
                try { if (Directory.Exists(link)) Directory.Delete(link, false); } catch { }
                try { if (Directory.Exists(target)) Directory.Delete(target, true); } catch { }
            }
        }

        static bool ProbeRegWritable(RegistryKey root, string subKey)
        {
            try
            {
                using (var k = root.OpenSubKey(subKey, true))
                    return k != null;
            }
            catch { return false; }
        }

        static void AppendFolderBreakdown(StringBuilder sb, string path, string label, int maxItems)
        {
            try
            {
                if (!Directory.Exists(path)) { sb.AppendLine(label + ": (not found)"); return; }
                var dirEntries = new List<Tuple<long, string>>();
                int zeroDirs = 0;
                foreach (string d in Directory.GetDirectories(path))
                {
                    long sz = EstimateDirSize(d, 80);
                    if (sz == 0) zeroDirs++;
                    else dirEntries.Add(Tuple.Create(sz, Path.GetFileName(d) + "/ (" + FormatBytes(sz) + ")"));
                }
                var entries = dirEntries.OrderByDescending(x => x.Item1).Take(maxItems).Select(x => x.Item2).ToList();
                if (zeroDirs > 0) entries.Add("+" + zeroDirs + " empty(0B) dirs");

                foreach (string f in Directory.GetFiles(path).Take(10))
                {
                    try { entries.Add(Path.GetFileName(f) + " (" + FormatBytes(new FileInfo(f).Length) + ")"); } catch { }
                }
                sb.AppendLine(label + ": " + string.Join(", ", entries));
            }
            catch (Exception ex) { sb.AppendLine(label + ": ERR " + ex.Message); }
        }

        static long EstimateDirSize(string dir, int maxFiles)
        {
            long total = 0;
            int count = 0;
            try
            {
                var stack = new Stack<string>();
                stack.Push(dir);
                while (stack.Count > 0 && count < maxFiles)
                {
                    string cur = stack.Pop();
                    try
                    {
                        foreach (string f in Directory.GetFiles(cur))
                        {
                            try { total += new FileInfo(f).Length; } catch { }
                            if (++count >= maxFiles) break;
                        }
                        foreach (string sub in Directory.GetDirectories(cur))
                            stack.Push(sub);
                    }
                    catch { }
                }
            }
            catch { }
            return total;
        }

        static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024L * 1024L) return string.Format("{0:F1}GB", bytes / (1024.0 * 1024.0 * 1024.0));
            if (bytes >= 1024L * 1024L) return string.Format("{0:F1}MB", bytes / (1024.0 * 1024.0));
            if (bytes >= 1024L) return string.Format("{0:F0}KB", bytes / 1024.0);
            return bytes + "B";
        }

        static bool IsAdministrator()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        static void AppendRegVal(StringBuilder sb, RegistryKey root, string subKey, string label)
        {
            try
            {
                using (var k = root.OpenSubKey(subKey, false))
                {
                    if (k == null) { sb.AppendLine(label + ": (missing)"); return; }
                    sb.AppendLine(label + ": Shell=" + Convert.ToString(k.GetValue("Shell")) + " | Userinit=" + Convert.ToString(k.GetValue("Userinit")));
                }
            }
            catch (Exception ex) { sb.AppendLine(label + ": ERR " + ex.Message); }
        }

        static bool MatchesInteresting(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            string l = s.ToLowerInvariant();
            return l.Contains("boost") || l.Contains("filebeat") || l.Contains("qemu") ||
                   l.Contains("vnc") || l.Contains("tvn") || l.Contains("launch") ||
                   l.Contains("steam") || l.Contains("watch") || l.Contains("guard") ||
                   l.Contains("telemetry") || l.Contains("agent") || l.Contains("idle");
        }
    }
}
