using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace SalsaNOW
{
    internal static class SteamManager
    {
        // Steam Server (NVIDIA Made Proxy Interceptor for Steam) "127.10.0.231:9753"
        // Steam Server communicates with Steam by proxy and intercepts function calls from Steam by
        // making them not happen or replaces them with special made ones to do something else.
        // Shutting the server down by POST request will lead to all opted-in games on
        // GeForce NOW to show up on Steam.
        
        public static Task ShutdownServerAsync(string globalDirectory)
        {
            SalsaLogger.Info("SteamManager.ShutdownServerAsync skipped (legacy GeForce NOW hook disabled on Boosteroid).");
            return Task.CompletedTask;
        }

        // Sets up directory junctions for cloud saves redirection (disabled unless SavePathsList is provided locally)
        public static Task SetupGameSavesAsync(string globalDirectory)
        {
            SalsaLogger.Info("SteamManager.SetupGameSavesAsync skipped (no legacy remote endpoint).");
            return Task.CompletedTask;
        }

        private static async Task HandlePublicDocs(string dir, string crafted)
        {
            // Kill NvContainerWindowClass to release the lock on Public Documents
            foreach (var p in Process.GetProcessesByName("NVDisplay.Container"))
            {
                NativeMethods.EnumWindows((hWnd, lp) => {
                    NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
                    if (pid == p.Id) {
                        var sb = new StringBuilder(256);
                        NativeMethods.GetClassName(hWnd, sb, sb.Capacity);
                        if (sb.ToString().StartsWith("NvContainerWindowClass", StringComparison.OrdinalIgnoreCase))
                            NativeMethods.PostMessage(hWnd, (uint)NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    }
                    return true;
                }, IntPtr.Zero);
            }
            // Retry loop to ensure junction is created once the process releases the handle
            for (int i = 0; i < 20; i++)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    if (!Directory.Exists(dir)) { Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{dir}\" \"{crafted}\"") { UseShellExecute = true }); break; }
                } catch { }
                await Task.Delay(200);
            }
        }
    }
}