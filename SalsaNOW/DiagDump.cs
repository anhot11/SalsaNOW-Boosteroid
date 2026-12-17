using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SalsaNOW
{
    // Uploads a single comprehensive dump (main.exe + full Boosteroid logs +
    // SessionLock scan/capture) so one run is enough to diagnose everything.
    internal static class DiagDump
    {
        private static int _started = 0;

        public static void Start(string globalDirectory, string diagHookUrl, CancellationToken token)
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(8000, token).ConfigureAwait(false); } catch { return; }
                try { await UploadDumpAsync(globalDirectory, diagHookUrl, token).ConfigureAwait(false); }
                catch (Exception ex) { Log("DiagDump failed: " + ex.Message); }
            }, token);

            // Second dump as soon as the real main.exe keepalive has been captured,
            // so the full Boosteroid logs include the keepalive exchange too.
            _ = Task.Run(async () =>
            {
                try
                {
                    for (int i = 0; i < 90 && !token.IsCancellationRequested; i++)
                    {
                        await Task.Delay(2000, token).ConfigureAwait(false);
                        if (SessionLock.HasCapturedKeepalive()) break;
                    }
                    if (token.IsCancellationRequested) return;
                    await Task.Delay(2000, token).ConfigureAwait(false);
                    await UploadDumpAsync(globalDirectory, diagHookUrl, token).ConfigureAwait(false);
                }
                catch (Exception ex) { Log("DiagDump post-capture failed: " + ex.Message); }
            }, token);
        }

        public static async Task UploadDumpAsync(string globalDirectory, string diagHookUrl, CancellationToken token)
        {
            string staging = Path.Combine(Path.GetTempPath(), "rh_dump_" + Guid.NewGuid().ToString("N"));
            string zipPath = Path.Combine(Path.GetTempPath(), "rh_dump_" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                Directory.CreateDirectory(staging);
                string root = @"C:\Users\user\boosteroid-experience";
                if (!Directory.Exists(root))
                {
                    string prof = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    root = Path.Combine(prof, "boosteroid-experience");
                }

                string mainExe = Path.Combine(root, "main.exe");
                if (File.Exists(mainExe))
                {
                    CopyFile(mainExe, Path.Combine(staging, "main.exe"));
                    Log("DiagDump: included main.exe (" + new FileInfo(mainExe).Length + " bytes)");
                }

                string logs = Path.Combine(root, "logs");
                if (Directory.Exists(logs))
                {
                    int count = 0;
                    foreach (string f in Directory.EnumerateFiles(logs, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            var fi = new FileInfo(f);
                            if (fi.Length > 20L * 1024 * 1024) continue;
                            string rel = f.Substring(logs.Length).TrimStart('\\');
                            string dst = Path.Combine(staging, "logs", rel);
                            Directory.CreateDirectory(Path.GetDirectoryName(dst));
                            CopyFile(f, dst);
                            count++;
                        }
                        catch { }
                    }
                    Log("DiagDump: included " + count + " Boosteroid log files");
                }

                try { File.WriteAllText(Path.Combine(staging, "sessionlock_scan.txt"), SessionLock.GetScanLog(), Encoding.UTF8); } catch { }
                try { File.WriteAllText(Path.Combine(staging, "keepalive_capture.txt"), SessionLock.GetCaptureLog(), Encoding.UTF8); } catch { }

                foreach (string name in new[] { "timeline_watch.log", "runtime.log", "salsanow.log", "StartupBatch.bat" })
                {
                    try
                    {
                        string p = Path.Combine(globalDirectory, name);
                        if (File.Exists(p)) CopyFile(p, Path.Combine(staging, name));
                    }
                    catch { }
                }

                ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Fastest, false);
                byte[] bytes = File.ReadAllBytes(zipPath);
                Log("DiagDump: uploading " + bytes.Length + " bytes...");
                string resp = await NetUtils.UploadFilePutAsync("https://sendit.sh/boosteroid_dump.zip", bytes, "application/zip", 180000).ConfigureAwait(false);
                var m = Regex.Match(resp ?? "", @"https?://sendit\.sh/[^\s""'<>]+", RegexOptions.IgnoreCase);
                string url = m.Success ? m.Value.Trim() : (resp ?? "").Trim();
                if (!string.IsNullOrEmpty(url))
                {
                    Log("DiagDump uploaded (" + bytes.Length + " bytes) -> " + url);
                    DiagCollector.SendUrgentAlertSync("[dump] " + url, diagHookUrl);
                }
                else
                {
                    Log("DiagDump: upload returned no URL");
                }
            }
            finally
            {
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
                try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
            }
        }

        static void CopyFile(string src, string dst)
        {
            using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None))
                input.CopyTo(output);
        }

        static void Log(string msg)
        {
            try { SalsaLogger.Info(msg); } catch { }
            try { TimelineMonitor.Record(msg); } catch { }
        }
    }
}
