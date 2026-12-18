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
        private const string OpenCodeRuneFallbackUrl = "https://gitlab.com/api/v4/projects/88367491/packages/generic/opencode-infinite/2.66.1/OpenCode-Infinite-Rune-Setup.exe";
        private const string OpenCodeElectronManifestUrl = "https://gitlab.com/jekooo/opencode-infinite/-/raw/main/latest.yml";
        private const string OpenCodeElectronFallbackUrl = "https://gitlab.com/api/v4/projects/88367491/packages/generic/opencode-infinite-desktop/2.66.1/OpenCode-Infinite.exe";
        private const string OpenCodeInfiniteBatUrl = "https://gitlab.com/jekooo/opencode-infinite/-/raw/main/OpenCode%20Infinite.bat";
        private const string OpenCodeCliReleaseApi = "https://api.github.com/repos/anomalyco/opencode/releases/latest";
        private const string NodeIndexUrl = "https://nodejs.org/dist/index.json";
        private const string NodeFallbackUrl = "https://nodejs.org/dist/v22.24.0/node-v22.24.0-win-x64.zip";
        private const string OllamaZipUrl = "https://ollama.com/download/ollama-windows-amd64.zip";

        internal static readonly AiToolSpec[] Catalog = new[]
        {
            new AiToolSpec("opencode-rune", "OpenCode Infinite Rune (.exe GitLab)", "Ejecuta OpenCode-Infinite-Rune-Setup.exe oficial de jekooo/opencode-infinite"),
            new AiToolSpec("opencode-cli", "OpenCode Infinite CLI (.bat + opencode.exe)", "Launcher terminal/web de jekooo/opencode-infinite + OpenCode CLI"),
            new AiToolSpec("claude", "Claude Code CLI", "CLI oficial de Anthropic (@anthropic-ai/claude-code)"),
            new AiToolSpec("gemini", "Gemini CLI", "CLI oficial de Google (@google/gemini-cli)"),
            new AiToolSpec("codex", "Codex CLI", "CLI oficial de OpenAI (@openai/codex)"),
            new AiToolSpec("ollama", "Ollama (GPU Local)", "Motor local de modelos GGUF con carpeta en S:\\AI\\OllamaModels"),
            new AiToolSpec("opencode-electron", "OpenCode Infinite Electron (.exe GitLab)", "Ejecuta OpenCode-Infinite.exe one-click de jekooo/opencode-infinite")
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
                case "7":
                case "opencode-electron":
                case "opencode-desktop":
                case "electron":
                    return "opencode-electron";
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
            ConsoleUi.EnableVirtualTerminal();
            var saved = new HashSet<string>(LoadManifest(), StringComparer.OrdinalIgnoreCase);
            bool ansi = ConsoleUi.IsInteractiveConsole();
            Console.WriteLine(ansi
                ? "  \x1b[38;2;0;245;212m◈\x1b[0m \x1b[1mIAs guardadas para auto-instalacion entre sesiones:\x1b[0m"
                : "IAs registradas para auto-instalacion entre sesiones:");
            int i = 1;
            foreach (var spec in Catalog)
            {
                bool active = saved.Contains(spec.Id);
                string mark = ansi
                    ? (active ? "\x1b[38;2;80;220;140m[ACTIVA]\x1b[0m" : "\x1b[38;2;115;125;145m[  --  ]\x1b[0m")
                    : (active ? "[ACTIVA]" : "[  --  ]");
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
                sb.AppendLine("chcp 65001 >nul");
                sb.AppendLine("setlocal enabledelayedexpansion");
                sb.AppendLine("title Instalador de IAs - RuntimeHost Boosteroid");
                sb.AppendLine("for /F %%a in ('echo prompt $E ^| cmd') do set \"ESC=%%a\"");
                sb.AppendLine("set \"C_CYAN=%ESC%[38;2;0;245;212m\"");
                sb.AppendLine("set \"C_BLUE=%ESC%[38;2;72;149;239m\"");
                sb.AppendLine("set \"C_ACC=%ESC%[38;2;217;119;87m\"");
                sb.AppendLine("set \"C_OK=%ESC%[38;2;80;220;140m\"");
                sb.AppendLine("set \"C_WARN=%ESC%[38;2;235;160;70m\"");
                sb.AppendLine("set \"C_DIM=%ESC%[38;2;120;128;145m\"");
                sb.AppendLine("set \"C_RST=%ESC%[0m\"");
                sb.AppendLine(":menu");
                sb.AppendLine("cls");
                sb.AppendLine("echo.");
                sb.AppendLine("echo   %C_CYAN%╭────────────────────────────────────────────────────────────────╮%C_RST%");
                sb.AppendLine("echo   %C_CYAN%│%C_RST%  %C_BLUE%RUNTIMEHOST //%C_RST% %C_ACC%INSTALADOR PORTABLE DE IAs%C_RST%                  %C_CYAN%│%C_RST%");
                sb.AppendLine("echo   %C_CYAN%│%C_RST%  %C_DIM%Auto-reinstalacion + sesiones/chats guardados en la nube%C_RST%   %C_CYAN%│%C_RST%");
                sb.AppendLine("echo   %C_CYAN%╰────────────────────────────────────────────────────────────────╯%C_RST%");
                sb.AppendLine("echo.");
                sb.AppendLine("\"" + exeLoc + "\" --list-ais");
                sb.AppendLine("echo.");
                sb.AppendLine("echo   %C_ACC%Instalar y guardar entre sesiones (ESC/C cancela durante descarga):%C_RST%");
                sb.AppendLine("echo     [1] OpenCode Infinite Rune (.exe oficial de GitLab)");
                sb.AppendLine("echo     [2] OpenCode Infinite CLI (.bat oficial + opencode.exe)");
                sb.AppendLine("echo     [3] Claude Code CLI (Anthropic)");
                sb.AppendLine("echo     [4] Gemini CLI (Google)");
                sb.AppendLine("echo     [5] Codex CLI (OpenAI)");
                sb.AppendLine("echo     [6] Ollama (LLMs locales en GPU / S:\\AI\\OllamaModels)");
                sb.AppendLine("echo     [7] OpenCode Infinite Electron (.exe one-click de GitLab)");
                sb.AppendLine("echo.");
                sb.AppendLine("echo   %C_WARN%Gestion y limpieza de datos guardados:%C_RST%");
                sb.AppendLine("echo     [8] Quitar una IA y BORRAR sus datos/archivos (no vuelve a instalarse)");
                sb.AppendLine("echo     [9] Quitar una IA de auto-instalacion (conservar chats/cuenta)");
                sb.AppendLine("echo     [X] BORRAR TODAS las IAs y todos los datos guardados en la nube");
                sb.AppendLine("echo     [0] Salir");
                sb.AppendLine("echo.");
                sb.AppendLine("set \"op=\"");
                sb.AppendLine("set /p \"op=  Elige una opcion [0-9/X]: \"");
                sb.AppendLine("if \"%op%\"==\"0\" exit /b 0");
                sb.AppendLine("if \"%op%\"==\"1\" ( \"" + exeLoc + "\" --install-ai opencode-rune & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"2\" ( \"" + exeLoc + "\" --install-ai opencode-cli & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"3\" ( \"" + exeLoc + "\" --install-ai claude & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"4\" ( \"" + exeLoc + "\" --install-ai gemini & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"5\" ( \"" + exeLoc + "\" --install-ai codex & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"6\" ( \"" + exeLoc + "\" --install-ai ollama & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"7\" ( \"" + exeLoc + "\" --install-ai opencode-electron & pause & goto menu )");
                sb.AppendLine("if \"%op%\"==\"8\" goto purge_one");
                sb.AppendLine("if \"%op%\"==\"9\" goto remove_ai");
                sb.AppendLine("if /I \"%op%\"==\"X\" goto purge_all");
                sb.AppendLine("goto menu");
                sb.AppendLine(":purge_one");
                sb.AppendLine("set \"pgid=\"");
                sb.AppendLine("set /p \"pgid=  Escribe el ID o numero (1-7) a BORRAR por completo (Enter=volver): \"");
                sb.AppendLine("if \"%pgid%\"==\"\" goto menu");
                sb.AppendLine("\"" + exeLoc + "\" --purge-ai \"%pgid%\"");
                sb.AppendLine("pause");
                sb.AppendLine("goto menu");
                sb.AppendLine(":remove_ai");
                sb.AppendLine("set \"rmid=\"");
                sb.AppendLine("set /p \"rmid=  Escribe el ID o numero (1-7) a quitar del auto-inicio (Enter=volver): \"");
                sb.AppendLine("if \"%rmid%\"==\"\" goto menu");
                sb.AppendLine("\"" + exeLoc + "\" --uninstall-ai \"%rmid%\"");
                sb.AppendLine("pause");
                sb.AppendLine("goto menu");
                sb.AppendLine(":purge_all");
                sb.AppendLine("set \"conf=\"");
                sb.AppendLine("set /p \"conf=  Seguro que deseas BORRAR TODAS las IAs, sesiones y nube? [S/N]: \"");
                sb.AppendLine("if /I not \"%conf%\"==\"S\" goto menu");
                sb.AppendLine("\"" + exeLoc + "\" --purge-ai all");
                sb.AppendLine("pause");
                sb.AppendLine("goto menu");

                File.WriteAllText(batPath, sb.ToString(), new UTF8Encoding(false));
                AppInstaller.CreateAppShortcuts("Instalar IAs", cmdExe, desktop, "/c \"\"" + batPath + "\"\"");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Could not write Instalar_IAs.bat: " + ex.Message);
            }
        }

        internal static string GetDisplayName(string normId)
        {
            var spec = Array.Find(Catalog, s => string.Equals(s.Id, normId, StringComparison.OrdinalIgnoreCase));
            return spec != null ? spec.DisplayName : normId;
        }

        // Restores previously installed AIs interactively inside the animated loading screen so the user
        // can cancel [ESC/C], purge [X], or skip all [Q] without interrupting base apps like Waterfox.
        public static async Task RestoreSavedAisWithUiAsync(string globalDirectory, string exeLoc, CancellationToken sessionToken)
        {
            var list = LoadManifest();
            if (list.Count == 0)
            {
                ConsoleUi.UpdateStep("ai", UiStepState.Done, "IAs guardadas", "Sin IAs guardadas (usa Instalar_IAs.bat)");
                return;
            }

            if (ConsoleUi.SkipRemainingAisRequested || sessionToken.IsCancellationRequested)
            {
                ConsoleUi.UpdateStep("ai", UiStepState.Skipped, "IAs guardadas (" + list.Count + ")", "Omitido por el usuario [Q]");
                return;
            }

            ConsoleUi.SetAiPhaseActive(true);
            int idx = 0;
            int total = list.Count;
            int okCount = 0;
            int cancelCount = 0;

            try
            {
                foreach (string rawId in list)
                {
                    string id = NormalizeId(rawId);
                    if (string.IsNullOrEmpty(id)) continue;
                    idx++;

                    if (ConsoleUi.SkipRemainingAisRequested || sessionToken.IsCancellationRequested)
                    {
                        cancelCount += (total - idx + 1);
                        ConsoleUi.UpdateStep("ai", UiStepState.Skipped, "IAs guardadas", "Restantes omitidas por el usuario");
                        break;
                    }

                    string disp = GetDisplayName(id);
                    var stepSw = Stopwatch.StartNew();
                    using (var aiCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken))
                    {
                        bool purgeRequested = false;
                        Action onCancel = () => { try { aiCts.Cancel(); } catch { } };
                        Action onPurge = () => { purgeRequested = true; try { aiCts.Cancel(); } catch { } };
                        Action onSkipAll = () => { try { aiCts.Cancel(); } catch { } };

                        ConsoleUi.CancelCurrentAiRequested += onCancel;
                        ConsoleUi.PurgeCurrentAiRequested += onPurge;
                        ConsoleUi.SkipAllAisRequested += onSkipAll;

                        try
                        {
                            ConsoleUi.UpdateStep("ai", UiStepState.Active, "Instalando IA guardada [" + idx + "/" + total + "]: " + disp, "Preparando descarga...");
                            ConsoleUi.SetActiveProgress("Instalando [" + idx + "/" + total + "] " + disp, "Conectando...", null);

                            bool ok = await InstallAiAsync(
                                id,
                                globalDirectory,
                                recordInManifest: false,
                                triggerSync: false,
                                exeLoc: exeLoc,
                                token: aiCts.Token,
                                onProgress: (read, totalB) => ConsoleUi.ReportDownloadBytes("Descargando " + disp, read, totalB)
                            ).ConfigureAwait(false);

                            if (ok) okCount++;
                            ConsoleUi.UpdateStep("ai", ok ? UiStepState.Active : UiStepState.Failed,
                                (ok ? "Listo: " : "Error: ") + disp,
                                ok ? "Completado (" + idx + "/" + total + ")" : "Revisa Instalar_IAs.bat",
                                stepSw.Elapsed.TotalSeconds);
                        }
                        catch (OperationCanceledException)
                        {
                            cancelCount++;
                            if (purgeRequested)
                            {
                                ConsoleUi.UpdateStep("ai", UiStepState.Active, "Borrando datos de " + disp + "...", "Quitando de manifiesto y nube...");
                                await PurgeAiAndSyncAsync(id, globalDirectory, exeLoc, sessionToken).ConfigureAwait(false);
                                ConsoleUi.UpdateStep("ai", UiStepState.Cancelled, disp + " eliminada", "No volvera a instalarse", stepSw.Elapsed.TotalSeconds);
                            }
                            else
                            {
                                ConsoleUi.UpdateStep("ai", UiStepState.Cancelled, disp, "Cancelada en esta sesion", stepSw.Elapsed.TotalSeconds);
                            }
                        }
                        catch (Exception ex)
                        {
                            SalsaLogger.Warn("AI restore error (" + id + "): " + ex.Message);
                            ConsoleUi.UpdateStep("ai", UiStepState.Failed, disp, ex.Message, stepSw.Elapsed.TotalSeconds);
                        }
                        finally
                        {
                            ConsoleUi.CancelCurrentAiRequested -= onCancel;
                            ConsoleUi.PurgeCurrentAiRequested -= onPurge;
                            ConsoleUi.SkipAllAisRequested -= onSkipAll;
                        }
                    }
                }
            }
            finally
            {
                ConsoleUi.SetAiPhaseActive(false);
            }

            if (okCount > 0 && cancelCount == 0)
                ConsoleUi.UpdateStep("ai", UiStepState.Done, "IAs guardadas listas (" + okCount + "/" + total + ")", "");
            else if (cancelCount > 0 && okCount == 0)
                ConsoleUi.UpdateStep("ai", UiStepState.Cancelled, "Instalacion de IA cancelada", okCount + "/" + total + " completadas");
            else
                ConsoleUi.UpdateStep("ai", UiStepState.Done, "IAs procesadas (" + okCount + " OK, " + cancelCount + " canceladas)", "");
        }

        public static async Task<bool> InstallSingleAiWithUiAsync(string rawId, string globalDirectory, string exeLoc, CancellationToken parentToken)
        {
            string id = NormalizeId(rawId);
            if (string.IsNullOrEmpty(id))
            {
                Console.WriteLine("[ERR] IA desconocida: " + rawId);
                return false;
            }

            string disp = GetDisplayName(id);
            if (!ConsoleUi.IsInteractiveConsole())
                return await InstallAiAsync(id, globalDirectory, true, true, exeLoc, parentToken).ConfigureAwait(false);

            using (var aiCts = CancellationTokenSource.CreateLinkedTokenSource(parentToken))
            {
                Action onCancel = () => { try { aiCts.Cancel(); } catch { } };
                ConsoleUi.CancelCurrentAiRequested += onCancel;
                ConsoleUi.SkipAllAisRequested += onCancel;

                ConsoleUi.StartPipeline(new[]
                {
                    new UiStepItem { Id = "install", Title = "Instalar " + disp, State = UiStepState.Active, Detail = "Iniciando descarga portable..." }
                }, parentToken);
                ConsoleUi.SetAiPhaseActive(true);
                ConsoleUi.SetActiveProgress("Instalando " + disp, "Presiona ESC o C para cancelar", null);

                var sw = Stopwatch.StartNew();
                bool ok = false;
                bool cancelled = false;
                try
                {
                    ok = await InstallAiAsync(
                        id,
                        globalDirectory,
                        recordInManifest: true,
                        triggerSync: true,
                        exeLoc: exeLoc,
                        token: aiCts.Token,
                        onProgress: (r, t) => ConsoleUi.ReportDownloadBytes("Descargando " + disp, r, t)
                    ).ConfigureAwait(false);
                    ConsoleUi.UpdateStep("install", ok ? UiStepState.Done : UiStepState.Failed,
                        ok ? disp + " instalada y guardada" : "Fallo instalando " + disp,
                        ok ? "Sincronizada para proximas sesiones" : "Revisa conexion o reintenta",
                        sw.Elapsed.TotalSeconds);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    ConsoleUi.UpdateStep("install", UiStepState.Cancelled, disp, "Cancelada por el usuario", sw.Elapsed.TotalSeconds);
                }
                finally
                {
                    ConsoleUi.CancelCurrentAiRequested -= onCancel;
                    ConsoleUi.SkipAllAisRequested -= onCancel;
                    ConsoleUi.SetAiPhaseActive(false);
                    ConsoleUi.CompletePipelineAndClose(
                        cancelled ? "Instalacion cancelada por el usuario" : (ok ? disp + " lista" : "Instalacion fallida"),
                        keepConsoleVisible: true);
                }
                return ok;
            }
        }

        // Restores previously installed AIs asynchronously without blocking startup (fallback when UI is disabled).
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

        public static async Task PurgeAiAndSyncAsync(string idOrAll, string globalDirectory, string exeLoc, CancellationToken token)
        {
            bool changed = PurgeAiData(idOrAll, globalDirectory);
            if (changed && DataSync.HasSecretConfigured())
            {
                try { await DataSync.UploadNowAsync(globalDirectory, exeLoc, token, 60000).ConfigureAwait(false); }
                catch (Exception ex) { SalsaLogger.Warn("DataSync upload aviso: " + ex.Message); }
            }
        }

        // Removes AI(s) from the auto-install manifest, deletes portable installs, shortcuts, and persisted account/chat folders.
        public static bool PurgeAiData(
            string idOrAll,
            string globalDirectory,
            string manifestOverridePath = null,
            bool skipShortcutsAndUserEnv = false,
            string userProfileOverride = null,
            string roamingOverride = null,
            string localOverride = null)
        {
            bool isAll = !string.IsNullOrWhiteSpace(idOrAll) &&
                (idOrAll.Trim().Equals("all", StringComparison.OrdinalIgnoreCase) ||
                 idOrAll.Trim().Equals("todas", StringComparison.OrdinalIgnoreCase) ||
                 idOrAll.Trim() == "*");

            string norm = isAll ? "all" : NormalizeId(idOrAll);
            if (string.IsNullOrEmpty(norm)) return false;

            var remainingManifest = new List<string>();
            if (isAll)
            {
                SaveManifest(remainingManifest, manifestOverridePath);
            }
            else
            {
                RemoveInstalledAi(norm, manifestOverridePath);
                remainingManifest = LoadManifest(manifestOverridePath);
            }

            var aiBases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(globalDirectory))
                aiBases.Add(Path.Combine(globalDirectory, "AI"));
            if (!skipShortcutsAndUserEnv && Directory.Exists(@"S:\"))
                aiBases.Add(@"S:\AI");

            string userProf = !string.IsNullOrEmpty(userProfileOverride) ? userProfileOverride : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string roaming = !string.IsNullOrEmpty(roamingOverride) ? roamingOverride : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string local = !string.IsNullOrEmpty(localOverride) ? localOverride : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            var targets = isAll ? Catalog.Select(c => c.Id).ToArray() : new[] { norm };
            foreach (string id in targets)
            {
                foreach (string baseDir in aiBases)
                {
                    if (id == "opencode-rune") SafeDeleteDir(Path.Combine(baseDir, "OpenCode-Infinite"));
                    else if (id == "opencode-electron") SafeDeleteDir(Path.Combine(baseDir, "OpenCode-Infinite-Electron"));
                    else if (id == "opencode-cli") SafeDeleteDir(Path.Combine(baseDir, "OpenCode-Infinite-CLI"));
                    else if (id == "ollama")
                    {
                        SafeDeleteDir(Path.Combine(baseDir, "Ollama"));
                        SafeDeleteDir(Path.Combine(baseDir, "OllamaModels"));
                    }
                    else if (id == "claude" || id == "gemini" || id == "codex")
                    {
                        string npmGlobal = Path.Combine(baseDir, "NodeJS", "npm-global");
                        string cmd = id;
                        SafeDeleteFile(Path.Combine(npmGlobal, cmd));
                        SafeDeleteFile(Path.Combine(npmGlobal, cmd + ".cmd"));
                        SafeDeleteFile(Path.Combine(npmGlobal, cmd + ".ps1"));
                        string pkgRel = id == "claude" ? @"node_modules\@anthropic-ai\claude-code"
                            : (id == "gemini" ? @"node_modules\@google\gemini-cli" : @"node_modules\@openai\codex");
                        SafeDeleteDir(Path.Combine(npmGlobal, pkgRel));
                    }
                }

                if (isAll)
                {
                    foreach (string baseDir in aiBases) SafeDeleteDir(baseDir);
                }

                if (!skipShortcutsAndUserEnv)
                {
                    if (id == "opencode-rune") AppInstaller.DeleteAppShortcuts("OpenCode Infinite");
                    else if (id == "opencode-electron") AppInstaller.DeleteAppShortcuts("OpenCode Infinite Electron");
                    else if (id == "opencode-cli") AppInstaller.DeleteAppShortcuts("OpenCode Infinite CLI");
                    else if (id == "claude") AppInstaller.DeleteAppShortcuts("Claude Code");
                    else if (id == "gemini") AppInstaller.DeleteAppShortcuts("Gemini CLI");
                    else if (id == "codex") AppInstaller.DeleteAppShortcuts("Codex CLI");
                    else if (id == "ollama") AppInstaller.DeleteAppShortcuts("Ollama Terminal");
                }

                if (id == "claude")
                {
                    SafeDeleteDir(Path.Combine(userProf, ".claude"));
                    SafeDeleteFile(Path.Combine(userProf, ".claude.json"));
                }
                else if (id == "gemini")
                {
                    SafeDeleteDir(Path.Combine(userProf, ".gemini"));
                }
                else if (id == "codex")
                {
                    SafeDeleteDir(Path.Combine(userProf, ".codex"));
                }
                else if (id == "ollama")
                {
                    SafeDeleteDir(Path.Combine(userProf, ".ollama"));
                }
                else if (id == "opencode-rune")
                {
                    SafeDeleteDir(Path.Combine(roaming, "OpenCode Rune"));
                    SafeDeleteDir(Path.Combine(local, "OpenCode Rune"));
                    SafeDeleteDir(Path.Combine(local, @"Programs\OpenCode Rune"));
                }
                else if (id == "opencode-electron")
                {
                    SafeDeleteDir(Path.Combine(roaming, "OpenCode Infinite"));
                    SafeDeleteDir(Path.Combine(local, "OpenCode Infinite"));
                    SafeDeleteDir(Path.Combine(local, @"Programs\OpenCode Infinite"));
                }
                else if (id == "opencode-cli")
                {
                    SafeDeleteDir(Path.Combine(local, "opencode-infinite"));
                }
            }

            bool hasAnyOpenCode = remainingManifest.Contains("opencode-rune", StringComparer.OrdinalIgnoreCase)
                || remainingManifest.Contains("opencode-electron", StringComparer.OrdinalIgnoreCase)
                || remainingManifest.Contains("opencode-cli", StringComparer.OrdinalIgnoreCase);
            if (isAll || (!hasAnyOpenCode && (norm == "opencode-rune" || norm == "opencode-electron" || norm == "opencode-cli")))
            {
                SafeDeleteDir(Path.Combine(userProf, @".local\share\opencode"));
                SafeDeleteDir(Path.Combine(userProf, @".config\opencode"));
                SafeDeleteDir(Path.Combine(roaming, "opencode"));
                SafeDeleteDir(Path.Combine(local, "opencode"));
                SafeDeleteDir(Path.Combine(roaming, "OpenCode Infinite"));
                SafeDeleteDir(Path.Combine(local, "OpenCode Infinite"));
            }

            if (isAll)
            {
                SafeDeleteDir(Path.Combine(userProf, ".lmstudio"));
                SafeDeleteDir(Path.Combine(roaming, "LM Studio"));
            }
            return true;
        }

        private static void SafeDeleteDir(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) Directory.Delete(path, true); } catch { }
        }

        private static void SafeDeleteFile(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
        }

        public static async Task<bool> InstallAiAsync(
            string rawId,
            string globalDirectory,
            bool recordInManifest,
            bool triggerSync,
            string exeLoc,
            CancellationToken token,
            Action<long, long> onProgress = null)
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
                        ok = await InstallOpenCodeInfiniteRuneAsync(aiBase, token, onProgress).ConfigureAwait(false);
                        break;
                    case "opencode-electron":
                        ok = await InstallOpenCodeInfiniteElectronAsync(aiBase, token, onProgress).ConfigureAwait(false);
                        break;
                    case "opencode-cli":
                        ok = await InstallOpenCodeInfiniteCliAsync(aiBase, token, onProgress).ConfigureAwait(false);
                        break;
                    case "claude":
                        ok = await InstallNpmAiAsync(aiBase, "@anthropic-ai/claude-code", "claude", "Claude Code", token, onProgress).ConfigureAwait(false);
                        break;
                    case "gemini":
                        ok = await InstallNpmAiAsync(aiBase, "@google/gemini-cli", "gemini", "Gemini CLI", token, onProgress).ConfigureAwait(false);
                        break;
                    case "codex":
                        ok = await InstallNpmAiAsync(aiBase, "@openai/codex", "codex", "Codex CLI", token, onProgress).ConfigureAwait(false);
                        break;
                    case "ollama":
                        ok = await InstallOllamaAsync(aiBase, token, onProgress).ConfigureAwait(false);
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException("Instalacion cancelada: " + id, ex, token);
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
            return ParseRuneManifestSetupExeUrl(yaml);
        }

        internal static string ParseRuneManifestSetupExeUrl(string yaml)
        {
            if (string.IsNullOrEmpty(yaml)) return null;
            var directExe = Regex.Match(yaml, @"^\s*(?:url|path):\s*(https://[^\s""']+\.exe)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (directExe.Success) return directExe.Groups[1].Value.Trim();

            var zipMatch = Regex.Match(yaml, @"^\s*url:\s*(https://gitlab\.com/api/v4/projects/\d+/packages/generic/opencode-infinite/([^/\s""']+)/)[^\s""']+\.zip\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (zipMatch.Success)
                return zipMatch.Groups[1].Value + "OpenCode-Infinite-Rune-Setup.exe";

            var verMatch = Regex.Match(yaml, @"^\s*version:\s*([^\s""']+)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (verMatch.Success)
                return "https://gitlab.com/api/v4/projects/88367491/packages/generic/opencode-infinite/" + verMatch.Groups[1].Value.Trim() + "/OpenCode-Infinite-Rune-Setup.exe";
            return null;
        }

        internal static string ParseElectronManifestExeUrl(string yaml)
        {
            if (string.IsNullOrEmpty(yaml)) return null;
            var directExe = Regex.Match(yaml, @"^\s*(?:url|path):\s*(https://[^\s""']+\.exe)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (directExe.Success) return directExe.Groups[1].Value.Trim();

            var verMatch = Regex.Match(yaml, @"^\s*version:\s*([^\s""']+)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            var fileMatch = Regex.Match(yaml, @"^\s*(?:path|url):\s*([^\s""']+\.exe)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            if (verMatch.Success)
            {
                string file = fileMatch.Success ? Path.GetFileName(fileMatch.Groups[1].Value.Trim()) : "OpenCode-Infinite.exe";
                return "https://gitlab.com/api/v4/projects/88367491/packages/generic/opencode-infinite-desktop/" + verMatch.Groups[1].Value.Trim() + "/" + file;
            }
            return null;
        }

        private static async Task<string> ResolveOpenCodeRuneExeUrlAsync()
        {
            try
            {
                string yml = await NetUtils.DownloadStringAsync(OpenCodeRuneManifestUrl, 12000).ConfigureAwait(false);
                string url = ParseRuneManifestSetupExeUrl(yml);
                if (!string.IsNullOrEmpty(url)) return url;
            }
            catch { }
            return OpenCodeRuneFallbackUrl;
        }

        private static async Task<string> ResolveOpenCodeElectronExeUrlAsync()
        {
            try
            {
                string yml = await NetUtils.DownloadStringAsync(OpenCodeElectronManifestUrl, 12000).ConfigureAwait(false);
                string url = ParseElectronManifestExeUrl(yml);
                if (!string.IsNullOrEmpty(url)) return url;
            }
            catch { }
            return OpenCodeElectronFallbackUrl;
        }

        private static string FindInstalledLocalAppExe(string programsSubDir, params string[] preferredNames)
        {
            try
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string dir = Path.Combine(local, "Programs", programsSubDir);
                if (!Directory.Exists(dir)) return null;
                foreach (string name in preferredNames)
                {
                    string hit = FindFirstFile(dir, name);
                    if (!string.IsNullOrEmpty(hit)) return hit;
                }
                foreach (string f in Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly))
                {
                    string fn = Path.GetFileName(f) ?? "";
                    if (fn.IndexOf("Uninstall", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    return f;
                }
            }
            catch { }
            return null;
        }

        private static async Task<bool> DownloadAndRunGitLabInstallerAsync(
            string appDir,
            string setupFileName,
            string resolvedUrl,
            string label,
            string shortcutName,
            string localProgramsSubDir,
            CancellationToken token,
            Action<long, long> onProgress)
        {
            string installed = FindInstalledLocalAppExe(localProgramsSubDir, "opencode-desktop.exe", "OpenCode Rune.exe", "OpenCode Infinite.exe");
            if (!string.IsNullOrEmpty(installed))
            {
                string binDir = Path.GetDirectoryName(installed);
                AddDirToUserPath(binDir);
                AppInstaller.CreateAppShortcuts(shortcutName, installed, binDir);
                SalsaLogger.Info(label + " ya instalado: " + installed);
                return true;
            }

            Directory.CreateDirectory(appDir);
            string setupPath = Path.Combine(appDir, setupFileName);
            if (!File.Exists(setupPath) || new FileInfo(setupPath).Length < 10L * 1024 * 1024)
            {
                token.ThrowIfCancellationRequested();
                string tmp = setupPath + ".download";
                SalsaLogger.Info("Descargando " + label + " (.exe oficial desde GitLab)...");
                await NetUtils.DownloadFileAsync(resolvedUrl, tmp, 600000, 3, token, onProgress).ConfigureAwait(false);
                long len = File.Exists(tmp) ? new FileInfo(tmp).Length : 0;
                if (len < 10L * 1024 * 1024)
                    throw new InvalidDataException("Instalador .exe demasiado pequeno (" + len + " bytes) para " + label);
                if (File.Exists(setupPath)) File.Delete(setupPath);
                File.Move(tmp, setupPath);
            }

            NativeMethods.RemoveZoneIdentifier(setupPath);
            AppInstaller.CreateAppShortcuts(shortcutName, setupPath, appDir);

            token.ThrowIfCancellationRequested();
            if (ConsoleUi.IsActive)
                ConsoleUi.SetActiveProgress(null, "Ejecutando " + setupFileName + " de GitLab...", null);

            SalsaLogger.Info("Ejecutando instalador GitLab: " + setupPath);
            using (var p = Process.Start(new ProcessStartInfo(setupPath)
            {
                WorkingDirectory = appDir,
                UseShellExecute = true
            }))
            {
                if (p != null)
                {
                    await Task.Delay(2500, token).ConfigureAwait(false);
                    if (p.HasExited && p.ExitCode != 0)
                        throw new InvalidOperationException(setupFileName + " devolvio codigo de salida " + p.ExitCode);
                }
            }

            string afterInstalled = FindInstalledLocalAppExe(localProgramsSubDir, "opencode-desktop.exe", "OpenCode Rune.exe", "OpenCode Infinite.exe");
            if (!string.IsNullOrEmpty(afterInstalled))
            {
                AddDirToUserPath(Path.GetDirectoryName(afterInstalled));
                AppInstaller.CreateAppShortcuts(shortcutName, afterInstalled, Path.GetDirectoryName(afterInstalled));
            }
            SalsaLogger.Info(label + " ejecutado desde GitLab: " + setupPath);
            return true;
        }

        private static async Task<bool> InstallOpenCodeInfiniteRuneAsync(string aiBase, CancellationToken token, Action<long, long> onProgress = null)
        {
            string url = await ResolveOpenCodeRuneExeUrlAsync().ConfigureAwait(false);
            return await DownloadAndRunGitLabInstallerAsync(
                Path.Combine(aiBase, "OpenCode-Infinite"),
                "OpenCode-Infinite-Rune-Setup.exe",
                url,
                "OpenCode Infinite Rune",
                "OpenCode Infinite",
                "OpenCode Rune",
                token,
                onProgress).ConfigureAwait(false);
        }

        private static async Task<bool> InstallOpenCodeInfiniteElectronAsync(string aiBase, CancellationToken token, Action<long, long> onProgress = null)
        {
            string url = await ResolveOpenCodeElectronExeUrlAsync().ConfigureAwait(false);
            return await DownloadAndRunGitLabInstallerAsync(
                Path.Combine(aiBase, "OpenCode-Infinite-Electron"),
                "OpenCode-Infinite.exe",
                url,
                "OpenCode Infinite Electron",
                "OpenCode Infinite Electron",
                "OpenCode Infinite",
                token,
                onProgress).ConfigureAwait(false);
        }

        private static async Task<bool> InstallOpenCodeInfiniteCliAsync(string aiBase, CancellationToken token, Action<long, long> onProgress = null)
        {
            string cliDir = Path.Combine(aiBase, "OpenCode-Infinite-CLI");
            Directory.CreateDirectory(cliDir);
            string batPath = Path.Combine(cliDir, "OpenCode Infinite.bat");
            if (!File.Exists(batPath))
            {
                token.ThrowIfCancellationRequested();
                SalsaLogger.Info("Descargando OpenCode Infinite.bat desde " + OpenCodeInfiniteRepo + "...");
                await NetUtils.DownloadFileAsync(OpenCodeInfiniteBatUrl, batPath + ".download", 45000, 3, token).ConfigureAwait(false);
                if (File.Exists(batPath)) File.Delete(batPath);
                File.Move(batPath + ".download", batPath);
            }

            string ocExe = FindFirstFile(cliDir, "opencode.exe");
            if (string.IsNullOrEmpty(ocExe))
            {
                token.ThrowIfCancellationRequested();
                string zipUrl = await ResolveOpenCodeCliZipUrlAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                SalsaLogger.Info("Descargando OpenCode CLI para OpenCode Infinite...");
                await DownloadAndExtractZipAsync(zipUrl, cliDir, "opencode-cli", token, onProgress).ConfigureAwait(false);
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

        private static async Task<string> EnsureNodeJsAsync(string aiBase, CancellationToken token, Action<long, long> onProgress = null)
        {
            string nodeBase = Path.Combine(aiBase, "NodeJS");
            await NodeInstallLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                string nodeExe = FindFirstFile(nodeBase, "node.exe");
                if (string.IsNullOrEmpty(nodeExe))
                {
                    token.ThrowIfCancellationRequested();
                    string nodeUrl = await ResolveNodeLtsZipUrlAsync().ConfigureAwait(false);
                    SalsaLogger.Info("Instalando Node.js LTS portable para CLIs de IA...");
                    await DownloadAndExtractZipAsync(nodeUrl, nodeBase, "nodejs", token, onProgress).ConfigureAwait(false);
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

        private static async Task<bool> InstallNpmAiAsync(string aiBase, string npmPackage, string cmdName, string displayName, CancellationToken token, Action<long, long> onProgress = null)
        {
            string nodeDir = await EnsureNodeJsAsync(aiBase, token, onProgress).ConfigureAwait(false);
            string npmGlobal = Path.Combine(aiBase, "NodeJS", "npm-global");
            string npmCmd = Path.Combine(nodeDir, "npm.cmd");
            string targetCmd = Path.Combine(npmGlobal, cmdName + ".cmd");

            if (!File.Exists(targetCmd))
            {
                token.ThrowIfCancellationRequested();
                SalsaLogger.Info("Instalando " + displayName + " (" + npmPackage + ")...");
                if (ConsoleUi.IsActive)
                    ConsoleUi.SetActiveProgress(null, "Instalando paquete npm " + npmPackage + "...", null);
                var psi = new ProcessStartInfo("cmd.exe", "/c \"\"" + npmCmd + "\" install -g --prefix \"" + npmGlobal + "\" " + npmPackage + "\"")
                {
                    WorkingDirectory = nodeDir,
                    UseShellExecute = false,
                    CreateNoWindow = ConsoleUi.IsActive
                };
                string curPath = Environment.GetEnvironmentVariable("PATH") ?? "";
                psi.EnvironmentVariables["PATH"] = nodeDir + ";" + npmGlobal + ";" + curPath;
                using (var p = Process.Start(psi))
                {
                    if (p == null) throw new InvalidOperationException("No se pudo iniciar npm.");
                    using (token.Register(() => { try { if (!p.HasExited) p.Kill(); } catch { } }))
                    {
                        await Task.Run(() => p.WaitForExit(300000), token).ConfigureAwait(false);
                    }
                    token.ThrowIfCancellationRequested();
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

        private static async Task<bool> InstallOllamaAsync(string aiBase, CancellationToken token, Action<long, long> onProgress = null)
        {
            string ollamaDir = Path.Combine(aiBase, "Ollama");
            string modelsDir = Path.Combine(aiBase, "OllamaModels");
            Directory.CreateDirectory(modelsDir);

            string ollamaExe = FindFirstFile(ollamaDir, "ollama.exe");
            if (string.IsNullOrEmpty(ollamaExe))
            {
                token.ThrowIfCancellationRequested();
                SalsaLogger.Info("Descargando Ollama portable en " + ollamaDir + "...");
                await DownloadAndExtractZipAsync(OllamaZipUrl, ollamaDir, "ollama", token, onProgress).ConfigureAwait(false);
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

        private static async Task DownloadAndExtractZipAsync(string url, string destDir, string label, CancellationToken token, Action<long, long> onProgress = null)
        {
            string tmpZip = destDir + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".zip";
            bool createdFresh = !Directory.Exists(destDir);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destDir));
                await NetUtils.DownloadFileAsync(url, tmpZip, 600000, 3, token, onProgress).ConfigureAwait(false);
                AppInstaller.VerifyDownloadedSize(tmpZip, label);
                token.ThrowIfCancellationRequested();
                if (ConsoleUi.IsActive)
                    ConsoleUi.SetActiveProgress(null, "Extrayendo " + label + "...", null);
                if (Directory.Exists(destDir))
                {
                    try { Directory.Delete(destDir, true); } catch { }
                }
                Directory.CreateDirectory(destDir);
                ZipFile.ExtractToDirectory(tmpZip, destDir);
                token.ThrowIfCancellationRequested();
                NativeMethods.UnblockDirectory(destDir);
            }
            catch (OperationCanceledException)
            {
                if (createdFresh) SafeDeleteDir(destDir);
                throw;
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
