using BGOverlay;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WinApiBindings
{
    public static class WinAPIBindings
    {
        [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090")]
        private class TaskbarList { }

        [ComImport, Guid("602D4995-B13A-429B-A66E-1935E44F4317"),
            InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ITaskbarList2
        {
            // The five ITaskbarList methods precede MarkFullscreenWindow in the vtable.
            void HrInit();
            void AddTab(IntPtr hwnd);
            void DeleteTab(IntPtr hwnd);
            void ActivateTab(IntPtr hwnd);
            void SetActiveAlt(IntPtr hwnd);
            void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        }

        internal static void MarkTaskbarFullscreen(IntPtr hwnd, bool fullscreen)
        {
            var taskbar = (ITaskbarList2)new TaskbarList();
            try
            {
                taskbar.HrInit();
                taskbar.MarkFullscreenWindow(hwnd, fullscreen);
            }
            finally { Marshal.ReleaseComObject(taskbar); }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(ProcessAccessFlags processAccess, bool bInheritHandle, int processId);

        [Flags]
        public enum ProcessAccessFlags : uint
        {
            All                     = 0x001F0FFF,
            Terminate               = 0x00000001,
            CreateThread            = 0x00000002,
            VirtualMemoryOperation  = 0x00000008,
            VirtualMemoryRead       = 0x00000010,
            VirtualMemoryWrite      = 0x00000020,
            DuplicateHandle         = 0x00000040,
            CreateProcess           = 0x000000080,
            SetQuota                = 0x00000100,
            SetInformation          = 0x00000200,
            QueryInformation        = 0x00000400,
            QueryLimitedInformation = 0x00001000,
            Synchronize             = 0x00100000
        }

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        public static IntPtr GetModuleBaseAddress(Process proc, string modName)
        {
            foreach (ProcessModule module in proc.Modules)
            {
                if (module.ModuleName.Equals(modName))
                {
                    return module.BaseAddress;
                }
            }

            return IntPtr.Zero;
        }

        public static IntPtr GetModuleBaseAddress(int procId, string modName)
        {
            IntPtr addr = IntPtr.Zero;

            IntPtr hSnap = CreateToolhelp32Snapshot(SnapshotFlags.Module | SnapshotFlags.Module32, (uint)procId);
            if (hSnap.ToInt64() != -1)
            {
                MODULEENTRY32 modEntry = new MODULEENTRY32();
                modEntry.dwSize = (uint)Marshal.SizeOf(typeof(MODULEENTRY32));

                if (Module32First(hSnap, ref modEntry))
                {
                    do
                    {
                        if (modEntry.szModule.Equals(modName))
                        {
                            CloseHandle(hSnap);
                            return modEntry.modBaseAddr;
                        }
                    } while (Module32Next(hSnap, ref modEntry));
                }
            }

            return IntPtr.Zero;
        }

        // Reused per-thread instead of allocating a fresh byte[] on every single scalar
        // read - the entity scan alone issues tens of thousands of these calls per tick.
        // Safe because every caller below converts the bytes to a value type before
        // returning, never handing the backing array itself out.
        [ThreadStatic]
        private static byte[] _scratchBuffer;

        private static byte[] GetScratchBuffer(int minSize)
        {
            var buffer = _scratchBuffer;
            if (buffer == null || buffer.Length < minSize)
            {
                buffer = new byte[Math.Max(minSize, IntPtr.Size)];
                _scratchBuffer = buffer;
            }
            return buffer;
        }

        // The scratch buffer is reused across calls, so unlike a freshly allocated array a
        // failed read would otherwise leak stale bytes from whatever was read into it last.
        // Zero the requested range on failure to keep the original new-byte[]-per-call
        // behaviour (fresh arrays always came back zero-filled on failure).
        private static bool ReadScratch(IntPtr hProc, IntPtr ptr, byte[] buffer, int size)
        {
            if (ReadProcessMemory(hProc, ptr, buffer, size, out _))
                return true;
            Array.Clear(buffer, 0, size);
            return false;
        }

        public static IntPtr FindDMAAddy(IntPtr ptr, int[] offsets = null)
        {
            offsets = offsets ?? new int[] { };

            IntPtr hProc = Configuration.hProc;
            var buffer = GetScratchBuffer(IntPtr.Size);
            foreach (int i in offsets)
            {
                ReadScratch(hProc, ptr, buffer, IntPtr.Size);
                ptr = (IntPtr.Size == 4)
                    ? IntPtr.Add(new IntPtr(BitConverter.ToInt32(buffer, 0)), i)
                    : ptr = IntPtr.Add(new IntPtr(BitConverter.ToInt64(buffer, 0)), i);
            }
            return ptr;
        }

        /// <summary>
        /// Single-hop overload of <see cref="FindDMAAddy(IntPtr, int[])"/>. Almost every caller
        /// passes exactly one offset, and the array form allocated a throwaway int[1] for each of
        /// them - tens of thousands per tick across the entity scan.
        /// </summary>
        public static IntPtr FindDMAAddy(IntPtr ptr, int offset)
        {
            return IntPtr.Add(ReadPointer(ptr), offset);
        }

        /// <summary>Reads the pointer stored at <paramref name="ptr"/>.</summary>
        public static IntPtr ReadPointer(IntPtr ptr)
        {
            IntPtr hProc = Configuration.hProc;
            var buffer = GetScratchBuffer(IntPtr.Size);
            ReadScratch(hProc, ptr, buffer, IntPtr.Size);
            return IntPtr.Size == 4
                ? new IntPtr(BitConverter.ToInt32(buffer, 0))
                : new IntPtr(BitConverter.ToInt64(buffer, 0));
        }

        /// <summary>
        /// Reads a block into a buffer the caller owns and reuses, for the case where one struct
        /// is about to be picked apart field by field: a single syscall copying two kilobytes
        /// costs far less than twenty syscalls copying four bytes each, and the difference is the
        /// entity scan's whole cost.
        ///
        /// Returns false if the range isn't fully readable - the caller decides what that means
        /// (for a creature that vanished mid-tick, it means fall back to a full rebuild).
        /// </summary>
        public static bool ReadInto(IntPtr ptr, byte[] buffer, int size)
        {
            return ReadScratch(Configuration.hProc, ptr, buffer, size);
        }

        public static UInt32 ReadUInt32(IntPtr ptr)
        {
            IntPtr hProc = Configuration.hProc;
            var buffer = GetScratchBuffer(4);
            ReadScratch(hProc, ptr, buffer, 4);
            var result = BitConverter.ToUInt32(buffer, 0);
            return result;
        }
        public static int ReadInt32(IntPtr ptr)
        {
            IntPtr hProc = Configuration.hProc;
            var buffer = GetScratchBuffer(4);
            ReadScratch(hProc, ptr, buffer, 4);
            var result = BitConverter.ToInt32(buffer, 0);
            return result;
        }

        public static short ReadInt16(IntPtr ptr)
        {
            IntPtr hProc = Configuration.hProc;
            var buffer = GetScratchBuffer(2);
            ReadScratch(hProc, ptr, buffer, 2);
            var result = BitConverter.ToInt16(buffer, 0);
            return result;
        }

        public static ushort ReadUInt16(IntPtr ptr)
        {
            IntPtr hProc = Configuration.hProc;
            var buffer = GetScratchBuffer(2);
            ReadScratch(hProc, ptr, buffer, 2);
            var result = BitConverter.ToUInt16(buffer, 0);
            return result;
        }

        public static byte ReadByte(IntPtr ptr)
        {
            IntPtr hProc = Configuration.hProc;
            var buffer = GetScratchBuffer(1);
            ReadScratch(hProc, ptr, buffer, 1);
            var result = buffer[0];
            return result;
        }
        public static byte[] ReadBytes(IntPtr ptr, int size)
        {
            IntPtr hProc = Configuration.hProc;
            var buffer = new byte[size];
            ReadProcessMemory(hProc, ptr, buffer, buffer.Length, out var read);
            return buffer;
        }

        // IE resource references (CRE/ITM/... filenames) are always [A-Za-z0-9_], never
        // longer than 8 characters, and null- or asterisk-padded. The reverse-engineered
        // field address can be a byte or two off in either direction (observed: the read
        // starting one byte late and silently swallowing the real first letter, with no
        // leftover garbage to signal it). Reading a small window around the nominal
        // address and keeping the longest run of valid resref characters in it recovers
        // the full name regardless of which direction the address is off by.
        public static string ReadResRef(IntPtr ptr, int maxLength = 8)
        {
            IntPtr hProc = Configuration.hProc;
            const int prePadding = 3;
            const int postPadding = 3;
            var buffer = new byte[prePadding + maxLength + postPadding];
            ReadProcessMemory(hProc, ptr - prePadding, buffer, buffer.Length, out _);

            int bestStart = -1, bestLength = 0;
            int i = 0;
            while (i < buffer.Length)
            {
                if (!IsResRefChar(buffer[i]))
                {
                    i++;
                    continue;
                }
                int runStart = i;
                while (i < buffer.Length && IsResRefChar(buffer[i]) && (i - runStart) < maxLength)
                    i++;
                int runLength = i - runStart;
                if (runLength > bestLength)
                {
                    bestLength = runLength;
                    bestStart = runStart;
                }
            }

            return bestStart >= 0 ? Encoding.ASCII.GetString(buffer, bestStart, bestLength) : "";
        }

        private static bool IsResRefChar(byte b)
        {
            return (b >= (byte)'A' && b <= (byte)'Z')
                || (b >= (byte)'a' && b <= (byte)'z')
                || (b >= (byte)'0' && b <= (byte)'9')
                || b == (byte)'_';
        }

        public static string ReadString(IntPtr ptr, int strLength = 16)
        {
            IntPtr hProc = Configuration.hProc;
            var buffer = new byte[strLength];
            ReadProcessMemory(hProc, ptr, buffer, buffer.Length, out var read);
            var result = UTF8Encoding.UTF8.GetString(buffer);
            if (result[0] == '\0')
            {
                return "<ERROR>";
            }
            var length = result.IndexOf('\0');
            result = length > 0
                ? result.Substring(0, result.IndexOf('\0'))
                : result;
            return result.Trim('\u0001');
        }

        public static IntPtr OpenProcess(Process proc, ProcessAccessFlags flags)
        {
            return OpenProcess(flags, false, proc.Id);
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        };

        [StructLayout(LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
        public struct MODULEENTRY32
        {
            internal uint dwSize;
            internal uint th32ModuleID;
            internal uint th32ProcessID;
            internal uint GlblcntUsage;
            internal uint ProccntUsage;
            internal IntPtr modBaseAddr;
            internal uint modBaseSize;
            internal IntPtr hModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            internal string szModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            internal string szExePath;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, [Out] byte[] lpBuffer, int dwSize, out IntPtr lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadProcessMemory(
            IntPtr hProcess,
            IntPtr lpBaseAddress,
            [Out, MarshalAs(UnmanagedType.AsAny)] object lpBuffer,
            int dwSize,
            out IntPtr lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadProcessMemory(
            IntPtr hProcess,
            IntPtr lpBaseAddress,
            IntPtr lpBuffer,
            int dwSize,
            out IntPtr lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, Int32 nSize, out IntPtr lpNumberOfBytesWritten);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteProcessMemory(
          IntPtr hProcess,
          IntPtr lpBaseAddress,
          [MarshalAs(UnmanagedType.AsAny)] object lpBuffer,
          int dwSize,
          out IntPtr lpNumberOfBytesWritten);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr VirtualQueryEx(IntPtr hProcess, IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, IntPtr dwLength);

        // Natural field alignment here already reproduces the native x64 layout (the two
        // __alignment DWORDs fall out of aligning the IntPtr fields), so no explicit padding
        // members are needed - the overlay only ever runs as x64, same as the game.
        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORY_BASIC_INFORMATION
        {
            public IntPtr BaseAddress;
            public IntPtr AllocationBase;
            public uint AllocationProtect;
            public IntPtr RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
        }

        // An exact PAGE_READWRITE comparison also rules out guarded/no-access pages, since
        // PAGE_GUARD is OR'd into Protect rather than replacing it.
        public const uint MEM_COMMIT     = 0x1000;
        public const uint MEM_PRIVATE    = 0x20000;
        public const uint PAGE_READWRITE = 0x04;

        public static bool WriteBytes(IntPtr ptr, byte[] buffer)
        {
            return WriteProcessMemory(Configuration.hProc, ptr, buffer, buffer.Length, out _);
        }

        [DllImport("kernel32.dll")]
        static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [DllImport("kernel32.dll")]
        static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

        [DllImport("kernel32.dll")]
        static extern bool Module32First(IntPtr hSnapshot, ref MODULEENTRY32 lpme);

        [DllImport("kernel32.dll")]
        static extern bool Module32Next(IntPtr hSnapshot, ref MODULEENTRY32 lpme);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr CreateToolhelp32Snapshot(SnapshotFlags dwFlags, uint th32ProcessID);

        [Flags]
        private enum SnapshotFlags : uint
        {
            HeapList = 0x00000001,
            Process  = 0x00000002,
            Thread   = 0x00000004,
            Module   = 0x00000008,
            Module32 = 0x00000010,
            Inherit  = 0x80000000,
            All      = 0x0000001F,
            NoHeaps  = 0x40000000
        }

        [Flags]
        public enum ShowWindowCommands : uint
        {
            SW_HIDE            = 0,
            SW_SHOWNORMAL      = 1,
            SW_NORMAL          = 1,
            SW_SHOWMINIMIZED   = 2,
            SW_SHOWMAXIMIZED   = 3,
            SW_MAXIMIZE        = 3,
            SW_SHOWNOACTIVATE  = 4,
            SW_SHOW            = 5,
            SW_MINIMIZE        = 6,
            SW_SHOWMINNOACTIVE = 7,
            SW_SHOWNA          = 8,
            SW_RESTORE         = 9,
            SW_SHOWDEFAULT     = 10,
            SW_FORCEMINIMIZE   = 11,
            SW_MAX             = 11
        }
        
        [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
        public static extern int SetWindowLong32(IntPtr hWnd, int nIndex, long dwNewLong);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);


        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
       
        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetFocus(IntPtr hWnd);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Auto, ExactSpelling = true)]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [Flags]
        public enum WindowStyles : uint
        {
            WS_OVERLAPPED       = 0x00000000,
            WS_POPUP            = 0x80000000,
            WS_CHILD            = 0x40000000,
            WS_MINIMIZE         = 0x20000000,
            WS_VISIBLE          = 0x10000000,
            WS_DISABLED         = 0x08000000,
            WS_CLIPSIBLINGS     = 0x04000000,
            WS_CLIPCHILDREN     = 0x02000000,
            WS_MAXIMIZE         = 0x01000000,
            WS_BORDER           = 0x00800000,
            WS_DLGFRAME         = 0x00400000,
            WS_VSCROLL          = 0x00200000,
            WS_HSCROLL          = 0x00100000,
            WS_SYSMENU          = 0x00080000,
            WS_THICKFRAME       = 0x00040000,
            WS_GROUP            = 0x00020000,
            WS_TABSTOP          = 0x00010000,
            WS_MINIMIZEBOX      = 0x00020000,
            WS_MAXIMIZEBOX      = 0x00010000,
            WS_CAPTION          = WS_BORDER | WS_DLGFRAME,
            WS_TILED            = WS_OVERLAPPED,
            WS_ICONIC           = WS_MINIMIZE,
            WS_SIZEBOX          = WS_THICKFRAME,
            WS_TILEDWINDOW      = WS_OVERLAPPEDWINDOW,
            WS_OVERLAPPEDWINDOW = WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX,
            WS_POPUPWINDOW      = WS_POPUP | WS_BORDER | WS_SYSMENU,
            WS_CHILDWINDOW      = WS_CHILD,
        }
        }
    }
