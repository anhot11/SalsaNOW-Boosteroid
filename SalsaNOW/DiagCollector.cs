using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SalsaNOW
{
    internal static class DiagCollector
    {
        public static async Task WriteAndUploadDiagnosticsAsync(
            string globalDirectory,
            string exePath,
            long elapsedMs,
            bool autoUpload,
            string stageTag = "boot",
            string explicitWebhookUrl = null)
        {
            string text = BuildReport(globalDirectory, exePath, elapsedMs, stageTag);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            string diagDesktop = Path.Combine(desktop, "vm_diag.txt");
            string diagData = Path.Combine(globalDirectory, "vm_diag.txt");

            try { File.WriteAllText(diagData, text, Encoding.UTF8); } catch { }
            try { File.WriteAllText(diagDesktop, text, Encoding.UTF8); } catch { }

            string batPath = Path.Combine(desktop, "Subir_Diag.bat");
            string bat =
                "@echo off\r\n" +
                "echo Subiendo diagnostico...\r\n" +
                "curl.exe -sS --upload-file \"%USERPROFILE%\\Desktop\\vm_diag.txt\" https://sendit.sh\r\n" +
                "echo.\r\n" +
                "pause\r\n";
            try { File.WriteAllText(batPath, bat, Encoding.ASCII); } catch { }

            if (autoUpload)
            {
                try
                {
                    string fileName = string.Equals(stageTag, "boot", StringComparison.OrdinalIgnoreCase)
                        ? "vm_diag.txt"
                        : "vm_diag_" + stageTag + ".txt";
                    string resp = await NetUtils.UploadPutAsync("https://sendit.sh/" + fileName, text, 10000);
                    var m = Regex.Match(resp ?? "", @"https?://sendit\.sh/[^\s""'<>]+", RegexOptions.IgnoreCase);
                    string link = m.Success ? m.Value.Trim() : (resp ?? "").Trim();
                    if (!string.IsNullOrEmpty(link))
                    {
                        string linkFile = Path.Combine(desktop, "DIAG_LINK.txt");
                        try { File.AppendAllText(linkFile, "[" + stageTag + "] " + link + Environment.NewLine, Encoding.UTF8); } catch { }
                        try { File.AppendAllText(Path.Combine(globalDirectory, "DIAG_LINK.txt"), "[" + stageTag + "] " + link + Environment.NewLine, Encoding.UTF8); } catch { }
                        SalsaLogger.Info("Diag uploaded (" + stageTag + ") -> " + link);

                        string webhookUrl = ResolveWebhookUrl(explicitWebhookUrl);
                        if (!string.IsNullOrEmpty(webhookUrl))
                        {
                            try
                            {
                                string summary = "[" + stageTag + "] " + link + " | admin=" + IsAdministrator() + " | ms=" + elapsedMs + " | user=" + Environment.UserName;
                                await NetUtils.UploadPostAsync(webhookUrl, summary, 8000);
                            }
                            catch { }
                        }
                    }
                }
                catch (Exception ex)
                {
                    SalsaLogger.Warn("Auto-upload diag failed: " + NetUtils.DescribeError(ex));
                }
            }
        }

        static string ResolveWebhookUrl(string explicitUrl)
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

        public static string BuildReport(string globalDirectory, string exePath, long elapsedMs, string stageTag = "boot")
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== RUNTIME DIAGNOSTICS (SANITIZED, STAGE=" + stageTag + ") ===");
            sb.AppendLine("TimestampUtc: " + DateTime.UtcNow.ToString("o"));
            sb.AppendLine("ElapsedSetupMs: " + elapsedMs);
            sb.AppendLine("OS: " + Environment.OSVersion + " | 64Bit=" + Environment.Is64BitOperatingSystem);
            sb.AppendLine("User: " + Environment.UserName + " | IsAdmin=" + IsAdministrator());
            sb.AppendLine("ExeDir: " + (Path.GetDirectoryName(exePath) ?? ""));
            sb.AppendLine("DataDir: " + globalDirectory);
            sb.AppendLine("UserProfile: " + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

            sb.AppendLine("\n=== PRIVILEGES & INTEGRITY ===");
            sb.AppendLine(RunText("whoami.exe", "/priv", 4000));
            sb.AppendLine("--- GROUPS (filtered) ---");
            string groups = RunText("whoami.exe", "/groups", 4000);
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
                @"C:\Users\Public\Documents",
                @"C:\ProgramData",
                @"C:\ProgramData\filebeat",
                @"C:\Program Files (x86)\Steam\config",
                @"C:\Program Files (x86)\Steam\steamapps\common",
                @"C:\Program Files (x86)\SteamLibrary\steamapps\common",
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

            sb.AppendLine("\n=== KEY FOLDERS & SIZES ===");
            string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            AppendFolderBreakdown(sb, @"C:\", "C:\\", 12);
            AppendFolderBreakdown(sb, @"C:\ProgramData", "C:\\ProgramData", 25);
            AppendFolderBreakdown(sb, userProf, "%USERPROFILE%", 20);
            AppendFolderBreakdown(sb, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%", 25);
            AppendFolderBreakdown(sb, @"C:\Program Files (x86)\Steam\steamapps\common", "Steam\\common", 20);
            AppendFolderBreakdown(sb, @"C:\Program Files (x86)\SteamLibrary\steamapps\common", "SteamLibrary\\common", 20);
            AppendFolderBreakdown(sb, globalDirectory, "DataDir", 30);

            sb.AppendLine("\n=== NETWORK / DNS ===");
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    var dns = nic.GetIPProperties().DnsAddresses.Select(x => x.ToString()).ToArray();
                    sb.AppendLine("NIC: " + nic.Name + " (" + nic.NetworkInterfaceType + ") DNS=" + string.Join(", ", dns));
                }
            }
            catch (Exception ex) { sb.AppendLine("NIC err: " + ex.Message); }

            foreach (string host in new[] { "salsanowfiles.work", "github.com", "api.github.com", "waterfox.net", "sendit.sh", "ntfy.sh" })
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

            sb.AppendLine("\n=== ACTIVE TCP LISTENERS & REMOTE CONNECTIONS ===");
            try
            {
                var ipProps = IPGlobalProperties.GetIPGlobalProperties();
                foreach (var ep in ipProps.GetActiveTcpListeners().Take(25))
                    sb.AppendLine("LISTEN " + ep.Address + ":" + ep.Port);
                foreach (var c in ipProps.GetActiveTcpConnections().Take(35))
                    sb.AppendLine("TCP " + c.LocalEndPoint + " -> " + c.RemoteEndPoint + " [" + c.State + "]");
            }
            catch (Exception ex) { sb.AppendLine("Netstat err: " + ex.Message); }

            sb.AppendLine("\n=== WINLOGON REGISTRY ===");
            AppendRegVal(sb, Registry.CurrentUser, @"Software\Microsoft\Windows NT\CurrentVersion\Winlogon", "HKCU\\Winlogon");
            AppendRegVal(sb, Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", "HKLM\\Winlogon");

            sb.AppendLine("\n=== PROCESSES (sanitized) ===");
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
                        sb.AppendLine(string.Format("{0} (PID {1}, sess {2}, {3:F1}MB){4}{5}", p.ProcessName, p.Id, p.SessionId, mb, path, title));
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch (Exception ex) { sb.AppendLine("Proc err: " + ex.Message); }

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

            sb.AppendLine("\n=== NON-MICROSOFT / INTERESTING SCHEDULED TASKS ===");
            try
            {
                string tasksOut = RunText("schtasks.exe", "/query /fo LIST", 5000);
                string curTask = "";
                foreach (string raw in tasksOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("TaskName:", StringComparison.OrdinalIgnoreCase))
                    {
                        curTask = line.Substring(9).Trim();
                        if (!curTask.StartsWith("\\Microsoft\\Windows\\", StringComparison.OrdinalIgnoreCase) || MatchesInteresting(curTask))
                            sb.AppendLine("TASK: " + curTask);
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine("Task err: " + ex.Message); }

            sb.AppendLine("\n=== RUNTIME LOG ===");
            sb.AppendLine(SalsaLogger.GetHistory());

            return sb.ToString();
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
                var entries = new List<string>();
                foreach (string d in Directory.GetDirectories(path).Take(maxItems))
                {
                    long sz = EstimateDirSize(d, 250);
                    entries.Add(Path.GetFileName(d) + "/ (" + FormatBytes(sz) + ")");
                }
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
