using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

        private sealed class CachedWireResponse
        {
            public byte[] Data;
            public DateTime ExpiresUtc;
        }

        private static readonly ConcurrentDictionary<string, CachedWireResponse> WireCache =
            new ConcurrentDictionary<string, CachedWireResponse>(StringComparer.Ordinal);

        private static readonly object DnsLock = new object();
        private static readonly object UdpSendLock = new object();
        private static bool _dnsChecked = false;
        private static bool _localDnsProxyRunning = false;

        public static bool IsLocalDnsProxyRunning => _localDnsProxyRunning;

        static NetUtils()
        {
            try
            {
                if (ServicePointManager.DefaultConnectionLimit < 32)
                    ServicePointManager.DefaultConnectionLimit = 32;
            }
            catch { }
        }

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

        public static void EnsureSystemDnsBypassed(bool allowLocalProxy = true)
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

                bool udp53Open = CanReachUdpDns("1.1.1.1", 1200);
                if (udp53Open)
                {
                    SalsaLogger.Warn("Boosteroid DNS filter detected (UDP/53 open). Switching IPv4 adapters to 1.1.1.1 / 8.8.8.8...");
                    if (SetActiveAdaptersDns("1.1.1.1", "8.8.8.8") > 0)
                    {
                        RunQuiet("ipconfig.exe", "/flushdns");
                        SalsaLogger.Info("Flushed Windows DNS cache.");
                        return;
                    }
                }
                else
                {
                    SalsaLogger.Warn("Boosteroid DNS filter detected (UDP/53 to 1.1.1.1 blocked).");
                }

                if (allowLocalProxy && StartLocalDohDnsProxy())
                {
                    if (SetActiveAdaptersDns("127.0.0.1", null) > 0)
                    {
                        RunQuiet("ipconfig.exe", "/flushdns");
                        SalsaLogger.Info("System DNS routed through local 127.0.0.1:53 DoH forwarder.");
                        return;
                    }
                }

                SalsaLogger.Warn("Could not update Windows adapter DNS; DoH direct-IP fallback will still be used.");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("EnsureSystemDnsBypassed warning: " + ex.Message);
            }
        }

        private static int SetActiveAdaptersDns(string primaryDns, string secondaryDns)
        {
            int updated = 0;
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                if (!nic.Supports(NetworkInterfaceComponent.IPv4)) continue;
                var ipProps = nic.GetIPProperties();
                bool hasIpv4 = ipProps.UnicastAddresses.Any(x => x.Address.AddressFamily == AddressFamily.InterNetwork);
                if (!hasIpv4) continue;

                string name = nic.Name;
                if (string.IsNullOrWhiteSpace(name)) continue;

                string quoted = name.Replace("\"", "");
                string args = "interface ipv4 set dns name=\"" + quoted + "\" source=static address=" + primaryDns + " register=primary validate=no";
                if (RunQuiet("netsh.exe", args) == 0)
                {
                    if (!string.IsNullOrEmpty(secondaryDns))
                        RunQuiet("netsh.exe", "interface ipv4 add dns name=\"" + quoted + "\" address=" + secondaryDns + " index=2 validate=no");
                    if (ipProps.DnsAddresses.Any(x => x.AddressFamily == AddressFamily.InterNetworkV6))
                        RunQuiet("netsh.exe", "interface ipv6 delete dnsservers name=\"" + quoted + "\" all");
                    SalsaLogger.Info("Set DNS " + primaryDns + (secondaryDns != null ? " / " + secondaryDns : "") + " on adapter: " + name);
                    updated++;
                }
            }
            return updated;
        }

        internal static bool CanReachUdpDns(string dnsServerIp, int timeoutMs)
        {
            try
            {
                // Standard DNS A query for github.com
                byte[] probe = new byte[]
                {
                    0x42, 0x42, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                    0x06, (byte)'g', (byte)'i', (byte)'t', (byte)'h', (byte)'u', (byte)'b',
                    0x03, (byte)'c', (byte)'o', (byte)'m', 0x00,
                    0x00, 0x01, 0x00, 0x01
                };
                using (var udp = new UdpClient())
                {
                    udp.Client.ReceiveTimeout = timeoutMs;
                    udp.Client.SendTimeout = timeoutMs;
                    var ep = new IPEndPoint(IPAddress.Parse(dnsServerIp), 53);
                    udp.Send(probe, probe.Length, ep);
                    IPEndPoint remote = null;
                    byte[] resp = udp.Receive(ref remote);
                    return resp != null && resp.Length >= 12 && (resp[3] & 0x0F) == 0 && (resp[6] != 0 || resp[7] != 0);
                }
            }
            catch
            {
                return false;
            }
        }

        // Minimal RFC 8484 DNS-over-HTTPS proxy on 127.0.0.1:53 (UDP + TCP) for VMs that block outbound UDP/53
        private static bool StartLocalDohDnsProxy()
        {
            if (_localDnsProxyRunning) return true;
            try
            {
                var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 53));
                try
                {
                    const int SIO_UDP_CONNRESET = -1744830452;
                    udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                }
                catch { }

                TcpListener tcp = null;
                try
                {
                    tcp = new TcpListener(IPAddress.Loopback, 53);
                    tcp.Start();
                }
                catch
                {
                    tcp = null;
                }

                _localDnsProxyRunning = true;

                Task.Run(async () =>
                {
                    while (_localDnsProxyRunning)
                    {
                        try
                        {
                            UdpReceiveResult res = await udp.ReceiveAsync().ConfigureAwait(false);
                            byte[] query = res.Buffer;
                            IPEndPoint remote = res.RemoteEndPoint;
                            if (query == null || query.Length < 12) continue;
                            _ = Task.Run(async () =>
                            {
                                byte[] reply = await ForwardDnsWireAsync(query).ConfigureAwait(false);
                                if (reply != null && reply.Length >= 12)
                                {
                                    lock (UdpSendLock)
                                    {
                                        try { udp.Send(reply, reply.Length, remote); } catch { }
                                    }
                                }
                            });
                        }
                        catch (ObjectDisposedException) { break; }
                        catch { }
                    }
                });

                if (tcp != null)
                {
                    Task.Run(async () =>
                    {
                        while (_localDnsProxyRunning)
                        {
                            try
                            {
                                TcpClient client = await tcp.AcceptTcpClientAsync().ConfigureAwait(false);
                                _ = Task.Run(async () =>
                                {
                                    using (client)
                                    using (NetworkStream ns = client.GetStream())
                                    {
                                        byte[] lenBuf = new byte[2];
                                        if (await ReadExactAsync(ns, lenBuf, 2).ConfigureAwait(false) != 2) return;
                                        int qlen = (lenBuf[0] << 8) | lenBuf[1];
                                        if (qlen < 12 || qlen > 4096) return;
                                        byte[] query = new byte[qlen];
                                        if (await ReadExactAsync(ns, query, qlen).ConfigureAwait(false) != qlen) return;
                                        byte[] reply = await ForwardDnsWireAsync(query).ConfigureAwait(false);
                                        if (reply == null || reply.Length < 12) return;
                                        byte[] outLen = new byte[] { (byte)(reply.Length >> 8), (byte)(reply.Length & 0xFF) };
                                        await ns.WriteAsync(outLen, 0, 2).ConfigureAwait(false);
                                        await ns.WriteAsync(reply, 0, reply.Length).ConfigureAwait(false);
                                    }
                                });
                            }
                            catch (ObjectDisposedException) { break; }
                            catch { }
                        }
                    });
                }

                return true;
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Could not bind local 127.0.0.1:53 DoH proxy: " + ex.Message);
                return false;
            }
        }

        private static async Task<int> ReadExactAsync(Stream s, byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int n = await s.ReadAsync(buf, off, count - off).ConfigureAwait(false);
                if (n <= 0) return off;
                off += n;
            }
            return off;
        }

        private static async Task<byte[]> ForwardDnsWireAsync(byte[] query)
        {
            if (query == null || query.Length < 12) return null;

            string key = Convert.ToBase64String(query, 2, query.Length - 2);
            CachedWireResponse hit;
            if (WireCache.TryGetValue(key, out hit) && hit.ExpiresUtc > DateTime.UtcNow)
            {
                byte[] cloned = (byte[])hit.Data.Clone();
                cloned[0] = query[0];
                cloned[1] = query[1];
                return cloned;
            }

            string[] dohEndpoints = new[]
            {
                "https://1.1.1.1/dns-query",
                "https://8.8.8.8/dns-query",
                "https://1.0.0.1/dns-query"
            };

            foreach (string ep in dohEndpoints)
            {
                HttpWebRequest req = null;
                try
                {
                    req = (HttpWebRequest)WebRequest.Create(ep);
                    req.Method = "POST";
                    req.ContentType = "application/dns-message";
                    req.Accept = "application/dns-message";
                    req.UserAgent = BrowserUa;
                    req.KeepAlive = true;
                    req.Timeout = 2200;
                    req.ReadWriteTimeout = 2200;
                    req.ContentLength = query.Length;

                    var ioTask = SendAndReadDohWireAsync(req, query);
                    var done = await Task.WhenAny(ioTask, Task.Delay(2500)).ConfigureAwait(false);
                    if (done != ioTask)
                    {
                        try { req.Abort(); } catch { }
                        continue;
                    }

                    byte[] reply = await ioTask.ConfigureAwait(false);
                    if (reply != null && reply.Length >= 12)
                    {
                        reply[0] = query[0];
                        reply[1] = query[1];
                        if (WireCache.Count > 1024) WireCache.Clear();
                        WireCache[key] = new CachedWireResponse
                        {
                            Data = (byte[])reply.Clone(),
                            ExpiresUtc = DateTime.UtcNow.AddSeconds(180)
                        };
                        return reply;
                    }
                }
                catch
                {
                    try { if (req != null) req.Abort(); } catch { }
                }
            }

            return null;
        }

        private static async Task<byte[]> SendAndReadDohWireAsync(HttpWebRequest req, byte[] query)
        {
            using (Stream rs = await req.GetRequestStreamAsync().ConfigureAwait(false))
            {
                await rs.WriteAsync(query, 0, query.Length).ConfigureAwait(false);
            }

            using (var resp = (HttpWebResponse)(await req.GetResponseAsync().ConfigureAwait(false)))
            using (var ms = new MemoryStream())
            {
                Stream s = resp.GetResponseStream();
                if (s != null) await s.CopyToAsync(ms, 8192).ConfigureAwait(false);
                return ms.ToArray();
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
