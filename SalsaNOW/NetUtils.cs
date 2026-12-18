using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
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
        private static string[] _originalDnsServers = new string[0];

        public static bool IsLocalDnsProxyRunning => _localDnsProxyRunning;
        internal static string[] OriginalDnsServers => _originalDnsServers;
        private static bool _proxyWanted = false;

        private static bool _tlsConfigured = false;

        static NetUtils()
        {
            ConfigureTls();
        }

        public static void ConfigureTls()
        {
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
                if (ServicePointManager.DefaultConnectionLimit < 32)
                    ServicePointManager.DefaultConnectionLimit = 32;
                ServicePointManager.Expect100Continue = false;
                ServicePointManager.UseNagleAlgorithm = false;
                if (!_tlsConfigured)
                {
                    _tlsConfigured = true;
                    ServicePointManager.ServerCertificateValidationCallback += ValidateServerCertificate;
                }
            }
            catch { }
        }

        internal static bool ValidateServerCertificate(object sender, X509Certificate cert, X509Chain chain, SslPolicyErrors errors)
        {
            if (errors == SslPolicyErrors.None) return true;
            // Allow IP-literal DoH bypass connections ONLY when the certificate chain is trusted
            // and the intended req.Host matches the certificate's SAN/CN hostname.
            if (errors != SslPolicyErrors.RemoteCertificateNameMismatch) return false;
            var req = sender as HttpWebRequest;
            if (req == null || string.IsNullOrWhiteSpace(req.Host) || cert == null) return false;
            string addrHost = req.Address != null ? req.Address.Host : "";
            IPAddress dummy;
            if (!IPAddress.TryParse(addrHost, out dummy)) return false;

            string expectedHost = req.Host.Split(':')[0].Trim();
            using (var cert2 = new X509Certificate2(cert))
            {
                return CertificateMatchesHost(cert2, expectedHost);
            }
        }

        internal static bool CertificateMatchesHost(X509Certificate2 cert2, string host)
        {
            if (cert2 == null || string.IsNullOrWhiteSpace(host)) return false;
            foreach (string san in ExtractCertDnsNames(cert2))
            {
                if (DnsPatternMatches(san, host)) return true;
            }
            string primary = cert2.GetNameInfo(X509NameType.DnsName, false);
            return !string.IsNullOrWhiteSpace(primary) && DnsPatternMatches(primary, host);
        }

        private static List<string> ExtractCertDnsNames(X509Certificate2 cert2)
        {
            var names = new List<string>();
            try
            {
                foreach (X509Extension ext in cert2.Extensions)
                {
                    if (ext.Oid == null || ext.Oid.Value != "2.5.29.17") continue;
                    byte[] raw = ext.RawData;
                    if (raw == null || raw.Length < 4 || raw[0] != 0x30) continue;
                    int pos = 1;
                    int seqLen = ReadDerLength(raw, ref pos);
                    if (seqLen < 0) continue;
                    int end = Math.Min(raw.Length, pos + seqLen);
                    while (pos < end)
                    {
                        byte tag = raw[pos++];
                        int len = ReadDerLength(raw, ref pos);
                        if (len < 0 || pos + len > end) break;
                        if (tag == 0x82 && len > 0)
                            names.Add(System.Text.Encoding.ASCII.GetString(raw, pos, len));
                        pos += len;
                    }
                }
            }
            catch { }
            return names;
        }

        private static int ReadDerLength(byte[] data, ref int pos)
        {
            if (pos >= data.Length) return -1;
            byte b = data[pos++];
            if ((b & 0x80) == 0) return b;
            int count = b & 0x7F;
            if (count == 0 || count > 4 || pos + count > data.Length) return -1;
            int len = 0;
            for (int i = 0; i < count; i++) len = (len << 8) | data[pos++];
            return len;
        }

        internal static bool DnsPatternMatches(string pattern, string host)
        {
            if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(host)) return false;
            string p = pattern.Trim().ToLowerInvariant();
            string h = host.Trim().ToLowerInvariant();
            if (p == h) return true;
            if (p.StartsWith("*.", StringComparison.Ordinal))
            {
                string suffix = p.Substring(1); // ".example.com"
                if (h.EndsWith(suffix, StringComparison.Ordinal) && h.Length > suffix.Length)
                {
                    string prefix = h.Substring(0, h.Length - suffix.Length);
                    return !prefix.Contains(".");
                }
            }
            return false;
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
                CaptureOriginalDnsServers();
                PinBoosteroidInternalHosts();

                bool filtered = IsDnsFiltered("github.com") ||
                                IsDnsFiltered("waterfox.net") ||
                                IsDnsFiltered("cdn.waterfox.com");
                if (!filtered)
                {
                    SalsaLogger.Info("System DNS looks clean (github/waterfox/cdn OK).");
                    return;
                }

                // Prefer Split-Horizon 127.0.0.1:53 proxy even when UDP/53 is open:
                // public queries go over DoH (1.1.1.1/8.8.8.8/1.0.0.1) while *.auto / internal LAN
                // names route back to Boosteroid's DHCP DNS so vm.auto / log.auto stay reachable.
                if (allowLocalProxy && StartLocalDohDnsProxy())
                {
                    _proxyWanted = true;
                    if (SetActiveAdaptersDns("127.0.0.1", null) > 0)
                    {
                        RunQuiet("ipconfig.exe", "/flushdns");
                        SalsaLogger.Info("System DNS routed through 127.0.0.1:53 Split-Horizon DoH/LAN proxy (internal DNS: " +
                            (_originalDnsServers.Length > 0 ? string.Join(",", _originalDnsServers) : "none") + ").");
                        return;
                    }
                }

                if (CanReachUdpDns("1.1.1.1", 1200))
                {
                    SalsaLogger.Warn("Boosteroid DNS filter detected (proxy unavailable, UDP/53 open). Switching IPv4 adapters to 1.1.1.1 / 8.8.8.8...");
                    if (SetActiveAdaptersDns("1.1.1.1", "8.8.8.8") > 0)
                    {
                        RunQuiet("ipconfig.exe", "/flushdns");
                        SalsaLogger.Info("Flushed Windows DNS cache (vm.auto/log.auto pinned in hosts).");
                        return;
                    }
                }
                else
                {
                    SalsaLogger.Warn("Boosteroid DNS filter detected (UDP/53 to 1.1.1.1 blocked).");
                }

                SalsaLogger.Warn("Could not update Windows adapter DNS; DoH direct-IP fallback will still be used.");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("EnsureSystemDnsBypassed warning: " + ex.Message);
            }
        }

        private static readonly string[] BoosteroidInternalHosts = new[] { "vm.auto", "log.auto" };

        private static void CaptureOriginalDnsServers()
        {
            var found = new List<string>();
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    if (!nic.Supports(NetworkInterfaceComponent.IPv4)) continue;
                    var ipProps = nic.GetIPProperties();
                    if (!ipProps.UnicastAddresses.Any(x => x.Address.AddressFamily == AddressFamily.InterNetwork)) continue;

                    foreach (IPAddress dns in ipProps.DnsAddresses)
                    {
                        if (dns.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = dns.ToString();
                        if (ip == "127.0.0.1" || ip == "0.0.0.0" ||
                            ip == "1.1.1.1" || ip == "1.0.0.1" ||
                            ip == "8.8.8.8" || ip == "8.8.4.4" || ip == "9.9.9.9")
                            continue;
                        if (!found.Contains(ip)) found.Add(ip);
                    }
                }
            }
            catch { }

            string cacheFile = Path.Combine(Path.GetTempPath(), "RuntimeHost_orig_dns.txt");
            if (found.Count > 0)
            {
                _originalDnsServers = found.ToArray();
                try { File.WriteAllText(cacheFile, string.Join(",", _originalDnsServers)); } catch { }
                SalsaLogger.Info("Captured original DHCP DNS server(s): " + string.Join(", ", _originalDnsServers));
            }
            else if (File.Exists(cacheFile))
            {
                try
                {
                    var cached = File.ReadAllText(cacheFile)
                        .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim())
                        .Where(s => s.Length > 0)
                        .ToArray();
                    if (cached.Length > 0)
                    {
                        _originalDnsServers = cached;
                        SalsaLogger.Info("Loaded persisted original DHCP DNS server(s): " + string.Join(", ", _originalDnsServers));
                    }
                }
                catch { }
            }
        }

        internal static string ResolveInternalHostIp(string host)
        {
            try
            {
                if (_originalDnsServers == null || _originalDnsServers.Length == 0)
                    CaptureOriginalDnsServers();
                IPAddress ip = ResolveHostViaSystemOrUdp(host);
                if (ip != null && !IPAddress.IsLoopback(ip) && !IsBlackholeIp(ip))
                    return ip.ToString();
            }
            catch { }
            return null;
        }

        private static void PinBoosteroidInternalHosts()
        {
            var resolved = new List<KeyValuePair<string, string>>();
            foreach (string host in BoosteroidInternalHosts)
            {
                if (host.Equals("vm.auto", StringComparison.OrdinalIgnoreCase) && SessionLock.IsProxyActive)
                {
                    resolved.Add(new KeyValuePair<string, string>(host, "127.0.0.1"));
                    continue;
                }
                try
                {
                    IPAddress ip = ResolveHostViaSystemOrUdp(host);
                    if (ip != null && !IsBlackholeIp(ip))
                    {
                        resolved.Add(new KeyValuePair<string, string>(host, ip.ToString()));
                    }
                }
                catch { }
            }

            if (resolved.Count == 0) return;

            try
            {
                string hostsPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"drivers\etc\hosts");
                const string beginMarker = "# >>> RuntimeHost Boosteroid internal DNS";
                const string endMarker = "# <<< RuntimeHost Boosteroid internal DNS";

                var kept = new List<string>();
                if (File.Exists(hostsPath))
                {
                    bool inBlock = false;
                    foreach (string line in File.ReadAllLines(hostsPath))
                    {
                        string trim = line.Trim();
                        if (trim == beginMarker) { inBlock = true; continue; }
                        if (trim == endMarker) { inBlock = false; continue; }
                        if (inBlock) continue;
                        kept.Add(line);
                    }
                }

                kept.Add(beginMarker);
                foreach (var kv in resolved)
                {
                    kept.Add(kv.Value + " " + kv.Key);
                    SalsaLogger.Info("Pinned internal host: " + kv.Key + " -> " + kv.Value);
                }
                kept.Add(endMarker);

                File.WriteAllLines(hostsPath, kept.ToArray());
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Could not pin Boosteroid internal hosts: " + ex.Message);
            }
        }

        private static IPAddress ResolveHostViaSystemOrUdp(string host)
        {
            try
            {
                IPAddress[] addrs = Dns.GetHostAddresses(host);
                IPAddress v4 = addrs?.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IsBlackholeIp(a));
                if (v4 != null) return v4;
            }
            catch { }

            if (_originalDnsServers == null || _originalDnsServers.Length == 0) return null;
            byte[] query = BuildDnsAQuery(host);
            if (query == null) return null;

            foreach (string srv in _originalDnsServers)
            {
                try
                {
                    byte[] resp = ForwardDnsUdpSync(query, srv, 1200);
                    IPAddress ip = ExtractFirstARecord(resp);
                    if (ip != null && !IsBlackholeIp(ip)) return ip;
                }
                catch { }
            }
            return null;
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
                    // Always clear IPv6 DNS servers so OS never bypasses IPv4 Split-Horizon proxy via v6 link-local DNS
                    RunQuiet("netsh.exe", "interface ipv6 delete dnsservers name=\"" + quoted + "\" all");
                    SalsaLogger.Info("Set DNS " + primaryDns + (secondaryDns != null ? " / " + secondaryDns : "") + " on adapter: " + name);
                    updated++;
                }
            }
            return updated;
        }

        public static bool VerifySplitHorizonHealth()
        {
            if (!_proxyWanted || !_localDnsProxyRunning) return true;
            try
            {
                bool needsReapply = false;
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    if (!nic.Supports(NetworkInterfaceComponent.IPv4)) continue;
                    var ipProps = nic.GetIPProperties();
                    if (!ipProps.UnicastAddresses.Any(x => x.Address.AddressFamily == AddressFamily.InterNetwork)) continue;

                    var v4Dns = ipProps.DnsAddresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToArray();
                    if (v4Dns.Length == 0 || !v4Dns[0].Equals(IPAddress.Loopback) ||
                        v4Dns.Any(a => IsBlackholeIp(a) && !a.Equals(IPAddress.Loopback)))
                    {
                        needsReapply = true;
                        break;
                    }
                }

                if (needsReapply)
                {
                    CaptureOriginalDnsServers();
                    PinBoosteroidInternalHosts();
                    if (SetActiveAdaptersDns("127.0.0.1", null) > 0)
                    {
                        RunQuiet("ipconfig.exe", "/flushdns");
                        SalsaLogger.Warn("DHCP overwrote adapter DNS; restored 127.0.0.1 Split-Horizon proxy.");
                    }
                    return false;
                }
                return true;
            }
            catch { return true; }
        }

        public static void PrewarmHostViaDoh(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return;
            try { ResolveViaDoh(host); }
            catch { }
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
                                try
                                {
                                    byte[] reply = await ForwardDnsWireAsync(query).ConfigureAwait(false);
                                    if (reply != null && reply.Length >= 12)
                                    {
                                        lock (UdpSendLock)
                                        {
                                            try { udp.Send(reply, reply.Length, remote); } catch { }
                                        }
                                    }
                                }
                                catch { }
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
                                    try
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
                                    }
                                    catch { }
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

        private static readonly Lazy<bool> HasGlobalIpv6 = new Lazy<bool>(DetectGlobalIpv6);

        private static bool DetectGlobalIpv6()
        {
            try
            {
                if (!Socket.OSSupportsIPv6) return false;
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        var ip = ua.Address;
                        if (ip.AddressFamily == AddressFamily.InterNetworkV6 &&
                            !IPAddress.IsLoopback(ip) &&
                            !ip.IsIPv6LinkLocal &&
                            !ip.IsIPv6SiteLocal &&
                            !ip.IsIPv6Multicast)
                            return true;
                    }
                }
            }
            catch { }
            return false;
        }

        internal static int ExtractDnsQType(byte[] query)
        {
            if (query == null || query.Length < 17) return 0;
            int qdCount = (query[4] << 8) | query[5];
            if (qdCount < 1) return 0;
            int pos = SkipDnsName(query, 12);
            if (pos < 0 || pos + 4 > query.Length) return 0;
            return (query[pos] << 8) | query[pos + 1];
        }

        internal static byte[] BuildEmptyDnsNoErrorReply(byte[] query)
        {
            if (query == null || query.Length < 17) return null;
            int pos = SkipDnsName(query, 12);
            if (pos < 0 || pos + 4 > query.Length) return null;
            int qEnd = pos + 4;
            byte[] reply = new byte[qEnd];
            reply[0] = query[0];
            reply[1] = query[1];
            reply[2] = (byte)(0x80 | (query[2] & 0x01));
            reply[3] = 0x80; // RA=1, RCODE=0 (NOERROR)
            reply[4] = 0x00;
            reply[5] = 0x01; // QDCOUNT=1
            Buffer.BlockCopy(query, 12, reply, 12, qEnd - 12);
            return reply;
        }

        internal static string ExtractDnsQName(byte[] query)
        {
            if (query == null || query.Length <= 12) return "";
            int pos = 12;
            var labels = new List<string>();
            while (pos < query.Length)
            {
                byte len = query[pos++];
                if (len == 0) break;
                if ((len & 0xC0) != 0 || pos + len > query.Length) break;
                labels.Add(System.Text.Encoding.ASCII.GetString(query, pos, len));
                pos += len;
            }
            return string.Join(".", labels).ToLowerInvariant();
        }

        internal static bool IsInternalDnsHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            string h = host.Trim().TrimEnd('.').ToLowerInvariant();
            if (h.Length == 0) return false;
            if (!h.Contains(".")) return true;
            return h.EndsWith(".auto") ||
                   h.EndsWith(".local") ||
                   h.EndsWith(".internal") ||
                   h.EndsWith(".lan") ||
                   h.EndsWith(".home") ||
                   h.EndsWith(".corp") ||
                   h.EndsWith(".arpa");
        }

        private static byte[] BuildDnsAQuery(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return null;
            var ms = new MemoryStream();
            byte[] header = new byte[] { 0x5A, 0xA5, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
            ms.Write(header, 0, header.Length);
            foreach (string part in host.Trim().TrimEnd('.').Split('.'))
            {
                if (part.Length == 0 || part.Length > 63) continue;
                byte[] label = System.Text.Encoding.ASCII.GetBytes(part);
                ms.WriteByte((byte)label.Length);
                ms.Write(label, 0, label.Length);
            }
            ms.WriteByte(0x00);
            ms.Write(new byte[] { 0x00, 0x01, 0x00, 0x01 }, 0, 4);
            return ms.ToArray();
        }

        private static IPAddress ExtractFirstARecord(byte[] resp)
        {
            if (resp == null || resp.Length < 12) return null;
            if ((resp[3] & 0x0F) != 0) return null;
            int qdCount = (resp[4] << 8) | resp[5];
            int anCount = (resp[6] << 8) | resp[7];
            if (anCount <= 0) return null;

            int pos = 12;
            for (int i = 0; i < qdCount; i++)
            {
                pos = SkipDnsName(resp, pos);
                if (pos < 0 || pos + 4 > resp.Length) return null;
                pos += 4;
            }
            for (int i = 0; i < anCount; i++)
            {
                pos = SkipDnsName(resp, pos);
                if (pos < 0 || pos + 10 > resp.Length) return null;
                int type = (resp[pos] << 8) | resp[pos + 1];
                int rdLen = (resp[pos + 8] << 8) | resp[pos + 9];
                pos += 10;
                if (pos + rdLen > resp.Length) return null;
                if (type == 1 && rdLen == 4)
                    return new IPAddress(new byte[] { resp[pos], resp[pos + 1], resp[pos + 2], resp[pos + 3] });
                pos += rdLen;
            }
            return null;
        }

        private static int SkipDnsName(byte[] msg, int pos)
        {
            while (pos < msg.Length)
            {
                byte len = msg[pos++];
                if (len == 0) return pos;
                if ((len & 0xC0) == 0xC0) return pos < msg.Length ? pos + 1 : -1;
                if ((len & 0xC0) != 0) return -1;
                pos += len;
            }
            return -1;
        }

        private static byte[] ForwardDnsUdpSync(byte[] query, string serverIp, int timeoutMs)
        {
            using (var udp = new UdpClient())
            {
                udp.Client.ReceiveTimeout = timeoutMs;
                udp.Client.SendTimeout = timeoutMs;
                var ep = new IPEndPoint(IPAddress.Parse(serverIp), 53);
                udp.Send(query, query.Length, ep);
                IPEndPoint remote = null;
                byte[] resp = udp.Receive(ref remote);
                if (resp != null && resp.Length >= 12)
                {
                    resp[0] = query[0];
                    resp[1] = query[1];
                }
                return resp;
            }
        }

        private static async Task<byte[]> ForwardDnsUdpRawAsync(byte[] query)
        {
            string[] servers = _originalDnsServers;
            if (servers == null || servers.Length == 0) return null;

            foreach (string srv in servers)
            {
                try
                {
                    using (var udp = new UdpClient())
                    {
                        var ep = new IPEndPoint(IPAddress.Parse(srv), 53);
                        await udp.SendAsync(query, query.Length, ep).ConfigureAwait(false);
                        var recvTask = udp.ReceiveAsync();
                        var done = await Task.WhenAny(recvTask, Task.Delay(1200)).ConfigureAwait(false);
                        if (done != recvTask) continue;
                        UdpReceiveResult res = await recvTask.ConfigureAwait(false);
                        if (res.Buffer != null && res.Buffer.Length >= 12)
                        {
                            res.Buffer[0] = query[0];
                            res.Buffer[1] = query[1];
                            return res.Buffer;
                        }
                    }
                }
                catch { }
            }
            return null;
        }

        private static async Task<byte[]> ForwardDnsWireAsync(byte[] query)
        {
            if (query == null || query.Length < 12) return null;

            string qname = ExtractDnsQName(query);
            if (IsInternalDnsHost(qname))
            {
                byte[] internalReply = await ForwardDnsUdpRawAsync(query).ConfigureAwait(false);
                if (internalReply != null) return internalReply;
            }
            else if (!HasGlobalIpv6.Value && ExtractDnsQType(query) == 28)
            {
                // Avoid returning AAAA IPv6 records on IPv4-only VMs so Electron/Node apps (e.g. LM Studio) don't stall on IPv6.
                byte[] nodata = BuildEmptyDnsNoErrorReply(query);
                if (nodata != null) return nodata;
            }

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
                        int rcode = reply[3] & 0x0F;
                        if (rcode == 2 || rcode == 5) continue; // SERVFAIL / REFUSED -> try next DoH provider
                        reply[0] = query[0];
                        reply[1] = query[1];
                        if (rcode == 0 || rcode == 3)
                        {
                            if (WireCache.Count > 1024) WireCache.Clear();
                            WireCache[key] = new CachedWireResponse
                            {
                                Data = (byte[])reply.Clone(),
                                ExpiresUtc = DateTime.UtcNow.AddSeconds(180)
                            };
                        }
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

        public static Task DownloadFileAsync(string url, string destinationPath, int timeoutMs = 60000, int maxAttempts = 3)
        {
            return DownloadFileAsync(url, destinationPath, timeoutMs, maxAttempts, CancellationToken.None, null);
        }

        public static async Task DownloadFileAsync(string url, string destinationPath, int timeoutMs, int maxAttempts, CancellationToken token, Action<long, long> onProgress = null)
        {
            Exception last = null;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using (var fs = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        await DownloadToStreamAsync(url, fs, timeoutMs, token, onProgress).ConfigureAwait(false);
                    }
                    return;
                }
                catch (OperationCanceledException)
                {
                    try { if (File.Exists(destinationPath)) File.Delete(destinationPath); } catch { }
                    throw;
                }
                catch (Exception ex) when (token.IsCancellationRequested)
                {
                    try { if (File.Exists(destinationPath)) File.Delete(destinationPath); } catch { }
                    throw new OperationCanceledException("Descarga cancelada.", ex, token);
                }
                catch (Exception ex) when (attempt < maxAttempts)
                {
                    last = ex;
                    await Task.Delay(700 * attempt, token).ConfigureAwait(false);
                }
            }
            if (last != null) throw last;
        }

        public static Task<string> UploadPutAsync(string url, string body, int timeoutMs = 12000)
        {
            return UploadTextAsync(url, "PUT", body, timeoutMs);
        }

        public static Task<string> UploadPostAsync(string url, string body, int timeoutMs = 10000)
        {
            return UploadTextAsync(url, "POST", body, timeoutMs);
        }

        public static async Task<string> UploadFilePutAsync(string url, byte[] data, string contentType, int timeoutMs = 60000)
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

            var req = (HttpWebRequest)WebRequest.Create(connectUrl);
            req.Method = "PUT";
            req.UserAgent = "curl/8.5.0";
            req.ContentType = string.IsNullOrEmpty(contentType) ? "application/octet-stream" : contentType;
            req.ContentLength = data.Length;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            if (!string.IsNullOrEmpty(hostHeader))
                req.Host = hostHeader;

            using (var cts = new CancellationTokenSource(timeoutMs))
            using (cts.Token.Register(() => { try { req.Abort(); } catch { } }))
            {
                using (var rs = await req.GetRequestStreamAsync().ConfigureAwait(false))
                {
                    await rs.WriteAsync(data, 0, data.Length, cts.Token).ConfigureAwait(false);
                }

                using (var resp = (HttpWebResponse)(await req.GetResponseAsync().ConfigureAwait(false)))
                using (var sr = new StreamReader(resp.GetResponseStream()))
                {
                    return await sr.ReadToEndAsync().ConfigureAwait(false);
                }
            }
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

            using (var cts = new CancellationTokenSource(timeoutMs))
            using (cts.Token.Register(() => { try { req.Abort(); } catch { } }))
            {
                using (var rs = await req.GetRequestStreamAsync().ConfigureAwait(false))
                {
                    await rs.WriteAsync(bytes, 0, bytes.Length, cts.Token).ConfigureAwait(false);
                }

                using (var resp = (HttpWebResponse)(await req.GetResponseAsync().ConfigureAwait(false)))
                using (var sr = new StreamReader(resp.GetResponseStream()))
                {
                    return await sr.ReadToEndAsync().ConfigureAwait(false);
                }
            }
        }

        private static async Task DownloadToStreamAsync(string url, Stream destination, int timeoutMs, CancellationToken token = default(CancellationToken), Action<long, long> onProgress = null)
        {
            string currentUrl = url;
            for (int hop = 0; hop < 6; hop++)
            {
                token.ThrowIfCancellationRequested();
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

                using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    linkedCts.CancelAfter(timeoutMs);
                    using (linkedCts.Token.Register(() => { try { req.Abort(); } catch { } }))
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

                        long totalBytes = resp.ContentLength;
                        onProgress?.Invoke(0, totalBytes);
                        using (var rs = resp.GetResponseStream())
                        {
                            if (rs != null)
                            {
                                byte[] buffer = new byte[65536];
                                long readTotal = 0;
                                int n;
                                while ((n = await rs.ReadAsync(buffer, 0, buffer.Length, linkedCts.Token).ConfigureAwait(false)) > 0)
                                {
                                    await destination.WriteAsync(buffer, 0, n, linkedCts.Token).ConfigureAwait(false);
                                    readTotal += n;
                                    onProgress?.Invoke(readTotal, totalBytes);
                                }
                            }
                        }
                        return;
                    }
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
