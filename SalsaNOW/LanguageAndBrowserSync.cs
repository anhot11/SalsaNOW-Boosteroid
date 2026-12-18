using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace SalsaNOW
{
    // Handles Windows configuration language persistence (HKCU + UI/keyboard apply),
    // portable Chromium/Brave DPAPI key re-wrapping across ephemeral Boosteroid VMs,
    // and Brave -> Waterfox cross-sync (bookmarks + language preferences).
    internal static class LanguageAndBrowserSync
    {
        private const string IntlSubKey = @"Control Panel\International";
        private const string UserProfileSubKey = @"Control Panel\International\User Profile";
        private const string DesktopSubKey = @"Control Panel\Desktop";
        private const string PreloadSubKey = @"Keyboard Layout\Preload";
        private const string SubstitutesSubKey = @"Keyboard Layout\Substitutes";
        private const string ToggleSubKey = @"Keyboard Layout\Toggle";

        private static readonly string[] IntlKeys = new[]
        {
            "LocaleName", "sLanguage", "Locale", "sCountry", "iCountry",
            "sShortDate", "sLongDate", "sTimeFormat", "sShortTime", "s1159", "s2359"
        };

        internal sealed class LanguageSnapshot
        {
            public Dictionary<string, string> Intl = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public List<string> UserProfileLanguages = new List<string>();
            public Dictionary<string, Dictionary<string, object>> UserProfileSubkeys = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            public List<string> PreferredUILanguages = new List<string>();
            public List<string> PreferredUILanguagesPending = new List<string>();
            public Dictionary<string, string> KeyboardPreload = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> KeyboardSubstitutes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> KeyboardToggle = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn,
            string szDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            uint dwFlags,
            out DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn,
            IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            uint dwFlags,
            out DATA_BLOB pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadKeyboardLayout(string pwszKLID, uint Flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref IntPtr pvParam, uint fWinIni);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, UIntPtr wParam, IntPtr lParam);

        private const uint KLF_ACTIVATE = 0x00000001;
        private const uint SPI_SETDEFAULTINPUTLANG = 0x005A;
        private const uint SPIF_SENDCHANGE = 0x0002;
        private const uint WM_INPUTLANGCHANGEREQUEST = 0x0050;

        // ============================================================
        // 1. Windows Configuration & Keyboard Language Sync
        // ============================================================

        internal static LanguageSnapshot CaptureLanguageSnapshot(RegistryKey rootOverride = null)
        {
            RegistryKey root = rootOverride ?? Registry.CurrentUser;
            var snap = new LanguageSnapshot();

            try
            {
                using (var k = root.OpenSubKey(IntlSubKey, false))
                {
                    if (k != null)
                    {
                        foreach (string name in IntlKeys)
                        {
                            object v = k.GetValue(name);
                            if (v != null) snap.Intl[name] = Convert.ToString(v);
                        }
                    }
                }
            }
            catch { }

            try
            {
                using (var k = root.OpenSubKey(UserProfileSubKey, false))
                {
                    if (k != null)
                    {
                        var langs = ReadMultiSzOrString(k.GetValue("Languages"));
                        if (langs.Count > 0) snap.UserProfileLanguages = langs;
                        foreach (string subName in k.GetSubKeyNames())
                        {
                            try
                            {
                                using (var sk = k.OpenSubKey(subName, false))
                                {
                                    if (sk == null) continue;
                                    var vals = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                                    foreach (string vn in sk.GetValueNames())
                                    {
                                        object vv = sk.GetValue(vn);
                                        if (vv != null) vals[vn] = vv;
                                    }
                                    if (vals.Count > 0)
                                        snap.UserProfileSubkeys[subName] = vals;
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            try
            {
                using (var k = root.OpenSubKey(DesktopSubKey, false))
                {
                    if (k != null)
                    {
                        snap.PreferredUILanguages = ReadMultiSzOrString(k.GetValue("PreferredUILanguages"));
                        snap.PreferredUILanguagesPending = ReadMultiSzOrString(k.GetValue("PreferredUILanguagesPending"));
                    }
                }
            }
            catch { }

            ReadStringMap(root, PreloadSubKey, snap.KeyboardPreload);
            ReadStringMap(root, SubstitutesSubKey, snap.KeyboardSubstitutes);
            ReadStringMap(root, ToggleSubKey, snap.KeyboardToggle);
            return snap;
        }

        internal static string CaptureLanguageSnapshotJson(RegistryKey rootOverride = null)
        {
            var snap = CaptureLanguageSnapshot(rootOverride);
            return JsonConvert.SerializeObject(snap, Formatting.Indented);
        }

        internal static string ComputeLanguageSignature(RegistryKey rootOverride = null)
        {
            try
            {
                string json = CaptureLanguageSnapshotJson(rootOverride);
                using (var sha = SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(json));
                    var sb = new StringBuilder(h.Length * 2);
                    foreach (byte b in h) sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }

        internal static bool RestoreLanguageSnapshotJson(string json, bool applyToSystem = true, RegistryKey rootOverride = null)
        {
            if (string.IsNullOrWhiteSpace(json)) return false;
            var snap = JsonConvert.DeserializeObject<LanguageSnapshot>(json);
            if (snap == null) return false;

            RegistryKey root = rootOverride ?? Registry.CurrentUser;
            try
            {
                if (snap.Intl != null && snap.Intl.Count > 0)
                {
                    using (var k = root.CreateSubKey(IntlSubKey, true))
                    {
                        if (k != null)
                        {
                            foreach (var kv in snap.Intl)
                            {
                                if (kv.Value != null)
                                    k.SetValue(kv.Key, kv.Value, RegistryValueKind.String);
                            }
                        }
                    }
                }
            }
            catch { }

            try
            {
                using (var k = root.CreateSubKey(UserProfileSubKey, true))
                {
                    if (k != null)
                    {
                        if (snap.UserProfileLanguages != null && snap.UserProfileLanguages.Count > 0)
                            k.SetValue("Languages", snap.UserProfileLanguages.ToArray(), RegistryValueKind.MultiString);

                        if (snap.UserProfileSubkeys != null)
                        {
                            foreach (var sub in snap.UserProfileSubkeys)
                            {
                                if (sub.Value == null) continue;
                                using (var sk = k.CreateSubKey(sub.Key, true))
                                {
                                    if (sk == null) continue;
                                    foreach (var vv in sub.Value)
                                    {
                                        if (vv.Value is long || vv.Value is int)
                                            sk.SetValue(vv.Key, Convert.ToInt32(vv.Value), RegistryValueKind.DWord);
                                        else if (vv.Value != null)
                                            sk.SetValue(vv.Key, Convert.ToString(vv.Value), RegistryValueKind.String);
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            try
            {
                using (var k = root.CreateSubKey(DesktopSubKey, true))
                {
                    if (k != null)
                    {
                        if (snap.PreferredUILanguages != null && snap.PreferredUILanguages.Count > 0)
                            k.SetValue("PreferredUILanguages", snap.PreferredUILanguages.ToArray(), RegistryValueKind.MultiString);
                        if (snap.PreferredUILanguagesPending != null && snap.PreferredUILanguagesPending.Count > 0)
                            k.SetValue("PreferredUILanguagesPending", snap.PreferredUILanguagesPending.ToArray(), RegistryValueKind.MultiString);
                    }
                }
            }
            catch { }

            WriteStringMap(root, PreloadSubKey, snap.KeyboardPreload, clearExistingPreload: true);
            WriteStringMap(root, SubstitutesSubKey, snap.KeyboardSubstitutes, clearExistingPreload: false);
            WriteStringMap(root, ToggleSubKey, snap.KeyboardToggle, clearExistingPreload: false);

            if (applyToSystem)
            {
                ApplyRestoredLanguageToLiveSession(snap);
            }
            return true;
        }

        private static void ApplyRestoredLanguageToLiveSession(LanguageSnapshot snap)
        {
            try
            {
                NativeMethods.BroadcastSettingChange("Intl");
                NativeMethods.BroadcastSettingChange("Locale");
            }
            catch { }

            try
            {
                if (snap.KeyboardPreload != null && snap.KeyboardPreload.TryGetValue("1", out string primaryKlid) && !string.IsNullOrWhiteSpace(primaryKlid))
                {
                    IntPtr hkl = LoadKeyboardLayout(primaryKlid.Trim(), KLF_ACTIVATE);
                    if (hkl != IntPtr.Zero)
                    {
                        SystemParametersInfo(SPI_SETDEFAULTINPUTLANG, 0, ref hkl, SPIF_SENDCHANGE);
                        PostMessage(new IntPtr(0xFFFF), WM_INPUTLANGCHANGEREQUEST, UIntPtr.Zero, hkl);
                    }
                }
            }
            catch { }

            // Also apply modern Windows Settings language list + culture silently in background
            _ = Task.Run(() =>
            {
                try
                {
                    var cmds = new List<string>();
                    string localeName = (snap.Intl != null && snap.Intl.TryGetValue("LocaleName", out string ln)) ? ln : null;
                    if (!string.IsNullOrWhiteSpace(localeName) && IsSafeTag(localeName))
                    {
                        cmds.Add("try { Set-Culture -CultureInfo '" + localeName + "' } catch {}");
                    }

                    var langs = (snap.UserProfileLanguages != null && snap.UserProfileLanguages.Count > 0)
                        ? snap.UserProfileLanguages.Where(IsSafeTag).ToList()
                        : ((snap.PreferredUILanguages != null) ? snap.PreferredUILanguages.Where(IsSafeTag).ToList() : new List<string>());

                    if (langs.Count > 0)
                    {
                        string arr = string.Join(",", langs.Select(l => "'" + l + "'"));
                        cmds.Add("try { Set-WinUserLanguageList " + arr + " -Force | Out-Null } catch {}");
                        cmds.Add("try { Set-WinUILanguageOverride -Language '" + langs[0] + "' } catch {}");
                    }

                    if (cmds.Count == 0) return;
                    string script = string.Join("; ", cmds);
                    string psExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\WindowsPowerShell\v1.0\powershell.exe");
                    if (!File.Exists(psExe)) psExe = "powershell.exe";
                    using (var p = Process.Start(new ProcessStartInfo(psExe, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -Command \"" + script + "\"")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }))
                    {
                        p?.WaitForExit(12000);
                    }
                    NativeMethods.BroadcastSettingChange("Intl");
                }
                catch { }
            });
        }

        private static bool IsSafeTag(string s)
        {
            if (string.IsNullOrWhiteSpace(s) || s.Length > 24) return false;
            foreach (char c in s)
            {
                if (!char.IsLetterOrDigit(c) && c != '-') return false;
            }
            return true;
        }

        private static List<string> ReadMultiSzOrString(object val)
        {
            var list = new List<string>();
            if (val is string[] arr)
            {
                foreach (string s in arr)
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
            }
            else if (val != null)
            {
                string s = Convert.ToString(val);
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
            }
            return list;
        }

        private static void ReadStringMap(RegistryKey root, string subKeyPath, Dictionary<string, string> target)
        {
            try
            {
                using (var k = root.OpenSubKey(subKeyPath, false))
                {
                    if (k == null) return;
                    foreach (string name in k.GetValueNames())
                    {
                        if (string.IsNullOrEmpty(name)) continue;
                        object v = k.GetValue(name);
                        if (v != null) target[name] = Convert.ToString(v);
                    }
                }
            }
            catch { }
        }

        private static void WriteStringMap(RegistryKey root, string subKeyPath, Dictionary<string, string> values, bool clearExistingPreload)
        {
            if (values == null || values.Count == 0) return;
            try
            {
                using (var k = root.CreateSubKey(subKeyPath, true))
                {
                    if (k == null) return;
                    if (clearExistingPreload)
                    {
                        foreach (string old in k.GetValueNames())
                        {
                            try { k.DeleteValue(old, false); } catch { }
                        }
                    }
                    foreach (var kv in values)
                    {
                        if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null)
                            k.SetValue(kv.Key, kv.Value, RegistryValueKind.String);
                    }
                }
            }
            catch { }
        }

        // ============================================================
        // 2. Brave/Chromium DPAPI Key Re-Wrapping Across VMs
        // ============================================================

        internal static byte[] DpapiProtect(byte[] plain)
        {
            if (plain == null || plain.Length == 0) return null;
            DATA_BLOB inBlob = new DATA_BLOB();
            DATA_BLOB outBlob = new DATA_BLOB();
            GCHandle handle = GCHandle.Alloc(plain, GCHandleType.Pinned);
            try
            {
                inBlob.cbData = plain.Length;
                inBlob.pbData = handle.AddrOfPinnedObject();
                if (!CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outBlob))
                    return null;
                byte[] res = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, res, 0, outBlob.cbData);
                return res;
            }
            finally
            {
                if (handle.IsAllocated) handle.Free();
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }

        internal static byte[] DpapiUnprotect(byte[] cipher)
        {
            if (cipher == null || cipher.Length == 0) return null;
            DATA_BLOB inBlob = new DATA_BLOB();
            DATA_BLOB outBlob = new DATA_BLOB();
            GCHandle handle = GCHandle.Alloc(cipher, GCHandleType.Pinned);
            try
            {
                inBlob.cbData = cipher.Length;
                inBlob.pbData = handle.AddrOfPinnedObject();
                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outBlob))
                    return null;
                byte[] res = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, res, 0, outBlob.cbData);
                return res;
            }
            finally
            {
                if (handle.IsAllocated) handle.Free();
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }

        // Extracts Chromium os_crypt.encrypted_key via source VM's DPAPI so cookies/logins survive VM reset.
        internal static bool ExportBravePortableKey(string sourceUserDataDir, string destStageUserDataDir)
        {
            try
            {
                if (string.IsNullOrEmpty(sourceUserDataDir) || string.IsNullOrEmpty(destStageUserDataDir)) return false;
                string localStatePath = Path.Combine(sourceUserDataDir, "Local State");
                if (!File.Exists(localStatePath)) return false;

                string rawJson;
                using (var fs = new FileStream(localStatePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                    rawJson = sr.ReadToEnd();

                var jo = JObject.Parse(rawJson);
                string b64 = Convert.ToString(jo["os_crypt"]?["encrypted_key"]) ?? "";
                if (string.IsNullOrEmpty(b64)) return false;

                byte[] blob = Convert.FromBase64String(b64);
                if (blob.Length <= 5 || Encoding.ASCII.GetString(blob, 0, 5) != "DPAPI") return false;

                byte[] dpapiPart = new byte[blob.Length - 5];
                Buffer.BlockCopy(blob, 5, dpapiPart, 0, dpapiPart.Length);
                byte[] plainAesKey = DpapiUnprotect(dpapiPart);
                if (plainAesKey == null || plainAesKey.Length == 0) return false;

                Directory.CreateDirectory(destStageUserDataDir);
                File.WriteAllBytes(Path.Combine(destStageUserDataDir, "Local State.salsa_key"), plainAesKey);
                return true;
            }
            catch { return false; }
        }

        // Re-encrypts portable key using target VM's current user DPAPI and patches Brave Local State.
        internal static bool RestoreBravePortableKey(string restoredUserDataDir)
        {
            try
            {
                if (string.IsNullOrEmpty(restoredUserDataDir) || !Directory.Exists(restoredUserDataDir)) return false;
                string keyPath = Path.Combine(restoredUserDataDir, "Local State.salsa_key");
                string localStatePath = Path.Combine(restoredUserDataDir, "Local State");
                if (!File.Exists(keyPath) || !File.Exists(localStatePath)) return false;

                byte[] plainAesKey = File.ReadAllBytes(keyPath);
                byte[] wrapped = DpapiProtect(plainAesKey);
                if (wrapped == null || wrapped.Length == 0) return false;

                byte[] prefixed = new byte[5 + wrapped.Length];
                Encoding.ASCII.GetBytes("DPAPI").CopyTo(prefixed, 0);
                Buffer.BlockCopy(wrapped, 0, prefixed, 5, wrapped.Length);
                string newB64 = Convert.ToBase64String(prefixed);

                var jo = JObject.Parse(File.ReadAllText(localStatePath, Encoding.UTF8));
                if (jo["os_crypt"] is JObject oc)
                    oc["encrypted_key"] = newB64;
                else
                    jo["os_crypt"] = new JObject { ["encrypted_key"] = newB64 };

                File.WriteAllText(localStatePath, jo.ToString(Formatting.None), new UTF8Encoding(false));
                return true;
            }
            catch { return false; }
        }

        // ============================================================
        // 3. Brave -> Waterfox Cross-Sync (Bookmarks & Language)
        // ============================================================

        internal static string GetBraveUserDataDir(string localAppDataOverride = null)
        {
            string local = !string.IsNullOrEmpty(localAppDataOverride)
                ? localAppDataOverride
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data");
        }

        internal static string ResolveWaterfoxCoreDir(string globalDirectory)
        {
            if (string.IsNullOrEmpty(globalDirectory)) return null;
            string cand = Path.Combine(globalDirectory, @"Waterfox\core");
            if (Directory.Exists(cand)) return cand;
            return null;
        }

        // Extracts ManagedBookmarks array cleanly from Chromium/Brave Bookmarks JSON.
        internal static JArray ExtractBraveManagedBookmarks(string braveUserDataDir)
        {
            var managed = new JArray();
            if (string.IsNullOrEmpty(braveUserDataDir) || !Directory.Exists(braveUserDataDir)) return managed;

            var files = new List<string>();
            string def = Path.Combine(braveUserDataDir, @"Default\Bookmarks");
            if (File.Exists(def)) files.Add(def);
            try
            {
                foreach (string d in Directory.GetDirectories(braveUserDataDir, "Profile *"))
                {
                    string pf = Path.Combine(d, "Bookmarks");
                    if (File.Exists(pf)) files.Add(pf);
                }
            }
            catch { }

            var items = new List<JObject>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string file in files)
            {
                try
                {
                    string raw;
                    using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                        raw = sr.ReadToEnd();

                    var jo = JObject.Parse(raw);
                    var roots = jo["roots"] as JObject;
                    if (roots == null) continue;
                    foreach (string rootName in new[] { "bookmark_bar", "other", "synced" })
                    {
                        var node = roots[rootName] as JObject;
                        if (node != null) CollectBookmarkChildren(node["children"] as JArray, items, seenUrls, 0);
                    }
                }
                catch { }
            }

            if (items.Count > 0)
            {
                managed.Add(new JObject { ["toplevel_name"] = "Brave Importados" });
                foreach (var it in items) managed.Add(it);
            }
            return managed;
        }

        private static void CollectBookmarkChildren(JArray children, List<JObject> output, HashSet<string> seenUrls, int depth)
        {
            if (children == null || depth > 4 || output.Count > 250) return;
            foreach (var tok in children)
            {
                var node = tok as JObject;
                if (node == null) continue;
                string type = Convert.ToString(node["type"]) ?? "";
                string name = Convert.ToString(node["name"]) ?? "";
                if (type.Equals("url", StringComparison.OrdinalIgnoreCase))
                {
                    string url = Convert.ToString(node["url"]) ?? "";
                    if (!string.IsNullOrWhiteSpace(url) &&
                        (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
                        seenUrls.Add(url))
                    {
                        output.Add(new JObject
                        {
                            ["name"] = string.IsNullOrWhiteSpace(name) ? url : name,
                            ["url"] = url
                        });
                    }
                }
                else if (type.Equals("folder", StringComparison.OrdinalIgnoreCase))
                {
                    var folderItems = new List<JObject>();
                    CollectBookmarkChildren(node["children"] as JArray, folderItems, seenUrls, depth + 1);
                    if (folderItems.Count > 0)
                    {
                        var chArr = new JArray();
                        foreach (var fi in folderItems) chArr.Add(fi);
                        output.Add(new JObject
                        {
                            ["name"] = string.IsNullOrWhiteSpace(name) ? "Carpeta Brave" : name,
                            ["children"] = chArr
                        });
                    }
                }
            }
        }

        internal static string ExtractBraveAcceptLanguages(string braveUserDataDir)
        {
            try
            {
                string prefsPath = Path.Combine(braveUserDataDir, @"Default\Preferences");
                if (!File.Exists(prefsPath)) return null;
                string raw;
                using (var fs = new FileStream(prefsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                    raw = sr.ReadToEnd();
                var jo = JObject.Parse(raw);
                string accept = Convert.ToString(jo["intl"]?["accept_languages"]);
                if (!string.IsNullOrWhiteSpace(accept)) return accept.Trim();
            }
            catch { }
            return null;
        }

        // Mirrors Brave bookmarks + language into Waterfox distribution/policies.json and user.js/HTML backup.
        internal static int SyncBraveDataToWaterfox(string braveUserDataDir, string waterfoxCoreDir, string roamingWaterfoxDir = null)
        {
            int exportedCount = 0;
            try
            {
                if (string.IsNullOrEmpty(braveUserDataDir) || !Directory.Exists(braveUserDataDir)) return 0;

                JArray managed = ExtractBraveManagedBookmarks(braveUserDataDir);
                exportedCount = Math.Max(0, managed.Count - 1);
                string braveLangs = ExtractBraveAcceptLanguages(braveUserDataDir);

                if (!string.IsNullOrEmpty(waterfoxCoreDir) && Directory.Exists(waterfoxCoreDir))
                {
                    if (managed.Count > 0 || !string.IsNullOrWhiteSpace(braveLangs))
                    {
                        AppInstaller.ConfigureWaterfoxDoh(
                            waterfoxCoreDir,
                            managedBookmarksOverride: managed.Count > 0 ? managed : null,
                            preferredAcceptLanguages: braveLangs);
                    }
                }

                // Also drop Netscape bookmarks-brave.html next to Waterfox profile(s) for manual import if wanted
                if (exportedCount > 0 && !string.IsNullOrEmpty(roamingWaterfoxDir))
                {
                    string profilesRoot = Path.Combine(roamingWaterfoxDir, "Profiles");
                    if (Directory.Exists(profilesRoot))
                    {
                        string html = BuildNetscapeBookmarksHtml(managed);
                        foreach (string profDir in Directory.GetDirectories(profilesRoot))
                        {
                            try { File.WriteAllText(Path.Combine(profDir, "bookmarks-brave.html"), html, new UTF8Encoding(false)); } catch { }
                        }
                    }
                }
            }
            catch { }
            return exportedCount;
        }

        private static string BuildNetscapeBookmarksHtml(JArray managed)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE NETSCAPE-Bookmark-file-1>");
            sb.AppendLine("<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">");
            sb.AppendLine("<TITLE>Brave Bookmarks</TITLE>");
            sb.AppendLine("<H1>Brave Bookmarks</H1>");
            sb.AppendLine("<DL><p>");
            AppendHtmlItems(sb, managed, 1);
            sb.AppendLine("</DL><p>");
            return sb.ToString();
        }

        private static void AppendHtmlItems(StringBuilder sb, JArray arr, int indent)
        {
            if (arr == null) return;
            string pad = new string(' ', indent * 2);
            foreach (var tok in arr)
            {
                var obj = tok as JObject;
                if (obj == null) continue;
                if (obj["toplevel_name"] != null) continue;
                string url = Convert.ToString(obj["url"]);
                string name = System.Net.WebUtility.HtmlEncode(Convert.ToString(obj["name"]) ?? "");
                if (!string.IsNullOrEmpty(url))
                {
                    sb.AppendLine(pad + "<DT><A HREF=\"" + System.Net.WebUtility.HtmlEncode(url) + "\">" + name + "</A>");
                }
                else if (obj["children"] is JArray ch)
                {
                    sb.AppendLine(pad + "<DT><H3>" + name + "</H3>");
                    sb.AppendLine(pad + "<DL><p>");
                    AppendHtmlItems(sb, ch, indent + 1);
                    sb.AppendLine(pad + "</DL><p>");
                }
            }
        }

        // ============================================================
        // 4. Windows Preferences & Custom Wallpaper Persistence
        // ============================================================

        private const string MouseSubKey = @"Control Panel\Mouse";
        private const string PersonalizeSubKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        private const string ExplorerAdvSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

        private static readonly string[] MouseStringKeys = { "MouseSensitivity", "MouseSpeed", "MouseThreshold1", "MouseThreshold2", "SwapMouseButtons" };
        private static readonly string[] DesktopStringKeys = { "Wallpaper", "WallpaperStyle", "TileWallpaper" };
        private static readonly string[] DesktopDwordKeys = { "LogPixels", "Win8DpiScaling" };
        private static readonly string[] PersonalizeDwordKeys = { "AppsUseLightTheme", "SystemUsesLightTheme", "EnableTransparency", "ColorPrevalence" };
        private static readonly string[] ExplorerAdvDwordKeys = { "TaskbarAl", "HideFileExt", "Hidden", "ShowTaskViewButton", "TaskbarDa", "TaskbarMn", "LaunchTo" };

        private static readonly HashSet<string> WallpaperExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".bmp"
        };

        internal sealed class WindowsPrefsSnapshot
        {
            public Dictionary<string, string> Mouse = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> DesktopStrings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, int> DesktopDwords = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, int> Personalize = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, int> ExplorerAdvanced = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }

        internal static WindowsPrefsSnapshot CaptureWindowsPrefsSnapshot(RegistryKey rootOverride = null)
        {
            RegistryKey root = rootOverride ?? Registry.CurrentUser;
            var snap = new WindowsPrefsSnapshot();
            ReadSelectedStrings(root, MouseSubKey, MouseStringKeys, snap.Mouse);
            ReadSelectedStrings(root, DesktopSubKey, DesktopStringKeys, snap.DesktopStrings);
            ReadSelectedDwords(root, DesktopSubKey, DesktopDwordKeys, snap.DesktopDwords);
            ReadSelectedDwords(root, PersonalizeSubKey, PersonalizeDwordKeys, snap.Personalize);
            ReadSelectedDwords(root, ExplorerAdvSubKey, ExplorerAdvDwordKeys, snap.ExplorerAdvanced);
            return snap;
        }

        internal static string CaptureWindowsPrefsJson(RegistryKey rootOverride = null)
        {
            return JsonConvert.SerializeObject(CaptureWindowsPrefsSnapshot(rootOverride), Formatting.Indented);
        }

        internal static string ComputeWindowsPrefsSignature(RegistryKey rootOverride = null)
        {
            try
            {
                string json = CaptureWindowsPrefsJson(rootOverride);
                using (var sha = SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(json));
                    var sb = new StringBuilder(h.Length * 2);
                    foreach (byte b in h) sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }
            catch { return ""; }
        }

        internal static bool RestoreWindowsPrefsJson(string json, bool applyToSystem = true, RegistryKey rootOverride = null)
        {
            if (string.IsNullOrWhiteSpace(json)) return false;
            var snap = JsonConvert.DeserializeObject<WindowsPrefsSnapshot>(json);
            if (snap == null) return false;

            RegistryKey root = rootOverride ?? Registry.CurrentUser;
            WriteSelectedStrings(root, MouseSubKey, snap.Mouse);
            WriteSelectedStrings(root, DesktopSubKey, snap.DesktopStrings);
            WriteSelectedDwords(root, DesktopSubKey, snap.DesktopDwords);
            WriteSelectedDwords(root, PersonalizeSubKey, snap.Personalize);
            WriteSelectedDwords(root, ExplorerAdvSubKey, snap.ExplorerAdvanced);

            if (applyToSystem)
            {
                try
                {
                    NativeMethods.BroadcastSettingChange("ImmersiveColorSet");
                    NativeMethods.BroadcastSettingChange("TraySettings");
                    NativeMethods.BroadcastSettingChange("Environment");
                }
                catch { }
            }
            return true;
        }

        internal static string ResolveActiveWallpaperPath(RegistryKey rootOverride = null)
        {
            try
            {
                RegistryKey root = rootOverride ?? Registry.CurrentUser;
                using (var k = root.OpenSubKey(DesktopSubKey, false))
                {
                    string wp = Convert.ToString(k != null ? k.GetValue("Wallpaper") : null) ?? "";
                    if (!string.IsNullOrWhiteSpace(wp) && File.Exists(wp))
                        return wp.Trim();
                }
            }
            catch { }
            return null;
        }

        internal static bool IsValidCustomWallpaperPath(string filePath, long maxBytes = 8L * 1024 * 1024)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
                string ext = Path.GetExtension(filePath);
                if (string.IsNullOrEmpty(ext) || !WallpaperExtensions.Contains(ext)) return false;
                long len = new FileInfo(filePath).Length;
                return len > 1024 && len <= maxBytes;
            }
            catch { return false; }
        }

        internal static string StageCustomWallpaper(string winCfgStageDir, string wallpaperPathOverride = null)
        {
            try
            {
                string src = !string.IsNullOrEmpty(wallpaperPathOverride) ? wallpaperPathOverride : ResolveActiveWallpaperPath();
                if (!IsValidCustomWallpaperPath(src)) return null;
                string name = Path.GetFileName(src) ?? "";
                // Skip staging the auto-generated abstract default wallpaper
                if (name.Equals("desktop_bg.png", StringComparison.OrdinalIgnoreCase)) return null;

                string ext = Path.GetExtension(src).ToLowerInvariant();
                Directory.CreateDirectory(winCfgStageDir);
                string dst = Path.Combine(winCfgStageDir, "custom_wallpaper" + ext);
                File.Copy(src, dst, true);
                return dst;
            }
            catch { return null; }
        }

        internal static string RestoreCustomWallpaper(string extractedWinCfgDir, string localAppDataOverride = null, bool applyToSystem = true)
        {
            try
            {
                if (string.IsNullOrEmpty(extractedWinCfgDir) || !Directory.Exists(extractedWinCfgDir)) return null;
                string hit = Directory.EnumerateFiles(extractedWinCfgDir, "custom_wallpaper.*")
                    .FirstOrDefault(f => IsValidCustomWallpaperPath(f));
                if (string.IsNullOrEmpty(hit)) return null;

                string local = !string.IsNullOrEmpty(localAppDataOverride)
                    ? localAppDataOverride
                    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                Directory.CreateDirectory(local);
                string dst = Path.Combine(local, Path.GetFileName(hit));
                File.Copy(hit, dst, true);

                if (applyToSystem)
                {
                    BackgroundTasks.SetPreferredWallpaperPath(dst);
                    NativeMethods.SetDesktopWallpaper(dst);
                }
                return dst;
            }
            catch { return null; }
        }

        private static void ReadSelectedStrings(RegistryKey root, string subKey, string[] names, Dictionary<string, string> target)
        {
            try
            {
                using (var k = root.OpenSubKey(subKey, false))
                {
                    if (k == null) return;
                    foreach (string n in names)
                    {
                        object v = k.GetValue(n);
                        if (v != null) target[n] = Convert.ToString(v);
                    }
                }
            }
            catch { }
        }

        private static void ReadSelectedDwords(RegistryKey root, string subKey, string[] names, Dictionary<string, int> target)
        {
            try
            {
                using (var k = root.OpenSubKey(subKey, false))
                {
                    if (k == null) return;
                    foreach (string n in names)
                    {
                        object v = k.GetValue(n);
                        if (v == null) continue;
                        int iv;
                        if (int.TryParse(Convert.ToString(v), out iv)) target[n] = iv;
                    }
                }
            }
            catch { }
        }

        private static void WriteSelectedStrings(RegistryKey root, string subKey, Dictionary<string, string> values)
        {
            if (values == null || values.Count == 0) return;
            try
            {
                using (var k = root.CreateSubKey(subKey, true))
                {
                    if (k == null) return;
                    foreach (var kv in values)
                        if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null)
                            k.SetValue(kv.Key, kv.Value, RegistryValueKind.String);
                }
            }
            catch { }
        }

        private static void WriteSelectedDwords(RegistryKey root, string subKey, Dictionary<string, int> values)
        {
            if (values == null || values.Count == 0) return;
            try
            {
                using (var k = root.CreateSubKey(subKey, true))
                {
                    if (k == null) return;
                    foreach (var kv in values)
                        if (!string.IsNullOrEmpty(kv.Key))
                            k.SetValue(kv.Key, kv.Value, RegistryValueKind.DWord);
                }
            }
            catch { }
        }
    }
}
