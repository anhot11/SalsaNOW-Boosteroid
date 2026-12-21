using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SalsaNOW
{
    // Persists the Steam account's browser profile (Waterfox cookies/logins/prefs) and
    // host-game save data across ephemeral Boosteroid sessions using authenticated encryption.
    internal static class DataSync
    {
        private static readonly byte[] ArchiveMagic = Encoding.ASCII.GetBytes("SNW2");
        private static int _uploading = 0;
        private static string _lastSignature = null;
        private static string _topicOverride = null;
        private static string _secretKey = null;
        private static string _lastUrl = null;

        private static readonly HashSet<string> ExcludedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cache2", "startupCache", "thumbnails", "crashes", "minidumps",
            "saved-telemetry-pings", "sessionstore-backups", "shader-cache",
            "gpucache", "dawncache", "code cache", "cache", "jumpListCache",
            "safebrowsing", "datareporting", "waterfox-blocker", "gmp-gmpopenh264",
            "storage", "security_state", "bookmarkbackups", "weave",
            "OfflineCache", "browser-extension-data",
            "models", "hub", "tor", "warp", "wireproxy", "node_modules",
            "ebwebview", "webview", "webview2", "service worker", "cachestorage",
            "blob_storage", "debug", "file-history", "shell-snapshots", "sidecar",
            "Cache_Data", "DawnGraphiteCache", "DawnWebGPUCache", "GrShaderCache", "ShaderCache",
            "OptimizationGuidePredictionModels", "ComponentUpdate", "WidevineCdm", "ZxcvbnData",
            "Crashpad", "BrowserMetrics", "Safe Browsing", "Subresource Filter",
            "Crowd Deny", "CertificateRevocation", "FileTypePolicies", "MEIPreload",
            "OnDeviceHeadSuggestModel", "PKIMetadata", "SafetyTips", "SSLErrorAssistant",
            "TLSDeprecationConfig", "TrustTokenKeyCommitments", "Webstore Downloads"
        };

        private static readonly HashSet<string> ExcludedAiExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".msi", ".zip", ".7z", ".tar", ".gz", ".gguf", ".safetensors", ".onnx", ".node"
        };

        private static readonly HashSet<string> ExcludedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "lock", ".parentlock", "parent.lock"
        };

        public static void Configure(string topic, string secretKey = null)
        {
            if (!string.IsNullOrWhiteSpace(topic)) _topicOverride = topic.Trim();
            if (!string.IsNullOrWhiteSpace(secretKey)) _secretKey = secretKey.Trim();
        }

        public static void SetDefaultSecret(string fallbackSecret)
        {
            if (string.IsNullOrWhiteSpace(_secretKey) && !string.IsNullOrWhiteSpace(fallbackSecret))
                _secretKey = fallbackSecret.Trim();
        }

        static string GetEffectiveSecret()
        {
            if (!string.IsNullOrWhiteSpace(_secretKey)) return _secretKey;
            string env = Environment.GetEnvironmentVariable("SALSA_SAVE_KEY");
            return string.IsNullOrWhiteSpace(env) ? "" : env.Trim();
        }

        public static bool HasSecretConfigured()
        {
            return !string.IsNullOrEmpty(GetEffectiveSecret());
        }

        static string Sha256Hex(string input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        public static string GetTopic()
        {
            if (!string.IsNullOrWhiteSpace(_topicOverride)) return _topicOverride;
            string env = Environment.GetEnvironmentVariable("SALSA_SAVE_TOPIC");
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
            string acct = GetSteamAccountId();
            string secret = GetEffectiveSecret();
            if (string.IsNullOrEmpty(acct) || string.IsNullOrEmpty(secret))
                return "bsave_unconfigured";
            return "bsave_" + Sha256Hex(secret + ":" + acct).Substring(0, 16);
        }

        public static string GetSteamAccountId()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess", false))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("ActiveUser");
                        if (v != null)
                        {
                            int id = Convert.ToInt32(v);
                            if (id > 0) return id.ToString();
                        }
                    }
                }
            }
            catch { }
            return "";
        }

        public static string GetSteamRoot()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam", false))
                {
                    string p = Convert.ToString(k != null ? k.GetValue("SteamPath") : null) ?? "";
                    if (!string.IsNullOrEmpty(p)) return p.Replace('/', '\\');
                }
            }
            catch { }
            return @"C:\Program Files (x86)\Steam";
        }

        public static int GetRunningSteamAppId()
        {
            try
            {
                using (var apps = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\Apps", false))
                {
                    if (apps != null)
                    {
                        foreach (string sub in apps.GetSubKeyNames())
                        {
                            try
                            {
                                using (var sk = apps.OpenSubKey(sub, false))
                                {
                                    object r = sk != null ? sk.GetValue("Running") : null;
                                    if (r != null && Convert.ToInt32(r) == 1)
                                    {
                                        int id;
                                        if (int.TryParse(sub, out id)) return id;
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
            return 0;
        }

        static string GetGameName(string exeLoc)
        {
            try
            {
                if (string.IsNullOrEmpty(exeLoc)) return "";
                string dir = Path.GetDirectoryName(exeLoc);
                if (string.IsNullOrEmpty(dir)) return "";
                return Path.GetFileName(dir.TrimEnd('\\', '/'));
            }
            catch { return ""; }
        }

        static string GetProfile() { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); }
        static string GetRoaming() { return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData); }
        static string GetLocal() { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); }

        private static IEnumerable<Tuple<string, string, string>> EnumerateAiFolderTargets(string roaming, string local, string prof)
        {
            yield return Tuple.Create("Roaming", roaming, @"RuntimeHost");
            yield return Tuple.Create("UserProfile", prof, @".local\share\opencode");
            yield return Tuple.Create("UserProfile", prof, @".config\opencode");
            yield return Tuple.Create("Roaming", roaming, @"opencode");
            yield return Tuple.Create("Local", local, @"opencode");
            yield return Tuple.Create("Local", local, @"opencode-infinite");
            yield return Tuple.Create("Roaming", roaming, @"OpenCode Rune");
            yield return Tuple.Create("Local", local, @"OpenCode Rune");
            yield return Tuple.Create("Roaming", roaming, @"OpenCode Infinite");
            yield return Tuple.Create("Local", local, @"OpenCode Infinite");
            yield return Tuple.Create("UserProfile", prof, @".claude");
            yield return Tuple.Create("UserProfile", prof, @".gemini");
            yield return Tuple.Create("UserProfile", prof, @".codex");
            yield return Tuple.Create("UserProfile", prof, @".lmstudio");
            yield return Tuple.Create("Roaming", roaming, @"LM Studio");
        }
        static string GetDocuments() { return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); }
        static string GetSavedGames()
        {
            try
            {
                string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games");
                return p;
            }
            catch { return ""; }
        }

        public static async Task RestoreAsync(string globalDirectory, string exeLoc, CancellationToken token)
        {
            string secret = GetEffectiveSecret();
            if (string.IsNullOrEmpty(secret))
            {
                Log("DataSync: disabled (no --save-key or private webhook secret configured)");
                return;
            }
            string acct = GetSteamAccountId();
            if (string.IsNullOrEmpty(acct))
            {
                Log("DataSync: no Steam account id; restore skipped");
                return;
            }

            string topic = GetTopic();
            string tempJson = Path.Combine(Path.GetTempPath(), "rh_ntfy_" + Guid.NewGuid().ToString("N") + ".json");
            string tempEnc = Path.Combine(Path.GetTempPath(), "rh_save_" + Guid.NewGuid().ToString("N") + ".bin");
            string tempZip = Path.Combine(Path.GetTempPath(), "rh_save_" + Guid.NewGuid().ToString("N") + ".zip");
            string tempDir = Path.Combine(Path.GetTempPath(), "rh_save_" + Guid.NewGuid().ToString("N"));
            try
            {
                token.ThrowIfCancellationRequested();
                await NetUtils.DownloadFileAsync("https://ntfy.sh/" + topic + "/json?poll=1&since=all", tempJson, 8000, 2, token).ConfigureAwait(false);
                var candidates = new List<string>();
                if (File.Exists(tempJson))
                {
                    var ntfyUrls = new List<string>();
                    foreach (string line in File.ReadAllLines(tempJson))
                    {
                        try
                        {
                            var jo = JObject.Parse(line);
                            string msg = Convert.ToString(jo["message"]) ?? "";
                            var m = Regex.Match(msg, @"https?://sendit\.sh/[^\s""'<>]+", RegexOptions.IgnoreCase);
                            if (m.Success) ntfyUrls.Add(m.Value.Trim());
                        }
                        catch { }
                    }
                    for (int i = ntfyUrls.Count - 1; i >= 0; i--)
                        AddUniqueUrl(candidates, ntfyUrls[i]);
                }

                token.ThrowIfCancellationRequested();
                string ptrUrl = await TryReadFilebinPointerAsync(topic, secret, "ptr.bin").ConfigureAwait(false);
                AddUniqueUrl(candidates, ptrUrl);
                string prevUrl = await TryReadFilebinPointerAsync(topic, secret, "ptr_prev.bin").ConfigureAwait(false);
                AddUniqueUrl(candidates, prevUrl);

                if (candidates.Count == 0)
                {
                    Log("DataSync: no saved data found for account " + acct);
                    return;
                }

                string url = null;
                byte[] plainZip = null;
                foreach (string cand in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (File.Exists(tempEnc)) File.Delete(tempEnc);
                        await NetUtils.DownloadFileAsync(cand, tempEnc, 30000, 2, token).ConfigureAwait(false);
                        if (!File.Exists(tempEnc) || new FileInfo(tempEnc).Length < 60)
                        {
                            Log("DataSync: candidate missing/empty (" + cand + "), trying fallback...");
                            continue;
                        }
                        plainZip = DecryptArchive(File.ReadAllBytes(tempEnc), secret);
                        url = cand;
                        break;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception dex)
                    {
                        Log("DataSync: candidate failed (" + cand + "): " + dex.Message + " -> trying backup slot...");
                    }
                }

                if (string.IsNullOrEmpty(url) || plainZip == null)
                {
                    Log("DataSync: no valid backup slot could be restored for account " + acct);
                    return;
                }

                token.ThrowIfCancellationRequested();
                File.WriteAllBytes(tempZip, plainZip);

                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                ZipFile.ExtractToDirectory(tempZip, tempDir);
                token.ThrowIfCancellationRequested();

                string roaming = GetRoaming();
                string local = GetLocal();
                string prof = GetProfile();
                string docs = GetDocuments();
                string savedGames = GetSavedGames();
                string steamRoot = GetSteamRoot();

                // If user opened Waterfox/Brave while cookies were still downloading, pause them briefly so
                // SQLite/Chromium files aren't locked during restore, then relaunch with cookies active.
                var reopenedBrowsers = CloseBrowsersForRestore();

                CopyOverwrite(Path.Combine(tempDir, "Roaming"), roaming);
                CopyOverwrite(Path.Combine(tempDir, "Local"), local);
                CopyOverwrite(Path.Combine(tempDir, "UserProfile"), prof);
                CopyOverwrite(Path.Combine(tempDir, "Documents"), docs);
                CopyOverwrite(Path.Combine(tempDir, "SavedGames"), savedGames);
                CopyOverwrite(Path.Combine(tempDir, "SteamUserdata"), Path.Combine(steamRoot, "userdata", acct));
                if (!string.IsNullOrEmpty(globalDirectory))
                {
                    CopyOverwrite(Path.Combine(tempDir, "RuntimeDataConfig"), globalDirectory);
                    try
                    {
                        int regCount = BackgroundTasks.ImportRegBackupFiles(globalDirectory);
                        if (regCount > 0) Log("DataSync: imported " + regCount + " RegBackup file(s) (Taskband/OpenShell/Explorer++)");
                    }
                    catch { }
                }

                string gameDir = "";
                try { if (!string.IsNullOrEmpty(exeLoc)) gameDir = Path.GetDirectoryName(exeLoc); } catch { }
                if (!string.IsNullOrEmpty(gameDir))
                    CopyOverwrite(Path.Combine(tempDir, "GameFiles"), gameDir);

                CleanWaterfoxLocks(Path.Combine(roaming, "Waterfox", "Profiles"));
                CleanWaterfoxLocks(Path.Combine(local, "Waterfox", "Profiles"));

                // Re-wrap Brave DPAPI os_crypt key for this VM + mirror Brave bookmarks/langs -> Waterfox
                string braveUserData = LanguageAndBrowserSync.GetBraveUserDataDir(local);
                if (LanguageAndBrowserSync.RestoreBravePortableKey(braveUserData))
                    Log("DataSync: re-wrapped Brave DPAPI key for this VM session");
                int mirroredBookmarks = LanguageAndBrowserSync.SyncBraveDataToWaterfox(
                    braveUserData,
                    LanguageAndBrowserSync.ResolveWaterfoxCoreDir(globalDirectory),
                    Path.Combine(roaming, "Waterfox"));
                if (mirroredBookmarks > 0)
                    Log("DataSync: mirrored " + mirroredBookmarks + " Brave bookmarks into Waterfox");

                // Restore Windows configuration, preferences, custom wallpaper & keyboard language
                try
                {
                    string winCfgDir = Path.Combine(tempDir, "WindowsConfig");
                    string langJsonPath = Path.Combine(winCfgDir, "language.json");
                    if (File.Exists(langJsonPath) && LanguageAndBrowserSync.RestoreLanguageSnapshotJson(File.ReadAllText(langJsonPath, Encoding.UTF8), applyToSystem: true))
                        Log("DataSync: restored Windows & keyboard language settings");

                    string prefsJsonPath = Path.Combine(winCfgDir, "prefs.json");
                    if (File.Exists(prefsJsonPath) && LanguageAndBrowserSync.RestoreWindowsPrefsJson(File.ReadAllText(prefsJsonPath, Encoding.UTF8), applyToSystem: true))
                        Log("DataSync: restored Windows mouse/DPI/theme/taskbar preferences");

                    string restoredWp = LanguageAndBrowserSync.RestoreCustomWallpaper(winCfgDir, local, applyToSystem: true);
                    if (!string.IsNullOrEmpty(restoredWp))
                        Log("DataSync: restored custom wallpaper -> " + Path.GetFileName(restoredWp));
                }
                catch { }

                ReopenClosedBrowsers(reopenedBrowsers);

                _lastUrl = url;
                Log("DataSync: restored save from " + url + " (account " + acct + ")");
            }
            catch (OperationCanceledException)
            {
                Log("DataSync: restore cancelled (clean mode [DEL])");
            }
            catch (Exception ex)
            {
                Log("DataSync: restore failed: " + ex.Message);
            }
            finally
            {
                try { if (File.Exists(tempJson)) File.Delete(tempJson); } catch { }
                try { if (File.Exists(tempEnc)) File.Delete(tempEnc); } catch { }
                try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        public static void StartPeriodicUpload(string globalDirectory, string exeLoc, CancellationToken token)
        {
            _ = Task.Run(async () =>
            {
                int delayMs = 45000;
                while (!token.IsCancellationRequested)
                {
                    try { await Task.Delay(delayMs, token).ConfigureAwait(false); } catch { break; }
                    delayMs = 90000;
                    try { await UploadNowAsync(globalDirectory, exeLoc, token, 180000).ConfigureAwait(false); } catch { }
                }
            }, token);
        }

        public static async Task UploadNowAsync(string globalDirectory, string exeLoc, CancellationToken token, int timeoutMs = 60000)
        {
            string secret = GetEffectiveSecret();
            if (string.IsNullOrEmpty(secret)) return;
            if (Interlocked.Exchange(ref _uploading, 1) != 0) return;
            string staging = Path.Combine(Path.GetTempPath(), "rh_stage_" + Guid.NewGuid().ToString("N"));
            string zipPath = Path.Combine(Path.GetTempPath(), "rh_save_" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                string acct = GetSteamAccountId();
                if (string.IsNullOrEmpty(acct)) return;

                string sig = ComputeSignature(globalDirectory, exeLoc, acct);
                if (sig == _lastSignature) return;

                Directory.CreateDirectory(staging);
                string roaming = GetRoaming();
                string local = GetLocal();
                string prof = GetProfile();
                string docs = GetDocuments();
                string savedGames = GetSavedGames();
                string steamRoot = GetSteamRoot();
                string gameName = GetGameName(exeLoc);
                int appId = GetRunningSteamAppId();

                CopyShared(Path.Combine(roaming, "Waterfox"), Path.Combine(staging, "Roaming", "Waterfox"));
                CopyShared(Path.Combine(local, "Waterfox"), Path.Combine(staging, "Local", "Waterfox"));
                string braveUserData = LanguageAndBrowserSync.GetBraveUserDataDir(local);
                string braveStageDir = Path.Combine(staging, @"Local\BraveSoftware\Brave-Browser\User Data");
                CopyShared(braveUserData, braveStageDir);
                LanguageAndBrowserSync.ExportBravePortableKey(braveUserData, braveStageDir);
                LanguageAndBrowserSync.SyncBraveDataToWaterfox(
                    braveUserData,
                    LanguageAndBrowserSync.ResolveWaterfoxCoreDir(globalDirectory),
                    Path.Combine(roaming, "Waterfox"));
                try
                {
                    string winCfgStage = Path.Combine(staging, "WindowsConfig");
                    string langJson = LanguageAndBrowserSync.CaptureLanguageSnapshotJson();
                    if (!string.IsNullOrWhiteSpace(langJson))
                    {
                        Directory.CreateDirectory(winCfgStage);
                        File.WriteAllText(Path.Combine(winCfgStage, "language.json"), langJson, new UTF8Encoding(false));
                    }
                    string prefsJson = LanguageAndBrowserSync.CaptureWindowsPrefsJson();
                    if (!string.IsNullOrWhiteSpace(prefsJson))
                    {
                        Directory.CreateDirectory(winCfgStage);
                        File.WriteAllText(Path.Combine(winCfgStage, "prefs.json"), prefsJson, new UTF8Encoding(false));
                    }
                    LanguageAndBrowserSync.StageCustomWallpaper(winCfgStage);
                }
                catch { }
                // Dev & shell configs (.gitconfig, PowerShell history, Windows Terminal settings)
                StageSingleFile(Path.Combine(prof, ".gitconfig"), Path.Combine(staging, "UserProfile", ".gitconfig"));
                StageSingleFile(
                    Path.Combine(roaming, @"Microsoft\Windows\PowerShell\PSReadLine\ConsoleHost_history.txt"),
                    Path.Combine(staging, @"Roaming\Microsoft\Windows\PowerShell\PSReadLine\ConsoleHost_history.txt"));
                StageSingleFile(
                    Path.Combine(local, @"Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json"),
                    Path.Combine(staging, @"Local\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json"));
                CopyShared(Path.Combine(roaming, "Notepad++"), Path.Combine(staging, "Roaming", "Notepad++"));
                foreach (var t in EnumerateAiFolderTargets(roaming, local, prof))
                    CopyShared(Path.Combine(t.Item2, t.Item3), Path.Combine(staging, t.Item1, t.Item3), skipExecutables: true);
                StageSingleFile(Path.Combine(prof, ".claude.json"), Path.Combine(staging, "UserProfile", ".claude.json"));
                if (!string.IsNullOrEmpty(globalDirectory))
                {
                    StageSingleFile(
                        Path.Combine(globalDirectory, @"System Informer\amd64\SystemInformer.exe.settings.xml"),
                        Path.Combine(staging, @"RuntimeDataConfig\System Informer\amd64\SystemInformer.exe.settings.xml"));
                    try
                    {
                        BackgroundTasks.ExportRegBackupFiles(globalDirectory);
                        CopyShared(Path.Combine(globalDirectory, "RegBackup"), Path.Combine(staging, @"RuntimeDataConfig\RegBackup"));
                    }
                    catch { }
                }

                if (!string.IsNullOrEmpty(gameName))
                {
                    CopyShared(Path.Combine(roaming, gameName), Path.Combine(staging, "Roaming", gameName));
                    CopyShared(Path.Combine(local, gameName), Path.Combine(staging, "Local", gameName));
                    CopyShared(Path.Combine(docs, gameName), Path.Combine(staging, "Documents", gameName));
                    if (!string.IsNullOrEmpty(savedGames))
                        CopyShared(Path.Combine(savedGames, gameName), Path.Combine(staging, "SavedGames", gameName));
                }

                if (appId > 0)
                {
                    string userdataApp = Path.Combine(steamRoot, "userdata", acct, appId.ToString());
                    CopyShared(userdataApp, Path.Combine(staging, "SteamUserdata", appId.ToString()));
                }

                // Save-like files in the host game folder (root only)
                try
                {
                    string gameDir = Path.GetDirectoryName(exeLoc);
                    if (!string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir))
                    {
                        string gameFilesStage = Path.Combine(staging, "GameFiles");
                        foreach (string f in Directory.GetFiles(gameDir))
                        {
                            string name = Path.GetFileName(f);
                            string low = name.ToLowerInvariant();
                            if (low.EndsWith(".sav") || low.EndsWith(".save") ||
                                low.StartsWith("save") || low.StartsWith("settings"))
                            {
                                try
                                {
                                    Directory.CreateDirectory(gameFilesStage);
                                    CopyFileShared(f, Path.Combine(gameFilesStage, name));
                                }
                                catch { }
                            }
                        }
                    }
                }
                catch { }

                var stagedRel = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                    .Select(p => p.Substring(staging.Length).TrimStart('\\', '/'))
                    .ToArray();
                if (!ShouldUploadStageFiles(stagedRel))
                {
                    Log("DataSync: skipped upload (no browser profile or game save files yet) for account " + acct);
                    return;
                }

                ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Optimal, false);
                byte[] plainBytes = File.ReadAllBytes(zipPath);
                byte[] encBytes = EncryptArchive(plainBytes, secret);
                string resp = await NetUtils.UploadFilePutAsync("https://sendit.sh/save.bin", encBytes, "application/octet-stream", timeoutMs).ConfigureAwait(false);
                var m = Regex.Match(resp ?? "", @"https?://sendit\.sh/[^\s""'<>]+", RegexOptions.IgnoreCase);
                string url = m.Success ? m.Value.Trim() : (resp ?? "").Trim();
                if (string.IsNullOrEmpty(url))
                {
                    Log("DataSync: upload returned no URL");
                    return;
                }

                string topic = GetTopic();
                string previousUrl = _lastUrl;
                await Task.WhenAll(
                    NetUtils.UploadPostAsync("https://ntfy.sh/" + topic, url, 8000),
                    PublishFilebinPointerWithBackupAsync(topic, url, previousUrl, secret)
                ).ConfigureAwait(false);
                _lastSignature = sig;
                _lastUrl = url;
                Log("DataSync: uploaded encrypted save (" + encBytes.Length + " bytes) -> " + url);
            }
            catch (Exception ex)
            {
                Log("DataSync: upload failed: " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                Interlocked.Exchange(ref _uploading, 0);
            }
        }

        static string ComputeSignature(string globalDirectory, string exeLoc, string acct)
        {
            var sb = new StringBuilder();
            string roaming = GetRoaming();
            string local = GetLocal();
            string prof = GetProfile();
            string docs = GetDocuments();
            string savedGames = GetSavedGames();
            string steamRoot = GetSteamRoot();
            string gameName = GetGameName(exeLoc);
            int appId = GetRunningSteamAppId();

            AppendFolderSignature(sb, Path.Combine(roaming, "Waterfox"));
            AppendFolderSignature(sb, Path.Combine(local, "Waterfox"));
            AppendFolderSignature(sb, LanguageAndBrowserSync.GetBraveUserDataDir(local));
            sb.Append("LANG|").Append(LanguageAndBrowserSync.ComputeLanguageSignature()).Append(';');
            sb.Append("PREFS|").Append(LanguageAndBrowserSync.ComputeWindowsPrefsSignature()).Append(';');
            AppendFileSignature(sb, Path.Combine(prof, ".gitconfig"));
            AppendFileSignature(sb, Path.Combine(roaming, @"Microsoft\Windows\PowerShell\PSReadLine\ConsoleHost_history.txt"));
            AppendFileSignature(sb, Path.Combine(local, @"Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json"));
            AppendFolderSignature(sb, Path.Combine(roaming, "Notepad++"));
            foreach (var t in EnumerateAiFolderTargets(roaming, local, prof))
                AppendFolderSignature(sb, Path.Combine(t.Item2, t.Item3), skipExecutables: true);
            AppendFileSignature(sb, Path.Combine(prof, ".claude.json"));
            if (!string.IsNullOrEmpty(globalDirectory))
            {
                AppendFileSignature(sb, Path.Combine(globalDirectory, @"System Informer\amd64\SystemInformer.exe.settings.xml"));
                AppendFolderSignature(sb, Path.Combine(globalDirectory, "RegBackup"));
            }
            if (!string.IsNullOrEmpty(gameName))
            {
                AppendFolderSignature(sb, Path.Combine(roaming, gameName));
                AppendFolderSignature(sb, Path.Combine(local, gameName));
                AppendFolderSignature(sb, Path.Combine(docs, gameName));
                if (!string.IsNullOrEmpty(savedGames))
                    AppendFolderSignature(sb, Path.Combine(savedGames, gameName));
            }
            if (appId > 0)
                AppendFolderSignature(sb, Path.Combine(steamRoot, "userdata", acct, appId.ToString()));
            return sb.ToString();
        }

        internal static bool ShouldIncludeSyncPath(string rootDir, string fullPath, bool forSignature, bool skipExecutables = false)
        {
            string name = Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(name) || ExcludedFiles.Contains(name)) return false;
            string low = name.ToLowerInvariant();
            if (forSignature && (low.EndsWith("-wal") || low.EndsWith("-shm") || low.EndsWith(".tmp")))
                return false;
            if (skipExecutables)
            {
                string ext = Path.GetExtension(low);
                if (ExcludedAiExtensions.Contains(ext))
                    return false;
            }
            string rel = fullPath.Substring(rootDir.Length).TrimStart('\\', '/');
            string relDir = Path.GetDirectoryName(rel) ?? "";
            if (!string.IsNullOrEmpty(relDir) && relDir.Split('\\', '/').Any(part => ExcludedDirs.Contains(part)))
                return false;
            return true;
        }

        static void AppendFolderSignature(StringBuilder sb, string dir, bool skipExecutables = false)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                long maxTicks = 0;
                long total = 0;
                int count = 0;
                long maxBytes = skipExecutables ? 10L * 1024 * 1024 : 25L * 1024 * 1024;
                foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (!ShouldIncludeSyncPath(dir, f, forSignature: true, skipExecutables: skipExecutables)) continue;
                        var fi = new FileInfo(f);
                        if (fi.Length > maxBytes) continue;
                        if (fi.LastWriteTimeUtc.Ticks > maxTicks) maxTicks = fi.LastWriteTimeUtc.Ticks;
                        total += fi.Length;
                        count++;
                    }
                    catch { }
                }
                sb.Append(dir).Append('|').Append(maxTicks).Append('|').Append(total).Append('|').Append(count).Append(';');
            }
            catch { }
        }

        static void CopyShared(string src, string dst, bool skipExecutables = false)
        {
            try
            {
                if (string.IsNullOrEmpty(src) || !Directory.Exists(src)) return;
                Directory.CreateDirectory(dst);
                long maxBytes = skipExecutables ? 10L * 1024 * 1024 : 25L * 1024 * 1024;
                foreach (string dir in Directory.EnumerateDirectories(src, "*", SearchOption.AllDirectories))
                {
                    string rel = dir.Substring(src.Length).TrimStart('\\', '/');
                    if (rel.Split('\\', '/').Any(part => ExcludedDirs.Contains(part))) continue;
                    Directory.CreateDirectory(Path.Combine(dst, rel));
                }
                foreach (string f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
                {
                    if (!ShouldIncludeSyncPath(src, f, forSignature: false, skipExecutables: skipExecutables)) continue;
                    string rel = f.Substring(src.Length).TrimStart('\\', '/');
                    try
                    {
                        var fi = new FileInfo(f);
                        if (fi.Length > maxBytes) continue;
                        string outPath = Path.Combine(dst, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                        CopyFileShared(f, outPath);
                    }
                    catch { }
                }
            }
            catch { }
        }

        static void StageSingleFile(string src, string dst)
        {
            try
            {
                if (string.IsNullOrEmpty(src) || !File.Exists(src)) return;
                var fi = new FileInfo(src);
                if (fi.Length <= 0 || fi.Length > 10L * 1024 * 1024) return;
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                CopyFileShared(src, dst);
            }
            catch { }
        }

        static void AppendFileSignature(StringBuilder sb, string filePath)
        {
            try
            {
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return;
                var fi = new FileInfo(filePath);
                sb.Append(filePath).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append('|').Append(fi.Length).Append(';');
            }
            catch { }
        }

        static void AddUniqueUrl(List<string> list, string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            string clean = url.Trim();
            if (!list.Any(u => string.Equals(u, clean, StringComparison.OrdinalIgnoreCase)))
                list.Add(clean);
        }

        static void CopyFileShared(string src, string dst)
        {
            using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
            }
        }

        static void CopyOverwrite(string src, string dst)
        {
            try
            {
                if (string.IsNullOrEmpty(src) || !Directory.Exists(src)) return;
                if (string.IsNullOrEmpty(dst)) return;
                Directory.CreateDirectory(dst);
                foreach (string dir in Directory.EnumerateDirectories(src, "*", SearchOption.AllDirectories))
                {
                    string rel = dir.Substring(src.Length).TrimStart('\\', '/');
                    Directory.CreateDirectory(Path.Combine(dst, rel));
                }
                foreach (string f in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
                {
                    string rel = f.Substring(src.Length).TrimStart('\\', '/');
                    string outPath = Path.Combine(dst, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                    File.Copy(f, outPath, true);
                }
            }
            catch { }
        }

        private static List<string> CloseBrowsersForRestore()
        {
            var exePaths = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string procName in new[] { "waterfox", "brave" })
            {
                try
                {
                    foreach (var p in System.Diagnostics.Process.GetProcessesByName(procName))
                    {
                        try
                        {
                            string imgPath;
                            if (NativeMethods.TryGetProcessImagePath(p.Id, out imgPath) &&
                                !string.IsNullOrEmpty(imgPath) && File.Exists(imgPath) && seen.Add(imgPath))
                            {
                                exePaths.Add(imgPath);
                            }
                            if (!p.HasExited)
                            {
                                p.CloseMainWindow();
                                if (!p.WaitForExit(1200))
                                    p.Kill();
                                p.WaitForExit(1500);
                            }
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }
                catch { }
            }
            if (exePaths.Count > 0)
                Log("DataSync: paused early browser(s) during cookie restore (" + exePaths.Count + ")");
            return exePaths;
        }

        private static void ReopenClosedBrowsers(List<string> exePaths)
        {
            if (exePaths == null || exePaths.Count == 0) return;
            foreach (string exe in exePaths)
            {
                try
                {
                    if (!File.Exists(exe)) continue;
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
                    {
                        WorkingDirectory = Path.GetDirectoryName(exe),
                        UseShellExecute = true
                    });
                    Log("DataSync: relaunched browser with restored cookies -> " + Path.GetFileName(exe));
                }
                catch { }
            }
        }

        static void CleanWaterfoxLocks(string profilesDir)
        {
            try
            {
                if (string.IsNullOrEmpty(profilesDir) || !Directory.Exists(profilesDir)) return;
                foreach (string f in Directory.EnumerateFiles(profilesDir, "*", SearchOption.AllDirectories))
                {
                    string name = Path.GetFileName(f);
                    if (name.Equals("lock", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(".parentlock", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("parent.lock", StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
            }
            catch { }
        }

        static void DeriveKeys(string secret, out byte[] encKey, out byte[] macKey)
        {
            using (var sha = SHA256.Create())
            {
                encKey = sha.ComputeHash(Encoding.UTF8.GetBytes("enc:" + secret));
                macKey = sha.ComputeHash(Encoding.UTF8.GetBytes("mac:" + secret));
            }
        }

        internal static byte[] EncryptArchive(byte[] plainBytes, string secret)
        {
            byte[] encKey, macKey;
            DeriveKeys(secret, out encKey, out macKey);
            byte[] iv = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(iv);

            byte[] cipher;
            using (var aes = Aes.Create())
            {
                aes.Key = encKey;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using (var ms = new MemoryStream())
                using (var cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
                {
                    cs.Write(plainBytes, 0, plainBytes.Length);
                    cs.FlushFinalBlock();
                    cipher = ms.ToArray();
                }
            }

            byte[] payload = new byte[ArchiveMagic.Length + iv.Length + cipher.Length];
            Buffer.BlockCopy(ArchiveMagic, 0, payload, 0, ArchiveMagic.Length);
            Buffer.BlockCopy(iv, 0, payload, ArchiveMagic.Length, iv.Length);
            Buffer.BlockCopy(cipher, 0, payload, ArchiveMagic.Length + iv.Length, cipher.Length);

            byte[] mac;
            using (var hmac = new HMACSHA256(macKey))
                mac = hmac.ComputeHash(payload);

            byte[] result = new byte[payload.Length + mac.Length];
            Buffer.BlockCopy(payload, 0, result, 0, payload.Length);
            Buffer.BlockCopy(mac, 0, result, payload.Length, mac.Length);
            return result;
        }

        internal static byte[] DecryptArchive(byte[] blob, string secret)
        {
            if (blob == null || blob.Length < ArchiveMagic.Length + 16 + 16 + 32)
                throw new CryptographicException("Archive too short");
            for (int i = 0; i < ArchiveMagic.Length; i++)
                if (blob[i] != ArchiveMagic[i]) throw new CryptographicException("Unsupported save format");

            byte[] encKey, macKey;
            DeriveKeys(secret, out encKey, out macKey);
            int payloadLen = blob.Length - 32;
            byte[] computedMac;
            using (var hmac = new HMACSHA256(macKey))
                computedMac = hmac.ComputeHash(blob, 0, payloadLen);

            int diff = 0;
            for (int i = 0; i < 32; i++) diff |= computedMac[i] ^ blob[payloadLen + i];
            if (diff != 0) throw new CryptographicException("Invalid key or corrupted archive");

            byte[] iv = new byte[16];
            Buffer.BlockCopy(blob, ArchiveMagic.Length, iv, 0, 16);
            int cipherOffset = ArchiveMagic.Length + 16;
            int cipherLen = payloadLen - cipherOffset;

            using (var aes = Aes.Create())
            {
                aes.Key = encKey;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                using (var ms = new MemoryStream())
                using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Write))
                {
                    cs.Write(blob, cipherOffset, cipherLen);
                    cs.FlushFinalBlock();
                    return ms.ToArray();
                }
            }
        }

        // Prevents overwriting a real cloud save with an empty stub before Waterfox/games have data.
        internal static bool ShouldUploadStageFiles(IEnumerable<string> relativePaths)
        {
            if (relativePaths == null) return false;
            foreach (string raw in relativePaths)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                string p = raw.Replace('/', '\\');
                string name = Path.GetFileName(p);
                if (name.Equals("cookies.sqlite", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("places.sqlite", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("logins.db", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("prefs.js", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("extensions.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("addonStartup.json.lz4", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("ai_manifest.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("cloud_drive.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("rclone.conf", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".claude.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".gitconfig", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("ConsoleHost_history.txt", StringComparison.OrdinalIgnoreCase) ||
                    (p.IndexOf(@"Microsoft.WindowsTerminal_", StringComparison.OrdinalIgnoreCase) >= 0 &&
                     name.Equals("settings.json", StringComparison.OrdinalIgnoreCase)) ||
                    (p.StartsWith(@"Local\BraveSoftware\", StringComparison.OrdinalIgnoreCase) &&
                    (name.Equals("Bookmarks", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("Preferences", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("Local State", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("Cookies", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("Login Data", StringComparison.OrdinalIgnoreCase))) ||
                    p.StartsWith(@"UserProfile\", StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith(@"Local\opencode-infinite\", StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith(@"Documents\", StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith(@"SavedGames\", StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith(@"SteamUserdata\", StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith(@"GameFiles\", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        static async Task PublishFilebinPointerWithBackupAsync(string topic, string saveUrl, string previousUrl, string secret)
        {
            if (string.IsNullOrEmpty(topic) || string.IsNullOrEmpty(saveUrl) || string.IsNullOrEmpty(secret)) return;
            if (!string.IsNullOrEmpty(previousUrl) && !string.Equals(previousUrl, saveUrl, StringComparison.OrdinalIgnoreCase))
            {
                await PublishFilebinPointerAsync(topic, previousUrl, secret, "ptr_prev.bin").ConfigureAwait(false);
            }
            await PublishFilebinPointerAsync(topic, saveUrl, secret, "ptr.bin").ConfigureAwait(false);
        }

        static async Task PublishFilebinPointerAsync(string topic, string saveUrl, string secret, string fileName = "ptr.bin")
        {
            try
            {
                if (string.IsNullOrEmpty(topic) || string.IsNullOrEmpty(saveUrl) || string.IsNullOrEmpty(secret)) return;
                byte[] ptrEnc = EncryptArchive(Encoding.UTF8.GetBytes(saveUrl), secret);
                string endpoint = "https://filebin.net/" + topic + "/" + fileName;
                var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(endpoint);
                req.Method = "POST";
                req.Timeout = 8000;
                req.ReadWriteTimeout = 8000;
                req.UserAgent = "curl/8.0";
                req.ContentType = "application/octet-stream";
                req.Headers["cid"] = "runtimehost";
                req.ContentLength = ptrEnc.Length;
                using (var s = await req.GetRequestStreamAsync().ConfigureAwait(false))
                    await s.WriteAsync(ptrEnc, 0, ptrEnc.Length).ConfigureAwait(false);
                using (var r = (System.Net.HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false)) { }
            }
            catch { }
        }

        static async Task<string> TryReadFilebinPointerAsync(string topic, string secret, string fileName = "ptr.bin")
        {
            try
            {
                if (string.IsNullOrEmpty(topic) || string.IsNullOrEmpty(secret)) return null;
                string endpoint = "https://filebin.net/" + topic + "/" + fileName;
                var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(endpoint);
                req.Method = "GET";
                req.Timeout = 8000;
                req.ReadWriteTimeout = 8000;
                req.UserAgent = "curl/8.0";
                req.Headers["Cookie"] = "verified=2024-05-24";
                using (var resp = (System.Net.HttpWebResponse)await req.GetResponseAsync().ConfigureAwait(false))
                using (var rs = resp.GetResponseStream())
                using (var ms = new MemoryStream())
                {
                    if (rs == null) return null;
                    await rs.CopyToAsync(ms).ConfigureAwait(false);
                    byte[] raw = ms.ToArray();
                    if (raw.Length < 60) return null;
                    byte[] plain = DecryptArchive(raw, secret);
                    string text = Encoding.UTF8.GetString(plain).Trim();
                    var m = Regex.Match(text, @"https?://sendit\.sh/[^\s""'<>]+", RegexOptions.IgnoreCase);
                    return m.Success ? m.Value.Trim() : null;
                }
            }
            catch { return null; }
        }

        internal static void RunCryptoSelfTest()
        {
            byte[] sample = Encoding.UTF8.GetBytes("waterfox-cookies-test-payload-1234567890");
            byte[] enc = EncryptArchive(sample, "secret-key-A");
            byte[] dec = DecryptArchive(enc, "secret-key-A");
            if (!dec.SequenceEqual(sample)) throw new Exception("DataSync decrypt mismatch");

            bool wrongRejected = false;
            try { DecryptArchive(enc, "wrong-key"); } catch (CryptographicException) { wrongRejected = true; }
            if (!wrongRejected) throw new Exception("DataSync accepted wrong key");

            byte[] tampered = (byte[])enc.Clone();
            tampered[tampered.Length / 2] ^= 0x5A;
            bool tamperRejected = false;
            try { DecryptArchive(tampered, "secret-key-A"); } catch (CryptographicException) { tamperRejected = true; }
            if (!tamperRejected) throw new Exception("DataSync accepted tampered ciphertext");

            if (ShouldUploadStageFiles(new[] { @"RuntimeDataConfig\System Informer\amd64\SystemInformer.exe.settings.xml" }))
                throw new Exception("ShouldUploadStageFiles accepted empty config-only stage");
            if (!ShouldUploadStageFiles(new[] { @"Roaming\Waterfox\Profiles\abc\cookies.sqlite" }))
                throw new Exception("ShouldUploadStageFiles rejected Waterfox cookies");

            byte[] ptrEnc = EncryptArchive(Encoding.UTF8.GetBytes("https://sendit.sh/Pjc5r/save.bin"), "secret-key-A");
            string ptrDec = Encoding.UTF8.GetString(DecryptArchive(ptrEnc, "secret-key-A"));
            if (ptrDec != "https://sendit.sh/Pjc5r/save.bin")
                throw new Exception("DataSync pointer roundtrip mismatch");
        }

        static void Log(string msg)
        {
            try { SalsaLogger.Info(msg); } catch { }
            try { TimelineMonitor.Record(msg); } catch { }
        }
    }
}
