using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SalsaNOW
{
    // Installs portable AI tools (OpenCode Infinite from GitLab, Claude Code, Gemini CLI, Codex CLI, Ollama),
    // records installed selections in %APPDATA%\RuntimeHost\ai_manifest.json, and auto-reinstalls them
    // on subsequent Boosteroid sessions alongside DataSync's account & chat-history restore.
    internal static class AiManager
    {
        internal sealed class AiToolSpec
        {
            public readonly string Id;
            public readonly string DisplayName;
            public readonly string Description;

            public AiToolSpec(string id, string displayName, string description)
            {
                Id = id;
                DisplayName = displayName;
                Description = description;
            }
        }

        private const string OpenCodeInfiniteRepo = "https://gitlab.com/jekooo/opencode-infinite";
        private const string OpenCodeRuneManifestUrl = "https://gitlab.com/jekooo/opencode-infinite/-/raw/main/latest-rune.yml";
        private const string OpenCodeRuneFallbackUrl = "https://gitlab.com/api/v4/projects/88367491/packages/generic/opencode-infinite/2.66.1/opencode-rune-win-x64.zip";
        private const string OpenCodeInfiniteBatUrl = "https://gitlab.com/jekooo/opencode-infinite/-/raw/main/OpenCode%20Infinite.bat";
        private const string OpenCodeCliReleaseApi = "https://api.github.com/repos/anomalyco/opencode/releases/latest";
        private const string NodeIndexUrl = "https://nodejs.org/dist/index.json";
        private const string NodeFallbackUrl = "https://nodejs.org/dist/v22.24.0/node-v22.24.0-win-x64.zip";
        private const string OllamaZipUrl = "https://ollama.com/download/ollama-windows-amd64.zip";

        internal static readonly AiToolSpec[] Catalog = new[]
        {
            new AiToolSpec("opencode-rune", "OpenCode Infinite Desktop (Rune)", "App nativa Rust de jekooo/opencode-infinite (GitLab) con rotacion de IP"),
            new AiToolSpec("opencode-cli", "OpenCode Infinite CLI (.bat + opencode.exe)", "Launcher terminal/web de jekooo/opencode-infinite + OpenCode CLI"),
            new AiToolSpec("claude", "Claude Code CLI", "CLI oficial de Anthropic (@anthropic-ai/claude-code)"),
            new AiToolSpec("gemini", "Gemini CLI", "CLI oficial de Google (@google/gemini-cli)"),
            new AiToolSpec("codex", "Codex CLI", "CLI oficial de OpenAI (@openai/codex)"),
            new AiToolSpec("ollama", "Ollama (GPU Local)", "Motor local de modelos GGUF con carpeta en S:\\AI\\OllamaModels")
        };

        private static readonly SemaphoreSlim NodeInstallLock = new SemaphoreSlim(1, 1);
        private static readonly object ManifestLock = new object();

        public static string GetManifestPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "RuntimeHost", "ai_manifest.json");
        }

        public static string NormalizeId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "";
            switch (id.Trim().ToLowerInvariant())
            {
                case "1":
                case "opencode":
                case "opencode-infinite":
                case "opencode-rune":
                case "rune":
                    return "opencode-rune";
                case "2":
                case "opencode-cli":
                case "opencode-bat":
                    return "opencode-cli";
                case "3":
                case "claude":
                case "claude-code":
                    return "claude";
                case "4":
                case "gemini":
                case "gemini-cli":
                    return "gemini";
                case "5":
                case "codex":
                case "codex-cli":
                    return "codex";
                case "6":
                case "ollama":
                    return "ollama";
                default:
                    return "";
            }
        }

        public static List<string> LoadManifest(string overridePath = null)
        {
            lock (ManifestLock)
            {
                string path = string.IsNullOrEmpty(overridePath) ? GetManifestPath() : overridePath;
                try
                {
                    if (!File.Exists(path)) return new List<string>();
                    var list = JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(path));
                    var result = new List<string>();
                    if (list != null)
                    {
                        foreach (string raw in list)
                        {
                            string norm = NormalizeId(raw);
                            if (!string.IsNullOrEmpty(norm) && !result.Contains(norm, StringComparer.OrdinalIgnoreCase))
                                result.Add(norm);
                        }
                    }
                    return result;
                }
                catch { return new List<string>(); }
            }
        }

        public static void SaveManifest(List<string> ids, string overridePath = null)
        {
            lock (ManifestLock)
            {
                string path = string.IsNullOrEmpty(overridePath) ? GetManifestPath() : overridePath;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var clean = new List<string>();
                if (ids != null)
                {
                    foreach (string raw in ids)
                    {
                        string norm = NormalizeId(raw);
                        if (!string.IsNullOrEmpty(norm) && !clean.Contains(norm, StringComparer.OrdinalIgnoreCase))
                            clean.Add(norm);
                    }
                }
                File.WriteAllText(path, JsonConvert.SerializeObject(clean, Formatting.Indented), Encoding.UTF8);
            }
        }

        public static void RecordInstalledAi(string id, string overridePath = null)
        {
            string norm = NormalizeId(id);
            if (string.IsNullOrEmpty(norm)) return;
            lock (ManifestLock)
            {
                var list = LoadManifest(overridePath);
                if (!list.Contains(norm, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(norm);
                    SaveManifest(list, overridePath);
                }
            }
        }

        public static bool RemoveInstalledAi(string id, string overridePath = null)
        {
            string norm = NormalizeId(id);
            if (string.IsNullOrEmpty(norm)) return false;
            lock (ManifestLock)
            {
                var list = LoadManifest(overridePath);
                int removed = list.RemoveAll(x => string.Equals(x, norm, StringComparison.OrdinalIgnoreCase));
                if (removed > 0) SaveManifest(list, overridePath);
                return removed > 0;
            }
        }

        // Prefers S:\AI (~140 GB free on Boosteroid) when S:\ is writable, falling back to RuntimeData\AI.
        public static string GetAiBaseDir(string globalDirectory)
        {
            const string driveS = @"S:\AI";
            try
            {
                if (Directory.Exists(@"S:\"))
                {
                    Directory.CreateDirectory(driveS);
                    string probe = Path.Combine(driveS, ".write_test");
                    File.WriteAllText(probe, "");
                    File.Delete(probe);
                    return driveS;
                }
            }
            catch { }

            string fallback = Path.Combine(globalDirectory, "AI");
            Directory.CreateDirectory(fallback);
            return fallback;
        }

        public static void PrintCatalogStatus()
        {
            var saved = new HashSet<string>(LoadManifest(), StringComparer.OrdinalIgnoreCase);
            Console.WriteLine("IAs registradas para auto-instalacion entre sesiones:");
            int i = 1;
            foreach (var spec in Catalog)
            {
                string mark = saved.Contains(spec.Id) ? "[ACTIVA]" : "[  --  ]";
                Console.WriteLine("  [" + i + "] " + mark + " " + spec.Id.PadRight(14) + " - " + spec.DisplayName);
                i++;
            }
        }

        public static void WriteInstallerBat(string exeLoc, string globalDirectory)
        {
            try
            {
                if (string.IsNullOrEmpty(exeLoc)) return;
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string batPath = Path.Combine(desktop, "Instalar_IAs.bat");
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string cmdExe = Path.Combine(winDir, @"System32\cmd.exe");

                var sb = new StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("title Instalador de IAs - RuntimeHost Boosteroid");
                sb.AppendLine(":menu");
                sb.AppendLine("cls");
                sb.AppendLine("echo ================================================================");
                sb.AppendLine("echo   INSTALADOR PORTABLE DE IAs (Auto-guardado entre sesiones)");
                sb.AppendLine("echo ================================================================");
                sb.AppendLine("echo.");
                sb.AppendLine("\"" + exeLoc + "\" --list-ais");
                sb.AppendLine("echo.");
                sb.AppendLine("echo   [1] Instalar OpenCode Infinite Desktop (Rune - jekooo/opencode-infinite)");
                sb.AppendLine("echo   [2] Instalar OpenCode Infinite CLI (.bat oficial + opencode.exe)");
                sb.AppendLine("echo   [3] Instalar Claude Code CLI (Anthropic)");
                sb.AppendLine("echo   [4] Instalar Gemini CLI (Google)");
                sb.AppendLine("echo   [5] Instalar Codex CLI (OpenAI)");
                sb.AppendLine("echo   [6] Instalar Ollama (LLMs locales en GPU / S:\\AI\\OllamaModels)");
                sb.AppendLine("echo   [7] Quitar una IA de la auto-instalacion");
                sb.AppendLine("echo   [0] Salir");
                sb.AppendLine("echo.");
                sb.AppendLine("set \"op=\"");
                sb.AppendLine("set /p \"op=Elige una opcion [0-7]: \"");
                sb.AppendLine("if \"%op%\"==\"0\" exit /b 0");
                sb.AppendLine("if \"%op%\"==\"1\" ( \"" + exeLoc + "\" --install-ai opencode-rune & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"2\" ( \"" + exeLoc + "\" --install-ai opencode-cli & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"3\" ( \"" + exeLoc + "\" --install-ai claude & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"4\" ( \"" + exeLoc + "\" --install-ai gemini & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"5\" ( \"" + exeLoc + "\" --install-ai codex & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"6\" ( \"" + exeLoc + "\" --install-ai ollama & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"7\" goto remove_ai");
                sb.AppendLine("goto menu");
                sb.AppendLine(":remove_ai");
                sb.AppendLine("set \"rmid=\"");
                sb.AppendLine("set /p \"rmid=Escribe el ID o numero (1-6) a quitar (Enter=volver): \"");
                sb.AppendLine("if \"%rmid%\"==\"\" goto menu");
                sb.AppendLine("\"" + exeLoc + "\" --uninstall-ai \"%rmid%\"");
                sb.AppendLine("pause");
                sb.AppendLine("goto menu");

                File.WriteAllText(batPath, sb.ToString(), Encoding.ASCII);
                AppInstaller.CreateAppShortcuts("Instalar IAs", cmdExe, desktop, "/c \"\"" + batPath + "\"\"");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Could not write Instalar_IAs.bat: " + ex.Message);
            }
        }

        // Restores previously installed AIs asynchronously after DataSync restored accounts/chats.
        public static void StartAutoRestoreBackground(string globalDirectory, string exeLoc, CancellationToken token)
        {
            var list = LoadManifest();
            if (list.Count == 0) return;
            SalsaLogger.Info("AI auto-restore queued (" + list.Count + "): " + string.Join(", ", list));
            _ = Task.Run(async () =>
            {
                try
                {
                    var tasks = list.Select(id => InstallAiAsync(id, globalDirectory, recordInManifest: false, triggerSync: false, exeLoc: exeLoc, token: token)).ToArray();
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                    SalsaLogger.Info("AI auto-restore completed.");
                }
                catch (Exception ex)
                {
                    SalsaLogger.Warn("AI auto-restore error: " + ex.Message);
                }
            }, token);
        }

        public static async Task<bool> InstallAiAsync(
            string rawId,
            string globalDirectory,
            bool recordInManifest,
            bool triggerSync,
            string exeLoc,
            CancellationToken token)
        {
            string id = NormalizeId(rawId);
            if (string.IsNullOrEmpty(id))
            {
                SalsaLogger.Error("IA desconocida: " + rawId);
                return false;
            }

            string aiBase = GetAiBaseDir(globalDirectory);
            bool ok = false;
            try
            {
                switch (id)
                {
                    case "opencode-rune":
                        ok = await InstallOpenCodeInfiniteRuneAsync(aiBase, token).ConfigureAwait(false);
                        break;
                    case "opencode-cli":
                        ok = await InstallOpenCodeInfiniteCliAsync(aiBase, token).ConfigureAwait(false);
                        break;
                    case "claude":
                        ok = await InstallNpmAiAsync(aiBase, "@anthropic-ai/claude-code", "claude", "Claude Code", token).ConfigureAwait(false);
                        break;
                    case "gemini":
                        ok = await InstallNpmAiAsync(aiBase, "@google/gemini-cli", "gemini", "Gemini CLI", token).ConfigureAwait(false);
                        break;
                    case "codex":
                        ok = await InstallNpmAiAsync(aiBase, "@openai/codex", "codex", "Codex CLI", token).ConfigureAwait(false);
                        break;
                    case "ollama":
                        ok = await InstallOllamaAsync(aiBase, token).ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception ex)
            {
                SalsaLogger.Error("Error instalando " + id + ": " + NetUtils.DescribeError(ex));
                return false;
            }

            if (ok && recordInManifest)
            {
                RecordInstalledAi(id);
                SalsaLogger.Info("Guardado en auto-instalacion para proximas sesiones: " + id);
                if (triggerSync && DataSync.HasSecretConfigured())
                {
                    try { await DataSync.UploadNowAsync(globalDirectory, exeLoc, token, 60000).ConfigureAwait(false); } catch { }
                }
            }
            return ok;
        }

        internal static string ParseRuneManifestZipUrl(string yaml)
        {
            if (string.IsNullOrEmpty(yaml)) return null;
            var m = Regex.Match(yaml, @"^\s*url:\s*(https://[^\s""']+\.zip)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        private static async Task<string> ResolveOpenCodeRuneZipUrlAsync()
        {
            try
            {
                string yml = await NetUtils.DownloadStringAsync(OpenCodeRuneManifestUrl, 12000).ConfigureAwait(false);
                string url = ParseRuneManifestZipUrl(yml);
                if (!string.IsNullOrEmpty(url)) return url;
            }
            catch { }
            return OpenCodeRuneFallbackUrl;
        }

        private static async Task<bool> InstallOpenCodeInfiniteRuneAsync(string aiBase, CancellationToken token)
        {
            string appDir = Path.Combine(aiBase, "OpenCode-Infinite");
            string existingExe = FindFirstFile(appDir, "opencode-desktop.exe");
            if (string.IsNullOrEmpty(existingExe))
            {
                string zipUrl = await ResolveOpenCodeRuneZipUrlAsync().ConfigureAwait(false);
                SalsaLogger.Info("Descargando OpenCode Infinite Desktop (Rune) desde " + OpenCodeInfiniteRepo + "...");
                await DownloadAndExtractZipAsync(zipUrl, appDir, "opencode-rune", token).ConfigureAwait(false);
                existingExe = FindFirstFile(appDir, "opencode-desktop.exe");
                if (string.IsNullOrEmpty(existingExe))
                    throw new FileNotFoundException("No se encontro opencode-desktop.exe tras extraer OpenCode Infinite Rune.");
            }

            string binDir = Path.GetDirectoryName(existingExe);
            // Also fetch the companion OpenCode Infinite.bat next to the portable app
            try
            {
                string batTarget = Path.Combine(appDir, "OpenCode Infinite.bat");
                if (!File.Exists(batTarget))
                    await NetUtils.DownloadFileAsync(OpenCodeInfiniteBatUrl, batTarget, 30000).ConfigureAwait(false);
            }
            catch { }

            string cliExe = FindFirstFile(appDir, "opencode-cli.exe");
            if (!string.IsNullOrEmpty(cliExe))
                AddDirToUserPath(Path.GetDirectoryName(cliExe));
            AddDirToUserPath(binDir);
            AppInstaller.CreateAppShortcuts("OpenCode Infinite", existingExe, binDir);
            SalsaLogger.Info("OpenCode Infinite Desktop listo: " + existingExe);
            return true;
        }

        private static async Task<bool> InstallOpenCodeInfiniteCliAsync(string aiBase, CancellationToken token)
        {
            string cliDir = Path.Combine(aiBase, "OpenCode-Infinite-CLI");
            Directory.CreateDirectory(cliDir);
            string batPath = Path.Combine(cliDir, "OpenCode Infinite.bat");
            if (!File.Exists(batPath))
            {
                SalsaLogger.Info("Descargando OpenCode Infinite.bat desde " + OpenCodeInfiniteRepo + "...");
                await NetUtils.DownloadFileAsync(OpenCodeInfiniteBatUrl, batPath + ".download", 45000).ConfigureAwait(false);
                if (File.Exists(batPath)) File.Delete(batPath);
                File.Move(batPath + ".download", batPath);
            }

            string ocExe = FindFirstFile(cliDir, "opencode.exe");
            if (string.IsNullOrEmpty(ocExe))
            {
                string zipUrl = await ResolveOpenCodeCliZipUrlAsync().ConfigureAwait(false);
                SalsaLogger.Info("Descargando OpenCode CLI para OpenCode Infinite...");
                await DownloadAndExtractZipAsync(zipUrl, cliDir, "opencode-cli", token).ConfigureAwait(false);
                ocExe = FindFirstFile(cliDir, "opencode.exe");
                if (string.IsNullOrEmpty(ocExe))
                    throw new FileNotFoundException("No se encontro opencode.exe tras extraer OpenCode CLI.");
            }

            string binDir = Path.GetDirectoryName(ocExe);
            AddDirToUserPath(binDir);
            if (!string.Equals(binDir, cliDir, StringComparison.OrdinalIgnoreCase))
                AddDirToUserPath(cliDir);

            string cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\cmd.exe");
            AppInstaller.CreateAppShortcuts("OpenCode Infinite CLI", cmdExe, cliDir, "/k \"\"" + batPath + "\"\"");
            SalsaLogger.Info("OpenCode Infinite CLI listo: " + batPath);
            return true;
        }

        private static async Task<string> ResolveOpenCodeCliZipUrlAsync()
        {
            string json = await NetUtils.DownloadStringAsync(OpenCodeCliReleaseApi, 15000).ConfigureAwait(false);
            var jo = JObject.Parse(json);
            var assets = jo["assets"] as JArray;
            if (assets != null)
            {
                foreach (var a in assets)
                {
                    string name = Convert.ToString(a["name"]) ?? "";
                    if (name.Equals("opencode-windows-x64.zip", StringComparison.OrdinalIgnoreCase))
                        return Convert.ToString(a["browser_download_url"]);
                }
            }
            throw new InvalidOperationException("No se encontro opencode-windows-x64.zip en GitHub releases.");
        }

        private static async Task<string> EnsureNodeJsAsync(string aiBase, CancellationToken token)
        {
            string nodeBase = Path.Combine(aiBase, "NodeJS");
            await NodeInstallLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                string nodeExe = FindFirstFile(nodeBase, "node.exe");
                if (string.IsNullOrEmpty(nodeExe))
                {
                    string nodeUrl = await ResolveNodeLtsZipUrlAsync().ConfigureAwait(false);
                    SalsaLogger.Info("Instalando Node.js LTS portable para CLIs de IA...");
                    await DownloadAndExtractZipAsync(nodeUrl, nodeBase, "nodejs", token).ConfigureAwait(false);
                    nodeExe = FindFirstFile(nodeBase, "node.exe");
                    if (string.IsNullOrEmpty(nodeExe))
                        throw new FileNotFoundException("No se encontro node.exe tras extraer Node.js.");
                }
                string nodeDir = Path.GetDirectoryName(nodeExe);
                string npmGlobal = Path.Combine(nodeBase, "npm-global");
                Directory.CreateDirectory(npmGlobal);
                AddDirToUserPath(nodeDir);
                AddDirToUserPath(npmGlobal);
                return nodeDir;
            }
            finally
            {
                NodeInstallLock.Release();
            }
        }

        private static async Task<string> ResolveNodeLtsZipUrlAsync()
        {
            try
            {
                string json = await NetUtils.DownloadStringAsync(NodeIndexUrl, 12000).ConfigureAwait(false);
                var arr = JArray.Parse(json);
                foreach (var row in arr)
                {
                    string ver = Convert.ToString(row["version"]) ?? "";
                    var lts = row["lts"];
                    if (ver.StartsWith("v22.", StringComparison.OrdinalIgnoreCase) && lts != null && lts.Type != JTokenType.Boolean)
                        return "https://nodejs.org/dist/" + ver + "/node-" + ver + "-win-x64.zip";
                }
            }
            catch { }
            return NodeFallbackUrl;
        }

        private static async Task<bool> InstallNpmAiAsync(string aiBase, string npmPackage, string cmdName, string displayName, CancellationToken token)
        {
            string nodeDir = await EnsureNodeJsAsync(aiBase, token).ConfigureAwait(false);
            string npmGlobal = Path.Combine(aiBase, "NodeJS", "npm-global");
            string npmCmd = Path.Combine(nodeDir, "npm.cmd");
            string targetCmd = Path.Combine(npmGlobal, cmdName + ".cmd");

            if (!File.Exists(targetCmd))
            {
                SalsaLogger.Info("Instalando " + displayName + " (" + npmPackage + ")...");
                var psi = new ProcessStartInfo("cmd.exe", "/c \"\"" + npmCmd + "\" install -g --prefix \"" + npmGlobal + "\" " + npmPackage + "\"")
                {
                    WorkingDirectory = nodeDir,
                    UseShellExecute = false,
                    CreateNoWindow = false
                };
                string curPath = Environment.GetEnvironmentVariable("PATH") ?? "";
                psi.EnvironmentVariables["PATH"] = nodeDir + ";" + npmGlobal + ";" + curPath;
                using (var p = Process.Start(psi))
                {
                    if (p == null) throw new InvalidOperationException("No se pudo iniciar npm.");
                    await Task.Run(() => p.WaitForExit(300000), token).ConfigureAwait(false);
                    if (p.ExitCode != 0)
                        throw new InvalidOperationException("npm install devolvio codigo " + p.ExitCode + " para " + npmPackage);
                }
            }

            string winCmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\cmd.exe");
            string workDir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            AppInstaller.CreateAppShortcuts(displayName, winCmd, workDir, "/k \"\"" + targetCmd + "\"\"");
            SalsaLogger.Info(displayName + " listo: " + targetCmd);
            return true;
        }

        private static async Task<bool> InstallOllamaAsync(string aiBase, CancellationToken token)
        {
            string ollamaDir = Path.Combine(aiBase, "Ollama");
            string modelsDir = Path.Combine(aiBase, "OllamaModels");
            Directory.CreateDirectory(modelsDir);

            string ollamaExe = FindFirstFile(ollamaDir, "ollama.exe");
            if (string.IsNullOrEmpty(ollamaExe))
            {
                SalsaLogger.Info("Descargando Ollama portable en " + ollamaDir + "...");
                await DownloadAndExtractZipAsync(OllamaZipUrl, ollamaDir, "ollama", token).ConfigureAwait(false);
                ollamaExe = FindFirstFile(ollamaDir, "ollama.exe");
                if (string.IsNullOrEmpty(ollamaExe))
                    throw new FileNotFoundException("No se encontro ollama.exe tras extraer Ollama.");
            }

            string binDir = Path.GetDirectoryName(ollamaExe);
            AddDirToUserPath(binDir);
            Environment.SetEnvironmentVariable("OLLAMA_MODELS", modelsDir, EnvironmentVariableTarget.Process);
            try
            {
                using (var env = Registry.CurrentUser.CreateSubKey("Environment", true))
                    env?.SetValue("OLLAMA_MODELS", modelsDir, RegistryValueKind.String);
                NativeMethods.BroadcastSettingChange("Environment");
            }
            catch { }

            string winCmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\cmd.exe");
            AppInstaller.CreateAppShortcuts("Ollama Terminal", winCmd, binDir, "/k \"echo Ollama listo (modelos en " + modelsDir + ") & ollama --version\"");
            SalsaLogger.Info("Ollama listo (modelos en " + modelsDir + ").");
            return true;
        }

        private static async Task DownloadAndExtractZipAsync(string url, string destDir, string label, CancellationToken token)
        {
            string tmpZip = destDir + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".zip";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destDir));
                await NetUtils.DownloadFileAsync(url, tmpZip, 600000).ConfigureAwait(false);
                AppInstaller.VerifyDownloadedSize(tmpZip, label);
                if (token.IsCancellationRequested) return;
                if (Directory.Exists(destDir))
                {
                    try { Directory.Delete(destDir, true); } catch { }
                }
                Directory.CreateDirectory(destDir);
                ZipFile.ExtractToDirectory(tmpZip, destDir);
                NativeMethods.UnblockDirectory(destDir);
            }
            finally
            {
                try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
            }
        }

        private static string FindFirstFile(string rootDir, string fileName)
        {
            if (string.IsNullOrEmpty(rootDir) || !Directory.Exists(rootDir)) return null;
            try
            {
                return Directory.EnumerateFiles(rootDir, fileName, SearchOption.AllDirectories).FirstOrDefault();
            }
            catch { return null; }
        }

        internal static void AddDirToUserPath(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                string procPath = Environment.GetEnvironmentVariable("PATH") ?? "";
                if (procPath.IndexOf(dir, StringComparison.OrdinalIgnoreCase) < 0)
                    Environment.SetEnvironmentVariable("PATH", dir + ";" + procPath, EnvironmentVariableTarget.Process);

                using (var env = Registry.CurrentUser.CreateSubKey("Environment", true))
                {
                    if (env == null) return;
                    string cur = Convert.ToString(env.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames)) ?? "";
                    var parts = cur.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim())
                        .Where(s => s.Length > 0)
                        .ToList();
                    if (!parts.Any(p => string.Equals(p.TrimEnd('\\'), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                    {
                        parts.Add(dir);
                        env.SetValue("Path", string.Join(";", parts), RegistryValueKind.ExpandString);
                        NativeMethods.BroadcastSettingChange("Environment");
                    }
                }
            }
            catch { }
        }
    }
}
