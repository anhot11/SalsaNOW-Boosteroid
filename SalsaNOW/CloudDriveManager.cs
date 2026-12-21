using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SalsaNOW
{
    // Connects a Google Drive (via official rclone OAuth2, one-time login), saves rclone.conf +
    // cloud_drive.json inside %APPDATA%\RuntimeHost (automatically encrypted by DataSync),
    // and auto-mounts the account as a labeled drive on every subsequent Boosteroid session.
    internal static class CloudDriveManager
    {
        private const string RcloneZipUrl = "https://downloads.rclone.org/rclone-current-windows-amd64.zip";
        private const string WinFspLatestApi = "https://api.github.com/repos/winfsp/winfsp/releases/latest";
        private const string WinFspFallbackMsiUrl = "https://github.com/winfsp/winfsp/releases/download/v2.2/winfsp-2.2.26323.msi";
        private const string DefaultRemoteName = "gdrive";
        private const int WebDavPort = 48123;
        private static readonly char[] PreferredLetters = { 'G', 'Z', 'Y', 'X', 'W', 'V', 'U', 'T', 'H', 'K', 'M', 'N' };
        private static readonly SemaphoreSlim MountLock = new SemaphoreSlim(1, 1);

        internal sealed class CloudDriveConfig
        {
            public string Remote = DefaultRemoteName;
            public string Label = "MiDrive";
            public string Email = "";
            public string DriveLetter = "G";
            public bool AutoMount = true;
        }

        public static string GetConfigDir()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "RuntimeHost");
        }

        public static string GetMetaPath(string dirOverride = null)
        {
            return Path.Combine(string.IsNullOrEmpty(dirOverride) ? GetConfigDir() : dirOverride, "cloud_drive.json");
        }

        public static string GetRcloneConfPath(string dirOverride = null)
        {
            return Path.Combine(string.IsNullOrEmpty(dirOverride) ? GetConfigDir() : dirOverride, "rclone.conf");
        }

        public static bool HasSavedConfig(string dirOverride = null)
        {
            string conf = GetRcloneConfPath(dirOverride);
            string meta = GetMetaPath(dirOverride);
            return File.Exists(conf) && new FileInfo(conf).Length > 20 && File.Exists(meta);
        }

        internal static CloudDriveConfig LoadConfig(string dirOverride = null)
        {
            try
            {
                string path = GetMetaPath(dirOverride);
                if (!File.Exists(path)) return null;
                var cfg = JsonConvert.DeserializeObject<CloudDriveConfig>(File.ReadAllText(path, Encoding.UTF8));
                if (cfg == null) return null;
                if (string.IsNullOrWhiteSpace(cfg.Remote)) cfg.Remote = DefaultRemoteName;
                cfg.Label = SanitizeVolumeLabel(cfg.Label);
                cfg.DriveLetter = NormalizeLetter(cfg.DriveLetter);
                return cfg;
            }
            catch { return null; }
        }

        internal static void SaveConfig(CloudDriveConfig cfg, string dirOverride = null)
        {
            string dir = string.IsNullOrEmpty(dirOverride) ? GetConfigDir() : dirOverride;
            Directory.CreateDirectory(dir);
            cfg.Label = SanitizeVolumeLabel(cfg.Label);
            cfg.DriveLetter = NormalizeLetter(cfg.DriveLetter);
            File.WriteAllText(GetMetaPath(dirOverride), JsonConvert.SerializeObject(cfg, Formatting.Indented), new UTF8Encoding(false));
        }

        internal static string SanitizeVolumeLabel(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "MiDrive";
            string s = raw.Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c, ' ');
            s = Regex.Replace(s, @"\s+", " ").Trim();
            s = s.Trim('.');
            if (s.Length > 32) s = s.Substring(0, 32).Trim();
            return string.IsNullOrEmpty(s) ? "MiDrive" : s;
        }

        internal static string NormalizeLetter(string raw)
        {
            if (!string.IsNullOrWhiteSpace(raw))
            {
                char c = char.ToUpperInvariant(raw.Trim()[0]);
                if (c >= 'D' && c <= 'Z' && c != 'I' && c != 'S')
                    return c.ToString();
            }
            return "G";
        }

        internal static string PickFreeDriveLetter(string preferred, HashSet<char> usedOverride = null)
        {
            var used = usedOverride;
            if (used == null)
            {
                used = new HashSet<char>();
                try
                {
                    foreach (var d in DriveInfo.GetDrives())
                    {
                        if (!string.IsNullOrEmpty(d.Name))
                            used.Add(char.ToUpperInvariant(d.Name[0]));
                    }
                }
                catch { }
            }

            string pref = NormalizeLetter(preferred);
            if (!used.Contains(pref[0])) return pref;
            foreach (char c in PreferredLetters)
            {
                if (!used.Contains(c)) return c.ToString();
            }
            for (char c = 'Z'; c >= 'D'; c--)
            {
                if (c != 'I' && c != 'S' && !used.Contains(c)) return c.ToString();
            }
            return "G";
        }

        internal static string ExtractAccessTokenFromRcloneConf(string confText, string remoteName = DefaultRemoteName)
        {
            if (string.IsNullOrEmpty(confText)) return null;
            string pattern = @"(?ms)^\[" + Regex.Escape(remoteName) + @"\]\s*(.*?)(?=^\[|\z)";
            var sec = Regex.Match(confText, pattern);
            if (!sec.Success) return null;
            var tm = Regex.Match(sec.Groups[1].Value, @"^\s*token\s*=\s*(\{.*\})\s*$", RegexOptions.Multiline);
            if (!tm.Success) return null;
            try
            {
                var jo = JObject.Parse(tm.Groups[1].Value);
                return Convert.ToString(jo["access_token"]);
            }
            catch { return null; }
        }

        internal static string BuildDriveIconPath(string globalDirectory)
        {
            return Path.Combine(globalDirectory, "CloudDrive", "drive.ico");
        }

        // Generates a clean 64x64 cloud-drive Windows icon (PNG-in-ICO) offline.
        internal static string WriteCloudDriveIcon(string iconPath)
        {
            try
            {
                string dir = Path.GetDirectoryName(iconPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                const int size = 64;
                using (var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(bmp))
                using (var pngMs = new MemoryStream())
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);

                    // Rounded dark glass badge
                    using (var bgPath = CreateRoundedRect(new RectangleF(4, 4, 56, 56), 14))
                    using (var bgBrush = new LinearGradientBrush(new PointF(0, 0), new PointF(64, 64),
                        Color.FromArgb(255, 16, 28, 52), Color.FromArgb(255, 9, 14, 28)))
                    using (var borderPen = new Pen(Color.FromArgb(220, 0, 225, 200), 2.5f))
                    {
                        g.FillPath(bgBrush, bgPath);
                        g.DrawPath(borderPen, bgPath);
                    }

                    // Cloud silhouette (top center)
                    using (var cloudBrush = new LinearGradientBrush(new PointF(14, 14), new PointF(50, 38),
                        Color.FromArgb(255, 0, 245, 212), Color.FromArgb(255, 72, 149, 239)))
                    {
                        g.FillEllipse(cloudBrush, 16, 23, 16, 15);
                        g.FillEllipse(cloudBrush, 24, 15, 19, 19);
                        g.FillEllipse(cloudBrush, 35, 22, 14, 16);
                        g.FillRectangle(cloudBrush, 22, 29, 20, 9);
                    }

                    // Drive bay (bottom)
                    using (var bayPath = CreateRoundedRect(new RectangleF(13, 41, 38, 12), 4))
                    using (var bayBrush = new SolidBrush(Color.FromArgb(245, 28, 42, 68)))
                    using (var bayPen = new Pen(Color.FromArgb(200, 95, 175, 255), 1.5f))
                    {
                        g.FillPath(bayBrush, bayPath);
                        g.DrawPath(bayPen, bayPath);
                    }

                    // Active LED dots
                    using (var led = new SolidBrush(Color.FromArgb(255, 80, 245, 170)))
                        g.FillEllipse(led, 18, 45, 4, 4);
                    using (var slot = new SolidBrush(Color.FromArgb(180, 120, 160, 220)))
                        g.FillRectangle(slot, 27, 46, 19, 2);

                    bmp.Save(pngMs, ImageFormat.Png);
                    byte[] pngBytes = pngMs.ToArray();

                    // Valid 1-image ICO header wrapping PNG payload
                    using (var fs = new FileStream(iconPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var bw = new BinaryWriter(fs))
                    {
                        bw.Write((ushort)0);           // reserved
                        bw.Write((ushort)1);           // icon type
                        bw.Write((ushort)1);           // image count
                        bw.Write((byte)size);          // width
                        bw.Write((byte)size);          // height
                        bw.Write((byte)0);             // palette
                        bw.Write((byte)0);             // reserved
                        bw.Write((ushort)1);           // color planes
                        bw.Write((ushort)32);          // bpp
                        bw.Write(pngBytes.Length);     // payload bytes
                        bw.Write(22);                  // offset
                        bw.Write(pngBytes);
                    }
                }
                return iconPath;
            }
            catch { return null; }
        }

        private static GraphicsPath CreateRoundedRect(RectangleF r, float radius)
        {
            float d = radius * 2f;
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void WriteConnectorBat(string exeLoc, string globalDirectory)
        {
            try
            {
                if (string.IsNullOrEmpty(exeLoc) || string.IsNullOrEmpty(globalDirectory)) return;
                string dir = Path.Combine(globalDirectory, "CloudDrive");
                Directory.CreateDirectory(dir);
                string iconPath = WriteCloudDriveIcon(BuildDriveIconPath(globalDirectory));
                string batPath = Path.Combine(dir, "Conectar_Drive.bat");

                var sb = new StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("chcp 65001 >nul");
                sb.AppendLine("setlocal enabledelayedexpansion");
                sb.AppendLine("title Disco Persistente Google Drive - RuntimeHost");
                sb.AppendLine("for /F %%a in ('echo prompt $E ^| cmd') do set \"ESC=%%a\"");
                sb.AppendLine("set \"C_CYAN=%ESC%[38;2;0;245;212m\"");
                sb.AppendLine("set \"C_BLUE=%ESC%[38;2;72;149;239m\"");
                sb.AppendLine("set \"C_OK=%ESC%[38;2;80;220;140m\"");
                sb.AppendLine("set \"C_WARN=%ESC%[38;2;235;160;70m\"");
                sb.AppendLine("set \"C_DIM=%ESC%[38;2;120;128;145m\"");
                sb.AppendLine("set \"C_RST=%ESC%[0m\"");
                sb.AppendLine(":menu");
                sb.AppendLine("cls");
                sb.AppendLine("echo.");
                sb.AppendLine("echo   %C_CYAN%╭────────────────────────────────────────────────────────────────╮%C_RST%");
                sb.AppendLine("echo   %C_CYAN%│%C_RST%  %C_BLUE%RUNTIMEHOST //%C_RST% %C_OK%DISCO EN LA NUBE (GOOGLE DRIVE)%C_RST%               %C_CYAN%│%C_RST%");
                sb.AppendLine("echo   %C_CYAN%│%C_RST%  %C_DIM%Se monta solo en cada sesion con el nombre de tu cuenta%C_RST%     %C_CYAN%│%C_RST%");
                sb.AppendLine("echo   %C_CYAN%╰────────────────────────────────────────────────────────────────╯%C_RST%");
                sb.AppendLine("echo.");
                sb.AppendLine("echo     [1] Conectar Google Drive (1 solo inicio de sesion OAuth)");
                sb.AppendLine("echo     [2] Montar disco ahora");
                sb.AppendLine("echo     [3] Cambiar nombre o letra del disco");
                sb.AppendLine("echo     [4] Desconectar y borrar cuenta guardada");
                sb.AppendLine("echo     [0] Salir");
                sb.AppendLine("echo.");
                sb.AppendLine("set \"op=\"");
                sb.AppendLine("set /p \"op=  Elige una opcion [0-4]: \"");
                sb.AppendLine("if \"%op%\"==\"0\" exit /b 0");
                sb.AppendLine("if \"%op%\"==\"1\" ( \"" + exeLoc + "\" --connect-drive & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"2\" ( \"" + exeLoc + "\" --mount-drive & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"3\" ( \"" + exeLoc + "\" --rename-drive & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"4\" ( \"" + exeLoc + "\" --disconnect-drive & pause & goto menu )");
                sb.AppendLine("goto menu");

                File.WriteAllText(batPath, sb.ToString(), new UTF8Encoding(false));

                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string cmdExe = Path.Combine(winDir, @"System32\cmd.exe");
                CreateShortcutWithIcon("Conectar Google Drive", cmdExe, dir, "/c \"\"" + batPath + "\"\"", iconPath);
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Could not write Conectar_Drive.bat: " + ex.Message);
            }
        }

        private static void CreateShortcutWithIcon(string name, string target, string workDir, string arguments, string iconPath)
        {
            string[] dirs = {
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs)
            };
            foreach (string d in dirs)
            {
                if (string.IsNullOrEmpty(d)) continue;
                try
                {
                    Directory.CreateDirectory(d);
                    string lnkPath = Path.Combine(d, name + ".lnk");
                    if (File.Exists(lnkPath)) File.Delete(lnkPath);
                    Type tWsh = Type.GetTypeFromProgID("WScript.Shell");
                    dynamic shell = Activator.CreateInstance(tWsh);
                    var lnk = shell.CreateShortcut(lnkPath);
                    lnk.TargetPath = target;
                    lnk.WorkingDirectory = workDir;
                    if (!string.IsNullOrEmpty(arguments)) lnk.Arguments = arguments;
                    if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
                        lnk.IconLocation = iconPath + ",0";
                    lnk.Save();
                }
                catch { }
            }
        }

        private static void DeleteShortcutByName(string name)
        {
            string[] dirs = {
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs)
            };
            foreach (string d in dirs)
            {
                try
                {
                    if (string.IsNullOrEmpty(d)) continue;
                    string p = Path.Combine(d, name + ".lnk");
                    if (File.Exists(p)) File.Delete(p);
                }
                catch { }
            }
        }

        private static async Task<string> EnsureRcloneExeAsync(string globalDirectory, CancellationToken token)
        {
            string baseDir = Path.Combine(globalDirectory, "CloudDrive", "rclone");
            string rcloneExe = FindFirstFile(baseDir, "rclone.exe");
            if (!string.IsNullOrEmpty(rcloneExe)) return rcloneExe;

            Directory.CreateDirectory(baseDir);
            string zipPath = baseDir + ".zip";
            try
            {
                Console.WriteLine("[*] Descargando rclone portable (~31 MB)...");
                await NetUtils.DownloadFileAsync(RcloneZipUrl, zipPath, 180000, 3, token).ConfigureAwait(false);
                AppInstaller.VerifyDownloadedSize(zipPath, "rclone");
                ZipFile.ExtractToDirectory(zipPath, baseDir);
                NativeMethods.UnblockDirectory(baseDir);
                rcloneExe = FindFirstFile(baseDir, "rclone.exe");
                if (string.IsNullOrEmpty(rcloneExe))
                    throw new FileNotFoundException("No se encontro rclone.exe tras extraer.");
                return rcloneExe;
            }
            finally
            {
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            }
        }

        private static bool IsWinFspInstalled()
        {
            return File.Exists(@"C:\Program Files (x86)\WinFsp\bin\winfsp-x64.dll") ||
                   File.Exists(@"C:\Program Files\WinFsp\bin\winfsp-x64.dll");
        }

        private static async Task<bool> EnsureWinFspInstalledAsync(string globalDirectory, CancellationToken token)
        {
            if (IsWinFspInstalled()) return true;
            try
            {
                string msiUrl = WinFspFallbackMsiUrl;
                try
                {
                    string json = await NetUtils.DownloadStringAsync(WinFspLatestApi, 10000).ConfigureAwait(false);
                    var jo = JObject.Parse(json);
                    var assets = jo["assets"] as JArray;
                    if (assets != null)
                    {
                        foreach (var a in assets)
                        {
                            string n = Convert.ToString(a["name"]) ?? "";
                            if (n.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
                            {
                                msiUrl = Convert.ToString(a["browser_download_url"]);
                                break;
                            }
                        }
                    }
                }
                catch { }

                string dir = Path.Combine(globalDirectory, "CloudDrive");
                Directory.CreateDirectory(dir);
                string msiPath = Path.Combine(dir, "winfsp.msi");
                Console.WriteLine("[*] Instalando WinFsp (~2 MB) para montar el disco en Windows...");
                await NetUtils.DownloadFileAsync(msiUrl, msiPath, 60000, 2, token).ConfigureAwait(false);
                AppInstaller.VerifyDownloadedSize(msiPath, "WinFsp");
                using (var p = Process.Start(new ProcessStartInfo("msiexec.exe", "/i \"" + msiPath + "\" /qn /norestart")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                }))
                {
                    if (p != null) await Task.Run(() => p.WaitForExit(60000), token).ConfigureAwait(false);
                }
                try { if (File.Exists(msiPath)) File.Delete(msiPath); } catch { }
            }
            catch { }
            return IsWinFspInstalled();
        }

        private static async Task<Tuple<string, string>> FetchGoogleDriveUserAsync(string confPath, string remoteName)
        {
            try
            {
                if (!File.Exists(confPath)) return Tuple.Create((string)null, (string)null);
                string accessToken = ExtractAccessTokenFromRcloneConf(File.ReadAllText(confPath, Encoding.UTF8), remoteName);
                if (string.IsNullOrEmpty(accessToken)) return Tuple.Create((string)null, (string)null);

                var req = (HttpWebRequest)WebRequest.Create("https://www.googleapis.com/drive/v3/about?fields=user(displayName,emailAddress)");
                req.Method = "GET";
                req.Timeout = 10000;
                req.Headers["Authorization"] = "Bearer " + accessToken;
                using (var resp = (HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false))
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var jo = JObject.Parse(sr.ReadToEnd());
                    string display = Convert.ToString(jo["user"]?["displayName"]) ?? "";
                    string email = Convert.ToString(jo["user"]?["emailAddress"]) ?? "";
                    string label = !string.IsNullOrWhiteSpace(display)
                        ? display
                        : (!string.IsNullOrWhiteSpace(email) ? email.Split('@')[0] : "MiDrive");
                    return Tuple.Create(SanitizeVolumeLabel(label), email);
                }
            }
            catch { return Tuple.Create((string)null, (string)null); }
        }

        public static async Task<bool> ConnectInteractiveAsync(string globalDirectory, string exeLoc, CancellationToken token)
        {
            try
            {
                string rcloneExe = await EnsureRcloneExeAsync(globalDirectory, token).ConfigureAwait(false);
                string confDir = GetConfigDir();
                Directory.CreateDirectory(confDir);
                string confPath = GetRcloneConfPath();

                Console.WriteLine();
                Console.WriteLine("[*] Se abrira tu navegador para autorizar Google Drive (solo esta vez).");
                Console.WriteLine("[*] Inicia sesion con tu cuenta de Google y acepta los permisos.");
                Console.WriteLine();

                string args = "--config \"" + confPath + "\" config create " + DefaultRemoteName + " drive scope=drive";
                using (var p = Process.Start(new ProcessStartInfo(rcloneExe, args)
                {
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(rcloneExe)
                }))
                {
                    if (p == null) return false;
                    await Task.Run(() => p.WaitForExit(300000), token).ConfigureAwait(false);
                    if (!p.HasExited || p.ExitCode != 0)
                    {
                        Console.WriteLine("[!] Autorizacion cancelada o incompleta.");
                        return false;
                    }
                }

                var user = await FetchGoogleDriveUserAsync(confPath, DefaultRemoteName).ConfigureAwait(false);
                string detectedLabel = !string.IsNullOrWhiteSpace(user.Item1) ? user.Item1 : "GoogleDrive";
                string email = user.Item2 ?? "";
                string letter = PickFreeDriveLetter("G");

                var cfg = new CloudDriveConfig
                {
                    Remote = DefaultRemoteName,
                    Label = detectedLabel,
                    Email = email,
                    DriveLetter = letter,
                    AutoMount = true
                };
                SaveConfig(cfg);
                Console.WriteLine("[+] Cuenta conectada: " + cfg.Label + (string.IsNullOrEmpty(email) ? "" : " (" + email + ")"));

                bool mounted = await MountAsync(globalDirectory, token).ConfigureAwait(false);
                if (DataSync.HasSecretConfigured())
                {
                    Console.WriteLine("[*] Guardando sesion cifrada en la nube (DataSync)...");
                    try { await DataSync.UploadNowAsync(globalDirectory, exeLoc, token, 60000).ConfigureAwait(false); } catch { }
                }
                Console.WriteLine(mounted
                    ? "[+] Listo. En las proximas sesiones este disco se montara solo al iniciar."
                    : "[!] Cuenta guardada, pero el montaje fallo en esta VM. Reintenta con opcion [2].");
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[!] Error conectando Google Drive: " + NetUtils.DescribeError(ex));
                return false;
            }
        }

        public static void StartAutoMountBackground(string globalDirectory, CancellationToken token)
        {
            if (!HasSavedConfig()) return;
            var cfg = LoadConfig();
            if (cfg == null || !cfg.AutoMount) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    bool ok = await MountAsync(globalDirectory, token).ConfigureAwait(false);
                    if (ok) SalsaLogger.Info("CloudDrive auto-mounted: " + cfg.Label + " (" + cfg.DriveLetter + ":)");
                }
                catch (Exception ex)
                {
                    SalsaLogger.Warn("CloudDrive auto-mount skipped: " + ex.Message);
                }
            }, token);
        }

        public static async Task<bool> MountAsync(string globalDirectory, CancellationToken token)
        {
            await MountLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!HasSavedConfig())
                {
                    SalsaLogger.Warn("CloudDrive: no hay cuenta conectada todavia.");
                    return false;
                }
                var cfg = LoadConfig();
                if (cfg == null) return false;

                string rcloneExe = await EnsureRcloneExeAsync(globalDirectory, token).ConfigureAwait(false);
                string confPath = GetRcloneConfPath();
                string iconPath = WriteCloudDriveIcon(BuildDriveIconPath(globalDirectory));
                string letter = PickFreeDriveLetter(cfg.DriveLetter);
                string rootPath = letter + ":\\";
                string label = SanitizeVolumeLabel(cfg.Label);

                StopExistingRcloneProcesses();

                // Method 1: WinFsp + rclone mount (true labeled drive letter)
                bool winFspReady = await EnsureWinFspInstalledAsync(globalDirectory, token).ConfigureAwait(false);
                if (winFspReady)
                {
                    string mArgs = string.Format(
                        "--config \"{0}\" mount {1}: {2}: --volname \"{3}\" --vfs-cache-mode writes --vfs-cache-max-age 1h --no-console --log-level NOTICE",
                        confPath, cfg.Remote, letter, label);
                    Process.Start(new ProcessStartInfo(rcloneExe, mArgs)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    });

                    for (int i = 0; i < 20; i++)
                    {
                        await Task.Delay(400, token).ConfigureAwait(false);
                        if (Directory.Exists(rootPath))
                        {
                            SetDriveExplorerLabel(letter, label);
                            CreateShortcutWithIcon(label, rootPath, rootPath, null, iconPath);
                            SalsaLogger.Info("CloudDrive montado con WinFsp: " + label + " (" + letter + ":)");
                            return true;
                        }
                    }
                    StopExistingRcloneProcesses();
                }

                // Method 2: Zero-driver fallback (rclone serve webdav + net use)
                string davArgs = string.Format(
                    "--config \"{0}\" serve webdav {1}: --addr 127.0.0.1:{2} --vfs-cache-mode writes --no-console",
                    confPath, cfg.Remote, WebDavPort);
                Process.Start(new ProcessStartInfo(rcloneExe, davArgs)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                await Task.Delay(1200, token).ConfigureAwait(false);

                TryRunHidden("sc.exe", "start WebClient");
                TryRunHidden("net.exe", "use " + letter + ": /delete /y");
                TryRunHidden("net.exe", "use " + letter + ": http://127.0.0.1:" + WebDavPort + "/DavWWWRoot /persistent:no");
                await Task.Delay(800, token).ConfigureAwait(false);

                if (Directory.Exists(rootPath))
                {
                    SetWebDavExplorerLabel(label);
                    CreateShortcutWithIcon(label, rootPath, rootPath, null, iconPath);
                    SalsaLogger.Info("CloudDrive montado via WebDAV: " + label + " (" + letter + ":)");
                    return true;
                }

                // Last resort: browser/HTTP access shortcut so the account is always reachable
                CreateShortcutWithIcon(label + " (Web)", "http://127.0.0.1:" + WebDavPort + "/", globalDirectory, null, iconPath);
                SalsaLogger.Warn("CloudDrive WebDAV activo en http://127.0.0.1:" + WebDavPort + " (Windows no permitio asignar letra " + letter + ":).");
                return true;
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("CloudDrive mount failed: " + NetUtils.DescribeError(ex));
                return false;
            }
            finally
            {
                MountLock.Release();
            }
        }

        public static void RenameInteractive(string globalDirectory)
        {
            var cfg = LoadConfig();
            if (cfg == null)
            {
                Console.WriteLine("[!] Primero conecta tu cuenta (opcion [1]).");
                return;
            }
            string oldLabel = cfg.Label;
            Console.Write("Nombre actual [" + cfg.Label + "]: ");
            string nl = Console.ReadLine();
            if (!string.IsNullOrWhiteSpace(nl)) cfg.Label = SanitizeVolumeLabel(nl);

            Console.Write("Letra actual [" + cfg.DriveLetter + "]: ");
            string dr = Console.ReadLine();
            if (!string.IsNullOrWhiteSpace(dr)) cfg.DriveLetter = NormalizeLetter(dr);

            SaveConfig(cfg);
            if (!string.Equals(oldLabel, cfg.Label, StringComparison.OrdinalIgnoreCase))
                DeleteShortcutByName(oldLabel);
            Console.WriteLine("[+] Actualizado: " + cfg.Label + " (" + cfg.DriveLetter + ":). Usa opcion [2] para remontar.");
        }

        public static async Task DisconnectAsync(string globalDirectory, string exeLoc, CancellationToken token)
        {
            var cfg = LoadConfig();
            StopExistingRcloneProcesses();
            if (cfg != null)
            {
                TryRunHidden("net.exe", "use " + cfg.DriveLetter + ": /delete /y");
                DeleteShortcutByName(cfg.Label);
                DeleteShortcutByName(cfg.Label + " (Web)");
            }
            try { if (File.Exists(GetRcloneConfPath())) File.Delete(GetRcloneConfPath()); } catch { }
            try { if (File.Exists(GetMetaPath())) File.Delete(GetMetaPath()); } catch { }
            Console.WriteLine("[+] Cuenta de Google Drive desconectada y eliminada.");
            if (DataSync.HasSecretConfigured())
            {
                try { await DataSync.UploadNowAsync(globalDirectory, exeLoc, token, 60000).ConfigureAwait(false); } catch { }
            }
        }

        private static void SetDriveExplorerLabel(string letter, string label)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\DriveIcons\" + letter + @"\DefaultLabel", true))
                    k?.SetValue("", label, RegistryValueKind.String);
                NativeMethods.BroadcastSettingChange("Environment");
            }
            catch { }
        }

        private static void SetWebDavExplorerLabel(string label)
        {
            try
            {
                string key = @"Software\Microsoft\Windows\CurrentVersion\Explorer\MountPoints2\##127.0.0.1@" + WebDavPort + "#DavWWWRoot";
                using (var k = Registry.CurrentUser.CreateSubKey(key, true))
                    k?.SetValue("_LabelFromReg", label, RegistryValueKind.String);
            }
            catch { }
        }

        private static void StopExistingRcloneProcesses()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("rclone"))
                {
                    try { if (!p.HasExited) { p.Kill(); p.WaitForExit(2000); } } catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
        }

        private static void TryRunHidden(string exe, string args)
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
                    p?.WaitForExit(5000);
                }
            }
            catch { }
        }

        private static string FindFirstFile(string rootDir, string fileName)
        {
            if (string.IsNullOrEmpty(rootDir) || !Directory.Exists(rootDir)) return null;
            try { return Directory.EnumerateFiles(rootDir, fileName, SearchOption.AllDirectories).FirstOrDefault(); }
            catch { return null; }
        }
    }
}
