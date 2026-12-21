using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SalsaNOW
{
    internal class Program
    {
        private static string globalDirectory = "";
        private static readonly CancellationTokenSource cts = new CancellationTokenSource();
        private static string customAppsJsonPath = null;
        private static string customDirectory = null;
        private static bool forceMode = false;
        private static bool skipExplorerReset = false;
        private static bool skipApps = false;
        private static bool keepConsole = false;
        private static bool writeDiskLog = false;
        private static bool skipDnsFix = false;
        private static bool useRemoteApps = false;
        private static bool suspendVmAgents = false;
        private static bool setWallpaper = true;
        private static bool exitAfterSetup = false;
        private static bool enablePersist = false;
        private static bool skipDiag = false;
        private static bool autoUploadDiag = true;
        private static bool diagOnly = false;
        private static bool enableCleanup = false;
        private static bool noHandleClose = false;
        private static bool keepAlive = true;
        private static bool enableAntiIdle = true;
        private static bool enableSessionLock = true;
        private static bool enableSaveSync = true;
        private static string saveTopic = null;
        private static string saveKey = null;
        private static bool enableDump = false;
        private static bool enableDarkTheme = true;
        private static bool enableStartMenu = true;
        private static bool optimizeGpu = false;
        private static bool openBrowser = false;
        private static bool snapshotNow = false;
        private static bool skipAiRestore = false;
        private static bool listAis = false;
        private static string installAiId = null;
        private static string uninstallAiId = null;
        private static string purgeAiId = null;
        private static bool connectDrive = false;
        private static bool mountDrive = false;
        private static bool renameDrive = false;
        private static bool disconnectDrive = false;
        private static bool skipConsoleUi = false;
        private static bool cleanMode = false;
        private static bool selfTest = false;
        private static bool showHelp = false;
        private static string diagHookUrl = null;
        private static string activeFlagsSummary = "";
        private static Mutex instanceMutex;
        private static int closingSent = 0;
        private static NativeMethods.ConsoleCtrlDelegate consoleCtrlHandler;

        [STAThread]
        static int Main(string[] args)
        {
            EmbeddedAssemblies.Register();
            try
            {
                return MainAsync(args).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                try { SalsaLogger.UploadLogAndShowError(ex.ToString()); } catch { }
                return 1;
            }
        }

        static async Task<int> MainAsync(string[] args)
        {
            Console.Title = "";
            var flags = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                flags.Add(a);
                if ((a == "--apps-json" || a == "-a") && i + 1 < args.Length) { customAppsJsonPath = args[++i]; flags.Add(customAppsJsonPath); }
                else if ((a == "--dir" || a == "-d") && i + 1 < args.Length) { customDirectory = args[++i]; flags.Add(customDirectory); }
                else if (a == "--force" || a == "-f") forceMode = true;
                else if (a == "--no-explorer") skipExplorerReset = true;
                else if (a == "--no-apps") skipApps = true;
                else if (a == "--keep-console") keepConsole = true;
                else if (a == "--log") writeDiskLog = true;
                else if (a == "--no-dns") skipDnsFix = true;
                else if (a == "--remote-apps") useRemoteApps = true;
                else if (a == "--suspend-vm-agents") suspendVmAgents = true;
                else if (a == "--wallpaper") setWallpaper = true;
                else if (a == "--no-wallpaper") setWallpaper = false;
                else if (a == "--exit") exitAfterSetup = true;
                else if (a == "--persist") enablePersist = true;
                else if (a == "--no-diag") skipDiag = true;
                else if (a == "--no-auto-diag") autoUploadDiag = false;
                else if (a == "--diag-only") diagOnly = true;
                else if (a == "--cleanup") enableCleanup = true;
                else if (a == "--no-cleanup") enableCleanup = false;
                else if (a == "--no-handle-close") noHandleClose = true;
                else if (a == "--keep-alive") keepAlive = true;
                else if (a == "--no-keep-alive") keepAlive = false;
                else if (a == "--no-anti-idle") enableAntiIdle = false;
                else if (a == "--no-session-lock") enableSessionLock = false;
                else if (a == "--session-lock") enableSessionLock = true;
                else if (a == "--no-save-sync") enableSaveSync = false;
                else if (a == "--save-sync") enableSaveSync = true;
                else if (a == "--save-topic" && i + 1 < args.Length) { saveTopic = args[++i]; flags.Add(saveTopic); }
                else if (a == "--save-key" && i + 1 < args.Length) { saveKey = args[++i]; flags.Add("--save-key ***"); }
                else if (a == "--dump") enableDump = true;
                else if (a == "--no-dark") enableDarkTheme = false;
                else if (a == "--no-start-menu") enableStartMenu = false;
                else if (a == "--optimize-gpu") optimizeGpu = true;
                else if (a == "--open-browser") openBrowser = true;
                else if (a == "--snapshot-now") snapshotNow = true;
                else if (a == "--no-ai-restore") skipAiRestore = true;
                else if (a == "--list-ais") listAis = true;
                else if (a == "--install-ai" && i + 1 < args.Length) { installAiId = args[++i]; flags.Add(installAiId); }
                else if (a == "--uninstall-ai" && i + 1 < args.Length) { uninstallAiId = args[++i]; flags.Add(uninstallAiId); }
                else if (a == "--purge-ai" && i + 1 < args.Length) { purgeAiId = args[++i]; flags.Add(purgeAiId); }
                else if (a == "--connect-drive") connectDrive = true;
                else if (a == "--mount-drive") mountDrive = true;
                else if (a == "--rename-drive") renameDrive = true;
                else if (a == "--disconnect-drive") disconnectDrive = true;
                else if (a == "--no-ui") skipConsoleUi = true;
                else if (a == "--clean" || a == "--fresh" || a == "--no-restore")
                {
                    cleanMode = true;
                    skipApps = true;
                    skipAiRestore = true;
                    enableSaveSync = false;
                }
                else if (a == "--self-test") selfTest = true;
                else if (a == "--help" || a == "-h" || a == "/?") showHelp = true;
                else if (a == "--diag-hook" && i + 1 < args.Length) { diagHookUrl = args[++i]; }
            }
            activeFlagsSummary = string.Join(" ", flags);
            DataSync.Configure(saveTopic, saveKey);
            DataSync.SetDefaultSecret(DiagCollector.ResolveWebhookUrl(diagHookUrl));

            if (showHelp)
            {
                PrintHelp();
                return 0;
            }

            if (selfTest)
                return RunSelfTest();

            bool isCliCommand = showHelp || selfTest || snapshotNow || listAis
                || connectDrive || mountDrive || renameDrive || disconnectDrive
                || !string.IsNullOrEmpty(installAiId)
                || !string.IsNullOrEmpty(uninstallAiId)
                || !string.IsNullOrEmpty(purgeAiId);

            if (!keepConsole && !isCliCommand && (diagOnly || skipConsoleUi))
            {
                try { NativeMethods.ShowWindow(NativeMethods.GetConsoleWindow(), NativeMethods.SW_HIDE); } catch { }
            }

            NetUtils.ConfigureTls();

            string exeLoc = Assembly.GetExecutingAssembly().Location;

            if (listAis)
            {
                AiManager.PrintCatalogStatus();
                return 0;
            }

            if (connectDrive || mountDrive || renameDrive || disconnectDrive)
            {
                globalDirectory = ResolveGlobalDirectory();
                Directory.CreateDirectory(globalDirectory);
                SalsaLogger.Initialize(globalDirectory, writeDiskLog);
                if (connectDrive)
                    return (await CloudDriveManager.ConnectInteractiveAsync(globalDirectory, exeLoc, cts.Token)) ? 0 : 1;
                if (mountDrive)
                    return (await CloudDriveManager.MountAsync(globalDirectory, cts.Token)) ? 0 : 1;
                if (renameDrive)
                {
                    CloudDriveManager.RenameInteractive(globalDirectory);
                    return 0;
                }
                await CloudDriveManager.DisconnectAsync(globalDirectory, exeLoc, cts.Token);
                return 0;
            }

            if (!string.IsNullOrEmpty(installAiId))
            {
                globalDirectory = ResolveGlobalDirectory();
                Directory.CreateDirectory(globalDirectory);
                SalsaLogger.Initialize(globalDirectory, writeDiskLog);
                bool ok = await AiManager.InstallSingleAiWithUiAsync(installAiId, globalDirectory, exeLoc, cts.Token);
                return ok ? 0 : 1;
            }

            if (!string.IsNullOrEmpty(uninstallAiId))
            {
                globalDirectory = ResolveGlobalDirectory();
                Directory.CreateDirectory(globalDirectory);
                SalsaLogger.Initialize(globalDirectory, writeDiskLog);
                string norm = AiManager.NormalizeId(uninstallAiId);
                bool removed = AiManager.RemoveInstalledAi(norm);
                Console.WriteLine(removed
                    ? "[+] Eliminado de auto-reinstalacion: " + norm
                    : "[!] No estaba marcado para auto-reinstalacion: " + uninstallAiId);
                if (removed && DataSync.HasSecretConfigured())
                {
                    try { await DataSync.UploadNowAsync(globalDirectory, exeLoc, cts.Token, 60000); }
                    catch (Exception ex) { Console.WriteLine("[!] DataSync upload aviso: " + ex.Message); }
                }
                return 0;
            }

            if (!string.IsNullOrEmpty(purgeAiId))
            {
                globalDirectory = ResolveGlobalDirectory();
                Directory.CreateDirectory(globalDirectory);
                SalsaLogger.Initialize(globalDirectory, writeDiskLog);
                bool purged = AiManager.PurgeAiData(purgeAiId, globalDirectory);
                Console.WriteLine(purged
                    ? "[+] Datos, archivos y auto-reinstalacion eliminados para: " + purgeAiId
                    : "[!] ID de IA invalido para borrado: " + purgeAiId);
                if (purged && DataSync.HasSecretConfigured())
                {
                    try { await DataSync.UploadNowAsync(globalDirectory, exeLoc, cts.Token, 60000); }
                    catch (Exception ex) { Console.WriteLine("[!] DataSync upload aviso: " + ex.Message); }
                }
                return purged ? 0 : 1;
            }

            if (snapshotNow)
            {
                globalDirectory = ResolveGlobalDirectory();
                Directory.CreateDirectory(globalDirectory);
                SalsaLogger.Initialize(globalDirectory, writeDiskLog);
                SalsaLogger.Info("Manual snapshot requested.");
                await DiagCollector.WriteAndUploadDiagnosticsAsync(globalDirectory, exeLoc, 0, true, "manual", diagHookUrl, activeFlagsSummary);
                return 0;
            }

            bool isBoosteroid = DetectBoosteroid();
            if (!isBoosteroid && !forceMode)
            {
                Console.WriteLine("[!] Not a Boosteroid environment. Use --force to run anyway.");
                await Task.Delay(1500);
                return 0;
            }

            if (!TryAcquireSingleInstance())
            {
                Console.WriteLine("[!] Already running. Exiting...");
                await Task.Delay(1000);
                return 0;
            }

            HookSessionShutdownEvents();
            if (keepAlive)
                NativeMethods.SetKeepDisplayAwake(true);

            var sw = Stopwatch.StartNew();

            globalDirectory = ResolveGlobalDirectory();
            Directory.CreateDirectory(globalDirectory);
            SalsaLogger.Initialize(globalDirectory, writeDiskLog);
            SalsaLogger.Info("Runtime started. Data directory: " + globalDirectory + " | Flags: " + (string.IsNullOrEmpty(activeFlagsSummary) ? "(default)" : activeFlagsSummary));

            // Capture pure pre-modification VM/Boosteroid/Steam/DNS snapshot BEFORE touching anything!
            string preReport = !skipDiag
                ? DiagCollector.BuildReport(globalDirectory, exeLoc, 0, "pre", activeFlagsSummary)
                : null;

            if (!diagOnly && !skipDnsFix)
                NetUtils.EnsureSystemDnsBypassed(!exitAfterSetup);

            // Start SessionLock immediately after DNS pinning so main.exe & LaunchersHelper
            // are frozen before Boosteroid's ~2m termination check can fire.
            if (!diagOnly && !exitAfterSetup && enableSessionLock)
                SessionLock.Start(cts.Token);

            if (autoUploadDiag && !skipDiag)
                _ = Task.Run(() => DiagCollector.PrewarmWebhookHost(diagHookUrl));

            if (!diagOnly && optimizeGpu)
                NvidiaManager.TrySetPreferMaxPerformance();

            bool useLoadingUi = !diagOnly && !skipConsoleUi && ConsoleUi.IsInteractiveConsole();
            using (var cleanAppsCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                Action onCleanMode = () =>
                {
                    cleanMode = true;
                    skipApps = true;
                    skipAiRestore = true;
                    enableSaveSync = false;
                    try { cleanAppsCts.Cancel(); } catch { }
                    if (useLoadingUi)
                    {
                        ConsoleUi.UpdateStep("apps", UiStepState.Cancelled, "Apps base (omitido por [DEL])", "Sin Waterfox ni apps preinstaladas");
                        ConsoleUi.UpdateStep("sync", UiStepState.Skipped, "DataSync (modo limpio [DEL])", "Sin cookies ni datos restaurados");
                        ConsoleUi.UpdateStep("ai", UiStepState.Skipped, "IAs guardadas (modo limpio [DEL])", "Guardado en la nube protegido");
                    }
                };

                if (useLoadingUi)
                {
                    ConsoleUi.CleanModeRequestedEvent += onCleanMode;
                    ConsoleUi.StartPipeline(new[]
                    {
                        new UiStepItem { Id = "env", Title = "Preparar entorno VM, DNS y bloqueo de sesion", State = UiStepState.Active },
                        new UiStepItem { Id = "apps", Title = skipApps ? "Apps base (omitido)" : "Instalar apps base (Waterfox, 7-Zip, CloudStore...)", State = skipApps ? UiStepState.Skipped : UiStepState.Active },
                        new UiStepItem { Id = "sync", Title = enableSaveSync ? "Restaurar cuentas, cookies y manifiesto (DataSync)" : "DataSync (desactivado)", State = enableSaveSync ? UiStepState.Pending : UiStepState.Skipped },
                        new UiStepItem { Id = "ai", Title = skipAiRestore ? "Auto-reinstalacion de IAs (--no-ai-restore)" : "IAs guardadas (fase cancelable)", State = skipAiRestore ? UiStepState.Skipped : UiStepState.Pending }
                    }, cts.Token);
                }

                try
                {
                    Task preUploadTask = (!skipDiag && preReport != null)
                        ? DiagCollector.UploadReportAsync(globalDirectory, preReport, sw.ElapsedMilliseconds, autoUploadDiag, "pre", diagHookUrl)
                        : Task.CompletedTask;

                    Task envGroupTask = !diagOnly
                        ? Task.Run(async () =>
                        {
                            var envSw = Stopwatch.StartNew();
                            await BackgroundTasks.PrepareBoosteroidAsync(
                                cts.Token,
                                suspendVmAgents,
                                setWallpaper,
                                runCleanup: enableCleanup,
                                closeHandles: !noHandleClose,
                                resetExplorer: !skipExplorerReset,
                                darkTheme: enableDarkTheme,
                                globalDirectory: globalDirectory).ConfigureAwait(false);
                            if (enableStartMenu && !cleanMode)
                                await AppInstaller.PrepareOpenShellAsync(globalDirectory, cleanAppsCts.Token).ConfigureAwait(false);
                            envSw.Stop();
                            if (useLoadingUi)
                                ConsoleUi.UpdateStep("env", UiStepState.Done, "Entorno VM, DNS y bloqueo de sesion", null, envSw.Elapsed.TotalSeconds);
                        })
                        : Task.CompletedTask;

                    Task appsTask = (!diagOnly && !skipApps)
                        ? Task.Run(async () =>
                        {
                            var appsSw = Stopwatch.StartNew();
                            await InstallAppsSafeAsync(cleanAppsCts.Token, deferBrowserLaunch: enableSaveSync && !cleanMode).ConfigureAwait(false);
                            appsSw.Stop();
                            if (useLoadingUi)
                            {
                                if (cleanMode)
                                    ConsoleUi.UpdateStep("apps", UiStepState.Cancelled, "Apps base canceladas [DEL]", "Sin apps preinstaladas", appsSw.Elapsed.TotalSeconds);
                                else
                                    ConsoleUi.UpdateStep("apps", UiStepState.Done, "Apps base instaladas (Waterfox listo tras restaurar cookies)", "", appsSw.Elapsed.TotalSeconds);
                            }
                        })
                        : Task.CompletedTask;

                    await Task.WhenAll(envGroupTask, appsTask, preUploadTask);
                    sw.Stop();

                    if (!diagOnly && enableStartMenu && !cleanMode)
                    {
                        AppInstaller.EnsureOpenShellRunning(globalDirectory);
                        if (!exitAfterSetup)
                            AppInstaller.StartOpenShellWatch(globalDirectory, cts.Token);
                    }

                    if (!diagOnly && enableSaveSync && !cleanMode)
                    {
                        var syncSw = Stopwatch.StartNew();
                        if (useLoadingUi)
                        {
                            ConsoleUi.UpdateStep("sync", UiStepState.Active, "Restaurando cuentas, cookies y manifiesto...", "Espera a que termine antes de abrir el navegador");
                            ConsoleUi.SetActiveProgress("Restaurando cookies (Waterfox bloqueado brevemente)", "Cookies, idioma, fondo, RegBackup y chats...", null);
                        }
                        try
                        {
                            if (DataSync.HasSecretConfigured())
                                SalsaLogger.Info("DataSync: restore starting (account=" + DataSync.GetSteamAccountId() + ")");
                            await DataSync.RestoreAsync(globalDirectory, exeLoc, cleanAppsCts.Token);
                            if (useLoadingUi)
                            {
                                if (cleanMode)
                                    ConsoleUi.UpdateStep("sync", UiStepState.Skipped, "DataSync omitido [DEL]", "Sin cookies ni datos restaurados", syncSw.Elapsed.TotalSeconds);
                                else
                                    ConsoleUi.UpdateStep("sync", UiStepState.Done, "Cuentas, cookies, idioma y fondo restaurados", "", syncSw.Elapsed.TotalSeconds);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            if (useLoadingUi)
                                ConsoleUi.UpdateStep("sync", UiStepState.Skipped, "DataSync omitido [DEL]", "Guardado en la nube protegido", syncSw.Elapsed.TotalSeconds);
                        }
                        catch (Exception ex)
                        {
                            SalsaLogger.Warn("DataSync restore failed: " + ex.Message);
                            if (useLoadingUi)
                                ConsoleUi.UpdateStep("sync", UiStepState.Failed, "DataSync restore aviso", ex.Message, syncSw.Elapsed.TotalSeconds);
                        }
                    }

                    // Expose Waterfox shortcut (and honor --open-browser) ONLY after cookies are restored
                    if (!diagOnly && !skipApps && !cleanMode)
                        AppInstaller.FinalizeWaterfoxShortcutAndLaunch(globalDirectory, openBrowser);

                    if (!diagOnly)
                    {
                        AiManager.WriteInstallerBat(exeLoc, globalDirectory);
                        if (!cleanMode)
                            CloudDriveManager.WriteConnectorBat(exeLoc, globalDirectory);
                        if (!exitAfterSetup && !cleanMode)
                            CloudDriveManager.StartAutoMountBackground(globalDirectory, cts.Token);
                        if (!exitAfterSetup && !skipAiRestore && !cleanMode)
                        {
                            if (useLoadingUi)
                                await AiManager.RestoreSavedAisWithUiAsync(globalDirectory, exeLoc, cts.Token);
                            else
                                AiManager.StartAutoRestoreBackground(globalDirectory, exeLoc, cts.Token);
                        }
                    }

                    if (useLoadingUi)
                        ConsoleUi.CompletePipelineAndClose(cleanMode ? "Entorno limpio listo [DEL]" : "Entorno Boosteroid listo", keepConsole);
                }
                finally
                {
                    if (useLoadingUi)
                    {
                        ConsoleUi.CleanModeRequestedEvent -= onCleanMode;
                        if (ConsoleUi.IsActive)
                            ConsoleUi.StopPipeline(hideConsoleWhenDone: !keepConsole);
                    }
                }
            }

            WriteTestSuiteLaunchers(exeLoc);

            if (!diagOnly && enablePersist && !exitAfterSetup)
            {
                _ = BackgroundTasks.StartLightweightPersistAsync(globalDirectory, cts.Token);
            }

            string batch = Path.Combine(globalDirectory, "StartupBatch.bat");
            if (!diagOnly && File.Exists(batch))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = batch,
                        WorkingDirectory = globalDirectory,
                        UseShellExecute = true
                    });
                }
                catch (Exception ex) { SalsaLogger.Error("StartupBatch failed: " + ex.Message); }
            }

            SalsaLogger.Info("Setup complete in " + sw.ElapsedMilliseconds + " ms.");
            if (!skipDiag)
            {
                await DiagCollector.WriteAndUploadDiagnosticsAsync(globalDirectory, exeLoc, sw.ElapsedMilliseconds, autoUploadDiag, "boot", diagHookUrl, activeFlagsSummary);
                if (!exitAfterSetup)
                {
                    TimelineMonitor.Start(globalDirectory, diagHookUrl, cts.Token, enableAntiIdle, exeLoc);
                    if (autoUploadDiag)
                        StartPeriodicTelemetry(exeLoc, sw.ElapsedMilliseconds);
                }
            }

            if (!exitAfterSetup && enableSaveSync && DataSync.HasSecretConfigured())
                DataSync.StartPeriodicUpload(globalDirectory, exeLoc, cts.Token);
            if (!exitAfterSetup && !skipDiag && enableDump)
                DiagDump.Start(globalDirectory, diagHookUrl, cts.Token);

            if (exitAfterSetup) return 0;

            if (!keepConsole)
            {
                try
                {
                    using (var hostForm = new HiddenHostForm())
                    using (var trayTimer = new System.Windows.Forms.Timer { Interval = 80 })
                    {
                        trayTimer.Tick += (s, e) => NativeMethods.EnsureTaskbarVisibleFast();
                        hostForm.Shown += (s, e) =>
                        {
                            NativeMethods.StartTaskbarHideHook();
                            NativeMethods.EnsureTaskbarVisibleFast();
                            trayTimer.Start();
                        };
                        hostForm.FormClosing += (s, e) =>
                        {
                            try { trayTimer.Stop(); } catch { }
                            NativeMethods.StopTaskbarHideHook();
                            SendClosingTelemetry("FormClosing:" + e.CloseReason);
                        };
                        Application.Run(hostForm);
                    }
                    return 0;
                }
                catch { }
            }

            try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (TaskCanceledException) { }
            return 0;
        }

        static void StartPeriodicTelemetry(string exeLoc, long baseMs)
        {
            var stages = new[]
            {
                Tuple.Create(4000, "forensics"),
                Tuple.Create(26000, "t30s"),
                Tuple.Create(60000, "t90s"),
                Tuple.Create(90000, "t3m"),
                Tuple.Create(120000, "t5m"),
                Tuple.Create(60000, "t6m"),
                Tuple.Create(60000, "t7m"),
                Tuple.Create(120000, "t9m"),
                Tuple.Create(180000, "t12m"),
                Tuple.Create(180000, "t15m"),
                Tuple.Create(300000, "t20m")
            };

            _ = Task.Run(async () =>
            {
                long acc = baseMs;
                foreach (var st in stages)
                {
                    try
                    {
                        await Task.Delay(st.Item1, cts.Token);
                        acc += st.Item1;
                        await DiagCollector.WriteAndUploadDiagnosticsAsync(globalDirectory, exeLoc, acc, true, st.Item2, diagHookUrl, activeFlagsSummary);
                    }
                    catch (TaskCanceledException) { break; }
                    catch { }
                }
            });
        }

        static void HookSessionShutdownEvents()
        {
            try
            {
                SystemEvents.SessionEnding += (s, e) => SendClosingTelemetry("SessionEnding:" + e.Reason);
                AppDomain.CurrentDomain.ProcessExit += (s, e) => SendClosingTelemetry("ProcessExit");
                AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                {
                    string err = e.ExceptionObject != null ? e.ExceptionObject.ToString() : "unknown";
                    if (err.Length > 300) err = err.Substring(0, 300);
                    SendClosingTelemetry("UnhandledException(term=" + e.IsTerminating + "):" + err.Replace("\r", " ").Replace("\n", " "));
                };
                Application.ThreadException += (s, e) =>
                {
                    string msg = e.Exception != null ? (e.Exception.GetType().Name + ":" + e.Exception.Message) : "ThreadException";
                    TimelineMonitor.Record("UI ThreadException: " + msg);
                    DiagCollector.SendUrgentAlertSync("[watch] UI ThreadException: " + msg, diagHookUrl);
                };
                TaskScheduler.UnobservedTaskException += (s, e) =>
                {
                    try
                    {
                        string msg = e.Exception?.GetBaseException()?.Message ?? "UnobservedTask";
                        TimelineMonitor.Record("UnobservedTask: " + msg);
                        e.SetObserved();
                    }
                    catch { }
                };
                consoleCtrlHandler = ctrlType =>
                {
                    SendClosingTelemetry("ConsoleCtrl:" + ctrlType);
                    return false;
                };
                NativeMethods.SetConsoleCtrlHandler(consoleCtrlHandler, true);
            }
            catch { }
        }

        private static int urgentSyncTriggered = 0;

        internal static void TriggerUrgentDataSync(string reason)
        {
            if (Interlocked.Exchange(ref urgentSyncTriggered, 1) != 0) return;
            try
            {
                if (!enableSaveSync || string.IsNullOrEmpty(globalDirectory) || !DataSync.HasSecretConfigured()) return;
                string selfExe = Assembly.GetExecutingAssembly().Location;
                SalsaLogger.Warn("Triggering urgent DataSync upload (" + reason + ")...");
                _ = Task.Run(async () =>
                {
                    try { await DataSync.UploadNowAsync(globalDirectory, selfExe, CancellationToken.None, 12000).ConfigureAwait(false); }
                    catch { }
                });
            }
            catch { }
        }

        internal static void SendClosingTelemetry(string reason)
        {
            if (Interlocked.Exchange(ref closingSent, 1) != 0) return;
            try
            {
                var interesting = new List<string> { "main", "DXGCap", "LaunchersHelper", "filebeat", "steam", "waterfox", "guest-agent", "tvnserver" };
                try
                {
                    string selfName = Path.GetFileNameWithoutExtension(Assembly.GetExecutingAssembly().Location);
                    if (!string.IsNullOrEmpty(selfName) && !interesting.Contains(selfName, StringComparer.OrdinalIgnoreCase))
                        interesting.Add(selfName);
                }
                catch { }
                var alive = interesting.Where(n =>
                {
                    try { return Process.GetProcessesByName(n).Length > 0; } catch { return false; }
                }).ToArray();
                string msg = string.Format("[closing] reason={0} | idleMs={1} | fg={2} | alive={3}",
                    reason, NativeMethods.GetLastInputIdleMs(), NativeMethods.GetForegroundWindowSummary(), string.Join(",", alive));
                DiagCollector.SendUrgentAlertSync(msg, diagHookUrl);
            }
            catch { }
            try
            {
                if (enableSaveSync && !string.IsNullOrEmpty(globalDirectory))
                {
                    string selfExe = Assembly.GetExecutingAssembly().Location;
                    DataSync.UploadNowAsync(globalDirectory, selfExe, CancellationToken.None, 10000).GetAwaiter().GetResult();
                }
            }
            catch { }
        }

        static void WriteTestSuiteLaunchers(string exeLoc)
        {
            try
            {
                if (string.IsNullOrEmpty(exeLoc)) return;
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string dir = Path.Combine(desktop, "Pruebas_RuntimeHost");
                Directory.CreateDirectory(dir);

                var presets = new Dictionary<string, string>
                {
                    { "1_Normal_SinCerrarBoosteroid.bat", "" },
                    { "2_Solo_Diagnostico.bat", "--diag-only --keep-console" },
                    { "3_Con_Limpieza_Boosteroid.bat", "--cleanup --keep-console" },
                    { "4_Sin_Explorer_Restart.bat", "--no-explorer --keep-console" },
                    { "5_Consola_Y_Log.bat", "--keep-console --log" },
                    { "6_Snapshot_Ahora.bat", "--snapshot-now --keep-console" },
                    { "7_SelfTest.bat", "--self-test" },
                    { "8_Abrir_Waterfox.bat", "--open-browser --no-explorer" }
                };

                foreach (var kv in presets)
                {
                    string bat =
                        "@echo off\r\n" +
                        "echo Ejecutando: " + kv.Key + "\r\n" +
                        "\"" + exeLoc + "\" " + kv.Value + "\r\n" +
                        "pause\r\n";
                    File.WriteAllText(Path.Combine(dir, kv.Key), bat, System.Text.Encoding.ASCII);
                }

                File.WriteAllText(Path.Combine(dir, "Abrir_CMD_Admin.bat"),
                    "@echo off\r\ncd /d \"%USERPROFILE%\\Desktop\"\r\nstart cmd.exe /k title RuntimeHost Shell\r\n", System.Text.Encoding.ASCII);
                File.WriteAllText(Path.Combine(dir, "Abrir_TaskMgr.bat"),
                    "@echo off\r\nstart taskmgr.exe\r\n", System.Text.Encoding.ASCII);
                File.WriteAllText(Path.Combine(dir, "Abrir_Panel_Control.bat"),
                    "@echo off\r\nstart control.exe\r\n", System.Text.Encoding.ASCII);
                File.WriteAllText(Path.Combine(dir, "Abrir_Apps_Windows.bat"),
                    "@echo off\r\nstart explorer.exe shell:AppsFolder\r\n", System.Text.Encoding.ASCII);
                File.WriteAllText(Path.Combine(dir, "Reparar_Barra_Y_DNS.bat"),
                    "@echo off\r\nschtasks.exe /run /tn \"CreateExplorerShellUnelevatedTask\" >nul 2>&1\r\nipconfig.exe /flushdns\r\n\"" + exeLoc + "\" --snapshot-now --keep-console\r\npause\r\n", System.Text.Encoding.ASCII);

                // Quick desktop shortcut for Windows apps/settings when StartMenuExperienceHost is stripped from VM
                try
                {
                    Type tWsh = Type.GetTypeFromProgID("WScript.Shell");
                    dynamic shell = Activator.CreateInstance(tWsh);
                    var lnk = shell.CreateShortcut(Path.Combine(desktop, "Aplicaciones y Panel.lnk"));
                    lnk.TargetPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                    lnk.Arguments = "shell:AppsFolder";
                    lnk.IconLocation = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"System32\shell32.dll") + ",21";
                    lnk.Save();
                }
                catch { }
            }
            catch { }
        }

        static async Task InstallAppsSafeAsync(CancellationToken cancelToken, bool deferBrowserLaunch)
        {
            try { await AppInstaller.AppsInstallAsync(globalDirectory, customAppsJsonPath, useRemoteApps, openBrowser, cancelToken, deferBrowserLaunch); }
            catch (OperationCanceledException) { SalsaLogger.Info("Apps install cancelled (clean mode [DEL])."); }
            catch (Exception ex) { SalsaLogger.Error("Apps install failed: " + ex.Message); }
        }

        static void PrintHelp()
        {
            Console.WriteLine("RuntimeHost (Boosteroid Edition) - Opciones:");
            Console.WriteLine("  --help, -h         Muestra esta ayuda");
            Console.WriteLine("  --self-test        Ejecuta pruebas internas no destructivas");
            Console.WriteLine("  --snapshot-now     Sube un diagnostico inmediato y sale");
            Console.WriteLine("  --list-ais         Lista el estado del catalogo de IAs y auto-reinstalacion");
            Console.WriteLine("  --install-ai <id>  Instala una IA portable y la marca para auto-reinstalacion");
            Console.WriteLine("  --uninstall-ai <i> Desmarca una IA de la auto-reinstalacion");
            Console.WriteLine("  --purge-ai <i|all> Borra datos, sesiones, archivos y manifiesto de la IA");
            Console.WriteLine("  --connect-drive    Conecta Google Drive (OAuth unico) y monta el disco");
            Console.WriteLine("  --mount-drive      Monta el disco de Google Drive guardado");
            Console.WriteLine("  --rename-drive     Cambia la etiqueta o letra del disco en la nube");
            Console.WriteLine("  --disconnect-drive Desconecta y borra la cuenta de Google Drive");
            Console.WriteLine("  --no-ai-restore    No auto-reinstala IAs previas al iniciar");
            Console.WriteLine("  --no-ui            Omite la pantalla de carga CLI animada al iniciar");
            Console.WriteLine("  --clean, --fresh   Inicia limpio sin apps preinstaladas, cookies ni guardado");
            Console.WriteLine("  --keep-console     Mantiene visible la ventana de consola");
            Console.WriteLine("  --log              Guarda runtime.log en RuntimeData");
            Console.WriteLine("  --open-browser     Abre Waterfox al finalizar la instalacion");
            Console.WriteLine("  --optimize-gpu     Aplica prefer-max-performance via NVAPI sin borrar perfiles");
            Console.WriteLine("  --no-anti-idle     Desactiva pulsos anti-inactividad zero-delta");
            Console.WriteLine("  --no-session-lock  No suspende main.exe/LaunchersHelper ni envia keepalive propio");
            Console.WriteLine("  --no-save-sync     No restaura/sube el perfil de Waterfox ni los saves de la cuenta");
            Console.WriteLine("  --save-topic <t>   Topic ntfy para el guardado cifrado");
            Console.WriteLine("  --save-key <k>     Clave para cifrar el guardado (AES-256 + HMAC-SHA256)");
            Console.WriteLine("  --dump             Sube volcado forense completo al iniciar");
            Console.WriteLine("  --no-dark          No fuerza tema oscuro en Explorer/Taskbar");
            Console.WriteLine("  --no-start-menu    Omite la instalacion/inicio de Open-Shell (Home)");
            Console.WriteLine("  --no-explorer      No reinicia Explorer");
            Console.WriteLine("  --no-dns           No configura DNS Split-Horizon");
            Console.WriteLine("  --no-apps          Omite descarga/instalacion de apps");
            Console.WriteLine("  --cleanup          Modo avanzado de limpieza Boosteroid");
            Console.WriteLine("  --force, -f        Ejecuta fuera de Boosteroid");
        }

        static int RunSelfTest()
        {
            NetUtils.ConfigureTls();
            string tempDir = Path.Combine(Path.GetTempPath(), "rh_selftest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                if (!NetUtils.IsInternalDnsHost("vm.auto") || !NetUtils.IsInternalDnsHost("log.auto") || NetUtils.IsInternalDnsHost("github.com"))
                    throw new Exception("IsInternalDnsHost check failed");
                if (!NetUtils.DnsPatternMatches("*.waterfox.com", "cdn.waterfox.com") || NetUtils.DnsPatternMatches("github.com", "evilgithub.com"))
                    throw new Exception("DnsPatternMatches check failed");
                byte[] aaaaQuery = new byte[] {
                    0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                    11, (byte)'h',(byte)'u',(byte)'g',(byte)'g',(byte)'i',(byte)'n',(byte)'g',(byte)'f',(byte)'a',(byte)'c',(byte)'e',
                    2, (byte)'c',(byte)'o', 0x00, 0x00, 28, 0x00, 0x01
                };
                if (NetUtils.ExtractDnsQType(aaaaQuery) != 28)
                    throw new Exception("ExtractDnsQType AAAA failed");
                byte[] nodata = NetUtils.BuildEmptyDnsNoErrorReply(aaaaQuery);
                if (nodata == null || nodata.Length != aaaaQuery.Length || (nodata[3] & 0x0F) != 0 || nodata[7] != 0)
                    throw new Exception("BuildEmptyDnsNoErrorReply AAAA failed");

                string tb = NativeMethods.GetTaskbarSummary();
                if (string.IsNullOrEmpty(tb)) throw new Exception("GetTaskbarSummary empty");

                string dummySmall = Path.Combine(tempDir, "bad.bin");
                File.WriteAllBytes(dummySmall, new byte[128]);
                bool rejectedSmall = false;
                try { AppInstaller.VerifyDownloadedSize(dummySmall, "bad"); } catch (InvalidDataException) { rejectedSmall = true; }
                if (!rejectedSmall) throw new Exception("VerifyDownloadedSize failed to reject tiny file");

                string wfDummy = Path.Combine(tempDir, "wf_core");
                Directory.CreateDirectory(wfDummy);
                AppInstaller.ConfigureWaterfoxDoh(wfDummy);
                string polFile = Path.Combine(wfDummy, @"distribution\policies.json");
                var polJson = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(polFile));
                if (polJson["policies"]?["DNSOverHTTPS"]?["Enabled"]?.ToObject<bool>() != true ||
                    polJson["policies"]?["DNSOverHTTPS"]?["Fallback"]?.ToObject<bool>() != true)
                    throw new Exception("Waterfox policies.json parse/DNS fallback check failed");
                if (polJson["policies"]?["Preferences"]?["network.dns.disableIPv6"]?["Value"]?.ToObject<bool>() != true ||
                    polJson["policies"]?["Preferences"]?["network.http.http3.enable"]?["Value"]?.ToObject<bool>() != false ||
                    polJson["policies"]?["Preferences"]?["media.suspend-background-video.enabled"]?["Value"]?.ToObject<bool>() != false ||
                    polJson["policies"]?["Preferences"]?["media.cache_readahead_limit"]?["Value"]?.ToObject<int>() != 300)
                    throw new Exception("Waterfox streaming stability prefs check failed");
                if (polJson["policies"]?["DisplayBookmarksToolbar"]?.ToString() != "always")
                    throw new Exception("Waterfox DisplayBookmarksToolbar policy missing");
                if (polJson["policies"]?["ExtensionSettings"]?["uBlock0@raymondhill.net"]?["installation_mode"]?.ToString() != "force_installed")
                    throw new Exception("Waterfox uBlock Origin ExtensionSettings missing");

                string siDummy = Path.Combine(tempDir, "si_bin");
                Directory.CreateDirectory(siDummy);
                AppInstaller.ConfigureSystemInformer(siDummy);
                string siXmlPath = Path.Combine(siDummy, "SystemInformer.exe.settings.xml");
                string siXml = File.ReadAllText(siXmlPath);
                if (!siXml.Contains("<setting name=\"KsiEnable\">0</setting>") || !siXml.Contains("<setting name=\"KsiEnableSplashScreen\">0</setting>"))
                    throw new Exception("SystemInformer settings XML validation failed");
                File.WriteAllText(siXmlPath, "<settings><setting name=\"Custom\">1</setting></settings>");
                AppInstaller.ConfigureSystemInformer(siDummy);
                if (!File.ReadAllText(siXmlPath).Contains("Custom"))
                    throw new Exception("ConfigureSystemInformer overwrote existing user settings");

                string wfProf = Path.Combine(tempDir, "wf_prof");
                if (DataSync.ShouldIncludeSyncPath(wfProf, Path.Combine(wfProf, @"Profiles\abc\waterfox-blocker\easylist.txt"), false))
                    throw new Exception("DataSync failed to exclude heavy waterfox-blocker cache");
                if (DataSync.ShouldIncludeSyncPath(wfProf, Path.Combine(wfProf, @"Profiles\abc\cookies.sqlite-wal"), true))
                    throw new Exception("DataSync signature should ignore volatile -wal files");
                if (!DataSync.ShouldIncludeSyncPath(wfProf, Path.Combine(wfProf, @"Profiles\abc\cookies.sqlite-wal"), false))
                    throw new Exception("DataSync copy must include cookies.sqlite-wal");
                if (!DataSync.ShouldIncludeSyncPath(wfProf, Path.Combine(wfProf, @"Profiles\abc\prefs.js"), false))
                    throw new Exception("DataSync failed to include browser prefs.js");
                if (!DataSync.ShouldIncludeSyncPath(wfProf, Path.Combine(wfProf, @"Profiles\abc\extensions\langpack-es-ES@waterfox.net.xpi"), false))
                    throw new Exception("DataSync failed to include Waterfox language pack");

                // Brave DPAPI local state key re-wrap & Brave -> Waterfox cross-sync self-test (all isolated inside tempDir)
                string braveTmp = Path.Combine(tempDir, @"Brave\User Data");
                string braveStageTmp = Path.Combine(tempDir, @"BraveStage\User Data");
                Directory.CreateDirectory(Path.Combine(braveTmp, "Default"));
                byte[] sampleAesKey = new byte[32];
                for (int k = 0; k < sampleAesKey.Length; k++) sampleAesKey[k] = (byte)(k + 17);
                byte[] encSample = LanguageAndBrowserSync.DpapiProtect(sampleAesKey);
                if (encSample == null || encSample.Length == 0)
                    throw new Exception("DPAPI protect self-test returned empty");
                byte[] dpapiPrefixed = new byte[5 + encSample.Length];
                System.Text.Encoding.ASCII.GetBytes("DPAPI").CopyTo(dpapiPrefixed, 0);
                Buffer.BlockCopy(encSample, 0, dpapiPrefixed, 5, encSample.Length);
                File.WriteAllText(Path.Combine(braveTmp, "Local State"),
                    "{\"os_crypt\":{\"encrypted_key\":\"" + Convert.ToBase64String(dpapiPrefixed) + "\"}}");
                if (!LanguageAndBrowserSync.ExportBravePortableKey(braveTmp, braveStageTmp) ||
                    !File.Exists(Path.Combine(braveStageTmp, "Local State.salsa_key")))
                    throw new Exception("ExportBravePortableKey self-test failed");
                File.Copy(Path.Combine(braveTmp, "Local State"), Path.Combine(braveStageTmp, "Local State"), true);
                if (!LanguageAndBrowserSync.RestoreBravePortableKey(braveStageTmp))
                    throw new Exception("RestoreBravePortableKey self-test failed");

                Directory.CreateDirectory(Path.Combine(wfProf, @"Profiles\abc"));
                File.WriteAllText(Path.Combine(braveTmp, @"Default\Bookmarks"),
                    "{\"roots\":{\"bookmark_bar\":{\"children\":[{\"type\":\"url\",\"name\":\"YouTube\",\"url\":\"https://www.youtube.com\"}]}}}");
                File.WriteAllText(Path.Combine(braveTmp, @"Default\Preferences"),
                    "{\"intl\":{\"accept_languages\":\"es-419,es,en-US,en\"}}");
                int mirroredCount = LanguageAndBrowserSync.SyncBraveDataToWaterfox(braveTmp, wfDummy, wfProf);
                if (mirroredCount != 1)
                    throw new Exception("SyncBraveDataToWaterfox count mismatch: " + mirroredCount);
                if (!File.Exists(Path.Combine(wfProf, @"Profiles\abc\bookmarks-brave.html")))
                    throw new Exception("SyncBraveDataToWaterfox did not write bookmarks-brave.html");
                var updatedPol = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(polFile));
                if (updatedPol["policies"]?["ManagedBookmarks"] == null ||
                    updatedPol["policies"]?["Preferences"]?["intl.accept_languages"]?["Value"]?.ToString() != "es-419,es,en-US,en")
                    throw new Exception("Brave -> Waterfox policies mirror check failed");

                string langJsonSample = LanguageAndBrowserSync.CaptureLanguageSnapshotJson();
                var langParsed = Newtonsoft.Json.JsonConvert.DeserializeObject<LanguageAndBrowserSync.LanguageSnapshot>(langJsonSample);
                if (langParsed == null || langParsed.Intl == null)
                    throw new Exception("CaptureLanguageSnapshotJson roundtrip failed");

                string prefsJsonSample = LanguageAndBrowserSync.CaptureWindowsPrefsJson();
                var prefsParsed = Newtonsoft.Json.JsonConvert.DeserializeObject<LanguageAndBrowserSync.WindowsPrefsSnapshot>(prefsJsonSample);
                if (prefsParsed == null || prefsParsed.Mouse == null || prefsParsed.Personalize == null)
                    throw new Exception("CaptureWindowsPrefsJson roundtrip failed");

                string wpSrcDir = Path.Combine(tempDir, "wp_src");
                string wpStageDir = Path.Combine(tempDir, "wp_stage");
                string wpLocalDir = Path.Combine(tempDir, "wp_local");
                Directory.CreateDirectory(wpSrcDir);
                string defaultWp = Path.Combine(wpSrcDir, "desktop_bg.png");
                string customWp = Path.Combine(wpSrcDir, "mi_fondo.png");
                File.WriteAllBytes(defaultWp, new byte[4096]);
                File.WriteAllBytes(customWp, new byte[4096]);
                if (LanguageAndBrowserSync.StageCustomWallpaper(wpStageDir, defaultWp) != null)
                    throw new Exception("StageCustomWallpaper should ignore auto-generated desktop_bg.png");
                string stagedWp = LanguageAndBrowserSync.StageCustomWallpaper(wpStageDir, customWp);
                if (string.IsNullOrEmpty(stagedWp) || !File.Exists(stagedWp))
                    throw new Exception("StageCustomWallpaper failed to copy custom wallpaper");
                string restoredWp = LanguageAndBrowserSync.RestoreCustomWallpaper(wpStageDir, wpLocalDir, applyToSystem: false);
                if (string.IsNullOrEmpty(restoredWp) || !File.Exists(restoredWp))
                    throw new Exception("RestoreCustomWallpaper failed");

                if (DataSync.ShouldUploadStageFiles(new[] { @"WindowsConfig\prefs.json" }))
                    throw new Exception("ShouldUploadStageFiles accepted empty prefs-only stub");
                if (!DataSync.ShouldUploadStageFiles(new[] { @"UserProfile\.gitconfig" }) ||
                    !DataSync.ShouldUploadStageFiles(new[] { @"Roaming\Microsoft\Windows\PowerShell\PSReadLine\ConsoleHost_history.txt" }) ||
                    !DataSync.ShouldUploadStageFiles(new[] { @"Local\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json" }))
                    throw new Exception("ShouldUploadStageFiles rejected dev config persistence files");
                if (DataSync.ShouldIncludeSyncPath(braveTmp, Path.Combine(braveTmp, @"Default\Cache\data_0"), false))
                    throw new Exception("Brave Cache directory was not excluded");
                if (!DataSync.ShouldIncludeSyncPath(braveTmp, Path.Combine(braveTmp, @"Default\Network\Cookies"), false))
                    throw new Exception("Brave Network\\Cookies was wrongly excluded");
                if (!DataSync.ShouldUploadStageFiles(new[] { @"Local\BraveSoftware\Brave-Browser\User Data\Default\Bookmarks" }))
                    throw new Exception("ShouldUploadStageFiles rejected Brave Bookmarks");

                string exeLoc = Assembly.GetExecutingAssembly().Location ?? "";
                string rep = DiagCollector.BuildReport(tempDir, exeLoc, 0, "pre", "--self-test");
                if (string.IsNullOrEmpty(rep) || !rep.Contains("Taskbar:"))
                    throw new Exception("DiagCollector.BuildReport missing expected headers");

                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("apps-boosteroid.json"))
                {
                    if (s == null) throw new Exception("Embedded apps-boosteroid.json missing");
                    using (var sr = new StreamReader(s))
                    {
                        var list = Newtonsoft.Json.JsonConvert.DeserializeObject<List<Apps>>(sr.ReadToEnd());
                        if (list == null || list.Count < 7
                            || !list.Any(x => x.name == "Waterfox" && x.exeName == "core\\waterfox.exe")
                            || !list.Any(x => x.name == "CloudStore" && x.exeName == "CloudStore.exe"))
                            throw new Exception("Embedded apps-boosteroid.json validation failed");
                    }
                }

                string sampleXml =
                    "<Settings><EnableStartButton value=\"0\"/>" +
                    "<Item16.Command>\"I:\\Apps\\SalsaNOW\\SilentApps\\SalsaNOWSettings.exe\"</Item16.Command>" +
                    "<Item16.Label=SalsaNOW Settings</Line>" +
                    "<Line>Item16.Icon=I:\\Apps\\SalsaNOW\\SilentApps\\Open-Shell\\icons\\settings.ico</Line>" +
                    "<Line>Item18.Command=cmd /c start \"\" \"I:\\Apps\\SalsaNOW\\SilentApps\\GfnOpenUrl.exe\" \"https://discord.gg/test\"</Line></Settings>";
                string adaptedXml = AppInstaller.AdaptOpenShellMenuXmlContent(sampleXml, @"C:\RuntimeData\SilentApps\Open-Shell");
                if (adaptedXml.IndexOf(@"I:\Apps\SalsaNOW", StringComparison.OrdinalIgnoreCase) >= 0
                    || !adaptedXml.Contains(@"C:\RuntimeData\SilentApps\Open-Shell\icons\settings.ico")
                    || !adaptedXml.Contains("ms-settings:")
                    || !adaptedXml.Contains("<EnableStartButton value=\"0\"/>"))
                    throw new Exception("AdaptOpenShellMenuXmlContent validation failed");

                string szDummy = Path.Combine(tempDir, "7z_dummy");
                Directory.CreateDirectory(szDummy);
                string szCli = Path.Combine(szDummy, "7z.exe");
                File.WriteAllText(szCli, "stub");
                if (AppInstaller.ConfigureSevenZipEnv(szDummy, persistRegistry: false) != szCli)
                    throw new Exception("ConfigureSevenZipEnv resolution failed");

                SessionLock.RunLoopbackSelfTest();
                DataSync.RunCryptoSelfTest();

                string aiManifestTmp = Path.Combine(tempDir, "ai_manifest.json");
                AiManager.RecordInstalledAi("opencode", aiManifestTmp);
                var loadedAis = AiManager.LoadManifest(aiManifestTmp);
                if (!loadedAis.Contains("opencode-rune"))
                    throw new Exception("AiManager manifest normalization failed for opencode");
                if (!AiManager.RemoveInstalledAi("1", aiManifestTmp) || AiManager.LoadManifest(aiManifestTmp).Count != 0)
                    throw new Exception("AiManager.RemoveInstalledAi failed");
                string runeExe = AiManager.ParseRuneManifestSetupExeUrl("version: 2.66.1\r\ntargets:\r\n  win-x64:\r\n    url: https://gitlab.com/api/v4/projects/88367491/packages/generic/opencode-infinite/2.66.1/opencode-rune-win-x64.zip\r\n");
                if (runeExe == null || !runeExe.EndsWith("/OpenCode-Infinite-Rune-Setup.exe"))
                    throw new Exception("AiManager.ParseRuneManifestSetupExeUrl failed: " + runeExe);
                string elecExe = AiManager.ParseElectronManifestExeUrl("version: 2.66.1\r\npath: OpenCode-Infinite.exe\r\n");
                if (elecExe == null || !elecExe.EndsWith("/OpenCode-Infinite.exe"))
                    throw new Exception("AiManager.ParseElectronManifestExeUrl failed: " + elecExe);

                string aiStageDir = Path.Combine(tempDir, "ai_stage");
                Directory.CreateDirectory(aiStageDir);
                if (!DataSync.ShouldUploadStageFiles(new[] { @"Roaming\RuntimeHost\ai_manifest.json" }))
                    throw new Exception("DataSync.ShouldUploadStageFiles rejected ai_manifest.json");
                if (DataSync.ShouldIncludeSyncPath(aiStageDir, Path.Combine(aiStageDir, "opencode-cli.exe"), false, skipExecutables: true))
                    throw new Exception("DataSync failed to skip .exe with skipExecutables=true");
                if (!DataSync.ShouldIncludeSyncPath(aiStageDir, Path.Combine(aiStageDir, "auth.json"), false, skipExecutables: true))
                    throw new Exception("DataSync rejected auth.json under AI root");

                string tmpAiGlobal = Path.Combine(tempDir, "ai_global");
                string tmpProf = Path.Combine(tempDir, "ai_prof");
                string tmpRoam = Path.Combine(tempDir, "ai_roam");
                string tmpLocal = Path.Combine(tempDir, "ai_local");
                Directory.CreateDirectory(Path.Combine(tmpAiGlobal, @"AI\NodeJS\npm-global"));
                Directory.CreateDirectory(Path.Combine(tmpProf, ".claude"));
                Directory.CreateDirectory(Path.Combine(tmpProf, ".gemini"));
                File.WriteAllText(Path.Combine(tmpProf, ".claude.json"), "{\"ok\":true}");
                File.WriteAllText(Path.Combine(tmpProf, @".claude\session.json"), "{}");
                File.WriteAllText(Path.Combine(tmpAiGlobal, @"AI\NodeJS\npm-global\claude.cmd"), "@echo off");
                AiManager.RecordInstalledAi("claude", aiManifestTmp);
                AiManager.RecordInstalledAi("gemini", aiManifestTmp);
                if (!AiManager.PurgeAiData("claude", tmpAiGlobal, aiManifestTmp, skipShortcutsAndUserEnv: true, userProfileOverride: tmpProf, roamingOverride: tmpRoam, localOverride: tmpLocal))
                    throw new Exception("AiManager.PurgeAiData(claude) returned false");
                if (Directory.Exists(Path.Combine(tmpProf, ".claude")) || File.Exists(Path.Combine(tmpProf, ".claude.json")) || File.Exists(Path.Combine(tmpAiGlobal, @"AI\NodeJS\npm-global\claude.cmd")))
                    throw new Exception("AiManager.PurgeAiData(claude) failed to remove Claude files");
                if (!Directory.Exists(Path.Combine(tmpProf, ".gemini")) || !AiManager.LoadManifest(aiManifestTmp).Contains("gemini"))
                    throw new Exception("AiManager.PurgeAiData(claude) disturbed unrelated Gemini data");
                if (!AiManager.PurgeAiData("all", tmpAiGlobal, aiManifestTmp, skipShortcutsAndUserEnv: true, userProfileOverride: tmpProf, roamingOverride: tmpRoam, localOverride: tmpLocal))
                    throw new Exception("AiManager.PurgeAiData(all) failed");
                if (Directory.Exists(Path.Combine(tmpProf, ".gemini")) || AiManager.LoadManifest(aiManifestTmp).Count != 0)
                    throw new Exception("AiManager.PurgeAiData(all) left leftover AI files or manifest entries");

                string smoothBar = ConsoleUi.BuildSmoothBar(0.5, 24);
                string pulseBar = ConsoleUi.BuildPulseBar(24, 0.4);
                string[] uiFrame = ConsoleUi.BuildFrameLines(0, false);
                string plainRow1 = System.Text.RegularExpressions.Regex.Replace(uiFrame[1], @"\x1b\[[0-9;]*m", "");
                if (string.IsNullOrEmpty(smoothBar) || !smoothBar.Contains("\x1b[38;2;") || string.IsNullOrEmpty(pulseBar) || uiFrame.Length < 6 || !plainRow1.Contains("RUNTIMEHOST"))
                    throw new Exception("ConsoleUi ANSI rendering check failed");

                // CloudDriveManager offline self-test (isolated inside tempDir)
                if (CloudDriveManager.SanitizeVolumeLabel("Juan: Drive*?") != "Juan Drive")
                    throw new Exception("CloudDriveManager.SanitizeVolumeLabel failed");
                if (CloudDriveManager.PickFreeDriveLetter("G", new HashSet<char> { 'C', 'G', 'Z' }) != "Y")
                    throw new Exception("CloudDriveManager.PickFreeDriveLetter fallback failed");
                string sampleConf = "[gdrive]\ntype = drive\ntoken = {\"access_token\":\"tok_abc_123\",\"token_type\":\"Bearer\"}\n";
                if (CloudDriveManager.ExtractAccessTokenFromRcloneConf(sampleConf, "gdrive") != "tok_abc_123")
                    throw new Exception("CloudDriveManager.ExtractAccessTokenFromRcloneConf failed");
                string cdDir = Path.Combine(tempDir, "cloud_drive_test");
                Directory.CreateDirectory(cdDir);
                File.WriteAllText(CloudDriveManager.GetRcloneConfPath(cdDir), sampleConf);
                CloudDriveManager.SaveConfig(new CloudDriveManager.CloudDriveConfig { Label = "JuanDrive", DriveLetter = "G", AutoMount = true }, cdDir);
                if (!CloudDriveManager.HasSavedConfig(cdDir) || CloudDriveManager.LoadConfig(cdDir)?.Label != "JuanDrive")
                    throw new Exception("CloudDriveManager config save/load failed");
                string icoFile = CloudDriveManager.WriteCloudDriveIcon(Path.Combine(cdDir, "drive.ico"));
                byte[] icoBytes = (!string.IsNullOrEmpty(icoFile) && File.Exists(icoFile)) ? File.ReadAllBytes(icoFile) : new byte[0];
                if (icoBytes.Length < 100 || icoBytes[0] != 0 || icoBytes[1] != 0 || icoBytes[2] != 1 || icoBytes[3] != 0)
                    throw new Exception("CloudDriveManager.WriteCloudDriveIcon produced invalid ICO");
                if (!DataSync.ShouldUploadStageFiles(new[] { @"Roaming\RuntimeHost\rclone.conf" }) ||
                    !DataSync.ShouldUploadStageFiles(new[] { @"Roaming\RuntimeHost\cloud_drive.json" }))
                    throw new Exception("DataSync.ShouldUploadStageFiles rejected CloudDrive config");

                Console.WriteLine("[PASS] Self-test completed successfully (DNS, TLS, Taskbar, SizeGuard, OpenShellXml, CloudStoreEnv, Diag, EmbeddedApps, SessionLock, DataSyncCrypto, AiSync, ConsoleUi, CloudDrive).");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[FAIL] Self-test error: " + ex.Message);
                return 1;
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        static bool DetectBoosteroid()
        {
            try
            {
                string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                foreach (string baseDir in new[] { userProf, @"C:\Users\user" })
                {
                    if (string.IsNullOrEmpty(baseDir)) continue;
                    if (File.Exists(Path.Combine(baseDir, @"boosteroid-experience\LaunchersHelper.exe"))) return true;
                    if (Directory.Exists(Path.Combine(baseDir, "boosteroid-experience"))) return true;
                    if (Directory.Exists(Path.Combine(baseDir, "boosteroid-conf"))) return true;
                }

                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BOOSTEROID")) ||
                    !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BOOSTEROID_SESSION"))) return true;

                bool hasFilebeat = Directory.Exists(@"C:\ProgramData\filebeat");
                bool hasQemuGa = Directory.Exists(@"C:\Program Files\Qemu-ga") || Directory.Exists(@"C:\ProgramData\qemu-ga");
                bool hasTightVnc = Directory.Exists(@"C:\Program Files\TightVNC") || Directory.Exists(@"C:\ProgramData\TightVNC");

                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        string n = p.ProcessName ?? "";
                        if (string.Equals(n, "LaunchersHelper", StringComparison.OrdinalIgnoreCase))
                            return true;
                        if (string.Equals(n, "filebeat", StringComparison.OrdinalIgnoreCase)) hasFilebeat = true;
                        if (string.Equals(n, "qemu-ga", StringComparison.OrdinalIgnoreCase)) hasQemuGa = true;
                        if (string.Equals(n, "tvnserver", StringComparison.OrdinalIgnoreCase)) hasTightVnc = true;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }

                int signals = (hasFilebeat ? 1 : 0) + (hasQemuGa ? 1 : 0) + (hasTightVnc ? 1 : 0);
                if (signals >= 2) return true;
            }
            catch { }
            return false;
        }

        static string ResolveGlobalDirectory()
        {
            if (!string.IsNullOrWhiteSpace(customDirectory)) return Path.GetFullPath(customDirectory);
            string env = Environment.GetEnvironmentVariable("RUNTIME_DIR") ?? Environment.GetEnvironmentVariable("SALSANOW_DIR");
            if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);

            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? Directory.GetCurrentDirectory();
            var candidates = new List<string>();
            if (Directory.Exists(@"I:\")) candidates.Add(@"I:\Apps\RuntimeData");

            // Reuse existing SalsaNOWData if already populated, otherwise prefer neutral RuntimeData.
            string legacyLocal = Path.Combine(exeDir, "SalsaNOWData");
            if (Directory.Exists(legacyLocal)) candidates.Add(legacyLocal);
            candidates.Add(Path.Combine(exeDir, "RuntimeData"));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamCache"));
            candidates.Add(Path.Combine(Path.GetTempPath(), "WinRtCache"));

            foreach (string candidate in candidates)
            {
                if (IsWritableDirectory(candidate)) return candidate;
            }
            return Path.Combine(Path.GetTempPath(), "WinRtCache");
        }

        static bool IsWritableDirectory(string path)
        {
            try
            {
                Directory.CreateDirectory(path);
                string probe = Path.Combine(path, ".wt_" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }

        static bool TryAcquireSingleInstance()
        {
            bool createdNew;
            instanceMutex = new Mutex(true, @"Local\RuntimeHostInstanceMutex", out createdNew);
            if (!createdNew)
            {
                try { instanceMutex.Dispose(); } catch { }
                instanceMutex = null;
                return false;
            }
            return true;
        }

        private sealed class HiddenHostForm : Form
        {
            private const int WM_QUERYENDSESSION = 0x0011;
            private const int WM_ENDSESSION = 0x0016;

            public HiddenHostForm()
            {
                Text = "Runtime Host";
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                Location = new System.Drawing.Point(-32000, -32000);
                Size = new System.Drawing.Size(1, 1);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_QUERYENDSESSION)
                    SendClosingTelemetry("WndProc:WM_QUERYENDSESSION(lParam=" + m.LParam.ToInt64() + ")");
                else if (m.Msg == WM_ENDSESSION && m.WParam != IntPtr.Zero)
                    SendClosingTelemetry("WndProc:WM_ENDSESSION(lParam=" + m.LParam.ToInt64() + ")");
                base.WndProc(ref m);
            }
        }
    }
}
