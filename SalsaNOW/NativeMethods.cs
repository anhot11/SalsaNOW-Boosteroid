using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SalsaNOW
{
    internal static class NativeMethods
    {
        // Window message and state constants
        public const int WM_CLOSE = 0x0010;
        public const int SW_HIDE = 0;
        public const int SW_SHOW = 5;
        public const uint ProcessQueryLimitedInformation = 0x1000;
        public const uint ProcessDupHandle = 0x0040;
        public const uint ProcessTerminate = 0x0001;
        public const uint ProcessSuspendResume = 0x0800;
        public const uint DUPLICATE_CLOSE_SOURCE = 0x00000001;
        public const uint DUPLICATE_SAME_ACCESS = 0x00000002;
        public const uint STATUS_SUCCESS = 0x00000000;
        public const uint STATUS_BUFFER_OVERFLOW = 0x80000005;
        public const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;
        public const uint STATUS_BUFFER_TOO_SMALL = 0xC0000023;
        public const int SystemExtendedHandleInformation = 64;
        public const int ObjectNameInformation = 1;
        public const int ObjectTypeInformation = 2;
        public const uint FILE_NAME_NORMALIZED = 0x00000008;
        public const uint FILE_TYPE_DISK = 0x00000001;
        public const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        public const uint TOKEN_QUERY = 0x0008;
        public const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct UNICODE_STRING
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct LUID_AND_ATTRIBUTES
        {
            public LUID Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID_AND_ATTRIBUTES Privileges;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX
        {
            public IntPtr Object;
            public IntPtr UniqueProcessId;
            public IntPtr HandleValue;
            public uint GrantedAccess;
            public ushort CreatorBackTraceIndex;
            public ushort ObjectTypeIndex;
            public uint HandleAttributes;
            public uint Reserved;
        }

        // --- user32.dll ---



        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", EntryPoint = "FindWindow", SetLastError = true)]
        public static extern IntPtr FindWindowByCaption(IntPtr ZeroOnly, string lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PostMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumChildWindows(IntPtr hwndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        public const uint SPI_SETDESKWALLPAPER = 0x0014;
        public const uint SPIF_UPDATEINIFILE = 0x01;
        public const uint SPIF_SENDCHANGE = 0x02;

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, string pvParam, uint fWinIni);

        public static bool SetDesktopWallpaper(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
                return false;
            return SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, Path.GetFullPath(fullPath), SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
        }

        // --- kernel32.dll ---

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetConsoleWindow();

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DuplicateHandle(IntPtr hSourceProcessHandle, IntPtr hSourceHandle, IntPtr hTargetProcessHandle, out IntPtr lpTargetHandle, uint dwDesiredAccess, bool bInheritHandle, uint dwOptions);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern uint QueryDosDevice(string lpDeviceName, StringBuilder lpTargetPath, int ucchMax);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AdjustTokenPrivileges(IntPtr TokenHandle, bool DisableAllPrivileges, ref TOKEN_PRIVILEGES NewState, uint BufferLength, IntPtr PreviousState, IntPtr ReturnLength);

        [DllImport("kernel32.dll")]
        public static extern uint GetFileType(IntPtr hFile);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern uint GetFinalPathNameByHandle(IntPtr hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

        [DllImport("ntdll.dll")]
        public static extern uint NtQuerySystemInformation(int SystemInformationClass, IntPtr SystemInformation, int SystemInformationLength, out int ReturnLength);

        [DllImport("ntdll.dll")]
        public static extern uint NtQueryObject(IntPtr Handle, int ObjectInformationClass, IntPtr ObjectInformation, int ObjectInformationLength, out int ReturnLength);

        [DllImport("ntdll.dll")]
        public static extern uint NtSuspendProcess(IntPtr processHandle);

        [DllImport("ntdll.dll")]
        public static extern uint NtResumeProcess(IntPtr processHandle);

        public static int SuspendProcessesByName(string processName)
        {
            int suspended = 0;
            foreach (var p in Process.GetProcessesByName(processName))
            {
                IntPtr h = IntPtr.Zero;
                try
                {
                    h = OpenProcess(ProcessSuspendResume, false, p.Id);
                    if (h != IntPtr.Zero && NtSuspendProcess(h) == 0)
                        suspended++;
                }
                catch { }
                finally
                {
                    if (h != IntPtr.Zero) CloseHandle(h);
                    try { p.Dispose(); } catch { }
                }
            }
            return suspended;
        }

        public static int CloseAllHandlesForProcessImagePath(string targetPath)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
                return 0;

            string targetComparable = NormalizeComparablePath(Path.GetFullPath(targetPath));
            if (string.IsNullOrEmpty(targetComparable))
                return 0;

            string exeName = Path.GetFileNameWithoutExtension(targetPath);
            var targetPids = new HashSet<int>();
            foreach (var p in Process.GetProcessesByName(exeName))
            {
                try
                {
                    string procPath = null;
                    if (TryGetProcessImagePath(p.Id, out string nativePath))
                        procPath = nativePath;
                    else
                    {
                        try { procPath = p.MainModule.FileName; } catch { }
                    }
                    if (procPath != null && string.Equals(NormalizeComparablePath(procPath), targetComparable, StringComparison.OrdinalIgnoreCase))
                        targetPids.Add(p.Id);
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }

            return CloseAllHandlesForPids(targetPids);
        }

        public static int CloseAllHandlesForProcessName(string processName)
        {
            var targetPids = new HashSet<int>();
            foreach (var p in Process.GetProcessesByName(processName))
            {
                try { targetPids.Add(p.Id); } catch { }
                finally { try { p.Dispose(); } catch { } }
            }
            return CloseAllHandlesForPids(targetPids);
        }

        static int CloseAllHandlesForPids(HashSet<int> targetPids)
        {
            if (targetPids == null || targetPids.Count == 0)
                return 0;

            TryEnableSeDebugPrivilege();

            int closed = 0;
            int size = 0x100000;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                while (true)
                {
                    uint status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, size, out int needed);
                    if (status == STATUS_INFO_LENGTH_MISMATCH || status == STATUS_BUFFER_TOO_SMALL)
                    {
                        Marshal.FreeHGlobal(buffer);
                        size = Math.Max(needed, size * 2);
                        buffer = Marshal.AllocHGlobal(size);
                        continue;
                    }
                    if (status != STATUS_SUCCESS)
                        return closed;
                    break;
                }

                ulong numHandles = (ulong)(IntPtr.Size == 8 ? Marshal.ReadInt64(buffer) : Marshal.ReadInt32(buffer));
                int entrySize = Marshal.SizeOf(typeof(SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX));
                IntPtr entryPtr = IntPtr.Add(buffer, IntPtr.Size * 2);

                for (ulong i = 0; i < numHandles; i++)
                {
                    var entry = (SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX)Marshal.PtrToStructure(
                        IntPtr.Add(entryPtr, (int)(i * (ulong)entrySize)), typeof(SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX));

                    int pid = HandleOwnerPidFromSystemHandle(entry.UniqueProcessId);
                    if (pid == 0 || !targetPids.Contains(pid))
                        continue;

                    IntPtr hRemote = OpenProcess(ProcessDupHandle, false, pid);
                    if (hRemote == IntPtr.Zero)
                        continue;

                    try
                    {
                        if (DuplicateHandle(hRemote, entry.HandleValue, GetCurrentProcess(), out IntPtr hClosed, 0, false, DUPLICATE_CLOSE_SOURCE))
                        {
                            if (hClosed != IntPtr.Zero)
                                CloseHandle(hClosed);
                            closed++;
                        }
                    }
                    finally
                    {
                        CloseHandle(hRemote);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return closed;
        }

        static int HandleOwnerPidFromSystemHandle(IntPtr uniqueProcessId)
        {
            if (uniqueProcessId == IntPtr.Zero)
                return 0;
            if (IntPtr.Size == 4)
                return uniqueProcessId.ToInt32();
            return unchecked((int)(uint)(uniqueProcessId.ToInt64() & 0xFFFFFFFFL));
        }

        static void TryEnableSeDebugPrivilege()
        {
            IntPtr hToken = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out hToken))
                    return;
                if (!LookupPrivilegeValue(null, "SeDebugPrivilege", out LUID luid))
                    return;
                var tp = new TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Privileges = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = SE_PRIVILEGE_ENABLED }
                };
                AdjustTokenPrivileges(hToken, false, ref tp, (uint)Marshal.SizeOf(typeof(TOKEN_PRIVILEGES)), IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
            finally
            {
                if (hToken != IntPtr.Zero)
                    CloseHandle(hToken);
            }
        }

        public static bool TryGetProcessImagePath(int pid, out string path)
        {
            path = null;
            IntPtr h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (h == IntPtr.Zero)
                return false;
            try
            {
                var sb = new StringBuilder(32767);
                int size = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref size))
                {
                    path = sb.ToString();
                    return true;
                }
            }
            finally
            {
                CloseHandle(h);
            }
            return false;
        }

        static string NormalizeComparablePath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;

            string p = path.Trim();
            if (p.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                    p = @"\\" + p.Substring(8);
                else
                    p = p.Substring(4);
            }

            try
            {
                return Path.GetFullPath(p).TrimEnd('\\').ToLowerInvariant();
            }
            catch
            {
                return p.TrimEnd('\\').ToLowerInvariant();
            }
        }

        // Closes ONLY disk file handles whose normalized path starts with one of the target directory prefixes.
        // Avoids closing arbitrary kernel handles (threads, mutexes, ALPC, sections) that crash live processes (WerFault).
        public static int CloseFileHandlesUnderPaths(string processName, IEnumerable<string> pathPrefixes)
        {
            if (string.IsNullOrWhiteSpace(processName) || pathPrefixes == null)
                return 0;

            var normalizedPrefixes = new List<string>();
            foreach (string raw in pathPrefixes)
            {
                string n = NormalizeComparablePath(raw);
                if (!string.IsNullOrEmpty(n)) normalizedPrefixes.Add(n);
            }
            if (normalizedPrefixes.Count == 0) return 0;

            var targetPids = new HashSet<int>();
            foreach (var p in Process.GetProcessesByName(processName))
            {
                try { targetPids.Add(p.Id); }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
            if (targetPids.Count == 0) return 0;

            TryEnableSeDebugPrivilege();

            int closed = 0;
            int size = 0x100000;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                while (true)
                {
                    uint status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, size, out int needed);
                    if (status == STATUS_INFO_LENGTH_MISMATCH || status == STATUS_BUFFER_TOO_SMALL)
                    {
                        Marshal.FreeHGlobal(buffer);
                        size = Math.Max(needed, size * 2);
                        buffer = Marshal.AllocHGlobal(size);
                        continue;
                    }
                    if (status != STATUS_SUCCESS) return closed;
                    break;
                }

                ulong numHandles = (ulong)(IntPtr.Size == 8 ? Marshal.ReadInt64(buffer) : Marshal.ReadInt32(buffer));
                int entrySize = Marshal.SizeOf(typeof(SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX));
                IntPtr entryPtr = IntPtr.Add(buffer, IntPtr.Size * 2);
                IntPtr curProc = GetCurrentProcess();

                for (ulong i = 0; i < numHandles; i++)
                {
                    var entry = (SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX)Marshal.PtrToStructure(
                        IntPtr.Add(entryPtr, (int)(i * (ulong)entrySize)), typeof(SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX));

                    int pid = HandleOwnerPidFromSystemHandle(entry.UniqueProcessId);
                    if (pid == 0 || !targetPids.Contains(pid)) continue;

                    IntPtr hRemote = OpenProcess(ProcessDupHandle, false, pid);
                    if (hRemote == IntPtr.Zero) continue;

                    try
                    {
                        if (!DuplicateHandle(hRemote, entry.HandleValue, curProc, out IntPtr hLocal, 0, false, DUPLICATE_SAME_ACCESS))
                            continue;

                        bool matchesTarget = false;
                        try
                        {
                            if (GetFileType(hLocal) == FILE_TYPE_DISK)
                            {
                                var pathBuf = new StringBuilder(1024);
                                uint len = GetFinalPathNameByHandle(hLocal, pathBuf, (uint)pathBuf.Capacity, FILE_NAME_NORMALIZED);
                                if (len > 0 && len < pathBuf.Capacity)
                                {
                                    string norm = NormalizeComparablePath(pathBuf.ToString());
                                    foreach (string pref in normalizedPrefixes)
                                    {
                                        if (norm.Equals(pref, StringComparison.OrdinalIgnoreCase) ||
                                            norm.StartsWith(pref + "\\", StringComparison.OrdinalIgnoreCase))
                                        {
                                            matchesTarget = true;
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                        finally
                        {
                            if (hLocal != IntPtr.Zero) CloseHandle(hLocal);
                        }

                        if (matchesTarget && DuplicateHandle(hRemote, entry.HandleValue, curProc, out IntPtr hClosed, 0, false, DUPLICATE_CLOSE_SOURCE))
                        {
                            if (hClosed != IntPtr.Zero) CloseHandle(hClosed);
                            closed++;
                        }
                    }
                    finally
                    {
                        CloseHandle(hRemote);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return closed;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [DllImport("user32.dll")]
        static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("kernel32.dll")]
        public static extern ulong GetTickCount64();

        [DllImport("kernel32.dll")]
        static extern uint SetThreadExecutionState(uint esFlags);

        const uint ES_CONTINUOUS = 0x80000000;
        const uint ES_SYSTEM_REQUIRED = 0x00000001;
        const uint ES_DISPLAY_REQUIRED = 0x00000002;

        public static long GetLastInputIdleMs()
        {
            try
            {
                var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
                if (GetLastInputInfo(ref lii))
                {
                    uint now = unchecked((uint)Environment.TickCount);
                    return unchecked(now - lii.dwTime);
                }
            }
            catch { }
            return -1;
        }

        public static bool SetKeepDisplayAwake(bool enable)
        {
            try
            {
                uint flags = enable ? (ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED) : ES_CONTINUOUS;
                return SetThreadExecutionState(flags) != 0;
            }
            catch { return false; }
        }

        public static string GetForegroundWindowSummary()
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return "(none)";
                GetWindowThreadProcessId(hwnd, out uint pid);
                var sb = new StringBuilder(256);
                GetWindowText(hwnd, sb, sb.Capacity);
                string procName = "?";
                try
                {
                    using (var p = Process.GetProcessById((int)pid))
                        procName = p.ProcessName;
                }
                catch { }
                return string.Format("{0} (PID {1}) title=\"{2}\"", procName, pid, sb.ToString());
            }
            catch { return "(err)"; }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        struct DEVMODE
        {
            private const int CCHDEVICENAME = 32;
            private const int CCHFORMNAME = 32;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCHDEVICENAME)]
            public string dmDeviceName;
            public short dmSpecVersion;
            public short dmDriverVersion;
            public short dmSize;
            public short dmDriverExtra;
            public int dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public int dmDisplayOrientation;
            public int dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCHFORMNAME)]
            public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel;
            public int dmPelsWidth;
            public int dmPelsHeight;
            public int dmDisplayFlags;
            public int dmDisplayFrequency;
            public int dmICMMethod;
            public int dmICMIntent;
            public int dmMediaType;
            public int dmDitherType;
            public int dmReserved1;
            public int dmReserved2;
            public int dmPanningWidth;
            public int dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

        public static string GetDisplayModeSummary()
        {
            try
            {
                var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf(typeof(DEVMODE)) };
                if (EnumDisplaySettings(null, -1, ref dm))
                    return string.Format("{0}x{1} @ {2}Hz ({3}bpp)", dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency, dm.dmBitsPerPel);
            }
            catch { }
            return "(unknown)";
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        public const uint SPI_SETWORKAREA = 0x002F;
        public const uint SPI_GETWORKAREA = 0x0030;
        const uint SWP_NOSIZE = 0x0001;
        const uint SWP_NOMOVE = 0x0002;
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_SHOWWINDOW = 0x0040;

        [StructLayout(LayoutKind.Sequential)]
        struct APPBARDATA
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uCallbackMessage;
            public uint uEdge;
            public RECT rc;
            public IntPtr lParam;
        }

        const uint ABM_GETSTATE = 0x00000004;
        const uint ABM_SETSTATE = 0x0000000A;
        const int ABS_AUTOHIDE = 0x00000001;
        const int ABS_ALWAYSONTOP = 0x00000002;

        [DllImport("shell32.dll")]
        static extern UIntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

        const uint EVENT_OBJECT_HIDE = 0x8003;
        const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        static WinEventDelegate _trayHideDelegate;
        static IntPtr _trayHideHook = IntPtr.Zero;
        static int _restoringTray = 0;
        static int _instantRestoreCount = 0;

        public static void StartTaskbarHideHook()
        {
            if (_trayHideHook != IntPtr.Zero) return;
            try
            {
                _trayHideDelegate = OnWinEventObjectHide;
                _trayHideHook = SetWinEventHook(EVENT_OBJECT_HIDE, EVENT_OBJECT_HIDE, IntPtr.Zero, _trayHideDelegate, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            }
            catch { }
        }

        public static void StopTaskbarHideHook()
        {
            try
            {
                if (_trayHideHook != IntPtr.Zero)
                {
                    UnhookWinEvent(_trayHideHook);
                    _trayHideHook = IntPtr.Zero;
                }
            }
            catch { }
        }

        public static int ConsumeTaskbarRestoreCount()
        {
            return System.Threading.Interlocked.Exchange(ref _instantRestoreCount, 0);
        }

        static void OnWinEventObjectHide(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            if (eventType != EVENT_OBJECT_HIDE || idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
            try
            {
                var cls = new StringBuilder(64);
                if (GetClassName(hwnd, cls, cls.Capacity) <= 0) return;
                string c = cls.ToString();
                if (c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd")
                {
                    EnsureTaskbarVisibleFast();
                }
            }
            catch { }
        }

        public static bool EnsureTaskbarVisibleFast()
        {
            if (System.Threading.Interlocked.CompareExchange(ref _restoringTray, 1, 0) != 0) return false;
            try
            {
                bool changed = false;
                IntPtr tray = FindWindow("Shell_TrayWnd", null);
                if (tray != IntPtr.Zero && !IsWindowVisible(tray))
                {
                    ShowWindow(tray, SW_SHOW);
                    SetWindowPos(tray, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                    changed = true;
                }
                IntPtr sec = FindWindow("Shell_SecondaryTrayWnd", null);
                if (sec != IntPtr.Zero && !IsWindowVisible(sec))
                {
                    ShowWindow(sec, SW_SHOW);
                    changed = true;
                }
                if (changed)
                {
                    int sw = GetSystemMetrics(0);
                    int sh = GetSystemMetrics(1);
                    if (sw > 0 && sh > 0 && tray != IntPtr.Zero && GetWindowRect(tray, out RECT tr))
                    {
                        RECT wa = new RECT();
                        if (SystemParametersInfo(SPI_GETWORKAREA, 0, ref wa, 0))
                        {
                            int trayHeight = tr.Bottom - tr.Top;
                            int targetBottom = (tr.Top > sh / 2 && tr.Top < sh && trayHeight > 10 && trayHeight < sh / 3) ? tr.Top : (sh - 48);
                            if (wa.Bottom >= sh && targetBottom < sh)
                            {
                                RECT fixedWa = new RECT { Left = 0, Top = 0, Right = sw, Bottom = targetBottom };
                                SystemParametersInfo(SPI_SETWORKAREA, 0, ref fixedWa, SPIF_SENDCHANGE);
                            }
                        }
                    }
                    System.Threading.Interlocked.Increment(ref _instantRestoreCount);
                }
                return changed;
            }
            catch { return false; }
            finally { System.Threading.Interlocked.Exchange(ref _restoringTray, 0); }
        }

        public static string GetTaskbarSummary()
        {
            try
            {
                IntPtr tray = FindWindow("Shell_TrayWnd", null);
                int sw = GetSystemMetrics(0);
                int sh = GetSystemMetrics(1);
                RECT wa = new RECT();
                bool hasWa = SystemParametersInfo(SPI_GETWORKAREA, 0, ref wa, 0);
                string waStr = hasWa ? string.Format("({0},{1},{2},{3})", wa.Left, wa.Top, wa.Right, wa.Bottom) : "?";
                if (tray == IntPtr.Zero)
                    return string.Format("Shell_TrayWnd=missing | Screen={0}x{1} | WorkArea={2}", sw, sh, waStr);
                bool vis = IsWindowVisible(tray);
                GetWindowRect(tray, out RECT tr);
                return string.Format("Shell_TrayWnd=0x{0:X} vis={1} rect=({2},{3},{4},{5}) | Screen={6}x{7} | WorkArea={8}",
                    tray.ToInt64(), vis, tr.Left, tr.Top, tr.Right, tr.Bottom, sw, sh, waStr);
            }
            catch { return "(taskbar err)"; }
        }

        public static bool EnsureTaskbarVisible(out string action)
        {
            action = null;
            try
            {
                IntPtr tray = FindWindow("Shell_TrayWnd", null);
                if (tray == IntPtr.Zero)
                {
                    action = "missing";
                    return false;
                }

                var changes = new List<string>();
                try
                {
                    var abd = new APPBARDATA { cbSize = (uint)Marshal.SizeOf(typeof(APPBARDATA)), hWnd = tray };
                    uint state = (uint)SHAppBarMessage(ABM_GETSTATE, ref abd).ToUInt64();
                    if ((state & ABS_AUTOHIDE) != 0)
                    {
                        abd.lParam = (IntPtr)ABS_ALWAYSONTOP;
                        SHAppBarMessage(ABM_SETSTATE, ref abd);
                        changes.Add("ABM_SETSTATE(AlwaysShow)");
                    }
                }
                catch { }

                if (!IsWindowVisible(tray))
                {
                    ShowWindow(tray, SW_SHOW);
                    SetWindowPos(tray, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                    changes.Add("ShowWindow(Shell_TrayWnd)");
                }

                IntPtr sec = FindWindow("Shell_SecondaryTrayWnd", null);
                if (sec != IntPtr.Zero && !IsWindowVisible(sec))
                {
                    ShowWindow(sec, SW_SHOW);
                    changes.Add("ShowWindow(Shell_SecondaryTrayWnd)");
                }

                int sw = GetSystemMetrics(0);
                int sh = GetSystemMetrics(1);
                RECT tr;
                RECT wa = new RECT();
                if (sw > 0 && sh > 0 && GetWindowRect(tray, out tr))
                {
                    if (tr.Bottom <= tr.Top || tr.Top >= sh || tr.Bottom <= 0)
                    {
                        int h = 48;
                        SetWindowPos(tray, IntPtr.Zero, 0, sh - h, sw, h, SWP_NOZORDER | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                        changes.Add("RepositionTray");
                        GetWindowRect(tray, out tr);
                    }

                    if (SystemParametersInfo(SPI_GETWORKAREA, 0, ref wa, 0))
                    {
                        int trayHeight = tr.Bottom - tr.Top;
                        int targetBottom = (tr.Top > sh / 2 && tr.Top < sh && trayHeight > 10 && trayHeight < sh / 3)
                            ? tr.Top
                            : (sh - 48);
                        if (wa.Bottom >= sh && targetBottom < sh)
                        {
                            RECT fixedWa = new RECT { Left = 0, Top = 0, Right = sw, Bottom = targetBottom };
                            if (SystemParametersInfo(SPI_SETWORKAREA, 0, ref fixedWa, SPIF_SENDCHANGE))
                                changes.Add("WorkAreaBottom=" + targetBottom);
                        }
                    }
                }

                if (changes.Count == 0) return false;
                action = string.Join(", ", changes);
                return true;
            }
            catch (Exception ex)
            {
                action = "err:" + ex.Message;
                return false;
            }
        }

        public static List<string> GetWindowsSummaryForPids(HashSet<int> targetPids)
        {
            var results = new List<string>();
            if (targetPids == null || targetPids.Count == 0) return results;
            try
            {
                EnumWindows((hWnd, lp) =>
                {
                    try
                    {
                        GetWindowThreadProcessId(hWnd, out uint pid);
                        if (!targetPids.Contains((int)pid)) return true;
                        bool vis = IsWindowVisible(hWnd);
                        var title = new StringBuilder(256);
                        var cls = new StringBuilder(128);
                        GetWindowText(hWnd, title, title.Capacity);
                        GetClassName(hWnd, cls, cls.Capacity);
                        if (!vis && title.Length == 0) return true;
                        results.Add(string.Format("PID={0} hwnd=0x{1:X} vis={2} cls=\"{3}\" title=\"{4}\"",
                            pid, hWnd.ToInt64(), vis, cls.ToString(), title.ToString()));
                    }
                    catch { }
                    return results.Count < 60;
                }, IntPtr.Zero);
            }
            catch { }
            return results;
        }

        public delegate bool ConsoleCtrlDelegate(int ctrlType);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool DeleteFileW(string lpFileName);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, UIntPtr wParam, string lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        [StructLayout(LayoutKind.Sequential)]
        struct INPUT
        {
            public uint type;
            public InputUnion u;
        }

        [StructLayout(LayoutKind.Explicit)]
        struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        public static bool PulseZeroMouseInput()
        {
            try
            {
                using (var cur = Process.GetCurrentProcess())
                {
                    if (cur.SessionId <= 0) return false;
                }
                var inputs = new INPUT[]
                {
                    new INPUT
                    {
                        type = 0, // INPUT_MOUSE
                        u = new InputUnion
                        {
                            mi = new MOUSEINPUT { dx = 0, dy = 0, dwFlags = 0x0001 } // MOUSEEVENTF_MOVE
                        }
                    }
                };
                return SendInput(1, inputs, Marshal.SizeOf(typeof(INPUT))) > 0;
            }
            catch { return false; }
        }

        public static bool RemoveZoneIdentifier(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            try { return DeleteFileW(filePath + ":Zone.Identifier"); }
            catch { return false; }
        }

        public static int UnblockDirectory(string rootDir)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return 0;
            int count = 0;
            try
            {
                foreach (string f in Directory.GetFiles(rootDir, "*.*", SearchOption.AllDirectories))
                {
                    if (RemoveZoneIdentifier(f)) count++;
                }
            }
            catch { }
            return count;
        }

        public static void BroadcastSettingChange(string area)
        {
            try
            {
                UIntPtr res;
                SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, area, 0x0002, 500, out res);
            }
            catch { }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate handler, bool add);
    }
}