using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SalsaNOW
{
    // Keeps the Boosteroid VM session alive by freezing the Boosteroid session manager
    // (main.exe) and its launcher helper, and sending the vmauto keepalive ourselves.
    internal static class SessionLock
    {
        private sealed class Variant
        {
            public string Name;
            public string Method;
            public string Url;
            public string HostHeader;
            public string Body;
            public string ContentType;
            public string RawHeaders;
            public byte[] RawBody;
        }

        private static int _started = 0;
        private static readonly object _lock = new object();
        private static readonly HashSet<int> _suspendedPids = new HashSet<int>();
        private static List<Variant> _variants = new List<Variant>();
        private static Variant _workingVariant = null;
        private static int _lastStatus = 0;
        private static string _lastBody = "";
        private static int _failCount = 0;
        private static int _probeRounds = 0;
        private static string _realVmAutoIp = null;
        private static Variant _capturedKeepalive = null;
        private static string _capturedKeepaliveResponse = null;
        internal static volatile bool IsProxyActive = false;
        private static readonly object _captureLock = new object();
        private static readonly List<string> _captureLines = new List<string>();
        private static readonly List<string> _scanLines = new List<string>();

        public static string GetCaptureLog()
        {
            lock (_captureLock) { return string.Join("\n", _captureLines.ToArray()); }
        }

        public static string GetScanLog()
        {
            lock (_captureLock) { return string.Join("\n", _scanLines.ToArray()); }
        }

        public static bool HasCapturedKeepalive()
        {
            lock (_captureLock) { return _capturedKeepalive != null; }
        }

        static void ScanLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            try { SalsaLogger.Info(line); } catch { }
            try { TimelineMonitor.Record(line); } catch { }
            lock (_captureLock)
            {
                if (_scanLines.Count < 400) _scanLines.Add(line);
            }
        }

        static void CaptureLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            try { SalsaLogger.Info(line); } catch { }
            try { TimelineMonitor.Record(line); } catch { }
            lock (_captureLock)
            {
                if (_captureLines.Count < 400) _captureLines.Add(line);
            }
        }

        public static void Start(CancellationToken token)
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;

            _ = Task.Run(async () =>
            {
                try { await Task.Delay(150, token).ConfigureAwait(false); } catch { }

                string hostname = Environment.MachineName ?? "";
                string mac = GetPrimaryMac();
                string ip = GetPrimaryIp();
                string info = "SessionLock: hostname=" + hostname + " mac=" + mac + " ip=" + ip;
                ScanLog(info);

                // Start a local proxy for vm.auto:9001 as a passive fallback capture tap.
                StartKeepaliveProxy();
                if (string.IsNullOrEmpty(_realVmAutoIp))
                    _realVmAutoIp = ResolveRealVmAutoIp();

                var candidates = new List<string>();
                try
                {
                    foreach (string c in CollectLogHints()) AddCandidate(candidates, c);
                }
                catch { }
                try
                {
                    int mainPid = FindBoosteroidProcessPid("main");
                    if (mainPid > 0)
                    {
                        foreach (string c in CollectSessionIdCandidates(mainPid)) AddCandidate(candidates, c);
                    }
                    else
                    {
                        ScanLog("SessionLock: main.exe not found for env/memory scan");
                    }
                }
                catch (Exception ex) { ScanLog("SessionLock: candidate scan failed: " + ex.Message); }

                string targetUrl = !string.IsNullOrEmpty(_realVmAutoIp)
                    ? ("http://" + _realVmAutoIp + ":9001/vmauto/keepalive_vm")
                    : "http://vm.auto:9001/vmauto/keepalive_vm";
                string hostHdr = !string.IsNullOrEmpty(_realVmAutoIp) ? "vm.auto:9001" : null;
                _variants = BuildVariants(targetUrl, hostHdr, hostname, mac, ip, candidates);

                bool locked = false;
                DateTime lastKeepalive = DateTime.MinValue;
                DateTime lastWatchdog = DateTime.UtcNow;
                DateTime mainResumedUntil = DateTime.MinValue;
                DateTime mainGraceCap = DateTime.MinValue;
                string lastHandledConnKey = "";

                while (!token.IsCancellationRequested)
                {
                    try { await Task.Delay(1000, token).ConfigureAwait(false); } catch { break; }

                    bool capturedNow = HasCapturedKeepalive();
                    if (capturedNow && !locked)
                    {
                        // The proxy already suspended main.exe/LaunchersHelper as soon as
                        // it saw the real keepalive request. Mark locked so the watchdog
                        // keeps them frozen and the captured request is replayed.
                        locked = true;
                        lastKeepalive = DateTime.UtcNow;
                        string msg = "SessionLock: using captured main.exe keepalive; targets locked";
                        CaptureLog(msg);
                    }

                    if (locked)
                    {
                        bool needReconnect = NeedsMainForStreamReconnect(out string reconnectReason, out string connKey);
                        if (!needReconnect)
                        {
                            lastHandledConnKey = "";
                        }
                        else
                        {
                            DateTime now = DateTime.UtcNow;
                            bool dxgMissing = FindBoosteroidProcessPid("DXGCap") == 0;
                            bool newSignal = dxgMissing || !string.Equals(connKey, lastHandledConnKey, StringComparison.Ordinal);
                            if (IsTargetSuspended("main") && newSignal)
                            {
                                ResumeTargets("main");
                                mainGraceCap = now.AddSeconds(20);
                                lastHandledConnKey = connKey;
                                string rmsg = "SessionLock: resumed main.exe for stream reconnect (" + reconnectReason + ")";
                                SalsaLogger.Warn(rmsg);
                                TimelineMonitor.Record(rmsg);
                                _ = Task.Run(() => { try { DiagCollector.SendUrgentAlertSync("[watch] " + rmsg); } catch { } });
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        await Task.Delay(2500).ConfigureAwait(false);
                                        BackgroundTasks.ReapplyWallpaper();
                                        await Task.Delay(3500).ConfigureAwait(false);
                                        BackgroundTasks.ReapplyWallpaper();
                                    }
                                    catch { }
                                });
                            }
                            if (!IsTargetSuspended("main"))
                            {
                                DateTime desired = now.AddSeconds(6);
                                mainResumedUntil = (dxgMissing || desired <= mainGraceCap) ? desired : mainGraceCap;
                            }
                        }
                    }

                    bool due;
                    if (_workingVariant == null && !capturedNow)
                        due = (DateTime.UtcNow - lastKeepalive).TotalSeconds >= 20;
                    else
                        due = (DateTime.UtcNow - lastKeepalive).TotalSeconds >= 25;

                    if (due)
                    {
                        lastKeepalive = DateTime.UtcNow;
                        LogPort47989Activity();
                        bool ok = await KeepaliveAsync(token).ConfigureAwait(false);
                        if (ok)
                        {
                            if (!locked)
                            {
                                SuspendTargets("main", true);
                                SuspendTargets("LaunchersHelper", true);
                                locked = true;
                            }
                        }
                        else if (locked)
                        {
                            _failCount++;
                            if (_failCount >= 3)
                            {
                                ResumeTargets("main");
                                ResumeTargets("LaunchersHelper");
                                locked = false;
                                _failCount = 0;
                                string msg = "SessionLock: keepalive failing, resumed main.exe/LaunchersHelper";
                                SalsaLogger.Warn(msg);
                                TimelineMonitor.Record(msg);
                            }
                        }
                    }

                    if (locked && (DateTime.UtcNow - lastWatchdog).TotalSeconds >= 5)
                    {
                        lastWatchdog = DateTime.UtcNow;
                        bool dxgAlive = FindBoosteroidProcessPid("DXGCap") > 0;
                        if (dxgAlive && DateTime.UtcNow >= mainResumedUntil)
                            SuspendTargets("main", IsTargetSuspended("main") ? false : (mainGraceCap != DateTime.MinValue));
                        SuspendTargets("LaunchersHelper", false);
                    }
                }
            }, token);
        }

        static string ToTitleHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return "Boosteroid";
            return host.Length == 1
                ? host.ToUpperInvariant()
                : char.ToUpperInvariant(host[0]) + host.Substring(1).ToLowerInvariant();
        }

        static List<Variant> BuildVariants(string baseUrl, string hostHeader, string hostname, string mac, string ip, List<string> candidates)
        {
            string hostTitle = ToTitleHost(hostname);
            string hostLower = (hostname ?? "").ToLowerInvariant();
            string hostUpper = (hostname ?? "").ToUpperInvariant();
            string macLower = (mac ?? "").ToLowerInvariant();
            string macUpper = (mac ?? "").ToUpperInvariant();
            string macNoSepLower = macLower.Replace(":", "").Replace("-", "");
            string macDashLower = macLower.Replace(":", "-");

            var list = new List<Variant>();
            Action<string, string, string, string, string> add = (name, method, url, body, ct) =>
                list.Add(new Variant { Name = name, Method = method, Url = url, HostHeader = hostHeader, Body = body, ContentType = ct });

            // Exact payload captured from main.exe heap:
            // {"type":"keepalive","vm":{"mac":"52:54:00:58:1a:06","address":"192.168.117.175","hostname":"Boosteroid"}}
            var hostForms = new[]
            {
                Tuple.Create("title", hostTitle),
                Tuple.Create("raw", hostname),
                Tuple.Create("lower", hostLower),
                Tuple.Create("upper", hostUpper)
            };
            var macForms = new[]
            {
                Tuple.Create("macLower", macLower),
                Tuple.Create("macUpper", macUpper),
                Tuple.Create("macDash", macDashLower),
                Tuple.Create("macNoSep", macNoSepLower)
            };
            var seenBodies = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mf in macForms)
            {
                foreach (var hf in hostForms)
                {
                    if (string.IsNullOrEmpty(hf.Item2)) continue;
                    string body = "{\"type\":\"keepalive\",\"vm\":{\"mac\":\"" + EscapeJson(mf.Item2) +
                                  "\",\"address\":\"" + EscapeJson(ip) +
                                  "\",\"hostname\":\"" + EscapeJson(hf.Item2) + "\"}}";
                    if (seenBodies.Add(body))
                        add("POST vm " + hf.Item1 + "+" + mf.Item1, "POST", baseUrl, body, "application/json");
                }
            }

            // Fallback flat + sessionId variants if vmauto schema changes in future
            add("POST vm ip+hostTitle", "POST", baseUrl, "{\"type\":\"keepalive\",\"vm\":{\"mac\":\"" + EscapeJson(macLower) + "\",\"ip\":\"" + EscapeJson(ip) + "\",\"hostname\":\"" + EscapeJson(hostTitle) + "\"}}", "application/json");
            add("POST flat type+hostname+mac+addr", "POST", baseUrl, "{\"type\":\"keepalive\",\"mac\":\"" + EscapeJson(macLower) + "\",\"address\":\"" + EscapeJson(ip) + "\",\"hostname\":\"" + EscapeJson(hostTitle) + "\"}", "application/json");

            int idx = 0;
            foreach (string cand in candidates)
            {
                string c = EscapeJson(cand);
                add("POST json type+sessionId+vm#" + idx, "POST", baseUrl, "{\"type\":\"keepalive\",\"sessionId\":\"" + c + "\",\"vm\":{\"mac\":\"" + EscapeJson(macLower) + "\",\"address\":\"" + EscapeJson(ip) + "\",\"hostname\":\"" + EscapeJson(hostTitle) + "\"}}", "application/json");
                if (++idx >= 5) break;
            }

            return list;
        }

        static int FindBoosteroidProcessPid(string name)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        string path;
                        if (NativeMethods.TryGetProcessImagePath(p.Id, out path) &&
                            !string.IsNullOrEmpty(path) &&
                            path.IndexOf("boosteroid-experience", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            return p.Id;
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return 0;
        }

        static void AddCandidate(List<string> candidates, string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            s = s.Trim();
            if (s.Length < 4 || s.Length > 200) return;
            if (s.Contains(";") || s.Contains("\\")) return;
            if (candidates.Any(x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase))) return;
            candidates.Add(s);
        }

        static List<string> CollectLogHints()
        {
            var result = new List<string>();
            try
            {
                string root = @"C:\Users\user\boosteroid-experience\logs";
                if (!Directory.Exists(root))
                {
                    string prof = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    root = Path.Combine(prof, @"boosteroid-experience\logs");
                }
                foreach (string name in new[] { "node-be.txt", "LaunchersHelperLog.txt" })
                {
                    string p = Path.Combine(root, name);
                    if (!File.Exists(p)) continue;
                    string text;
                    using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        long start = Math.Max(0, fs.Length - 512 * 1024);
                        fs.Seek(start, SeekOrigin.Begin);
                        using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                            text = sr.ReadToEnd();
                    }
                    int shown = 0;
                    foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0) continue;
                        bool interesting = line.IndexOf("sessionId", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           line.IndexOf("userSession", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           line.IndexOf("keepalive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           line.IndexOf("tested_vm", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           line.IndexOf("terminate", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!interesting) continue;
                        if (shown < 40) ScanLog("SessionLock log[" + name + "]: " + Truncate(line, 400));
                        shown++;
                        var m = Regex.Match(line, @"sessionId=([A-Za-z0-9\-_]{4,})", RegexOptions.IgnoreCase);
                        if (m.Success) AddCandidate(result, m.Groups[1].Value);
                        var m2 = Regex.Match(line, @"""sessionId""\s*:\s*""([^""]+)""", RegexOptions.IgnoreCase);
                        if (m2.Success) AddCandidate(result, m2.Groups[1].Value);
                    }
                }
            }
            catch (Exception ex) { ScanLog("SessionLock log scan failed: " + ex.Message); }
            return result;
        }

        static List<string> CollectSessionIdCandidates(int pid)
        {
            var candidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = s =>
            {
                if (string.IsNullOrEmpty(s)) return;
                s = s.Trim();
                if (s.Length < 4 || s.Length > 200) return;
                if (s.Contains(";") || s.Contains("\\")) return;
                if (seen.Add(s)) candidates.Add(s);
            };

            try
            {
                var env = ReadProcessEnvironment(pid);
                ScanLog("SessionLock: main.exe env vars=" + env.Count);
                foreach (var kv in env)
                {
                    string line = "SessionLock env: " + kv.Key + "=" + Truncate(kv.Value, 160);
                    ScanLog(line);
                    if (LooksLikeUuid(kv.Value) || IsInterestingEnvName(kv.Key))
                        add(kv.Value);
                }
            }
            catch (Exception ex) { ScanLog("SessionLock env read failed: " + ex.Message); }

            try
            {
                var uuids = new List<string>();
                var kwHits = new List<string>();
                ScanProcessMemory(pid, uuids, kwHits);
                ScanLog("SessionLock: memory scan uuids=" + uuids.Count + " keywordStrings=" + kwHits.Count);
                foreach (string uuid in uuids)
                {
                    add(uuid);
                    if (candidates.Count >= 60) break;
                }
                foreach (string hit in kwHits)
                {
                    ScanLog("SessionLock memstr: " + Truncate(hit, 300));
                    var m = Regex.Match(hit, @"sessionId[""']?\s*[:=]\s*[""']?([A-Za-z0-9\-_]{4,})", RegexOptions.IgnoreCase);
                    if (m.Success) add(m.Groups[1].Value);
                }
            }
            catch (Exception ex) { ScanLog("SessionLock memory scan failed: " + ex.Message); }

            int i = 0;
            foreach (string c in candidates)
            {
                ScanLog("SessionLock candidate[" + i + "]=" + c);
                i++;
                if (i >= 60) break;
            }
            return candidates;
        }

        static bool IsInterestingEnvName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.ToUpperInvariant();
            return n.Contains("SESSION") || n.Contains("VM") || n.Contains("UUID") ||
                   n.Contains("TOKEN") || n.Contains("ID") || n.Contains("USER") ||
                   n.Contains("HOST") || n.Contains("BOOSTER");
        }

        static bool LooksLikeUuid(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            return Regex.IsMatch(s, @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$");
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_BASIC_INFORMATION
        {
            public IntPtr Reserved1;
            public IntPtr PebBaseAddress;
            public IntPtr Reserved2_0;
            public IntPtr Reserved2_1;
            public IntPtr UniqueProcessId;
            public IntPtr Reserved3;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MEMORY_BASIC_INFORMATION
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public IntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        [DllImport("ntdll.dll")]
        static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, ref PROCESS_BASIC_INFORMATION processInformation, int processInformationLength, out int returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, out IntPtr lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, IntPtr dwLength);

        static IntPtr OpenReadProcess(int pid)
        {
            return NativeMethods.OpenProcess(0x0410, false, pid); // PROCESS_QUERY_INFORMATION | PROCESS_VM_READ
        }

        static List<KeyValuePair<string, string>> ReadProcessEnvironment(int pid)
        {
            var result = new List<KeyValuePair<string, string>>();
            IntPtr h = OpenReadProcess(pid);
            if (h == IntPtr.Zero) return result;
            try
            {
                var pbi = new PROCESS_BASIC_INFORMATION();
                int retLen;
                int st = NtQueryInformationProcess(h, 0, ref pbi, Marshal.SizeOf(typeof(PROCESS_BASIC_INFORMATION)), out retLen);
                if (st != 0 || pbi.PebBaseAddress == IntPtr.Zero) return result;

                byte[] ptrBuf = new byte[8];
                IntPtr read;
                if (!ReadProcessMemory(h, IntPtr.Add(pbi.PebBaseAddress, 0x20), ptrBuf, 8, out read)) return result;
                IntPtr processParams = (IntPtr)BitConverter.ToInt64(ptrBuf, 0);
                if (processParams == IntPtr.Zero) return result;

                if (!ReadProcessMemory(h, IntPtr.Add(processParams, 0x80), ptrBuf, 8, out read)) return result;
                IntPtr envPtr = (IntPtr)BitConverter.ToInt64(ptrBuf, 0);
                if (envPtr == IntPtr.Zero) return result;

                byte[] envBuf = new byte[65536];
                if (!ReadProcessMemory(h, envPtr, envBuf, envBuf.Length, out read)) return result;
                int len = (int)read.ToInt64();
                if (len <= 0) return result;

                var current = new StringBuilder();
                for (int i = 0; i + 1 < len; i += 2)
                {
                    char ch = (char)(envBuf[i] | (envBuf[i + 1] << 8));
                    if (ch == '\0')
                    {
                        if (current.Length == 0) break;
                        string entry = current.ToString();
                        current.Clear();
                        int eq = entry.IndexOf('=');
                        if (eq > 0) result.Add(new KeyValuePair<string, string>(entry.Substring(0, eq), entry.Substring(eq + 1)));
                    }
                    else
                    {
                        current.Append(ch);
                    }
                }
            }
            catch { }
            finally { NativeMethods.CloseHandle(h); }
            return result;
        }

        static void ScanProcessMemory(int pid, List<string> foundUuids, List<string> keywordHits)
        {
            var seenUuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenHits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IntPtr h = OpenReadProcess(pid);
            if (h == IntPtr.Zero) return;
            try
            {
                long address = 0;
                long maxAddress = 0x7FFFFFFFFFFF;
                long totalScanned = 0;
                const long maxTotal = 256L * 1024 * 1024;
                byte[] buffer = new byte[1024 * 1024];
                while (address < maxAddress && totalScanned < maxTotal)
                {
                    MEMORY_BASIC_INFORMATION mbi;
                    IntPtr q = VirtualQueryEx(h, (IntPtr)address, out mbi, (IntPtr)Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION)));
                    if (q == IntPtr.Zero) break;
                    long baseAddr = mbi.BaseAddress.ToInt64();
                    long regionSize = mbi.RegionSize.ToInt64();
                    if (regionSize <= 0) break;
                    long next = baseAddr + regionSize;
                    bool readable = mbi.State == 0x1000 && (mbi.Protect & 0x01) == 0 && (mbi.Protect & 0x100) == 0;
                    bool privateOrImage = mbi.Type == 0x20000 || mbi.Type == 0x1000000;
                    if (readable && privateOrImage && regionSize <= 64L * 1024 * 1024)
                    {
                        long offset = 0;
                        while (offset < regionSize && totalScanned < maxTotal)
                        {
                            int toRead = (int)Math.Min(buffer.Length, regionSize - offset);
                            IntPtr read;
                            if (!ReadProcessMemory(h, (IntPtr)(baseAddr + offset), buffer, toRead, out read)) break;
                            int got = (int)read.ToInt64();
                            if (got <= 0) break;
                            totalScanned += got;
                            ExtractUuids(buffer, got, foundUuids, seenUuids);
                            ExtractKeywordStrings(buffer, got, keywordHits, seenHits);
                            offset += got;
                        }
                    }
                    if (next <= address) break;
                    address = next;
                }
            }
            catch { }
            finally { NativeMethods.CloseHandle(h); }
        }

        static void ExtractKeywordStrings(byte[] buf, int len, List<string> hits, HashSet<string> seen)
        {
            if (hits.Count >= 200) return;
            var cur = new StringBuilder(128);
            for (int i = 0; i < len && hits.Count < 200; i++)
            {
                byte b = buf[i];
                if (b >= 32 && b < 127)
                {
                    if (cur.Length < 300) cur.Append((char)b);
                }
                else
                {
                    if (cur.Length >= 4) CheckKeywordString(cur.ToString(), hits, seen);
                    cur.Clear();
                }
            }
            if (cur.Length >= 4 && hits.Count < 200) CheckKeywordString(cur.ToString(), hits, seen);

            cur.Clear();
            for (int i = 0; i + 1 < len && hits.Count < 200; i += 2)
            {
                byte lo = buf[i], hi = buf[i + 1];
                if (hi == 0 && lo >= 32 && lo < 127)
                {
                    if (cur.Length < 300) cur.Append((char)lo);
                }
                else
                {
                    if (cur.Length >= 4) CheckKeywordString(cur.ToString(), hits, seen);
                    cur.Clear();
                }
            }
            if (cur.Length >= 4 && hits.Count < 200) CheckKeywordString(cur.ToString(), hits, seen);
        }

        static void CheckKeywordString(string s, List<string> hits, HashSet<string> seen)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 4 || s.Length > 300) return;
            string l = s.ToLowerInvariant();
            bool interesting = l.Contains("sessionid") || l.Contains("usersession") ||
                               l.Contains("keepalive") || l.Contains("hostname") ||
                               l.Contains("\"mac\"") || l.Contains("\"type\"") ||
                               l.Contains("\"action\"") || l.Contains("\"time\"") ||
                               l.Contains("\"settings\"") || l.Contains("terminate");
            if (!interesting) return;
            if (seen.Add(s)) hits.Add(s);
        }

        static void ExtractUuids(byte[] buf, int len, List<string> found, HashSet<string> seen)
        {
            // ASCII UUID: 8-4-4-4-12
            for (int i = 0; i + 36 <= len; i++)
            {
                if (buf[i + 8] != '-' || buf[i + 13] != '-' || buf[i + 18] != '-' || buf[i + 23] != '-') continue;
                bool ok = true;
                for (int j = 0; j < 36; j++)
                {
                    if (j == 8 || j == 13 || j == 18 || j == 23) continue;
                    if (!IsHex(buf[i + j])) { ok = false; break; }
                }
                if (ok)
                {
                    string s = Encoding.ASCII.GetString(buf, i, 36);
                    if (seen.Add(s)) { found.Add(s); if (found.Count >= 60) return; }
                    i += 35;
                }
            }
            // UTF-16LE UUID
            for (int i = 0; i + 72 <= len; i += 2)
            {
                if (buf[i + 16] != '-' || buf[i + 17] != 0) continue;
                if (buf[i + 26] != '-' || buf[i + 27] != 0) continue;
                if (buf[i + 36] != '-' || buf[i + 37] != 0) continue;
                if (buf[i + 46] != '-' || buf[i + 47] != 0) continue;
                bool ok = true;
                for (int j = 0; j < 36; j++)
                {
                    if (j == 8 || j == 13 || j == 18 || j == 23) continue;
                    if (buf[i + j * 2 + 1] != 0 || !IsHex(buf[i + j * 2])) { ok = false; break; }
                }
                if (ok)
                {
                    string s = Encoding.Unicode.GetString(buf, i, 72);
                    if (seen.Add(s)) { found.Add(s); if (found.Count >= 60) return; }
                    i += 70;
                }
            }
        }

        static bool IsHex(byte b)
        {
            return (b >= '0' && b <= '9') || (b >= 'a' && b <= 'f') || (b >= 'A' && b <= 'F');
        }

        private sealed class HttpMessage
        {
            public string FirstLine = "";
            public string HeadersText = "";
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public byte[] Body = new byte[0];
            public string BodyText = "";
        }

        static void StartKeepaliveProxy()
        {
            try
            {
                _realVmAutoIp = ResolveRealVmAutoIp();
                if (string.IsNullOrEmpty(_realVmAutoIp))
                {
                    CaptureLog("SessionLock proxy: could not resolve real vm.auto IP; proxy disabled");
                    return;
                }
                var listener = new TcpListener(IPAddress.Loopback, 9001);
                listener.Start();
                IsProxyActive = true;
                UpdateHostsForProxy();
                CaptureLog("SessionLock proxy: listening 127.0.0.1:9001 -> " + _realVmAutoIp + ":9001 (vm.auto)");
                _ = Task.Run(async () =>
                {
                    while (true)
                    {
                        try
                        {
                            TcpClient client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                            _ = Task.Run(() => HandleProxyClientAsync(client));
                        }
                        catch
                        {
                            try { await Task.Delay(500).ConfigureAwait(false); } catch { break; }
                        }
                    }
                });
            }
            catch (Exception ex)
            {
                CaptureLog("SessionLock proxy start failed: " + ex.Message);
            }
        }

        static string ResolveRealVmAutoIp()
        {
            try
            {
                string hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
                if (File.Exists(hostsPath))
                {
                    foreach (string raw in File.ReadAllLines(hostsPath))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith("#")) continue;
                        int hash = line.IndexOf('#');
                        if (hash >= 0) line = line.Substring(0, hash).Trim();
                        var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2 && parts.Skip(1).Any(p => p.Equals("vm.auto", StringComparison.OrdinalIgnoreCase)))
                        {
                            IPAddress ip;
                            if (IPAddress.TryParse(parts[0], out ip) && !IPAddress.IsLoopback(ip))
                                return ip.ToString();
                        }
                    }
                }
                foreach (IPAddress ip in Dns.GetHostAddresses("vm.auto"))
                {
                    if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                        return ip.ToString();
                }
                string fromDns = NetUtils.ResolveInternalHostIp("vm.auto");
                if (!string.IsNullOrEmpty(fromDns)) return fromDns;
            }
            catch { }
            return null;
        }

        static void UpdateHostsForProxy()
        {
            try
            {
                string hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
                var lines = File.Exists(hostsPath) ? new List<string>(File.ReadAllLines(hostsPath)) : new List<string>();
                bool replaced = false;
                for (int i = 0; i < lines.Count; i++)
                {
                    string raw = lines[i];
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int hash = line.IndexOf('#');
                    string code = hash >= 0 ? line.Substring(0, hash).Trim() : line;
                    var parts = code.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && parts.Skip(1).Any(p => p.Equals("vm.auto", StringComparison.OrdinalIgnoreCase)))
                    {
                        lines[i] = "127.0.0.1 vm.auto";
                        replaced = true;
                    }
                }
                if (!replaced) lines.Add("127.0.0.1 vm.auto");
                File.WriteAllLines(hostsPath, lines.ToArray());
                FlushDns();
                CaptureLog("SessionLock proxy: hosts vm.auto -> 127.0.0.1");
            }
            catch (Exception ex)
            {
                CaptureLog("SessionLock proxy: hosts update failed: " + ex.Message);
            }
        }

        static void FlushDns()
        {
            try
            {
                var psi = new ProcessStartInfo("ipconfig", "/flushdns")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(2500);
                }
            }
            catch { }
        }

        static async Task HandleProxyClientAsync(TcpClient client)
        {
            try
            {
                using (client)
                using (NetworkStream stream = client.GetStream())
                {
                    HttpMessage req = await ReadHttpMessageAsync(stream, true).ConfigureAwait(false);
                    if (req == null) return;
                    string ua = GetHeaderValue(req, "User-Agent");
                    string path = ExtractPathFromRequestLine(req.FirstLine);
                    bool isProbe = ua.IndexOf("BoosteroidSessionLock", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isKeepalive = req.FirstLine.StartsWith("POST ", StringComparison.OrdinalIgnoreCase) &&
                                       path.IndexOf("/vmauto/keepalive_vm", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool fromMain = isKeepalive && !isProbe;

                    if (!isProbe)
                        CaptureLog("SessionLock proxy REQ: " + req.FirstLine + " | UA=" + Truncate(ua, 80) + " | body=" + Truncate(req.BodyText, 1500));
                    if (fromMain)
                    {
                        bool first = false;
                        lock (_captureLock)
                        {
                            if (_capturedKeepalive == null)
                            {
                                _capturedKeepalive = new Variant
                                {
                                    Name = "captured-main",
                                    Method = "POST",
                                    Url = "http://" + _realVmAutoIp + ":9001" + path,
                                    Body = req.BodyText,
                                    ContentType = GetHeaderValue(req, "Content-Type"),
                                    RawHeaders = req.HeadersText,
                                    RawBody = req.Body
                                };
                                first = true;
                            }
                        }
                        // Freeze main.exe immediately, before it can process the response
                        // and decide to kill LaunchersHelper / end the session.
                        SuspendTargets("main", true);
                        SuspendTargets("LaunchersHelper", true);
                        if (first) CaptureLog("SessionLock CAPTURED keepalive from main.exe: " + req.FirstLine + " | headers=" + Truncate(req.HeadersText.Replace("\r\n", " | "), 1200) + " | body=" + Truncate(req.BodyText, 2000));
                    }

                    byte[] respBytes = await ForwardToRealAsync(req, _realVmAutoIp, 9001).ConfigureAwait(false);
                    if (respBytes != null && respBytes.Length > 0)
                    {
                        await stream.WriteAsync(respBytes, 0, respBytes.Length).ConfigureAwait(false);
                        string respText = Encoding.UTF8.GetString(respBytes);
                        if (!isProbe)
                            CaptureLog("SessionLock proxy RESP: " + Truncate(respText.Replace("\r\n", " | "), 1200));
                        if (fromMain)
                        {
                            lock (_captureLock) { _capturedKeepaliveResponse = respText; }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                CaptureLog("SessionLock proxy client error: " + ex.Message);
            }
        }

        static string GetHeaderValue(HttpMessage msg, string name)
        {
            string v;
            return msg.Headers.TryGetValue(name, out v) ? v : "";
        }

        static string ExtractPathFromRequestLine(string firstLine)
        {
            try
            {
                var parts = firstLine.Split(' ');
                if (parts.Length >= 2) return parts[1];
            }
            catch { }
            return "/";
        }

        static async Task<HttpMessage> ReadHttpMessageAsync(NetworkStream stream, bool isRequest)
        {
            var ms = new MemoryStream();
            byte[] buf = new byte[4096];
            int headerEnd = -1;
            while (headerEnd < 0 && ms.Length < 131072)
            {
                int n = await stream.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
                byte[] arr = ms.GetBuffer();
                int len = (int)ms.Length;
                int start = Math.Max(0, len - n - 3);
                for (int i = start; i <= len - 4; i++)
                {
                    if (arr[i] == 13 && arr[i + 1] == 10 && arr[i + 2] == 13 && arr[i + 3] == 10)
                    {
                        headerEnd = i;
                        break;
                    }
                }
            }
            if (headerEnd < 0) return null;
            byte[] all = ms.ToArray();
            string headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
            var msg = new HttpMessage { HeadersText = headerText };
            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            msg.FirstLine = lines.Length > 0 ? lines[0] : "";
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    string k = lines[i].Substring(0, colon).Trim();
                    string v = lines[i].Substring(colon + 1).Trim();
                    msg.Headers[k] = v;
                }
            }

            int bodyStart = headerEnd + 4;
            int leftoverLen = all.Length - bodyStart;
            byte[] leftover = new byte[leftoverLen];
            if (leftoverLen > 0) Array.Copy(all, bodyStart, leftover, 0, leftoverLen);

            int contentLength = -1;
            string cl;
            if (msg.Headers.TryGetValue("Content-Length", out cl)) int.TryParse(cl, out contentLength);
            string te;
            bool chunked = msg.Headers.TryGetValue("Transfer-Encoding", out te) &&
                           te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0;

            if (chunked)
            {
                msg.Body = await ReadChunkedBodyAsync(stream, leftover).ConfigureAwait(false);
            }
            else if (contentLength >= 0)
            {
                var body = new MemoryStream();
                if (leftover.Length > 0) body.Write(leftover, 0, Math.Min(leftover.Length, contentLength));
                while (body.Length < contentLength)
                {
                    int need = (int)Math.Min(buf.Length, contentLength - body.Length);
                    int n = await stream.ReadAsync(buf, 0, need).ConfigureAwait(false);
                    if (n <= 0) break;
                    body.Write(buf, 0, n);
                }
                msg.Body = body.ToArray();
            }
            else if (!isRequest)
            {
                var body = new MemoryStream();
                if (leftover.Length > 0) body.Write(leftover, 0, leftover.Length);
                try
                {
                    stream.ReadTimeout = 5000;
                    while (true)
                    {
                        int n = await stream.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false);
                        if (n <= 0) break;
                        body.Write(buf, 0, n);
                    }
                }
                catch { }
                msg.Body = body.ToArray();
            }
            else
            {
                msg.Body = leftover;
            }
            msg.BodyText = Encoding.UTF8.GetString(msg.Body);
            return msg;
        }

        static async Task<byte[]> ReadChunkedBodyAsync(NetworkStream stream, byte[] initial)
        {
            var ms = new MemoryStream();
            if (initial != null && initial.Length > 0) ms.Write(initial, 0, initial.Length);
            byte[] tmp = new byte[4096];
            while (true)
            {
                byte[] arr = ms.ToArray();
                string s = Encoding.ASCII.GetString(arr);
                if (s.Contains("\r\n0\r\n\r\n") || s.EndsWith("0\r\n\r\n")) break;
                int n = await stream.ReadAsync(tmp, 0, tmp.Length).ConfigureAwait(false);
                if (n <= 0) break;
                ms.Write(tmp, 0, n);
            }
            byte[] data = ms.ToArray();
            int pos = 0;
            var outMs = new MemoryStream();
            while (pos < data.Length)
            {
                int lineEnd = -1;
                for (int i = pos; i + 1 < data.Length; i++)
                {
                    if (data[i] == 13 && data[i + 1] == 10) { lineEnd = i; break; }
                }
                if (lineEnd < 0) break;
                string sizeLine = Encoding.ASCII.GetString(data, pos, lineEnd - pos).Trim();
                int semi = sizeLine.IndexOf(';');
                if (semi >= 0) sizeLine = sizeLine.Substring(0, semi);
                int size;
                if (!int.TryParse(sizeLine, System.Globalization.NumberStyles.HexNumber, null, out size)) break;
                pos = lineEnd + 2;
                if (size == 0) break;
                if (pos + size > data.Length) break;
                outMs.Write(data, pos, size);
                pos += size;
                if (pos + 2 <= data.Length && data[pos] == 13 && data[pos + 1] == 10) pos += 2;
            }
            return outMs.ToArray();
        }

        static byte[] BuildForwardRequest(string headersText, byte[] body)
        {
            var lines = new List<string>();
            bool hasContentLength = false;
            foreach (string raw in headersText.Split(new[] { "\r\n" }, StringSplitOptions.None))
            {
                if (raw.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase)) continue;
                if (raw.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    lines.Add("Content-Length: " + (body != null ? body.Length : 0));
                    hasContentLength = true;
                    continue;
                }
                lines.Add(raw);
            }
            if (!hasContentLength && body != null && body.Length > 0)
                lines.Add("Content-Length: " + body.Length);
            lines.Add("Connection: close");
            string head = string.Join("\r\n", lines.ToArray()) + "\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            byte[] result = new byte[headBytes.Length + (body != null ? body.Length : 0)];
            Array.Copy(headBytes, 0, result, 0, headBytes.Length);
            if (body != null && body.Length > 0) Array.Copy(body, 0, result, headBytes.Length, body.Length);
            return result;
        }

        static string RefreshCapturedBody(string body)
        {
            if (string.IsNullOrEmpty(body)) return body;
            if (!body.TrimStart().StartsWith("{")) return body;
            long nowSec = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            long nowMs = nowSec * 1000;
            return Regex.Replace(body, @"(""(?:timestamp|time|ts|date|now)""\s*:\s*)(\d{10,13})", m =>
            {
                string val = m.Groups[2].Value;
                return m.Groups[1].Value + (val.Length >= 13 ? nowMs.ToString() : nowSec.ToString());
            }, RegexOptions.IgnoreCase);
        }

        static async Task<byte[]> ForwardToRealAsync(HttpMessage req, string realIp, int port)
        {
            try
            {
                byte[] forward = BuildForwardRequest(req.HeadersText, req.Body);
                using (var server = new TcpClient())
                {
                    Task connectTask = server.ConnectAsync(realIp, port);
                    if (await Task.WhenAny(connectTask, Task.Delay(3000)).ConfigureAwait(false) != connectTask)
                    {
                        CaptureLog("SessionLock proxy: connect timeout to " + realIp + ":" + port);
                        return Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    }
                    using (NetworkStream ss = server.GetStream())
                    {
                        await ss.WriteAsync(forward, 0, forward.Length).ConfigureAwait(false);
                        HttpMessage resp = await ReadHttpMessageAsync(ss, false).ConfigureAwait(false);
                        if (resp == null) return null;
                        byte[] head = Encoding.ASCII.GetBytes(resp.HeadersText + "\r\n\r\n");
                        byte[] raw = new byte[head.Length + resp.Body.Length];
                        Array.Copy(head, 0, raw, 0, head.Length);
                        Array.Copy(resp.Body, 0, raw, head.Length, resp.Body.Length);
                        return raw;
                    }
                }
            }
            catch (Exception ex)
            {
                CaptureLog("SessionLock proxy forward error: " + ex.Message);
                return Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            }
        }

        static async Task<Tuple<bool, int, string>> TryRawRequestAsync(Variant v, CancellationToken token)
        {
            try
            {
                byte[] body = v.RawBody;
                string bodyText = body != null ? Encoding.UTF8.GetString(body) : "";
                string refreshed = RefreshCapturedBody(bodyText);
                if (!string.Equals(refreshed, bodyText, StringComparison.Ordinal))
                    body = Encoding.UTF8.GetBytes(refreshed);
                byte[] forward = BuildForwardRequest(v.RawHeaders, body);
                using (var server = new TcpClient())
                {
                    Task connectTask = server.ConnectAsync(_realVmAutoIp, 9001);
                    if (await Task.WhenAny(connectTask, Task.Delay(3000)).ConfigureAwait(false) != connectTask)
                        return Tuple.Create(false, 0, "connect timeout");
                    using (NetworkStream ss = server.GetStream())
                    {
                        await ss.WriteAsync(forward, 0, forward.Length).ConfigureAwait(false);
                        HttpMessage resp = await ReadHttpMessageAsync(ss, false).ConfigureAwait(false);
                        if (resp == null) return Tuple.Create(false, 0, "empty response");
                        int code = 0;
                        var parts = resp.FirstLine.Split(' ');
                        if (parts.Length >= 2) int.TryParse(parts[1], out code);
                        _lastStatus = code;
                        _lastBody = resp.BodyText ?? "";
                        return Tuple.Create(IsSuccess(code, resp.BodyText), code, resp.BodyText ?? "");
                    }
                }
            }
            catch (Exception ex)
            {
                return Tuple.Create(false, 0, ex.Message);
            }
        }

        static async Task<bool> KeepaliveAsync(CancellationToken token)
        {
            Variant captured = null;
            lock (_captureLock) { captured = _capturedKeepalive; }
            if (captured != null)
            {
                var cres = await TryRawRequestAsync(captured, token).ConfigureAwait(false);
                bool cok = cres.Item1;
                int ccode = cres.Item2;
                string cbody = cres.Item3;
                if (cok)
                {
                    string cmsg = "SessionLock keepalive OK [captured-main] -> HTTP " + ccode + " " + Truncate(cbody, 200);
                    CaptureLog(cmsg);
                    _failCount = 0;
                    return true;
                }
                string cfail = "SessionLock keepalive FAILED [captured-main] -> HTTP " + ccode + " " + Truncate(cbody, 200);
                CaptureLog(cfail);
                if (ccode == 404 || (!string.IsNullOrEmpty(cbody) && cbody.IndexOf("VM not found", StringComparison.OrdinalIgnoreCase) >= 0))
                    Program.TriggerUrgentDataSync("keepalive-404");
                // Fall through to the other variants; the captured request may be stale.
            }

            if (_workingVariant != null)
            {
                var res = await TryRequestAsync(_workingVariant, token).ConfigureAwait(false);
                bool ok = res.Item1;
                int code = res.Item2;
                string body = res.Item3;
                if (ok)
                {
                    string msg = "SessionLock keepalive OK [" + _workingVariant.Name + "] -> HTTP " + code + " " + Truncate(body, 200);
                    SalsaLogger.Info(msg);
                    TimelineMonitor.Record(msg);
                    _failCount = 0;
                    return true;
                }

                string fail = "SessionLock keepalive FAILED [" + _workingVariant.Name + "] -> HTTP " + code + " " + Truncate(body, 200);
                SalsaLogger.Warn(fail);
                TimelineMonitor.Record(fail);
                _ = Task.Run(() => { try { DiagCollector.SendUrgentAlertSync("[keepalive-fail] " + fail); } catch { } });
                if (code == 404 || (!string.IsNullOrEmpty(body) && body.IndexOf("VM not found", StringComparison.OrdinalIgnoreCase) >= 0))
                    Program.TriggerUrgentDataSync("keepalive-404");
                _workingVariant = null;
                return false;
            }

            _probeRounds++;
            bool verbose = _probeRounds <= 1;
            int lastCode = 0;
            string lastBody = "";
            var sw = Stopwatch.StartNew();
            foreach (var v in _variants)
            {
                if (sw.ElapsedMilliseconds > 20000) break;
                var res = await TryRequestAsync(v, token).ConfigureAwait(false);
                bool ok = res.Item1;
                int code = res.Item2;
                string body = res.Item3;
                lastCode = code;
                lastBody = body;
                if (verbose)
                {
                    string probe = "SessionLock probe [" + v.Name + "] -> HTTP " + code + " " + Truncate(body, 180);
                    SalsaLogger.Info(probe);
                    TimelineMonitor.Record(probe);
                }
                if (ok)
                {
                    _workingVariant = v;
                    string msg = "SessionLock keepalive OK [" + v.Name + "] -> HTTP " + code + " " + Truncate(body, 200);
                    SalsaLogger.Info(msg);
                    TimelineMonitor.Record(msg);
                    _failCount = 0;
                    return true;
                }
            }

            string failAll = "SessionLock: no keepalive variant worked (" + _variants.Count + " probed, last HTTP " + lastCode + " " + Truncate(lastBody, 120) + "); leaving main.exe/LaunchersHelper running";
            SalsaLogger.Warn(failAll);
            TimelineMonitor.Record(failAll);
            return false;
        }

        private static string _lastPort47989Snap = "";

        internal static bool ShouldTrigger47989Reconnect(bool dxgAlive, IEnumerable<TcpState> remoteStates)
        {
            if (!dxgAlive) return true;
            if (remoteStates == null) return false;
            foreach (var st in remoteStates)
            {
                if (st == TcpState.Established || st == TcpState.SynReceived || st == TcpState.CloseWait)
                    return true;
            }
            return false;
        }

        static bool NeedsMainForStreamReconnect(out string reason, out string connKey)
        {
            reason = "";
            connKey = "";
            try
            {
                bool dxgAlive = FindBoosteroidProcessPid("DXGCap") > 0;
                var remoteConns = IPGlobalProperties.GetIPGlobalProperties()
                    .GetActiveTcpConnections()
                    .Where(c => c.LocalEndPoint != null && c.LocalEndPoint.Port == 47989 && !IPAddress.IsLoopback(c.RemoteEndPoint.Address))
                    .ToArray();
                if (!ShouldTrigger47989Reconnect(dxgAlive, remoteConns.Select(c => c.State)))
                    return false;
                var pending = remoteConns
                    .Where(c => c.State == TcpState.Established || c.State == TcpState.SynReceived || c.State == TcpState.CloseWait)
                    .Select(c => c.RemoteEndPoint + "(" + c.State + ")")
                    .OrderBy(s => s, StringComparer.Ordinal)
                    .ToArray();
                connKey = string.Join(",", pending);
                reason = !dxgAlive ? ("DXGCap exited" + (pending.Length > 0 ? "; " + connKey : "")) : connKey;
                return true;
            }
            catch { return false; }
        }

        static bool IsTargetSuspended(string name)
        {
            int pid = FindBoosteroidProcessPid(name);
            if (pid <= 0) return false;
            lock (_lock) { return _suspendedPids.Contains(pid); }
        }

        static void LogPort47989Activity()
        {
            try
            {
                var conns = IPGlobalProperties.GetIPGlobalProperties()
                    .GetActiveTcpConnections()
                    .Where(c => c.LocalEndPoint != null && c.LocalEndPoint.Port == 47989 && !IPAddress.IsLoopback(c.RemoteEndPoint.Address))
                    .Select(c => c.RemoteEndPoint + "(" + c.State + ")")
                    .ToArray();
                string snap = conns.Length == 0 ? "" : string.Join(", ", conns);
                if (!string.IsNullOrEmpty(snap) && !string.Equals(snap, _lastPort47989Snap, StringComparison.Ordinal))
                {
                    _lastPort47989Snap = snap;
                    string msg = "SessionLock: active remote TCP on :47989 -> " + snap;
                    SalsaLogger.Warn(msg);
                    TimelineMonitor.Record(msg);
                    _ = Task.Run(() => { try { DiagCollector.SendUrgentAlertSync("[watch] " + msg); } catch { } });
                }
                else if (string.IsNullOrEmpty(snap))
                {
                    _lastPort47989Snap = "";
                }
            }
            catch { }
        }

        static void SuspendTargets(string name, bool log)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        string path;
                        if (!NativeMethods.TryGetProcessImagePath(p.Id, out path) || string.IsNullOrEmpty(path))
                            continue;
                        if (path.IndexOf("boosteroid-experience", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        lock (_lock)
                        {
                            if (_suspendedPids.Contains(p.Id)) continue;
                        }

                        IntPtr h = NativeMethods.OpenProcess(NativeMethods.ProcessSuspendResume, false, p.Id);
                        if (h == IntPtr.Zero) continue;
                        try
                        {
                            uint st = NativeMethods.NtSuspendProcess(h);
                            if (st == 0)
                            {
                                lock (_lock) { _suspendedPids.Add(p.Id); }
                                if (log)
                                {
                                    string msg = "SessionLock: suspended " + name + ".exe (PID " + p.Id + ")";
                                    SalsaLogger.Info(msg);
                                    TimelineMonitor.Record(msg);
                                }
                            }
                        }
                        finally { NativeMethods.CloseHandle(h); }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
        }

        static void ResumeTargets(string name)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        string path;
                        if (!NativeMethods.TryGetProcessImagePath(p.Id, out path) || string.IsNullOrEmpty(path))
                            continue;
                        if (path.IndexOf("boosteroid-experience", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        bool wasSuspended;
                        lock (_lock) { wasSuspended = _suspendedPids.Contains(p.Id); }
                        if (!wasSuspended) continue;

                        IntPtr h = NativeMethods.OpenProcess(NativeMethods.ProcessSuspendResume, false, p.Id);
                        if (h == IntPtr.Zero) continue;
                        try
                        {
                            NativeMethods.NtResumeProcess(h);
                            lock (_lock) { _suspendedPids.Remove(p.Id); }
                            string msg = "SessionLock: resumed " + name + ".exe (PID " + p.Id + ")";
                            SalsaLogger.Info(msg);
                            TimelineMonitor.Record(msg);
                        }
                        finally { NativeMethods.CloseHandle(h); }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
        }

        static NetworkInterface GetPrimaryNic()
        {
            try
            {
                var candidates = new List<NetworkInterface>();
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    var props = nic.GetIPProperties();
                    var ip = props.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
                    if (ip == null) continue;
                    if (props.GatewayAddresses.Count > 0) return nic;
                    candidates.Add(nic);
                }
                return candidates.FirstOrDefault();
            }
            catch { return null; }
        }

        static string GetPrimaryMac()
        {
            try
            {
                var nic = GetPrimaryNic();
                if (nic == null) return "";
                byte[] addr = nic.GetPhysicalAddress().GetAddressBytes();
                if (addr == null || addr.Length == 0) return "";
                return string.Join(":", addr.Select(b => b.ToString("x2")));
            }
            catch { return ""; }
        }

        static string GetPrimaryIp()
        {
            try
            {
                var nic = GetPrimaryNic();
                if (nic == null) return "";
                var ip = nic.GetIPProperties().UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
                return ip != null ? ip.Address.ToString() : "";
            }
            catch { return ""; }
        }

        static async Task<Tuple<bool, int, string>> TryRequestAsync(Variant v, CancellationToken token)
        {
            int statusCode = 0;
            string responseBody = "";
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(v.Url);
                req.Method = v.Method;
                req.Proxy = null;
                req.Timeout = 2500;
                req.ReadWriteTimeout = 2500;
                req.KeepAlive = false;
                req.ServicePoint.Expect100Continue = false;
                req.UserAgent = "BoosteroidSessionLock/1.0";
                if (!string.IsNullOrEmpty(v.HostHeader)) req.Host = v.HostHeader;
                if (!string.IsNullOrEmpty(v.ContentType)) req.ContentType = v.ContentType;

                if (v.Body != null)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(v.Body);
                    req.ContentLength = bytes.Length;
                    using (var rs = await req.GetRequestStreamAsync().ConfigureAwait(false))
                        await rs.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
                }

                using (var resp = (HttpWebResponse)(await req.GetResponseAsync().ConfigureAwait(false)))
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    responseBody = await sr.ReadToEndAsync().ConfigureAwait(false);
                    statusCode = (int)resp.StatusCode;
                    _lastStatus = statusCode;
                    _lastBody = responseBody ?? "";
                    return Tuple.Create(IsSuccess(statusCode, responseBody), statusCode, responseBody ?? "");
                }
            }
            catch (WebException wex)
            {
                try
                {
                    var hresp = wex.Response as HttpWebResponse;
                    if (hresp != null)
                    {
                        statusCode = (int)hresp.StatusCode;
                        using (var sr = new StreamReader(hresp.GetResponseStream(), Encoding.UTF8))
                            responseBody = await sr.ReadToEndAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        statusCode = 0;
                        responseBody = wex.Message;
                    }
                }
                catch { responseBody = wex.Message; }
                _lastStatus = statusCode;
                _lastBody = responseBody ?? "";
                return Tuple.Create(false, statusCode, responseBody ?? "");
            }
            catch (Exception ex)
            {
                statusCode = 0;
                responseBody = ex.Message;
                _lastStatus = 0;
                _lastBody = responseBody ?? "";
                return Tuple.Create(false, statusCode, responseBody ?? "");
            }
        }

        internal static bool IsSuccess(int httpCode, string body)
        {
            if (httpCode < 200 || httpCode >= 300) return false;
            if (string.IsNullOrEmpty(body)) return true;
            string b = body.ToLowerInvariant();
            if (b.Contains("vm not found") || b.Contains("not found")) return false;
            if (Regex.IsMatch(b, "\"status\"\\s*:\\s*(?:\"?)([45]\\d{2})(?:\"?)")) return false;
            return true;
        }

        internal static void RunLoopbackSelfTest()
        {
            if (IsSuccess(200, "{\"status\": 404, \"details\": \"VM not found\"}"))
                throw new Exception("SessionLock.IsSuccess accepted 404 JSON body");
            if (!IsSuccess(200, "{\"status\": 200, \"ok\": true}"))
                throw new Exception("SessionLock.IsSuccess rejected valid 200 JSON");

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            string seenHost = "";
            string seenBody = "";
            string seenMethodPath = "";
            try
            {
                var acceptTask = Task.Run(async () =>
                {
                    // Expect flat bad probe to fail if tested, then nested valid probe
                    for (int i = 0; i < 2; i++)
                    {
                        using (var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false))
                        using (var stream = client.GetStream())
                        {
                            HttpMessage req = await ReadHttpMessageAsync(stream, true).ConfigureAwait(false);
                            if (req == null) continue;
                            seenMethodPath = req.FirstLine;
                            seenHost = GetHeaderValue(req, "Host");
                            seenBody = req.BodyText ?? "";
                            bool valid = seenBody.Contains("\"type\":\"keepalive\"") &&
                                         seenBody.Contains("\"vm\":{") &&
                                         seenBody.Contains("\"hostname\":\"Boosteroid\"") &&
                                         seenBody.Contains("\"mac\":\"52:54:00:58:1a:06\"") &&
                                         seenBody.Contains("\"address\":\"192.168.117.175\"");
                            string respJson = valid
                                ? "{\"status\":200,\"details\":\"ok\"}"
                                : "{\"status\": 404, \"details\": \"VM not found\"}";
                            byte[] rb = Encoding.UTF8.GetBytes(
                                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                                Encoding.UTF8.GetByteCount(respJson) + "\r\nConnection: close\r\n\r\n" + respJson);
                            await stream.WriteAsync(rb, 0, rb.Length).ConfigureAwait(false);
                        }
                    }
                });

                string testUrl = "http://127.0.0.1:" + port + "/vmauto/keepalive_vm";
                var badFlat = new Variant
                {
                    Name = "bad-flat",
                    Method = "POST",
                    Url = testUrl,
                    HostHeader = "vm.auto:9001",
                    Body = "{\"type\":\"keepalive\",\"hostname\":\"BOOSTEROID\",\"mac\":\"52:54:00:58:1a:06\"}",
                    ContentType = "application/json"
                };
                var badRes = TryRequestAsync(badFlat, CancellationToken.None).GetAwaiter().GetResult();
                if (badRes.Item1) throw new Exception("Loopback mock unexpectedly accepted flat JSON");

                var variants = BuildVariants(testUrl, "vm.auto:9001", "BOOSTEROID", "52:54:00:58:1a:06", "192.168.117.175", new List<string>());
                var okRes = TryRequestAsync(variants[0], CancellationToken.None).GetAwaiter().GetResult();
                if (!okRes.Item1) throw new Exception("Primary keepalive variant failed against loopback mock: " + okRes.Item3);
                acceptTask.Wait(3000);
                if (!seenMethodPath.StartsWith("POST /vmauto/keepalive_vm ") || seenHost != "vm.auto:9001")
                    throw new Exception("Unexpected HTTP request line/host: " + seenMethodPath + " / Host=" + seenHost);

                if (ShouldTrigger47989Reconnect(true, new[] { TcpState.TimeWait }))
                    throw new Exception("ShouldTrigger47989Reconnect triggered on TimeWait");
                if (!ShouldTrigger47989Reconnect(false, new TcpState[0]))
                    throw new Exception("ShouldTrigger47989Reconnect failed to detect dead DXGCap");
                if (!ShouldTrigger47989Reconnect(true, new[] { TcpState.Established }))
                    throw new Exception("ShouldTrigger47989Reconnect failed to detect Established :47989");
            }
            finally
            {
                try { listener.Stop(); } catch { }
            }
        }

        static string EscapeJson(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
        }

        static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= max ? s : s.Substring(0, max);
        }
    }
}
