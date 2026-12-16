using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SalsaNOW
{
    internal static class TimelineMonitor
    {
        private static readonly object LockObj = new object();
        private static readonly List<string> Lines = new List<string>(500);
        private const int MaxLines = 450;
        private static string _diskLogPath;
        private static int _started = 0;

        private static readonly HashSet<string> WatchedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "main", "DXGCap", "LaunchersHelper", "filebeat", "guest-agent", "tvnserver",
            "steam", "steamservice", "steamwebhelper", "Brawlhalla", "WerFault", "wermgr",
            "waterfox", "explorer", "msedge", "cmd", "powershell", "conhost", "taskmgr",
            "SystemInformer", "Explorer++", "7zFM", "notepad++", "fdm", "GameBar"
        };

        private static readonly HashSet<string> CriticalAlerts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "main", "DXGCap", "LaunchersHelper", "steam", "Brawlhalla", "guest-agent", "tvnserver", "WerFault"
        };

        public static void Start(string globalDirectory, string diagHookUrl, CancellationToken token, bool enableAntiIdle = true)
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;

            try
            {
                if (!string.IsNullOrEmpty(globalDirectory))
                    _diskLogPath = Path.Combine(globalDirectory, "timeline_watch.log");
            }
            catch { }

            Record("TimelineMonitor started (2s interval, antiIdle=" + enableAntiIdle + ").");

            _ = Task.Run(async () =>
            {
                var prevProcs = SnapshotWatchedProcesses();
                string lastFg = "";
                long lastIdleBucket = 0;
                int lastRunningSteamApp = GetSteamRunningAppId();
                DateTime lastEventCheckUtc = DateTime.UtcNow.AddSeconds(-5);
                var alertCooldown = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
                var logOffsets = InitBoosteroidLogOffsets();
                DateTime lastShellHealUtc = DateTime.MinValue;
                DateTime lastAntiIdleUtc = DateTime.UtcNow;
                int tickCount = 0;

                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(2000, token).ConfigureAwait(false);
                    }
                    catch (TaskCanceledException) { break; }

                    tickCount++;
                    try
                    {
                        // 0. Keep taskbar visible (and self-heal missing Shell_TrayWnd at most once per 30s)
                        if (NativeMethods.EnsureTaskbarVisible(out string tbAction))
                        {
                            if (!string.IsNullOrEmpty(tbAction)) Record("Taskbar restored: " + tbAction);
                        }
                        else if (tbAction == "missing" && (DateTime.UtcNow - lastShellHealUtc).TotalSeconds >= 30)
                        {
                            lastShellHealUtc = DateTime.UtcNow;
                            TryTriggerUnelevatedExplorer();
                            Record("Taskbar missing -> triggered CreateExplorerShellUnelevatedTask.");
                        }

                        // 0b. Live tail LaunchersHelperLog.txt, node-be.txt & filebeat ndjson
                        CheckBoosteroidLogsLive(logOffsets, diagHookUrl, alertCooldown);

                        // 0c. Every ~30s verify Split-Horizon DNS wasn't overwritten by DHCP
                        if (tickCount % 15 == 0)
                            NetUtils.VerifySplitHorizonHealth();

                        // 1. Process starts & exits
                        var curProcs = SnapshotWatchedProcesses();
                        foreach (var kv in curProcs)
                        {
                            if (!prevProcs.ContainsKey(kv.Key))
                            {
                                string msg = "+PROC " + kv.Value;
                                Record(msg);
                                if (IsCriticalName(kv.Value, "WerFault"))
                                    TriggerUrgentAlert(msg, diagHookUrl, alertCooldown, "werfault");
                            }
                        }
                        foreach (var kv in prevProcs)
                        {
                            if (!curProcs.ContainsKey(kv.Key))
                            {
                                string msg = "-PROC " + kv.Value;
                                Record(msg);
                                string procName = kv.Value.Split(' ')[0];
                                if (CriticalAlerts.Contains(procName))
                                    TriggerUrgentAlert(msg, diagHookUrl, alertCooldown, "exit:" + procName);
                            }
                        }
                        prevProcs = curProcs;

                        // 2. Foreground window changes
                        string fg = NativeMethods.GetForegroundWindowSummary();
                        if (!string.Equals(fg, lastFg, StringComparison.Ordinal))
                        {
                            lastFg = fg;
                            Record("FG -> " + fg);
                        }

                        // 3. Idle timer milestones & zero-delta anti-idle keepalive
                        long idleMs = NativeMethods.GetLastInputIdleMs();
                        if (enableAntiIdle && idleMs >= 45000 && (DateTime.UtcNow - lastAntiIdleUtc).TotalSeconds >= 45)
                        {
                            lastAntiIdleUtc = DateTime.UtcNow;
                            if (NativeMethods.PulseZeroMouseInput())
                                Record("Anti-idle pulse sent (idleMs=" + idleMs + ")");
                        }
                        long bucket = idleMs >= 0 ? (idleMs / 60000) : -1;
                        if (bucket != lastIdleBucket)
                        {
                            if (bucket > 0 || lastIdleBucket > 0)
                                Record("IDLE " + (idleMs / 1000) + "s (bucket=" + bucket + "m)");
                            lastIdleBucket = bucket;
                        }

                        // 4. Steam RunningAppID state change
                        int curApp = GetSteamRunningAppId();
                        if (curApp != lastRunningSteamApp)
                        {
                            Record("STEAM RunningAppID: " + lastRunningSteamApp + " -> " + curApp);
                            lastRunningSteamApp = curApp;
                        }

                        // 5. Live Windows Application & System EventLog errors / shutdown triggers
                        DateTime nowUtc = DateTime.UtcNow;
                        CheckRecentEvents(lastEventCheckUtc, diagHookUrl, alertCooldown);
                        lastEventCheckUtc = nowUtc;
                    }
                    catch { }
                }
            }, token);
        }

        public static void Record(string text)
        {
            string line = string.Format("[{0:HH:mm:ss.ff}] {1}", DateTime.UtcNow, DiagCollector.SanitizeText(text));
            lock (LockObj)
            {
                if (Lines.Count >= MaxLines) Lines.RemoveAt(0);
                Lines.Add(line);
                if (!string.IsNullOrEmpty(_diskLogPath))
                {
                    try { File.AppendAllText(_diskLogPath, line + Environment.NewLine, Encoding.UTF8); } catch { }
                }
            }
        }

        public static string GetHistory()
        {
            lock (LockObj)
            {
                return Lines.Count == 0 ? "(empty)" : string.Join(Environment.NewLine, Lines);
            }
        }

        static bool IsCriticalName(string procSummary, string name)
        {
            return procSummary.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase);
        }

        static Dictionary<int, string> SnapshotWatchedProcesses()
        {
            var map = new Dictionary<int, string>();
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        string n = p.ProcessName ?? "";
                        if (!WatchedProcesses.Contains(n)) continue;
                        string title = "";
                        try { if (!string.IsNullOrWhiteSpace(p.MainWindowTitle)) title = " title=\"" + p.MainWindowTitle + "\""; } catch { }
                        map[p.Id] = string.Format("{0} (PID={1}, sess={2}){3}", n, p.Id, p.SessionId, title);
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return map;
        }

        static int GetSteamRunningAppId()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam", false))
                {
                    if (k == null) return -1;
                    object v = k.GetValue("RunningAppID");
                    return v != null ? Convert.ToInt32(v) : 0;
                }
            }
            catch { return -1; }
        }

        static void CheckRecentEvents(DateTime sinceUtc, string diagHookUrl, Dictionary<string, DateTime> cooldown)
        {
            string iso = sinceUtc.ToString("yyyy-MM-ddTHH:mm:ss.000Z");
            foreach (string log in new[] { "Application", "System" })
            {
                try
                {
                    string queryStr = string.Format("*[System[TimeCreated[@SystemTime>='{0}'] and (Level=1 or Level=2 or Level=3 or EventID=1074 or EventID=6006 or EventID=7031 or EventID=7034)]]", iso);
                    var q = new EventLogQuery(log, PathType.LogName, queryStr) { ReverseDirection = true };
                    using (var reader = new EventLogReader(q))
                    {
                        EventRecord rec;
                        int count = 0;
                        while ((rec = reader.ReadEvent()) != null && count < 8)
                        {
                            using (rec)
                            {
                                string desc = "";
                                try { desc = rec.FormatDescription() ?? ""; } catch { }
                                desc = desc.Replace("\r", " ").Replace("\n", " ").Trim();
                                if (desc.Length > 220) desc = desc.Substring(0, 220) + "...";
                                string line = string.Format("EVT[{0}] ID={1} Lvl={2} Src={3}: {4}", log, rec.Id, rec.LevelDisplayName ?? rec.Level.ToString(), rec.ProviderName, desc);
                                Record(line);
                                if (rec.Id == 1000 || rec.Id == 1001 || rec.Id == 1074 || rec.Id == 6006 || rec.Id == 7031 || rec.Id == 7034)
                                    TriggerUrgentAlert(line, diagHookUrl, cooldown, "evt:" + rec.Id);
                                count++;
                            }
                        }
                    }
                }
                catch { }
            }
        }

        static void TryTriggerUnelevatedExplorer()
        {
            try
            {
                using (var p = Process.Start(new ProcessStartInfo("schtasks.exe", "/run /tn \"CreateExplorerShellUnelevatedTask\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    if (p != null) p.WaitForExit(3000);
                }
            }
            catch { }
        }

        static Dictionary<string, long> InitBoosteroidLogOffsets()
        {
            var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string dir in new[] { Path.Combine(userProf, @"boosteroid-experience\logs"), @"C:\Users\user\boosteroid-experience\logs" }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (string name in new[] { "LaunchersHelperLog.txt", "node-be.txt" })
                {
                    string p = Path.Combine(dir, name);
                    if (map.ContainsKey(p)) continue;
                    try { map[p] = File.Exists(p) ? new FileInfo(p).Length : 0L; }
                    catch { map[p] = 0L; }
                }
            }
            try
            {
                const string fbLogs = @"C:\ProgramData\filebeat\logs";
                if (Directory.Exists(fbLogs))
                {
                    string latestFb = Directory.GetFiles(fbLogs, "filebeat-*.ndjson")
                        .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                        .FirstOrDefault();
                    if (!string.IsNullOrEmpty(latestFb) && !map.ContainsKey(latestFb))
                        map[latestFb] = new FileInfo(latestFb).Length;
                }
            }
            catch { }
            return map;
        }

        static void CheckBoosteroidLogsLive(Dictionary<string, long> offsets, string diagHookUrl, Dictionary<string, DateTime> cooldown)
        {
            foreach (string p in offsets.Keys.ToList())
            {
                try
                {
                    if (!File.Exists(p)) continue;
                    long prev = offsets[p];
                    using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        long len = fs.Length;
                        if (len < prev) prev = 0;
                        if (len == prev) continue;
                        long toRead = Math.Min(len - prev, 16384);
                        fs.Seek(len - toRead, SeekOrigin.Begin);
                        using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                        {
                            string chunk = sr.ReadToEnd();
                            offsets[p] = len;
                            string tag = Path.GetFileNameWithoutExtension(p);
                            foreach (string raw in chunk.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                            {
                                string l = raw.Trim();
                                if (l.Length == 0) continue;
                                string low = l.ToLowerInvariant();
                                if (low.Contains("inactivity") || low.Contains("ending session") || low.Contains("closing session") ||
                                    low.Contains("unexpected") || low.Contains("keepalive") || low.Contains("close_vm") ||
                                    low.Contains("process scan") || low.Contains("timing") || low.Contains("shutdown") ||
                                    low.Contains("[error]") || low.Contains("\"log.level\":\"error\"") ||
                                    low.Contains("backoff") || low.Contains("failed") || low.Contains("terminated") ||
                                    low.Contains("taskbar"))
                                {
                                    string shortLine = tag + ": " + (l.Length > 200 ? l.Substring(0, 200) : l);
                                    Record(shortLine);
                                    TriggerUrgentAlert(shortLine, diagHookUrl, cooldown, "blog:" + tag + ":" + (low.Contains("inactiv") ? "idle" : low.Contains("ending") || low.Contains("closing") ? "end" : "warn"));
                                }
                            }
                        }
                    }
                }
                catch { }
            }
        }

        static void TriggerUrgentAlert(string msg, string diagHookUrl, Dictionary<string, DateTime> cooldown, string key)
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                DateTime until;
                if (cooldown.TryGetValue(key, out until) && now < until) return;
                cooldown[key] = now.AddSeconds(20);
                _ = Task.Run(() => DiagCollector.SendUrgentAlertSync("[watch] " + msg, diagHookUrl));
            }
            catch { }
        }
    }
}
