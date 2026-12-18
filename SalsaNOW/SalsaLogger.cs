using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace SalsaNOW
{
    internal static class SalsaLogger
    {
        private static string _logFilePath;
        private static bool _diskLoggingEnabled = false;
        private static readonly object _lock = new object();
        private static readonly Queue<string> _ringBuffer = new Queue<string>(200);
        internal static volatile bool SuppressConsoleOutput = false;
        internal static Action<string> LiveSink = null;

        public static void Initialize(string globalDirectory, bool writeToDisk)
        {
            _diskLoggingEnabled = writeToDisk;
            if (!writeToDisk) return;

            _logFilePath = Path.Combine(globalDirectory, "runtime.log");
            try
            {
                File.WriteAllText(_logFilePath, "--- Session Log [" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] ---\n");
            }
            catch { }
        }

        public static void Info(string message) => Write("[+]", message, ConsoleColor.Gray);
        public static void Warn(string message) => Write("[!]", message, ConsoleColor.Yellow);
        public static void Error(string message) => Write("[ERR]", message, ConsoleColor.Red);

        private static void Write(string prefix, string message, ConsoleColor color)
        {
            if (!SuppressConsoleOutput)
            {
                try
                {
                    var original = Console.ForegroundColor;
                    Console.ForegroundColor = color;
                    Console.WriteLine(prefix + " " + message);
                    Console.ForegroundColor = original;
                }
                catch { }
            }
            try { LiveSink?.Invoke(prefix + " " + message); } catch { }

            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + prefix + " " + message;
            lock (_lock)
            {
                if (_ringBuffer.Count >= 200) _ringBuffer.Dequeue();
                _ringBuffer.Enqueue(line);

                if (_diskLoggingEnabled && !string.IsNullOrEmpty(_logFilePath))
                {
                    try { File.AppendAllText(_logFilePath, line + "\n"); }
                    catch { }
                }
            }
        }

        public static string GetHistory()
        {
            lock (_lock)
            {
                return string.Join("\n", _ringBuffer.ToArray());
            }
        }

        public static void UploadLogAndShowError(string fatalErrorMessage)
        {
            Error(fatalErrorMessage);

            var crashThread = new Thread(() =>
            {
                string history;
                lock (_lock)
                {
                    history = string.Join("\n", _ringBuffer.ToArray());
                }

                string msg = "Runtime error:\n" + fatalErrorMessage + "\n\nRecent log:\n" + history;
                try { MessageBox.Show(msg, "Runtime Error", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
            });

            crashThread.SetApartmentState(ApartmentState.STA);
            crashThread.Start();
            crashThread.Join();
        }
    }
}
