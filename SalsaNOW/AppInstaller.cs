using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace SalsaNOW
{
    internal static class AppInstaller
    {
        private const string SevenZrUrl = "https://www.7-zip.org/a/7zr.exe";
        private static readonly SemaphoreSlim SevenZrLock = new SemaphoreSlim(1, 1);
        private const long MinDownloadBytes = 100 * 1024;
        private static readonly string[] RemoteAppUrls = new string[0];

        // Parallel installation of user-defined apps from local/embedded (or optional remote) JSON sources
        public static async Task AppsInstallAsync(string globalDirectory, string customAppsJsonPath, bool useRemoteApps = false, bool openBrowser = false, CancellationToken cancelToken = default, bool deferBrowserLaunch = false)
        {
            List<Apps> apps = new List<Apps>();
            string loadedFrom = null;

            if (useRemoteApps)
            {
                foreach (string url in RemoteAppUrls)
                {
                    try
                    {
                        string json = await NetUtils.DownloadStringAsync(url, 15000);
                        var list = JsonConvert.DeserializeObject<List<Apps>>(json);
                        if (list != null && list.Count > 0)
                        {
                            apps = list;
                            loadedFrom = url;
                            break;
                        }
                    }
                    catch (Exception ex) { SalsaLogger.Warn("Apps list " + url + " failed: " + NetUtils.DescribeError(ex)); }
                }

                if (loadedFrom != null)
                    SalsaLogger.Info("Loaded apps list from " + loadedFrom + " (" + apps.Count + " apps).");
                else
                    SalsaLogger.Warn("Remote apps list unavailable. Using embedded/local lists.");
            }

            // Load embedded Boosteroid-clean list (no GFN-only GameManager/SalsaSteam bloat) if remote wasn't used or failed.
            if (apps.Count == 0)
            {
                try
                {
                    using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("apps-boosteroid.json"))
                    {
                        if (stream != null)
                        {
                            using (var sr = new StreamReader(stream))
                            {
                                var embApps = JsonConvert.DeserializeObject<List<Apps>>(sr.ReadToEnd());
                                if (embApps != null && embApps.Count > 0)
                                {
                                    apps = embApps;
                                    SalsaLogger.Info("Loaded embedded apps list (" + apps.Count + " apps).");
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) { SalsaLogger.Warn("Embedded apps JSON error: " + ex.Message); }
            }

            // Local lists: --apps-json, apps-boosteroid.json next to the exe, and one in the data directory.
            var localPaths = new List<string>();
            if (!string.IsNullOrWhiteSpace(customAppsJsonPath)) localPaths.Add(customAppsJsonPath);
            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "";
            if (!string.IsNullOrEmpty(exeDir)) localPaths.Add(Path.Combine(exeDir, "apps-boosteroid.json"));
            localPaths.Add(Path.Combine(globalDirectory, "apps-boosteroid.json"));

            foreach (string p in localPaths)
            {
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) continue;
                try
                {
                    var localApps = JsonConvert.DeserializeObject<List<Apps>>(File.ReadAllText(p));
                    if (localApps == null) continue;
                    foreach (var app in localApps)
                    {
                        if (app == null || string.IsNullOrWhiteSpace(app.name)) continue;
                        int idx = apps.FindIndex(x => string.Equals(x.name, app.name, StringComparison.OrdinalIgnoreCase));
                        if (idx >= 0) apps[idx] = app; else apps.Add(app);
                    }
                    SalsaLogger.Info("Merged local apps list: " + p);
                }
                catch (Exception ex) { SalsaLogger.Error("Local apps JSON error (" + p + "): " + ex.Message); }
            }

            if (apps.Count == 0) return;

            int completedCount = 0;
            int totalCount = apps.Count;
            var tasks = apps.Select(app => Task.Run(async () =>
            {
                try
                {
                    cancelToken.ThrowIfCancellationRequested();
                    string appDir = Path.Combine(globalDirectory, app.name);
                    string appExePath = Path.Combine(globalDirectory, app.exeName);
                    string appZipExe = Path.Combine(appDir, app.exeName);

                    bool isZip = string.Equals(app.fileExtension, "zip", StringComparison.OrdinalIgnoreCase);
                    bool is7z = string.Equals(app.fileExtension, "7z", StringComparison.OrdinalIgnoreCase);
                    bool isExe = string.Equals(app.fileExtension, "exe", StringComparison.OrdinalIgnoreCase);

                    if (isExe)
                    {
                        if (!File.Exists(appExePath))
                        {
                            SalsaLogger.Info("Downloading " + app.name + "...");
                            string tmp = appExePath + ".download";
                            try
                            {
                                await NetUtils.DownloadFileAsync(app.url, tmp, 120000, 3, cancelToken, (read, total) =>
                                {
                                    if (ConsoleUi.IsActive)
                                        ConsoleUi.ReportDownloadBytes("Descargando " + app.name, read, total);
                                });
                                cancelToken.ThrowIfCancellationRequested();
                                VerifyDownloadedSize(tmp, app.name);
                                if (File.Exists(appExePath)) File.Delete(appExePath);
                                File.Move(tmp, appExePath);
                                NativeMethods.RemoveZoneIdentifier(appExePath);
                                SalsaLogger.Info("Downloaded " + app.name + ".");
                            }
                            catch (OperationCanceledException)
                            {
                                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                                throw;
                            }
                        }
                        else
                        {
                            SalsaLogger.Info(app.name + " already exists. Skipping download.");
                        }

                        cancelToken.ThrowIfCancellationRequested();
                        CreateAppShortcuts(app.name, appExePath, globalDirectory);
                        if (app.run == "true") Process.Start(appExePath);
                    }
                    else if (isZip || is7z)
                    {
                        if (!Directory.Exists(appDir) || !File.Exists(appZipExe))
                        {
                            SalsaLogger.Info("Installing " + app.name + "...");
                            if (Directory.Exists(appDir))
                            {
                                try { Directory.Delete(appDir, true); } catch { }
                            }
                            string urlExt = null;
                            try { urlExt = Path.GetExtension(new Uri(app.url).AbsolutePath); } catch { }
                            string ext = !string.IsNullOrEmpty(urlExt) ? urlExt : (isZip ? ".zip" : ".7z");
                            string archPath = appDir + ext;
                            try
                            {
                                await NetUtils.DownloadFileAsync(app.url, archPath, 180000, 3, cancelToken, (read, total) =>
                                {
                                    if (ConsoleUi.IsActive && (string.Equals(app.name, "Waterfox", StringComparison.OrdinalIgnoreCase) || total > 5 * 1024 * 1024))
                                        ConsoleUi.ReportDownloadBytes("Descargando " + app.name, read, total);
                                });
                                cancelToken.ThrowIfCancellationRequested();
                                VerifyDownloadedSize(archPath, app.name);
                                if (ConsoleUi.IsActive)
                                    ConsoleUi.SetActiveProgress(null, "Extrayendo " + app.name + "...", null);
                                if (isZip)
                                {
                                    ZipFile.ExtractToDirectory(archPath, appDir);
                                }
                                else
                                {
                                    string sevenZr = await EnsureSevenZrAsync(globalDirectory, cancelToken);
                                    cancelToken.ThrowIfCancellationRequested();
                                    ExtractWithSevenZr(sevenZr, archPath, appDir);
                                }
                            }
                            finally
                            {
                                if (File.Exists(archPath))
                                {
                                    try { File.Delete(archPath); } catch { }
                                }
                            }
                            cancelToken.ThrowIfCancellationRequested();
                            if (!File.Exists(appZipExe))
                                throw new FileNotFoundException("Expected executable not found after extract: " + appZipExe);
                            NativeMethods.UnblockDirectory(appDir);
                            SalsaLogger.Info("Installed " + app.name + ".");
                        }
                        else
                        {
                            SalsaLogger.Info(app.name + " already exists. Skipping download.");
                        }

                        cancelToken.ThrowIfCancellationRequested();
                        string binDir = Path.GetDirectoryName(appZipExe);
                        bool isWaterfox = string.Equals(app.name, "Waterfox", StringComparison.OrdinalIgnoreCase);
                        bool isSystemInformer = string.Equals(app.name, "System Informer", StringComparison.OrdinalIgnoreCase);
                        bool isSevenZip = string.Equals(app.name, "7-Zip", StringComparison.OrdinalIgnoreCase);
                        bool isCloudStore = string.Equals(app.name, "CloudStore", StringComparison.OrdinalIgnoreCase);
                        string shortcutArgs = isSystemInformer ? "-nokph" : null;
                        if (isWaterfox && deferBrowserLaunch)
                            DeleteAppShortcuts(app.name);
                        else
                            CreateAppShortcuts(app.name, appZipExe, binDir, shortcutArgs);
                        if (isWaterfox)
                        {
                            ConfigureWaterfoxDoh(binDir);
                            await InstallWaterfoxUBlockAsync(binDir, cancelToken);
                        }
                        else if (isSystemInformer)
                            ConfigureSystemInformer(binDir);
                        else if (isSevenZip)
                            ConfigureArchiveAssociations(appZipExe);
                        else if (isCloudStore)
                            ConfigureCloudStore(globalDirectory, appDir, binDir);
                        if (!cancelToken.IsCancellationRequested && (app.run == "true" || (openBrowser && isWaterfox && !deferBrowserLaunch)))
                            Process.Start(new ProcessStartInfo(appZipExe) { WorkingDirectory = binDir, UseShellExecute = true });
                    }
                }
                catch (OperationCanceledException)
                {
                    SalsaLogger.Info(app.name + " omitted (clean mode [DEL]).");
                }
                catch (Exception ex) { SalsaLogger.Error(app.name + " install failed: " + NetUtils.DescribeError(ex)); }
                finally
                {
                    int done = Interlocked.Increment(ref completedCount);
                    if (ConsoleUi.IsActive && !cancelToken.IsCancellationRequested)
                        ConsoleUi.UpdateStep("apps", UiStepState.Active, detail: string.Format("{0}/{1} completadas ({2})", done, totalCount, app.name));
                }
            })).ToList();

            await Task.WhenAll(tasks);
        }

        internal static void VerifyDownloadedSize(string filePath, string label)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException("Downloaded file missing for " + label);
            long len = new FileInfo(filePath).Length;
            if (len < MinDownloadBytes)
                throw new InvalidDataException("Downloaded payload too small (" + len + " bytes) for " + label + " - likely HTML error page.");
        }

        private static async Task<string> EnsureSevenZrAsync(string globalDirectory, CancellationToken cancelToken = default)
        {
            string sevenZr = Path.Combine(globalDirectory, "7zr.exe");
            await SevenZrLock.WaitAsync(cancelToken).ConfigureAwait(false);
            try
            {
                cancelToken.ThrowIfCancellationRequested();
                if (!File.Exists(sevenZr) || new FileInfo(sevenZr).Length < 100000)
                {
                    Directory.CreateDirectory(globalDirectory);
                    string tmp = sevenZr + ".download";
                    SalsaLogger.Info("Downloading 7zr extractor...");
                    try
                    {
                        await NetUtils.DownloadFileAsync(SevenZrUrl, tmp, 60000, 3, cancelToken).ConfigureAwait(false);
                        cancelToken.ThrowIfCancellationRequested();
                        if (File.Exists(sevenZr)) File.Delete(sevenZr);
                        File.Move(tmp, sevenZr);
                    }
                    catch (OperationCanceledException)
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                        throw;
                    }
                }
                return sevenZr;
            }
            finally
            {
                SevenZrLock.Release();
            }
        }

        private static void ExtractWithSevenZr(string sevenZrPath, string archivePath, string destDir)
        {
            Directory.CreateDirectory(destDir);
            var psi = new ProcessStartInfo(sevenZrPath, "x \"" + archivePath + "\" -o\"" + destDir + "\" -y")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                if (p == null) throw new InvalidOperationException("Failed to start 7zr.exe");
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(180000))
                {
                    try { p.Kill(); } catch { }
                    throw new TimeoutException("7zr timed out extracting " + Path.GetFileName(archivePath));
                }
                string err = errTask.GetAwaiter().GetResult();
                outTask.GetAwaiter().GetResult();
                if (p.ExitCode != 0)
                    throw new InvalidOperationException("7zr exit " + p.ExitCode + (string.IsNullOrWhiteSpace(err) ? "" : ": " + err.Trim()));
            }
        }

        // Generates Windows shortcuts, deleting existing dead shortcuts first to ensure proper VM binding
        private static void CreateShortcut(string name, string path, string target, string workDir, string arguments = null)
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
                    break;
                }
                catch { Thread.Sleep(200); }
            }

            try
            {
                // Instantiate WScript.Shell without Interop dependencies to prevent COM thread crashes
                Type tWsh = Type.GetTypeFromProgID("WScript.Shell");
                dynamic shell = Activator.CreateInstance(tWsh);
                var lnk = shell.CreateShortcut(path);
                lnk.TargetPath = target;
                lnk.WorkingDirectory = workDir;
                if (!string.IsNullOrEmpty(arguments))
                    lnk.Arguments = arguments;
                lnk.Save();
            }
            catch (Exception ex) { SalsaLogger.Error("Shortcut creation failed for " + name + ": " + ex.Message); }
        }

        private const string UBlockOriginAddonId = "uBlock0@raymondhill.net";
        private const string UBlockOriginXpiUrl = "https://addons.mozilla.org/firefox/downloads/latest/ublock-origin/latest.xpi";

        internal static async Task InstallWaterfoxUBlockAsync(string waterfoxDir, CancellationToken cancelToken = default)
        {
            try
            {
                cancelToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(waterfoxDir) || !Directory.Exists(waterfoxDir)) return;
                string extDir = Path.Combine(waterfoxDir, "distribution", "extensions");
                Directory.CreateDirectory(extDir);
                string xpiPath = Path.Combine(extDir, UBlockOriginAddonId + ".xpi");
                if (!File.Exists(xpiPath) || new FileInfo(xpiPath).Length < MinDownloadBytes)
                {
                    string tmp = xpiPath + ".download";
                    try
                    {
                        await NetUtils.DownloadFileAsync(UBlockOriginXpiUrl, tmp, 45000, 3, cancelToken).ConfigureAwait(false);
                        cancelToken.ThrowIfCancellationRequested();
                        VerifyDownloadedSize(tmp, "uBlock Origin");
                        if (File.Exists(xpiPath)) File.Delete(xpiPath);
                        File.Move(tmp, xpiPath);
                        NativeMethods.RemoveZoneIdentifier(xpiPath);
                    }
                    catch (OperationCanceledException)
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                        throw;
                    }
                }
                ConfigureWaterfoxDoh(waterfoxDir);
                SalsaLogger.Info("Waterfox: uBlock Origin preparado (" + Path.GetFileName(xpiPath) + ").");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Waterfox uBlock prefetch warning (se usara URL de Mozilla): " + NetUtils.DescribeError(ex));
            }
        }

        // Enables direct Cloudflare DoH, uBlock Origin policy, language preservation, and optional Brave bookmarks inside Waterfox.
        // Waterfox enables Oblivious HTTP (network.trr.use_ohttp=true -> dooh.waterfox.net) by default,
        // which fails when Boosteroid's DNS sinkhole blocks *.waterfox.net / dooh.cloudflare-dns.com.
        internal static void ConfigureWaterfoxDoh(string waterfoxDir, JArray managedBookmarksOverride = null, string preferredAcceptLanguages = null)
        {
            try
            {
                if (string.IsNullOrEmpty(waterfoxDir) || !Directory.Exists(waterfoxDir)) return;
                string distDir = Path.Combine(waterfoxDir, "distribution");
                Directory.CreateDirectory(distDir);
                string policyPath = Path.Combine(distDir, "policies.json");

                JArray existingManaged = null;
                string existingAcceptLang = null;
                if (File.Exists(policyPath))
                {
                    try
                    {
                        var oldPol = JObject.Parse(File.ReadAllText(policyPath));
                        if (managedBookmarksOverride == null)
                            existingManaged = oldPol["policies"]?["ManagedBookmarks"] as JArray;
                        if (string.IsNullOrWhiteSpace(preferredAcceptLanguages))
                            existingAcceptLang = Convert.ToString(oldPol["policies"]?["Preferences"]?["intl.accept_languages"]?["Value"]);
                    }
                    catch { }
                }

                string localXpi = Path.Combine(distDir, "extensions", UBlockOriginAddonId + ".xpi");
                string ublockInstallUrl = (File.Exists(localXpi) && new FileInfo(localXpi).Length >= MinDownloadBytes)
                    ? new Uri(localXpi).AbsoluteUri
                    : UBlockOriginXpiUrl;

                string acceptLangs = !string.IsNullOrWhiteSpace(preferredAcceptLanguages)
                    ? preferredAcceptLanguages.Trim()
                    : (!string.IsNullOrWhiteSpace(existingAcceptLang) ? existingAcceptLang : "es-ES, es, en-US, en");

                var policies = new JObject
                {
                    ["DNSOverHTTPS"] = new JObject
                    {
                        ["Enabled"] = true,
                        ["ProviderURL"] = "https://1.1.1.1/dns-query",
                        ["Fallback"] = true,
                        ["Locked"] = false
                    },
                    ["SearchEngines"] = new JObject
                    {
                        ["Add"] = new JArray
                        {
                            new JObject
                            {
                                ["Name"] = "GoogleSearch",
                                ["URLTemplate"] = "https://www.google.com/search?q={searchTerms}"
                            }
                        },
                        ["Default"] = "GoogleSearch"
                    },
                    ["ExtensionSettings"] = new JObject
                    {
                        [UBlockOriginAddonId] = new JObject
                        {
                            ["installation_mode"] = "force_installed",
                            ["install_url"] = ublockInstallUrl
                        }
                    },
                    ["DontCheckDefaultBrowser"] = true,
                    ["DisableTelemetry"] = true,
                    ["DisableFirefoxStudies"] = true,
                    ["DisablePocket"] = true,
                    ["NoDefaultBookmarks"] = true,
                    ["OverrideFirstRunPage"] = "",
                    ["OverridePostUpdatePage"] = "",
                    ["DisplayBookmarksToolbar"] = "always",
                    ["Bookmarks"] = new JArray
                    {
                        new JObject { ["Title"] = "YouTube", ["URL"] = "https://www.youtube.com", ["Placement"] = "toolbar" },
                        new JObject { ["Title"] = "YT Music", ["URL"] = "https://music.youtube.com", ["Placement"] = "toolbar" },
                        new JObject { ["Title"] = "Kick", ["URL"] = "https://kick.com", ["Placement"] = "toolbar" },
                        new JObject { ["Title"] = "GitHub", ["URL"] = "https://github.com", ["Placement"] = "toolbar" },
                        new JObject { ["Title"] = "Sendit", ["URL"] = "https://sendit.sh", ["Placement"] = "toolbar" }
                    },
                    ["Preferences"] = new JObject
                    {
                        ["network.trr.use_ohttp"] = new JObject { ["Value"] = false, ["Status"] = "default" },
                        ["network.trr.ohttp.relay_uri"] = new JObject { ["Value"] = "", ["Status"] = "default" },
                        ["network.trr.ohttp.config_uri"] = new JObject { ["Value"] = "", ["Status"] = "default" },
                        ["network.trr.ohttp.uri"] = new JObject { ["Value"] = "", ["Status"] = "default" },
                        ["network.trr.confirmationNS"] = new JObject { ["Value"] = "skip", ["Status"] = "default" },
                        ["network.trr.disable-ECS"] = new JObject { ["Value"] = true, ["Status"] = "default" },
                        ["network.trr.request_timeout_ms"] = new JObject { ["Value"] = 3000, ["Status"] = "default" },
                        ["network.trr.request_timeout_mode_trronly_ms"] = new JObject { ["Value"] = 3000, ["Status"] = "default" },
                        ["network.dns.disableIPv6"] = new JObject { ["Value"] = true, ["Status"] = "default" },
                        ["network.http.http3.enable"] = new JObject { ["Value"] = false, ["Status"] = "default" },
                        ["network.http.keep-alive.timeout"] = new JObject { ["Value"] = 300, ["Status"] = "default" },
                        ["browser.startup.homepage_override.mstone"] = new JObject { ["Value"] = "ignore", ["Status"] = "default" },
                        ["browser.aboutwelcome.enabled"] = new JObject { ["Value"] = false, ["Status"] = "default" },
                        ["trailhead.firstrun.didSeeAboutWelcome"] = new JObject { ["Value"] = true, ["Status"] = "default" },
                        ["browser.tabs.warnOnClose"] = new JObject { ["Value"] = false, ["Status"] = "default" },
                        ["browser.tabs.unloadOnLowMemory"] = new JObject { ["Value"] = false, ["Status"] = "default" },
                        ["browser.shell.checkDefaultBrowser"] = new JObject { ["Value"] = false, ["Status"] = "default" },
                        ["ui.systemUsesDarkTheme"] = new JObject { ["Value"] = 1, ["Status"] = "default" },
                        ["media.autoplay.default"] = new JObject { ["Value"] = 0, ["Status"] = "default" },
                        ["media.autoplay.blocking_policy"] = new JObject { ["Value"] = 0, ["Status"] = "default" },
                        ["dom.media.autoplay-policy-detection.enabled"] = new JObject { ["Value"] = false, ["Status"] = "default" },
                        ["media.suspend-background-video.enabled"] = new JObject { ["Value"] = false, ["Status"] = "default" },
                        ["media.cache_readahead_limit"] = new JObject { ["Value"] = 300, ["Status"] = "default" },
                        ["media.cache_resume_threshold"] = new JObject { ["Value"] = 120, ["Status"] = "default" },
                        ["media.av1.enabled"] = new JObject { ["Value"] = false, ["Status"] = "default" },
                        ["dom.timeout.enable_budget_timer_throttling"] = new JObject { ["Value"] = false, ["Status"] = "default" },
                        ["intl.accept_languages"] = new JObject { ["Value"] = acceptLangs, ["Status"] = "default" },
                        ["media.hardwaremediakeys.enabled"] = new JObject { ["Value"] = true, ["Status"] = "default" },
                        ["dom.webaudio.enabled"] = new JObject { ["Value"] = true, ["Status"] = "default" }
                    }
                };

                JArray finalManaged = managedBookmarksOverride ?? existingManaged;
                if (finalManaged != null && finalManaged.Count > 0)
                    policies["ManagedBookmarks"] = finalManaged;

                var root = new JObject { ["policies"] = policies };
                File.WriteAllText(policyPath, root.ToString(Formatting.Indented));
                SalsaLogger.Info("Configured Waterfox DoH (fallback on), IPv6/HTTP3 off, media buffer, uBlock & UX policy.");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Waterfox DoH policy skipped: " + ex.Message);
            }
        }

        internal static void ConfigureSystemInformer(string binDir)
        {
            try
            {
                if (string.IsNullOrEmpty(binDir) || !Directory.Exists(binDir)) return;
                string cfgPath = Path.Combine(binDir, "SystemInformer.exe.settings.xml");
                if (File.Exists(cfgPath)) return;
                const string xml =
                    "<settings>\n" +
                    "  <setting name=\"FirstRun\">0</setting>\n" +
                    "  <setting name=\"KsiEnable\">0</setting>\n" +
                    "  <setting name=\"KsiEnableSplashScreen\">0</setting>\n" +
                    "  <setting name=\"KsiEnableWarnings\">0</setting>\n" +
                    "  <setting name=\"EnableWarnings\">0</setting>\n" +
                    "  <setting name=\"EnableWarningsRunas\">0</setting>\n" +
                    "  <setting name=\"EnableThemeSupport\">1</setting>\n" +
                    "  <setting name=\"UpdateChecker.PromptStart\">0</setting>\n" +
                    "  <setting name=\"UpdateChecker.AutoCheckPage\">0</setting>\n" +
                    "  <setting name=\"UpdateChecker.ShowNotification\">0</setting>\n" +
                    "</settings>\n";
                File.WriteAllText(cfgPath, xml);
                SalsaLogger.Info("Configured System Informer (skip kernel splash/keep prompts).");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("System Informer config skipped: " + ex.Message);
            }
        }

        internal static void ConfigureArchiveAssociations(string sevenZipFmExe)
        {
            try
            {
                if (string.IsNullOrEmpty(sevenZipFmExe) || !File.Exists(sevenZipFmExe)) return;
                const string progId = "RuntimeHost.7ZipArchive";
                using (var cls = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + progId, true))
                {
                    if (cls != null)
                    {
                        cls.SetValue("", "Archive File");
                        using (var ico = cls.CreateSubKey("DefaultIcon", true))
                            ico?.SetValue("", "\"" + sevenZipFmExe + "\",0");
                        using (var cmd = cls.CreateSubKey(@"shell\open\command", true))
                            cmd?.SetValue("", "\"" + sevenZipFmExe + "\" \"%1\"");
                    }
                }
                foreach (string ext in new[] { ".zip", ".7z", ".rar", ".tar", ".gz" })
                {
                    using (var ek = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + ext, true))
                        ek?.SetValue("", progId);
                }
                ConfigureSevenZipEnv(Path.GetDirectoryName(sevenZipFmExe));
                NativeMethods.BroadcastSettingChange("Environment");
                SalsaLogger.Info("Associated .zip/.7z/.rar with 7-Zip (HKCU).");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Archive association skipped: " + ex.Message);
            }
        }

        private const string OpenShellUrl = "https://storage.zortos.me/salsanow/silentapps/Open-Shell.zip";
        private static readonly object OpenShellLock = new object();

        // Creates shortcuts both on Desktop and inside Start Menu Programs so Open-Shell lists installed apps.
        internal static void FinalizeWaterfoxShortcutAndLaunch(string globalDirectory, bool openBrowser)
        {
            try
            {
                if (string.IsNullOrEmpty(globalDirectory)) return;
                string wfExe = Path.Combine(globalDirectory, @"Waterfox\core\waterfox.exe");
                if (!File.Exists(wfExe)) return;
                string binDir = Path.GetDirectoryName(wfExe);
                CreateAppShortcuts("Waterfox", wfExe, binDir);
                if (openBrowser && Process.GetProcessesByName("waterfox").Length == 0)
                    Process.Start(new ProcessStartInfo(wfExe) { WorkingDirectory = binDir, UseShellExecute = true });
            }
            catch { }
        }

        internal static void CreateAppShortcuts(string name, string target, string workDir, string arguments = null)
        {
            string desktopPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), name + ".lnk");
            CreateShortcut(name, desktopPath, target, workDir, arguments);
            try
            {
                string programsDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                if (!string.IsNullOrEmpty(programsDir))
                {
                    Directory.CreateDirectory(programsDir);
                    CreateShortcut(name, Path.Combine(programsDir, name + ".lnk"), target, workDir, arguments);
                }
            }
            catch { }
        }

        internal static void DeleteAppShortcuts(string name)
        {
            try
            {
                string desktopPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), name + ".lnk");
                if (File.Exists(desktopPath)) File.Delete(desktopPath);
            }
            catch { }
            try
            {
                string programsDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                if (!string.IsNullOrEmpty(programsDir))
                {
                    string startPath = Path.Combine(programsDir, name + ".lnk");
                    if (File.Exists(startPath)) File.Delete(startPath);
                }
            }
            catch { }
        }

        // Exposes portable 7z.exe via CLOUDSTORE_7Z so CloudStore archive extraction works without HKLM 7-Zip install.
        internal static string ConfigureSevenZipEnv(string binDir, bool persistRegistry = true)
        {
            try
            {
                if (string.IsNullOrEmpty(binDir) || !Directory.Exists(binDir)) return null;
                string cli = Path.Combine(binDir, "7z.exe");
                if (!File.Exists(cli)) return null;
                if (persistRegistry)
                {
                    Environment.SetEnvironmentVariable("CLOUDSTORE_7Z", cli, EnvironmentVariableTarget.Process);
                    using (var env = Registry.CurrentUser.CreateSubKey("Environment", true))
                        env?.SetValue("CLOUDSTORE_7Z", cli, RegistryValueKind.String);
                }
                return cli;
            }
            catch
            {
                return null;
            }
        }

        internal static string GetCloudStoreLibraryPath(string globalDirectory)
        {
            const string preferred = @"C:\CloudStore";
            try
            {
                Directory.CreateDirectory(preferred);
                string probe = Path.Combine(preferred, ".write_test");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return preferred;
            }
            catch
            {
                string fallback = Path.Combine(globalDirectory, "CloudStoreApps");
                Directory.CreateDirectory(fallback);
                return fallback;
            }
        }

        internal static void ConfigureCloudStore(string globalDirectory, string appDir, string binDir)
        {
            try
            {
                if (string.IsNullOrEmpty(binDir) || !Directory.Exists(binDir)) return;
                string portableMarker = Path.Combine(binDir, ".portable");
                if (!File.Exists(portableMarker)) File.WriteAllText(portableMarker, "");
                string sevenZ = ConfigureSevenZipEnv(Path.Combine(globalDirectory, "7-Zip"));
                string libraryRoot = GetCloudStoreLibraryPath(globalDirectory);
                NativeMethods.BroadcastSettingChange("Environment");
                SalsaLogger.Info("CloudStore adapted to C:\\ (library root: " + libraryRoot +
                    (string.IsNullOrEmpty(sevenZ) ? "" : ", CLOUDSTORE_7Z=" + sevenZ) + ").");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("CloudStore C:\\ setup skipped: " + ex.Message);
            }
        }

        internal static string GetOpenShellDir(string globalDirectory)
        {
            return Path.Combine(globalDirectory, "SilentApps", "Open-Shell");
        }

        // Adapts GFN's Menu Settings.xml (I:\Apps\SalsaNOW\...) to Boosteroid's C:\ directory layout.
        internal static string AdaptOpenShellMenuXmlContent(string xml, string openShellDir)
        {
            if (string.IsNullOrEmpty(xml)) return xml;
            string iconsDir = Path.Combine(openShellDir, "icons") + "\\";
            string result = System.Text.RegularExpressions.Regex.Replace(
                xml,
                @"I:\\Apps\\SalsaNOW\\SilentApps\\Open-Shell\\icons\\",
                iconsDir,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            result = System.Text.RegularExpressions.Regex.Replace(
                result,
                @"cmd\s+/c\s+start\s+""""\s+""I:\\Apps\\SalsaNOW\\SilentApps\\GfnOpenUrl\.exe""\s+",
                "cmd /c start \"\" ",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            result = System.Text.RegularExpressions.Regex.Replace(
                result,
                @"""?I:\\Apps\\SalsaNOW\\SilentApps\\SalsaNOWSettings\.exe""?",
                "cmd /c start ms-settings:",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            result = result.Replace("Item16.Label=SalsaNOW Settings", "Item16.Label=Windows Settings");
            return result;
        }

        // Downloads and prepares portable Open-Shell in parallel with apps so the left Start button opens a real menu.
        internal static async Task PrepareOpenShellAsync(string globalDirectory, CancellationToken cancelToken = default)
        {
            try
            {
                cancelToken.ThrowIfCancellationRequested();
                string openShellDir = GetOpenShellDir(globalDirectory);
                string exePath = Path.Combine(openShellDir, "StartMenu.exe");
                if (!File.Exists(exePath))
                {
                    SalsaLogger.Info("Installing Open-Shell (Start Menu)...");
                    Directory.CreateDirectory(Path.GetDirectoryName(openShellDir));
                    string zipPath = openShellDir + ".zip";
                    try
                    {
                        if (Directory.Exists(openShellDir))
                        {
                            try { Directory.Delete(openShellDir, true); } catch { }
                        }
                        await NetUtils.DownloadFileAsync(OpenShellUrl, zipPath, 120000, 3, cancelToken);
                        cancelToken.ThrowIfCancellationRequested();
                        VerifyDownloadedSize(zipPath, "Open-Shell");
                        ZipFile.ExtractToDirectory(zipPath, openShellDir);
                        if (!File.Exists(exePath))
                            throw new FileNotFoundException("StartMenu.exe missing after Open-Shell extract.");
                        NativeMethods.UnblockDirectory(openShellDir);
                        SalsaLogger.Info("Installed Open-Shell.");
                    }
                    finally
                    {
                        if (File.Exists(zipPath))
                        {
                            try { File.Delete(zipPath); } catch { }
                        }
                    }
                }

                string xmlPath = Path.Combine(openShellDir, "Menu Settings.xml");
                if (File.Exists(xmlPath))
                {
                    string raw = File.ReadAllText(xmlPath);
                    string adapted = AdaptOpenShellMenuXmlContent(raw, openShellDir);
                    if (!string.Equals(raw, adapted, StringComparison.Ordinal))
                        File.WriteAllText(xmlPath, adapted);
                }
            }
            catch (OperationCanceledException)
            {
                SalsaLogger.Info("Open-Shell omitted (clean mode [DEL]).");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Open-Shell prepare failed: " + NetUtils.DescribeError(ex));
            }
        }

        // Imports adapted Menu Settings.xml (first run in VM session) and keeps StartMenu.exe attached to Explorer.
        internal static bool EnsureOpenShellRunning(string globalDirectory)
        {
            lock (OpenShellLock)
            {
                try
                {
                    string openShellDir = GetOpenShellDir(globalDirectory);
                    string exePath = Path.Combine(openShellDir, "StartMenu.exe");
                    if (!File.Exists(exePath)) return false;

                    bool settingsExist = false;
                    try
                    {
                        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\OpenShell\StartMenu\Settings", false))
                            settingsExist = k != null && k.GetValue("MenuStyle") != null;
                    }
                    catch { }

                    string xmlPath = Path.Combine(openShellDir, "Menu Settings.xml");
                    if (!settingsExist && File.Exists(xmlPath))
                    {
                        try
                        {
                            using (var imp = Process.Start(new ProcessStartInfo(exePath, "-xml \"" + xmlPath + "\"")
                            {
                                WorkingDirectory = openShellDir,
                                UseShellExecute = false,
                                CreateNoWindow = true
                            }))
                            {
                                imp?.WaitForExit(6000);
                            }
                        }
                        catch (Exception ex) { SalsaLogger.Warn("Open-Shell XML import warning: " + ex.Message); }
                    }

                    if (Process.GetProcessesByName("StartMenu").Length == 0)
                    {
                        Process.Start(new ProcessStartInfo(exePath)
                        {
                            WorkingDirectory = openShellDir,
                            UseShellExecute = false
                        });
                        SalsaLogger.Info("Open-Shell Start Menu started (left Windows Home button active).");
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    SalsaLogger.Warn("Open-Shell start failed: " + ex.Message);
                    return false;
                }
            }
        }

        internal static void StartOpenShellWatch(string globalDirectory, CancellationToken token)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        await Task.Delay(10000, token);
                        if (Process.GetProcessesByName("StartMenu").Length == 0)
                            EnsureOpenShellRunning(globalDirectory);
                    }
                }
                catch (TaskCanceledException) { }
                catch { }
            }, token);
        }
    }
}
