using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;

namespace SalsaNOW
{
    internal static class DiagCollector
    {
        public static void WriteDiagnostics(string globalDirectory, string exePath, long elapsedMs)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("=== RUNTIME DIAGNOSTICS ===");
                sb.AppendLine("TimestampUtc: " + DateTime.UtcNow.ToString("o"));
                sb.AppendLine("ElapsedSetupMs: " + elapsedMs);
                sb.AppendLine("OS: " + Environment.OSVersion + " | 64Bit=" + Environment.Is64BitOperatingSystem);
                sb.AppendLine("User: " + Environment.UserName + " | IsAdmin=" + IsAdministrator());
                sb.AppendLine("ExeDir: " + (Path.GetDirectoryName(exePath) ?? ""));
                sb.AppendLine("DataDir: " + globalDirectory);
                sb.AppendLine("UserProfile: " + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

                sb.AppendLine("\n=== DRIVES ===");
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!d.IsReady) { sb.AppendLine(d.Name + " (not ready)"); continue; }
                        double freeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                        double totalGb = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                        sb.AppendLine(string.Format("{0} [{1}] {2:F1}/{3:F1} GB free | {4}", d.Name, d.DriveType, freeGb, totalGb, d.VolumeLabel));
                    }
                    catch { }
                }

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

                foreach (string host in new[] { "salsanowfiles.work", "github.com", "api.github.com", "waterfox.net", "paste.rs" })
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
                            string title = "";
                            try { title = string.IsNullOrWhiteSpace(p.MainWindowTitle) ? "" : " | title=" + p.MainWindowTitle; } catch { }
                            string path = "";
                            try { path = " | " + p.MainModule.FileName; } catch { }
                            sb.AppendLine(string.Format("{0} (PID {1}, sess {2}){3}{4}", p.ProcessName, p.Id, p.SessionId, path, title));
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }
                catch (Exception ex) { sb.AppendLine("Proc err: " + ex.Message); }

                sb.AppendLine("\n=== INTERESTING SERVICES ===");
                try
                {
                    using (var searcher = new ManagementObjectSearcher("SELECT Name, State, StartMode, PathName FROM Win32_Service"))
                    {
                        foreach (ManagementObject svc in searcher.Get())
                        {
                            string name = Convert.ToString(svc["Name"]) ?? "";
                            string path = Convert.ToString(svc["PathName"]) ?? "";
                            string state = Convert.ToString(svc["State"]) ?? "";
                            string mode = Convert.ToString(svc["StartMode"]) ?? "";
                            if (MatchesInteresting(name) || MatchesInteresting(path))
                                sb.AppendLine(string.Format("{0} [{1}/{2}] -> {3}", name, state, mode, path));
                        }
                    }
                }
                catch (Exception ex) { sb.AppendLine("Svc err: " + ex.Message); }

                sb.AppendLine("\n=== KEY FOLDERS ===");
                string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                ListFolderNames(sb, @"C:\ProgramData", "C:\\ProgramData");
                ListFolderNames(sb, userProf, "%USERPROFILE%");
                ListFolderNames(sb, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)), "%LOCALAPPDATA%");
                ListFolderNames(sb, @"C:\Program Files (x86)\Steam", "Steam");
                ListFolderNames(sb, @"C:\Program Files (x86)\Steam\userdata", "Steam\\userdata");

                sb.AppendLine("\n=== RUNTIME LOG ===");
                sb.AppendLine(SalsaLogger.GetHistory());

                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string diagDesktop = Path.Combine(desktop, "vm_diag.txt");
                string diagData = Path.Combine(globalDirectory, "vm_diag.txt");
                string text = sb.ToString();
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

                SalsaLogger.Info("Diagnostics saved to Desktop\\vm_diag.txt (+ Subir_Diag.bat).");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("DiagCollector warning: " + ex.Message);
            }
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
                   l.Contains("telemetry") || l.Contains("agent");
        }

        static void ListFolderNames(StringBuilder sb, string path, string label)
        {
            try
            {
                if (!Directory.Exists(path)) { sb.AppendLine(label + ": (not found)"); return; }
                var dirs = Directory.GetDirectories(path).Select(Path.GetFileName).Take(40);
                sb.AppendLine(label + ": " + string.Join(", ", dirs));
            }
            catch (Exception ex) { sb.AppendLine(label + ": ERR " + ex.Message); }
        }
    }
}
