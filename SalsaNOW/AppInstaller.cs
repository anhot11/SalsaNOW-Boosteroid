using Newtonsoft.Json;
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
        private static readonly string[] RemoteAppUrls = new[]
        {
            "https://salsanowfiles.work/jsons/appsV2.json",
            "https://salsanowfiles.work/jsons/apps.json"
        };

        // Parallel installation of user-defined apps from local/embedded (or optional remote) JSON sources
        public static async Task AppsInstallAsync(string globalDirectory, string customAppsJsonPath, bool useRemoteApps = false)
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

            var tasks = apps.Select(app => Task.Run(async () =>
            {
                try
                {
                    string desktopPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), app.name + ".lnk");
                    string appDir = Path.Combine(globalDirectory, app.name);
                    string appExePath = Path.Combine(globalDirectory, app.exeName);
                    string appZipExe = Path.Combine(appDir, app.exeName);

                    bool isZip = string.Equals(app.fileExtension, "zip", StringComparison.OrdinalIgnoreCase);
                    bool isExe = string.Equals(app.fileExtension, "exe", StringComparison.OrdinalIgnoreCase);

                    if (isExe)
                    {
                        if (!File.Exists(appExePath))
                        {
                            SalsaLogger.Info("Downloading " + app.name + "...");
                            string tmp = appExePath + ".download";
                            await NetUtils.DownloadFileAsync(app.url, tmp, 120000);
                            if (File.Exists(appExePath)) File.Delete(appExePath);
                            File.Move(tmp, appExePath);
                            SalsaLogger.Info("Downloaded " + app.name + ".");
                        }
                        else
                        {
                            SalsaLogger.Info(app.name + " already exists. Skipping download.");
                        }

                        CreateShortcut(app.name, desktopPath, appExePath, globalDirectory);
                        if (app.run == "true") Process.Start(appExePath);
                    }
                    else if (isZip)
                    {
                        if (!Directory.Exists(appDir) || !File.Exists(appZipExe))
                        {
                            SalsaLogger.Info("Installing " + app.name + "...");
                            if (Directory.Exists(appDir))
                            {
                                try { Directory.Delete(appDir, true); } catch { }
                            }
                            string zipPath = appDir + ".zip";
                            await NetUtils.DownloadFileAsync(app.url, zipPath, 180000);
                            ZipFile.ExtractToDirectory(zipPath, appDir);
                            if (File.Exists(zipPath)) File.Delete(zipPath);
                            SalsaLogger.Info("Installed " + app.name + ".");
                        }
                        else
                        {
                            SalsaLogger.Info(app.name + " already exists. Skipping download.");
                        }

                        CreateShortcut(app.name, desktopPath, appZipExe, Path.GetDirectoryName(appZipExe));
                        if (string.Equals(app.name, "Waterfox", StringComparison.OrdinalIgnoreCase))
                            ConfigureWaterfoxDoh(appDir);
                        if (app.run == "true") Process.Start(appZipExe);
                    }
                }
                catch (Exception ex) { SalsaLogger.Error(app.name + " install failed: " + NetUtils.DescribeError(ex)); }
            })).ToList();

            await Task.WhenAll(tasks);
        }

        // Generates Windows shortcuts, deleting existing dead shortcuts first to ensure proper VM binding
        private static void CreateShortcut(string name, string path, string target, string workDir)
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
                lnk.Save();
            }
            catch (Exception ex) { SalsaLogger.Error("Shortcut creation failed for " + name + ": " + ex.Message); }
        }

        // Enables direct Cloudflare DoH inside Waterfox via enterprise policy.
        // Waterfox enables Oblivious HTTP (network.trr.use_ohttp=true -> dooh.waterfox.net) by default,
        // which fails when Boosteroid's DNS sinkhole blocks *.waterfox.net / dooh.cloudflare-dns.com.
        private static void ConfigureWaterfoxDoh(string waterfoxDir)
        {
            try
            {
                if (string.IsNullOrEmpty(waterfoxDir) || !Directory.Exists(waterfoxDir)) return;
                string distDir = Path.Combine(waterfoxDir, "distribution");
                Directory.CreateDirectory(distDir);
                string policyPath = Path.Combine(distDir, "policies.json");
                const string policyJson =
                    "{\n" +
                    "  \"policies\": {\n" +
                    "    \"DNSOverHTTPS\": {\n" +
                    "      \"Enabled\": true,\n" +
                    "      \"ProviderURL\": \"https://1.1.1.1/dns-query\",\n" +
                    "      \"Fallback\": false,\n" +
                    "      \"Locked\": false\n" +
                    "    },\n" +
                    "    \"SearchEngines\": {\n" +
                    "      \"Add\": [\n" +
                    "        {\n" +
                    "          \"Name\": \"GoogleSearch\",\n" +
                    "          \"URLTemplate\": \"https://www.google.com/search?q={searchTerms}\"\n" +
                    "        }\n" +
                    "      ],\n" +
                    "      \"Default\": \"GoogleSearch\"\n" +
                    "    },\n" +
                    "    \"DontCheckDefaultBrowser\": true,\n" +
                    "    \"DisableTelemetry\": true,\n" +
                    "    \"OverrideFirstRunPage\": \"\",\n" +
                    "    \"OverridePostUpdatePage\": \"\",\n" +
                    "    \"Preferences\": {\n" +
                    "      \"network.trr.use_ohttp\": { \"Value\": false, \"Status\": \"default\" },\n" +
                    "      \"network.trr.ohttp.relay_uri\": { \"Value\": \"\", \"Status\": \"default\" },\n" +
                    "      \"network.trr.ohttp.config_uri\": { \"Value\": \"\", \"Status\": \"default\" },\n" +
                    "      \"network.trr.ohttp.uri\": { \"Value\": \"\", \"Status\": \"default\" },\n" +
                    "      \"network.trr.confirmationNS\": { \"Value\": \"skip\", \"Status\": \"default\" },\n" +
                    "      \"network.trr.request_timeout_mode_trronly_ms\": { \"Value\": 5000, \"Status\": \"default\" }\n" +
                    "    }\n" +
                    "  }\n" +
                    "}\n";
                File.WriteAllText(policyPath, policyJson);
                SalsaLogger.Info("Configured Waterfox DoH policy (1.1.1.1, OHTTP disabled).");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Waterfox DoH policy skipped: " + ex.Message);
            }
        }
    }
}
