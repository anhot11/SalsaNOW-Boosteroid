using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SalsaNOW
{
    internal enum UiStepState
    {
        Pending,
        Active,
        Done,
        Cancelled,
        Skipped,
        Failed
    }

    internal sealed class UiStepItem
    {
        public string Id;
        public string Title;
        public string Detail = "";
        public UiStepState State = UiStepState.Pending;
        public double? DurationSec;
    }

    // Animated TrueColor ANSI CLI loading screen inspired by Claude CLI & Antigravity CLI loaders.
    // Supports real-time progress bars, multi-step pipeline tree, and live AI cancellation keys.
    internal static class ConsoleUi
    {
        private const int STD_OUTPUT_HANDLE = -11;
        private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;
        private const string ESC = "\x1b";
        private const string RST = "\x1b[0m";
        private const string BOLD = "\x1b[1m";
        private const string HIDE_CURSOR = "\x1b[?25l";
        private const string SHOW_CURSOR = "\x1b[?25h";
        private static readonly string DIM = "\x1b[38;2;115;125;145m";

        private static readonly char[] SpinnerBraille = { '\u280B', '\u2819', '\u2839', '\u2838', '\u283C', '\u2834', '\u2826', '\u2827', '\u2807', '\u280F' };
        private static readonly char[] SpinnerClaude = { '\u00B7', '\u2722', '\u2733', '\u2736', '\u273B', '\u273D', '\u273B', '\u2736', '\u2733', '\u2722' };
        private static readonly char[] SubPixelBlocks = { ' ', '\u258F', '\u258E', '\u258D', '\u258C', '\u258B', '\u258A', '\u2589', '\u2588' };

        private static readonly object StateLock = new object();
        private static readonly List<UiStepItem> Steps = new List<UiStepItem>();
        private static string _cardHeader = "RUNTIMEHOST // BOOSTEROID CLI";
        private static string _cardLabel = "Iniciando entorno Boosteroid...";
        private static string _cardFoot = "Preparando componentes";
        private static string _hintLine = "Fase actual: instalando apps base (Waterfox, utilidades)...";
        private static string _lastLog = "";
        private static double? _progress01 = null;
        private static long _dlDoneBytes = 0;
        private static long _dlTotalBytes = 0;
        private static DateTime _dlStartUtc = DateTime.UtcNow;
        private static volatile bool _running = false;
        private static volatile bool _aiPhaseActive = false;
        private static volatile bool _skipRemainingAisRequested = false;
        private static volatile bool _cleanModeRequested = false;
        private static Task _renderTask = null;
        private static CancellationTokenSource _uiCts = null;
        private static Stopwatch _totalSw = new Stopwatch();
        private static int _lastDrawnLines = 0;

        public static bool IsActive => _running;
        public static bool SkipRemainingAisRequested => _skipRemainingAisRequested;
        public static bool CleanModeRequested => _cleanModeRequested;

        public static event Action CancelCurrentAiRequested;
        public static event Action PurgeCurrentAiRequested;
        public static event Action SkipAllAisRequested;
        public static event Action CleanModeRequestedEvent;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

        public static bool EnableVirtualTerminal()
        {
            try
            {
                if (!Console.IsOutputRedirected)
                    Console.OutputEncoding = new UTF8Encoding(false);
                IntPtr h = GetStdHandle(STD_OUTPUT_HANDLE);
                uint mode;
                if (h != IntPtr.Zero && GetConsoleMode(h, out mode))
                    return SetConsoleMode(h, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
            }
            catch { }
            return false;
        }

        public static bool IsInteractiveConsole()
        {
            try
            {
                return !Console.IsOutputRedirected && NativeMethods.GetConsoleWindow() != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }

        public static void StartPipeline(IEnumerable<UiStepItem> initialSteps, CancellationToken parentToken)
        {
            StopPipeline(hideConsoleWhenDone: false);
            EnableVirtualTerminal();

            lock (StateLock)
            {
                Steps.Clear();
                if (initialSteps != null) Steps.AddRange(initialSteps);
                _cardHeader = "RUNTIMEHOST // BOOSTEROID CLI";
                _cardLabel = "Instalando utilidades base (Waterfox, 7-Zip, CloudStore)...";
                _cardFoot = "Preparando entorno y barra de tareas";
                _hintLine = "[DEL] Modo limpio (sin cookies/apps/guardado)   [Q] Saltar auto-IAs";
                _lastLog = "";
                _progress01 = null;
                _dlDoneBytes = 0;
                _dlTotalBytes = 0;
                _aiPhaseActive = false;
                _skipRemainingAisRequested = false;
                _cleanModeRequested = false;
                _lastDrawnLines = 0;
            }

            _totalSw = Stopwatch.StartNew();
            _uiCts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
            _running = true;
            SalsaLogger.SuppressConsoleOutput = true;
            SalsaLogger.LiveSink = PushLogLine;

            if (IsInteractiveConsole())
            {
                try
                {
                    Console.Title = "RuntimeHost // Cargando entorno Boosteroid";
                    Console.Write(HIDE_CURSOR);
                }
                catch { }
                _renderTask = Task.Run(() => RenderLoop(_uiCts.Token));
            }
        }

        public static void SetAiPhaseActive(bool active)
        {
            lock (StateLock)
            {
                _aiPhaseActive = active;
                if (active)
                {
                    _hintLine = "[ESC / C] Cancelar IA actual   [X] Quitar + borrar datos (no reinstalar)   [Q] Saltar todas";
                }
                else
                {
                    _hintLine = _skipRemainingAisRequested
                        ? "IAs guardadas omitidas por el usuario [Q]"
                        : "Fase actual: apps base (luego: IAs guardadas cancelables)";
                }
            }
        }

        public static void UpdateStep(string stepId, UiStepState state, string title = null, string detail = null, double? durationSec = null)
        {
            lock (StateLock)
            {
                var step = Steps.Find(s => string.Equals(s.Id, stepId, StringComparison.OrdinalIgnoreCase));
                if (step == null)
                {
                    step = new UiStepItem { Id = stepId, Title = title ?? stepId };
                    Steps.Add(step);
                }
                step.State = state;
                if (title != null) step.Title = title;
                if (detail != null) step.Detail = detail;
                if (durationSec.HasValue) step.DurationSec = durationSec.Value;
            }
        }

        public static void SetActiveProgress(string cardLabel, string footDetail, double? progress01 = null, long downloadedBytes = 0, long totalBytes = 0)
        {
            lock (StateLock)
            {
                if (cardLabel != null) _cardLabel = cardLabel;
                if (footDetail != null) _cardFoot = footDetail;
                _progress01 = progress01;
                if (downloadedBytes == 0 && totalBytes > 0)
                    _dlStartUtc = DateTime.UtcNow;
                _dlDoneBytes = downloadedBytes;
                _dlTotalBytes = totalBytes;
            }
        }

        public static void ReportDownloadBytes(string label, long readBytes, long totalBytes)
        {
            double? pct = null;
            string detail;
            if (totalBytes > 0)
            {
                pct = Math.Max(0.0, Math.Min(1.0, (double)readBytes / totalBytes));
                detail = string.Format("{0} ({1:0.0} / {2:0.0} MB)", label, readBytes / (1024.0 * 1024.0), totalBytes / (1024.0 * 1024.0));
            }
            else
            {
                detail = string.Format("{0} ({1:0.0} MB)", label, readBytes / (1024.0 * 1024.0));
            }
            SetActiveProgress(null, detail, pct, readBytes, totalBytes);
        }

        public static void PushLogLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (StateLock)
            {
                _lastLog = line.Trim();
            }
        }

        public static void CompletePipelineAndClose(string finalSummary, bool keepConsoleVisible)
        {
            if (!_running) return;
            lock (StateLock)
            {
                _cardLabel = finalSummary ?? "Entorno Boosteroid listo";
                _cardFoot = _cleanModeRequested
                    ? "Modo limpio: sin cookies, apps preinstaladas ni restauracion"
                    : (_skipRemainingAisRequested
                        ? "IAs canceladas; Waterfox y utilidades listas"
                        : "Aplicaciones y sesion sincronizadas");
                _progress01 = 1.0;
                _hintLine = keepConsoleVisible ? "Consola activa (--keep-console)" : "Ocultando ventana en un instante...";
            }

            StopPipeline(hideConsoleWhenDone: !keepConsoleVisible);
        }

        public static void StopPipeline(bool hideConsoleWhenDone)
        {
            if (!_running && _uiCts == null) return;
            _running = false;
            try { _uiCts?.Cancel(); } catch { }
            try { _renderTask?.Wait(1000); } catch { }
            try { _uiCts?.Dispose(); } catch { }
            _renderTask = null;
            _uiCts = null;

            SalsaLogger.LiveSink = null;
            SalsaLogger.SuppressConsoleOutput = false;

            if (IsInteractiveConsole())
            {
                try
                {
                    DrawFrame(frameIndex: 0, isFinal: true);
                    Console.Write(SHOW_CURSOR + RST + "\r\n");
                    if (hideConsoleWhenDone)
                    {
                        Thread.Sleep(950);
                        NativeMethods.ShowWindow(NativeMethods.GetConsoleWindow(), NativeMethods.SW_HIDE);
                    }
                }
                catch { }
            }
        }

        private static void RenderLoop(CancellationToken token)
        {
            int frame = 0;
            while (!token.IsCancellationRequested && _running)
            {
                PollKeyboard();
                try { DrawFrame(frame, isFinal: false); } catch { }
                frame++;
                try { Thread.Sleep(45); } catch { break; }
            }
        }

        private static void PollKeyboard()
        {
            try
            {
                if (Console.IsInputRedirected) return;
                while (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(true);
                    if (key.Key == ConsoleKey.Delete)
                    {
                        if (!_cleanModeRequested)
                        {
                            _cleanModeRequested = true;
                            _skipRemainingAisRequested = true;
                            lock (StateLock)
                            {
                                _cardLabel = "Modo limpio activado [DEL]...";
                                _cardFoot = "Cancelando apps base, cookies y datos guardados";
                                _hintLine = "[DEL] Sesion limpia (guardado en la nube protegido)";
                            }
                            try { CleanModeRequestedEvent?.Invoke(); } catch { }
                            try { SkipAllAisRequested?.Invoke(); } catch { }
                        }
                    }
                    else if (key.Key == ConsoleKey.Q)
                    {
                        _skipRemainingAisRequested = true;
                        lock (StateLock)
                        {
                            _hintLine = "[Q] Cancelando IAs restantes...";
                        }
                        try { SkipAllAisRequested?.Invoke(); } catch { }
                    }
                    else if (_aiPhaseActive && (key.Key == ConsoleKey.Escape || key.Key == ConsoleKey.C))
                    {
                        lock (StateLock)
                        {
                            _cardFoot = "Cancelando instalacion de IA actual...";
                        }
                        try { CancelCurrentAiRequested?.Invoke(); } catch { }
                    }
                    else if (_aiPhaseActive && key.Key == ConsoleKey.X)
                    {
                        lock (StateLock)
                        {
                            _cardFoot = "Cancelando IA y borrando datos guardados...";
                        }
                        try { PurgeCurrentAiRequested?.Invoke(); } catch { }
                    }
                }
            }
            catch { }
        }

        private static void DrawFrame(int frameIndex, bool isFinal)
        {
            string[] lines = BuildFrameLines(frameIndex, isFinal);
            var sb = new StringBuilder();
            if (_lastDrawnLines > 0)
                sb.Append(ESC).Append('[').Append(_lastDrawnLines).Append('A');
            foreach (string line in lines)
                sb.Append('\r').Append(line).Append(ESC).Append("[K\n");
            Console.Write(sb.ToString());
            _lastDrawnLines = lines.Length;
        }

        internal static string[] BuildFrameLines(int frameIndex, bool isFinal)
        {
            List<UiStepItem> snapSteps;
            string hdr, lbl, foot, hint, logLine;
            double? prog;
            long dlDone, dlTotal;
            bool aiActive;
            DateTime dlStart;

            lock (StateLock)
            {
                snapSteps = new List<UiStepItem>(Steps.Count);
                foreach (var s in Steps)
                {
                    snapSteps.Add(new UiStepItem
                    {
                        Id = s.Id,
                        Title = s.Title,
                        Detail = s.Detail,
                        State = s.State,
                        DurationSec = s.DurationSec
                    });
                }
                hdr = _cardHeader;
                lbl = _cardLabel;
                foot = _cardFoot;
                hint = _hintLine;
                logLine = _lastLog;
                prog = _progress01;
                dlDone = _dlDoneBytes;
                dlTotal = _dlTotalBytes;
                aiActive = _aiPhaseActive;
                dlStart = _dlStartUtc;
            }

            const int boxW = 66;
            string hLine = new string('\u2500', boxW);
            string borderCol = Rgb(70, 82, 115);
            double elSec = _totalSw.IsRunning ? _totalSw.Elapsed.TotalSeconds : 0.0;
            char spin = isFinal ? '\u2713' : SpinnerBraille[frameIndex % SpinnerBraille.Length];
            char claudeSpin = SpinnerClaude[frameIndex % SpinnerClaude.Length];

            var lines = new List<string>();
            lines.Add("  " + borderCol + "\u256D" + hLine + "\u256E" + RST);

            string waveTitle = BuildWaveGradient(hdr, isFinal ? 0.0 : frameIndex * 0.035);
            bool cleanActive = _cleanModeRequested;
            string badge = isFinal
                ? (cleanActive ? Rgb(235, 190, 90) + "\u2713 CLEAN" + RST : Rgb(80, 230, 160) + "\u2713 READY" + RST)
                : (cleanActive ? Rgb(235, 190, 90) + "\u25CF CLEAN" + RST : (aiActive ? Rgb(217, 119, 87) + "\u25CF AI SYNC" + RST : Rgb(0, 245, 212) + "\u25CF LIVE" + RST));
            int badgeVisLen = isFinal ? 7 : (cleanActive ? 7 : (aiActive ? 9 : 6));
            int pad1 = Math.Max(1, boxW - 2 - hdr.Length - badgeVisLen - 2);
            lines.Add("  " + borderCol + "\u2502" + RST + "  " + BOLD + waveTitle + RST + new string(' ', pad1) + badge + "  " + borderCol + "\u2502" + RST);

            string cleanLbl = TruncateVisible(lbl, boxW - 6);
            string spinCol = isFinal ? Rgb(80, 230, 160) : (aiActive ? Rgb(217, 119, 87) : Rgb(0, 245, 212));
            string shimmerLbl = isFinal
                ? Rgb(235, 245, 255) + cleanLbl + RST
                : BuildShimmerText(cleanLbl, aiActive ? new[] { 217, 119, 87 } : new[] { 160, 180, 215 }, new[] { 255, 245, 235 }, frameIndex * 0.75, 5.5);
            int pad2 = Math.Max(1, boxW - 4 - cleanLbl.Length);
            lines.Add("  " + borderCol + "\u2502" + RST + "  " + spinCol + BOLD + spin + RST + " " + shimmerLbl + new string(' ', pad2) + borderCol + "\u2502" + RST);

            string bar = prog.HasValue
                ? BuildSmoothBar(prog.Value, 38)
                : BuildPulseBar(38, frameIndex * 0.16);
            string pctTxt = prog.HasValue ? string.Format("{0,3}%", (int)Math.Round(prog.Value * 100)) : " ...";
            string speedTxt = "";
            if (dlDone > 0 && dlTotal > 0)
            {
                double secs = Math.Max(0.2, (DateTime.UtcNow - dlStart).TotalSeconds);
                double mbps = (dlDone / (1024.0 * 1024.0)) / secs;
                speedTxt = string.Format(" {0:0.0}MB/s", mbps);
            }
            string timeTxt = string.Format("{0,5:0.0}s", elSec);
            string row3Meta = pctTxt + "  " + timeTxt + speedTxt;
            int pad3 = Math.Max(1, boxW - 2 - 38 - 2 - row3Meta.Length);
            lines.Add("  " + borderCol + "\u2502" + RST + "  " + bar + "  " + Rgb(235, 245, 255) + BOLD + pctTxt + RST + "  " + DIM + timeTxt + speedTxt + RST + new string(' ', pad3) + borderCol + "\u2502" + RST);

            string footRaw = "\u25B8 " + foot;
            string cleanFoot = TruncateVisible(footRaw, boxW - 4);
            int pad4 = Math.Max(1, boxW - 2 - cleanFoot.Length);
            lines.Add("  " + borderCol + "\u2502" + RST + "  " + DIM + cleanFoot + RST + new string(' ', pad4) + borderCol + "\u2502" + RST);
            lines.Add("  " + borderCol + "\u2570" + hLine + "\u256F" + RST);

            foreach (var step in snapSteps)
            {
                string icon;
                string titleStr;
                switch (step.State)
                {
                    case UiStepState.Done:
                        icon = Rgb(80, 220, 140) + "\u2713" + RST;
                        titleStr = Rgb(200, 212, 228) + step.Title + RST;
                        break;
                    case UiStepState.Active:
                        icon = Rgb(217, 119, 87) + BOLD + claudeSpin + RST;
                        titleStr = BuildShimmerText(step.Title, new[] { 150, 205, 255 }, new[] { 255, 255, 255 }, frameIndex * 0.7, 5.5);
                        break;
                    case UiStepState.Cancelled:
                        icon = Rgb(235, 160, 70) + "\u25CF" + RST;
                        titleStr = Rgb(235, 185, 110) + step.Title + " (cancelado)" + RST;
                        break;
                    case UiStepState.Skipped:
                        icon = DIM + "\u2013" + RST;
                        titleStr = DIM + step.Title + " (omitido)" + RST;
                        break;
                    case UiStepState.Failed:
                        icon = Rgb(235, 95, 95) + "!" + RST;
                        titleStr = Rgb(240, 130, 130) + step.Title + RST;
                        break;
                    default:
                        icon = DIM + "\u25CB" + RST;
                        titleStr = DIM + step.Title + RST;
                        break;
                }

                string durSuffix = step.DurationSec.HasValue ? (" " + DIM + string.Format("({0:0.1}s)", step.DurationSec.Value) + RST) : "";
                lines.Add("  " + icon + " " + titleStr + durSuffix);

                if (step.State == UiStepState.Active && !string.IsNullOrWhiteSpace(step.Detail))
                {
                    lines.Add("    " + Rgb(95, 135, 185) + "\u23BF" + RST + " " + DIM + TruncateVisible(step.Detail, 72) + RST);
                }
            }

            if (!string.IsNullOrEmpty(logLine) && !isFinal)
                lines.Add("  " + DIM + "\u23BF log: " + TruncateVisible(logLine, 68) + RST);

            string hintCol = (aiActive || cleanActive) ? Rgb(235, 195, 120) : DIM;
            lines.Add("  " + hintCol + hint + RST);
            return lines.ToArray();
        }

        internal static string BuildSmoothBar(double progress01, int width)
        {
            double p = Math.Max(0.0, Math.Min(1.0, progress01));
            double exact = p * width;
            int full = (int)Math.Floor(exact);
            int rem = (int)Math.Floor((exact - full) * 8.0);
            int[] c1 = { 0, 245, 212 };
            int[] c2 = { 72, 149, 239 };
            int[] c3 = { 181, 23, 158 };

            var sb = new StringBuilder();
            for (int i = 0; i < width; i++)
            {
                double ratio = (double)i / width;
                string col = ratio < 0.5 ? LerpRgb(c1, c2, ratio * 2.0) : LerpRgb(c2, c3, (ratio - 0.5) * 2.0);
                if (i < full)
                    sb.Append(col).Append(SubPixelBlocks[8]);
                else if (i == full && rem > 0 && rem < SubPixelBlocks.Length)
                    sb.Append(col).Append(SubPixelBlocks[rem]);
                else
                    sb.Append(Rgb(50, 56, 72)).Append('\u2500');
            }
            sb.Append(RST);
            return sb.ToString();
        }

        internal static string BuildPulseBar(int width, double phase)
        {
            var sb = new StringBuilder();
            double center = ((width - 1) / 2.0) * (1.0 + Math.Sin(phase));
            int[] bg = { 48, 54, 72 };
            int[] hi = { 0, 245, 212 };
            for (int i = 0; i < width; i++)
            {
                double d = Math.Abs(i - center);
                if (d < 7.0)
                {
                    double t = 0.5 * (1.0 + Math.Cos((Math.PI * d) / 7.0));
                    sb.Append(LerpRgb(bg, hi, t)).Append('\u2501');
                }
                else
                {
                    sb.Append(Rgb(bg[0], bg[1], bg[2])).Append('\u2500');
                }
            }
            sb.Append(RST);
            return sb.ToString();
        }

        internal static string BuildShimmerText(string text, int[] baseRgb, int[] peakRgb, double phase, double width)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder();
            double span = text.Length + (width * 2.0);
            double pos = (phase % span) - width;
            for (int i = 0; i < text.Length; i++)
            {
                double dist = Math.Abs(i - pos);
                double t = dist < width ? 0.5 * (1.0 + Math.Cos((Math.PI * dist) / width)) : 0.0;
                sb.Append(LerpRgb(baseRgb, peakRgb, t)).Append(text[i]);
            }
            sb.Append(RST);
            return sb.ToString();
        }

        internal static string BuildWaveGradient(string text, double phase)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int[][] stops = {
                new[] { 0, 245, 212 },
                new[] { 67, 97, 238 },
                new[] { 181, 23, 158 },
                new[] { 0, 245, 212 }
            };
            var sb = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                double u = ((i * 0.045) - phase) % 1.0;
                if (u < 0.0) u += 1.0;
                double scaled = u * 3.0;
                int idx = Math.Min(2, (int)Math.Floor(scaled));
                double frac = scaled - idx;
                sb.Append(LerpRgb(stops[idx], stops[idx + 1], frac)).Append(text[i]);
            }
            sb.Append(RST);
            return sb.ToString();
        }

        private static string Rgb(int r, int g, int b) => "\x1b[38;2;" + r + ";" + g + ";" + b + "m";

        private static string LerpRgb(int[] c1, int[] c2, double t)
        {
            if (t < 0.0) t = 0.0;
            if (t > 1.0) t = 1.0;
            int r = (int)Math.Round(c1[0] + (c2[0] - c1[0]) * t);
            int g = (int)Math.Round(c1[1] + (c2[1] - c1[1]) * t);
            int b = (int)Math.Round(c1[2] + (c2[2] - c1[2]) * t);
            return Rgb(r, g, b);
        }

        private static string TruncateVisible(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLen) return text ?? "";
            return maxLen > 3 ? text.Substring(0, maxLen - 3) + "..." : text.Substring(0, maxLen);
        }
    }
}
