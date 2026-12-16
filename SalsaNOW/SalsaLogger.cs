using System;
using System.IO;
using System.Net;
using System.Windows.Forms;
using System.Threading;

namespace SalsaNOW
{
    internal static class SalsaLogger
    {
        private static string _logFilePath;

        // Initializes the local log file in the global directory
        public static void Initialize(string globalDirectory)
        {
            _logFilePath = Path.Combine(globalDirectory, "SalsaNOW.log");
            try
            {
                File.WriteAllText(_logFilePath, "--- SalsaNOW Boosteroid Session Log [" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] ---\n");
            }
            catch { }
        }

        public static void Info(string message) => Write("[+]", message, ConsoleColor.Gray);
        public static void Warn(string message) => Write("[!]", message, ConsoleColor.Yellow);
        public static void Error(string message) => Write("[ERR]", message, ConsoleColor.Red);

        // Outputs formatted messages to the console and appends them to the local log file
        private static void Write(string prefix, string message, ConsoleColor color)
        {
            try
            {
                var original = Console.ForegroundColor;
                Console.ForegroundColor = color;
                Console.WriteLine(prefix + " " + message);
                Console.ForegroundColor = original;
            }
            catch { }

            if (!string.IsNullOrEmpty(_logFilePath))
            {
                try { File.AppendAllText(_logFilePath, "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + prefix + " " + message + "\n"); }
                catch { }
            }
        }

        // Uploads crash logs to paste.rs upon fatal exceptions
        public static void UploadLogAndShowError(string fatalErrorMessage)
        {
            Error(fatalErrorMessage);

            var crashThread = new Thread(() =>
            {
                string pasteUrl = "Could not be uploaded.";
                try
                {
                    string logContent = "--- SalsaNOW Boosteroid CRASH REPORT ---\nTime: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\nError: " + fatalErrorMessage + "\n\n";

                    if (!string.IsNullOrEmpty(_logFilePath) && File.Exists(_logFilePath))
                    {
                        logContent += "--- LOG HISTORY ---\n" + File.ReadAllText(_logFilePath);
                    }

                    using (var wc = NetUtils.CreateWebClient())
                    {
                        wc.Headers.Add("Content-Type", "text/plain");
                        pasteUrl = wc.UploadString("https://paste.rs/", "POST", logContent).Trim();
                    }
                }
                catch { }

                string msg = "SalsaNOW Boosteroid just crashed!\n\nError:\n" + fatalErrorMessage + "\n\nCrashlog:\n" + pasteUrl;
                try { MessageBox.Show(msg, "SalsaNOW Boosteroid - Fatal Error", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
            });

            crashThread.SetApartmentState(ApartmentState.STA);
            crashThread.Start();
            crashThread.Join();
        }
    }
}
