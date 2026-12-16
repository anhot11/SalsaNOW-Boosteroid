using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace SalsaNOW
{
    internal static class NetUtils
    {
        private static readonly ConcurrentDictionary<string, string> DohCache =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly object DnsLock = new object();
        private static bool _dnsChecked = false;

        private const string BrowserUa =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        public static WebClient CreateWebClient()
        {
            var wc = new WebClient();
            wc.Headers.Add("User-Agent", BrowserUa);
            wc.Headers.Add("Cache-Control", "no-cache");
            wc.Headers.Add("Pragma", "no-cache");
            return wc;
        }

        public static bool IsBlackholeIp(IPAddress ip)
        {
            if (ip == null) return true;
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                if (b[0] == 10 && b[1] == 10 && b[2] == 10 && b[3] == 1) return true; // Boosteroid DNS sinkhole 10.10.10.1
                if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any)) return true;
            }
            return false;
        }

        public static bool IsDnsFiltered(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            IPAddress parsed;
            if (IPAddress.TryParse(host, out parsed)) return false;

            try
            {
                IPAddress[] addrs = Dns.GetHostAddresses(host);
                if (addrs == null || addrs.Length == 0) return true;
                foreach (var a in addrs)
                {
                    if (IsBlackholeIp(a)) return true;
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        public static void EnsureSystemDnsBypassed()
        {
            lock (DnsLock)
            {
                if (_dnsChecked) return;
                _dnsChecked = true;
            }

            try
            {
                bool filtered = IsDnsFiltered("salsanowfiles.work") ||
                                IsDnsFiltered("github.com") ||
                                IsDnsFiltered("waterfox.net");
                if (!filtered)
                {
                    SalsaLogger.Info("System DNS looks clean (salsanowfiles/github/waterfox OK).");
                    return;
                }

                SalsaLogger.Warn("Boosteroid DNS filter detected. Switching active IPv4 adapters to 1.1.1.1 / 8.8.8.8...");
                int updated = 0;

                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    if (!nic.Supports(NetworkInterfaceComponent.IPv4)) continue;

                    string name = nic.Name;
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    string quoted = name.Replace("\"", "");
                    if (RunQuiet("netsh.exe", "interface ipv4 set dns name=\"" + quoted + "\" static 1.1.1.1 primary") == 0)
                    {
                        RunQuiet("netsh.exe", "interface ipv4 add dns name=\"" + quoted + "\" 8.8.8.8 index=2");
                        SalsaLogger.Info("Set DNS 1.1.1.1 / 8.8.8.8 on adapter: " + name);
                        updated++;
                    }
                }

                if (updated > 0)
                {
                    RunQuiet("ipconfig.exe", "/flushdns");
                    SalsaLogger.Info("Flushed Windows DNS cache.");
                }
                else
                {
                    SalsaLogger.Warn("Could not update Windows adapter DNS; DoH direct-IP fallback will still be used.");
                }
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("EnsureSystemDnsBypassed warning: " + ex.Message);
            }
        }

        private static int RunQuiet(string exe, string args)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) return -1;
                    if (!p.WaitForExit(10000)) return -1;
                    return p.ExitCode;
                }
            }
            catch
            {
                return -1;
            }
        }

        public static string ResolveViaDoh(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return null;
            IPAddress parsed;
            if (IPAddress.TryParse(host, out parsed)) return host;

            string cached;
            if (DohCache.TryGetValue(host, out cached)) return cached;

            string[] endpoints = new[]
            {
                "https://1.1.1.1/dns-query?name=" + Uri.EscapeDataString(host) + "&type=A",
                "https://8.8.8.8/resolve?name=" + Uri.EscapeDataString(host) + "&type=A"
            };

            foreach (string ep in endpoints)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(ep);
                    req.Method = "GET";
                    req.Accept = "application/dns-json";
                    req.UserAgent = BrowserUa;
                    req.Timeout = 5000;
                    req.ReadWriteTimeout = 5000;

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream()))
                    {
                        string json = sr.ReadToEnd();
                        JObject obj = JObject.Parse(json);
                        JArray answers = obj["Answer"] as JArray;
                        if (answers != null)
                        {
                            foreach (JToken ans in answers)
                            {
                                int type = ans["type"] != null ? ans["type"].Value<int>() : 0;
                                string data = ans["data"] != null ? ans["data"].Value<string>() : null;
                                IPAddress ip;
                                if (type == 1 && !string.IsNullOrWhiteSpace(data) &&
                                    IPAddress.TryParse(data.Trim(), out ip) &&
                                    ip.AddressFamily == AddressFamily.InterNetwork &&
                                    !IsBlackholeIp(ip))
                                {
                                    string ipStr = ip.ToString();
                                    DohCache[host] = ipStr;
                                    return ipStr;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    SalsaLogger.Warn("DoH lookup failed (" + ep + "): " + ex.Message);
                }
            }

            return null;
        }

        public static async Task<string> DownloadStringAsync(string url, int timeoutMs = 15000)
        {
            using (var ms = new MemoryStream())
            {
                await DownloadToStreamAsync(url, ms, timeoutMs).ConfigureAwait(false);
                ms.Position = 0;
                using (var sr = new StreamReader(ms))
                {
                    return sr.ReadToEnd();
                }
            }
        }

        public static async Task DownloadFileAsync(string url, string destinationPath, int timeoutMs = 60000)
        {
            using (var fs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                await DownloadToStreamAsync(url, fs, timeoutMs).ConfigureAwait(false);
            }
        }

        public static Task<string> UploadPutAsync(string url, string body, int timeoutMs = 12000)
        {
            return UploadTextAsync(url, "PUT", body, timeoutMs);
        }

        public static Task<string> UploadPostAsync(string url, string body, int timeoutMs = 10000)
        {
            return UploadTextAsync(url, "POST", body, timeoutMs);
        }

        public static async Task<string> UploadTextAsync(string url, string method, string body, int timeoutMs = 12000)
        {
            Uri uri = new Uri(url);
            string connectUrl = url;
            string hostHeader = null;

            if (IsDnsFiltered(uri.Host))
            {
                string resolvedIp = ResolveViaDoh(uri.Host);
                if (!string.IsNullOrEmpty(resolvedIp))
                {
                    var ub = new UriBuilder(uri);
                    ub.Host = resolvedIp;
                    connectUrl = ub.Uri.AbsoluteUri;
                    hostHeader = uri.IsDefaultPort ? uri.Host : uri.Authority;
                }
            }

            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(body ?? "");
            var req = (HttpWebRequest)WebRequest.Create(connectUrl);
            req.Method = method;
            req.UserAgent = "curl/8.5.0";
            req.ContentType = "text/plain; charset=utf-8";
            req.ContentLength = bytes.Length;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            if (!string.IsNullOrEmpty(hostHeader))
                req.Host = hostHeader;

            using (var rs = await req.GetRequestStreamAsync().ConfigureAwait(false))
            {
                await rs.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            }

            using (var resp = (HttpWebResponse)(await req.GetResponseAsync().ConfigureAwait(false)))
            using (var sr = new StreamReader(resp.GetResponseStream()))
            {
                return await sr.ReadToEndAsync().ConfigureAwait(false);
            }
        }

        private static async Task DownloadToStreamAsync(string url, Stream destination, int timeoutMs)
        {
            string currentUrl = url;
            for (int hop = 0; hop < 6; hop++)
            {
                Uri uri = new Uri(currentUrl);
                string connectUrl = currentUrl;
                string hostHeader = null;

                if (IsDnsFiltered(uri.Host))
                {
                    string resolvedIp = ResolveViaDoh(uri.Host);
                    if (!string.IsNullOrEmpty(resolvedIp))
                    {
                        var ub = new UriBuilder(uri);
                        ub.Host = resolvedIp;
                        connectUrl = ub.Uri.AbsoluteUri;
                        hostHeader = uri.IsDefaultPort ? uri.Host : uri.Authority;
                        SalsaLogger.Info("DoH bypass: " + uri.Host + " -> " + resolvedIp);
                    }
                }

                var req = (HttpWebRequest)WebRequest.Create(connectUrl);
                req.Method = "GET";
                req.AllowAutoRedirect = false;
                req.UserAgent = BrowserUa;
                req.Headers.Add("Cache-Control", "no-cache");
                req.Headers.Add("Pragma", "no-cache");
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                if (!string.IsNullOrEmpty(hostHeader))
                    req.Host = hostHeader;

                using (var resp = (HttpWebResponse)(await req.GetResponseAsync().ConfigureAwait(false)))
                {
                    int code = (int)resp.StatusCode;
                    if (code >= 300 && code < 400)
                    {
                        string loc = resp.Headers["Location"];
                        if (string.IsNullOrWhiteSpace(loc))
                            throw new WebException("Redirect without Location header.");
                        currentUrl = new Uri(uri, loc).AbsoluteUri;
                        continue;
                    }

                    using (var rs = resp.GetResponseStream())
                    {
                        if (rs != null)
                            await rs.CopyToAsync(destination, 81920).ConfigureAwait(false);
                    }
                    return;
                }
            }

            throw new WebException("Too many redirects for " + url);
        }

        public static string DescribeError(Exception ex)
        {
            var parts = new List<string>();
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                string message = e.Message;
                var web = e as WebException;
                if (web != null)
                {
                    var response = web.Response as HttpWebResponse;
                    if (response != null)
                        message += " (HTTP " + (int)response.StatusCode + " " + response.StatusDescription + ")";
                }
                if (!parts.Contains(message)) parts.Add(message);
            }
            return string.Join(" -> ", parts);
        }
    }
}
