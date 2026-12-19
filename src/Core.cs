using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowHider
{
    internal static class Native
    {
        public const uint WDA_NONE = 0;
        public const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

        public delegate bool EnumProc(IntPtr h, IntPtr l);
        public delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr p, IntPtr min, IntPtr max);
        /// <summary>Gives back the memory this process is not using right now, so that games have it.</summary>
        public static void Trim() { GC.Collect(); GC.WaitForPendingFinalizers(); SetProcessWorkingSetSize(new IntPtr(-1), new IntPtr(-1), new IntPtr(-1)); }

        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr h, EnumProc p, IntPtr l);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint f);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", SetLastError = true)] public static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool GetWindowDisplayAffinity(IntPtr h, out uint a);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc p, uint pid, uint tid, uint flags);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, IntPtr l, uint f, uint t, out IntPtr r);
        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] public static extern IntPtr GetClassLongPtr(IntPtr h, int i);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int n);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int n);

        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint a, bool i, uint pid);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageName(IntPtr h, uint f, StringBuilder s, ref uint n);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool IsWow64Process2(IntPtr h, out ushort proc, out ushort native);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr VirtualAllocEx(IntPtr h, IntPtr a, UIntPtr n, uint t, uint p);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool VirtualProtectEx(IntPtr h, IntPtr a, UIntPtr n, uint p, out uint old);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool VirtualFreeEx(IntPtr h, IntPtr a, UIntPtr n, uint t);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool WriteProcessMemory(IntPtr h, IntPtr a, byte[] b, UIntPtr n, out UIntPtr w);
        [DllImport("ntdll.dll")] public static extern int NtCreateThreadEx(out IntPtr t, uint access, IntPtr attr, IntPtr process, IntPtr fn, IntPtr arg, uint flags, UIntPtr zero, UIntPtr stack, UIntPtr max, IntPtr list);
        [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll")] public static extern bool GetExitCodeThread(IntPtr h, out uint c);
        [DllImport("kernel32.dll")] public static extern bool FlushInstructionCache(IntPtr h, IntPtr a, UIntPtr n);
        [DllImport("psapi.dll", SetLastError = true)] public static extern bool EnumProcessModulesEx(IntPtr h, [Out] IntPtr[] m, int cb, out int need, uint f);
        [DllImport("psapi.dll", CharSet = CharSet.Unicode)] public static extern uint GetModuleBaseName(IntPtr h, IntPtr m, StringBuilder s, int n);

        [DllImport("ntdll.dll")] public static extern int NtQueryInformationProcess(IntPtr h, int what, out IntPtr value, int size, out int got);
        [DllImport("psapi.dll", CharSet = CharSet.Unicode)] public static extern uint GetMappedFileName(IntPtr h, IntPtr address, StringBuilder s, int n);

        public static string ClassOf(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }
        public static string TitleOf(IntPtr h) { var s = new StringBuilder(512); GetWindowText(h, s, 512); return s.ToString(); }
        public static uint PidOf(IntPtr h) { uint p; GetWindowThreadProcessId(h, out p); return p; }
        public static uint AffinityOf(IntPtr h) { uint a; return GetWindowDisplayAffinity(h, out a) ? a : 0; }

        public static string PathOf(uint pid)
        {
            IntPtr p = OpenProcess(0x1000, false, pid);
            if (p == IntPtr.Zero) return null;
            try
            {
                var s = new StringBuilder(1024); uint n = 1024;
                return QueryFullProcessImageName(p, 0, s, ref n) ? s.ToString() : null;
            }
            finally { CloseHandle(p); }
        }
    }

    internal enum HideResult { Ok, Waiting, Gone, NeedAdmin, Blocked, Failed }

    /// <summary>
    /// Windows only lets a process change the capture setting of its own windows, so the
    /// single call SetWindowDisplayAffinity(hwnd, value) is run inside the owning process.
    /// No DLL is loaded and nothing stays behind.
    /// </summary>
    internal static class Affinity
    {
        static readonly uint SelfPid = (uint)Process.GetCurrentProcess().Id;
        static readonly Lazy<uint> Rva64 = new Lazy<uint>(() => ExportRva(Path.Combine(Environment.SystemDirectory, "user32.dll"), "SetWindowDisplayAffinity"));
        static readonly Lazy<uint> Rva32 = new Lazy<uint>(() => ExportRva(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "user32.dll"), "SetWindowDisplayAffinity"));
        // user32 is mapped at one address per bitness until the next reboot.
        static long base64, base32;

        static readonly byte[] Stub64 = {
            0x48,0x83,0xEC,0x28,  // sub  rsp, 28h
            0x48,0x8B,0xC1,       // mov  rax, rcx
            0x48,0x8B,0x08,       // mov  rcx, [rax]       hwnd
            0x8B,0x50,0x08,       // mov  edx, [rax+8]     affinity
            0xFF,0x50,0x10,       // call [rax+10h]
            0x48,0x83,0xC4,0x28,  // add  rsp, 28h
            0xC3 };
        static readonly byte[] Stub32 = {
            0x8B,0x44,0x24,0x04,  // mov  eax, [esp+4]
            0xFF,0x70,0x04,       // push [eax+4]          affinity
            0xFF,0x30,            // push [eax]            hwnd
            0xFF,0x50,0x08,       // call [eax+8]
            0xC2,0x04,0x00 };     // ret  4
        const int DataOffset = 64;

        // Windows freezes idle Store-style processes (the notification host is one). A call made then
        // runs as soon as the process wakes, so it is kept here instead of being made again and again.
        sealed class Parked { public IntPtr Process, Thread, Memory; public bool X86; public uint Want; }
        static readonly Dictionary<IntPtr, Parked> parked = new Dictionary<IntPtr, Parked>();

        /// <summary>True if a call for this window is still waiting; it is changed to the wanted value.</summary>
        static bool StillParked(IntPtr hwnd, uint want)
        {
            lock (parked)
            {
                Parked k;
                if (!parked.TryGetValue(hwnd, out k)) return false;
                if (Native.WaitForSingleObject(k.Thread, 0) == 0)
                {
                    Native.VirtualFreeEx(k.Process, k.Memory, UIntPtr.Zero, 0x8000);
                    Native.CloseHandle(k.Thread); Native.CloseHandle(k.Process);
                    parked.Remove(hwnd);
                    return false;
                }
                if (k.Want != want)
                {
                    UIntPtr w;
                    Native.WriteProcessMemory(k.Process, new IntPtr(k.Memory.ToInt64() + DataOffset + (k.X86 ? 4 : 8)), BitConverter.GetBytes(want), new UIntPtr(4), out w);
                    k.Want = want;
                }
                return true;
            }
        }

        // Hiding and showing the same window must not overtake each other.
        static readonly object[] turns = MakeTurns();
        static object[] MakeTurns() { var a = new object[64]; for (int i = 0; i < a.Length; i++) a[i] = new object(); return a; }

        /// <summary>The lock of one window. Whoever decides and records must hold it too, not only whoever calls Set.</summary>
        public static object Turn(IntPtr hwnd) { return turns[(hwnd.ToInt64() >> 1) & 63]; }

        public static HideResult Set(IntPtr hwnd, bool hide) { lock (Turn(hwnd)) return SetNow(hwnd, hide); }

        static HideResult SetNow(IntPtr hwnd, bool hide)
        {
            uint want = hide ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE;
            uint pid = Native.PidOf(hwnd);
            if (pid == 0) return HideResult.Gone;
            if (StillParked(hwnd, want)) return HideResult.Waiting;
            if (Native.AffinityOf(hwnd) == want) return HideResult.Ok;
            if (pid == SelfPid) return Native.SetWindowDisplayAffinity(hwnd, want) ? HideResult.Ok : HideResult.Failed;
            if (Guard.IsProtected(Native.PathOf(pid))) return HideResult.Blocked;

            // Windows reports a console window as belonging to the program running in it, but its real
            // owner is the console host. The program itself may not even have user32 loaded.
            if (Native.ClassOf(hwnd) == "ConsoleWindowClass")
            {
                pid = ConsoleHost(pid);
                if (pid == 0) return Native.IsWindow(hwnd) ? HideResult.Failed : HideResult.Gone;
            }

            // CREATE_THREAD | QUERY_INFORMATION | VM_OPERATION | VM_WRITE | VM_READ
            IntPtr p = Native.OpenProcess(0x43A, false, pid);
            if (p == IntPtr.Zero)
                return Marshal.GetLastWin32Error() == 5 ? HideResult.NeedAdmin : HideResult.Gone;
            bool keep = false;
            try { keep = Run(p, hwnd, want); }
            finally { if (!keep) Native.CloseHandle(p); }
            if (keep) return HideResult.Waiting;

            if (!Native.IsWindow(hwnd)) return HideResult.Gone;
            return Native.AffinityOf(hwnd) == want ? HideResult.Ok : HideResult.Failed;
        }

        static uint ConsoleHost(uint client)
        {
            IntPtr p = Native.OpenProcess(0x1000, false, client), v; int got;
            if (p == IntPtr.Zero) return 0;
            try { return Native.NtQueryInformationProcess(p, 49, out v, IntPtr.Size, out got) == 0 ? (uint)v.ToInt64() & ~3u : 0; }   // low bits are flags
            finally { Native.CloseHandle(p); }
        }

        /// <summary>Returns true if the call is parked, in which case the process handle stays open.</summary>
        static bool Run(IntPtr p, IntPtr hwnd, uint want)
        {
            ushort machine, native;
            if (!Native.IsWow64Process2(p, out machine, out native)) return false;
            bool x86 = machine == 0x14C;
            if (!x86 && (machine != 0 || native != 0x8664)) return false;

            long fn = FunctionAddress(p, x86);
            if (fn == 0) return false;

            var buf = new byte[DataOffset + 24];
            if (x86)
            {
                Stub32.CopyTo(buf, 0);
                BitConverter.GetBytes((uint)hwnd.ToInt64()).CopyTo(buf, DataOffset);
                BitConverter.GetBytes(want).CopyTo(buf, DataOffset + 4);
                BitConverter.GetBytes((uint)fn).CopyTo(buf, DataOffset + 8);
            }
            else
            {
                Stub64.CopyTo(buf, 0);
                BitConverter.GetBytes(hwnd.ToInt64()).CopyTo(buf, DataOffset);
                BitConverter.GetBytes(want).CopyTo(buf, DataOffset + 8);
                BitConverter.GetBytes(fn).CopyTo(buf, DataOffset + 16);
            }

            var size = new UIntPtr((uint)buf.Length);
            IntPtr mem = Native.VirtualAllocEx(p, IntPtr.Zero, size, 0x3000, 0x04);
            if (mem == IntPtr.Zero) return false;
            bool finished = true;
            try
            {
                UIntPtr w; uint old; IntPtr t;
                if (!Native.WriteProcessMemory(p, mem, buf, size, out w)) return false;
                if (!Native.VirtualProtectEx(p, mem, size, 0x20, out old)) return false;
                Native.FlushInstructionCache(p, mem, size);
                if (Native.NtCreateThreadEx(out t, 0x1FFFFF, IntPtr.Zero, p, mem, new IntPtr(mem.ToInt64() + DataOffset), 0, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero, IntPtr.Zero) < 0) return false;
                finished = Native.WaitForSingleObject(t, 1000) == 0;
                if (finished) { Native.CloseHandle(t); return false; }
                lock (parked) parked[hwnd] = new Parked { Process = p, Thread = t, Memory = mem, X86 = x86, Want = want };
                return true;
            }
            finally
            {
                // Never free code that a stalled thread may still be about to run.
                if (finished) Native.VirtualFreeEx(p, mem, UIntPtr.Zero, 0x8000);
            }
        }

        static long FunctionAddress(IntPtr p, bool x86)
        {
            long b = x86 ? base32 : base64;
            // The shared address is only a hint: calling it where user32 is not loaded would crash the program.
            if (b == 0 || !IsUser32(p, b))
            {
                b = ModuleBase(p, "user32.dll", x86 ? 1u : 2u);
                if (b == 0 || !IsUser32(p, b)) return 0;
                if (x86) base32 = b; else base64 = b;
            }
            return b + (x86 ? Rva32.Value : Rva64.Value);
        }

        static bool IsUser32(IntPtr p, long address)
        {
            var s = new StringBuilder(512);
            return Native.GetMappedFileName(p, new IntPtr(address), s, 512) > 0 && s.ToString().EndsWith(@"\user32.dll", StringComparison.OrdinalIgnoreCase);
        }

        static long ModuleBase(IntPtr p, string name, uint filter)
        {
            var mods = new IntPtr[1024]; int need;
            if (!Native.EnumProcessModulesEx(p, mods, mods.Length * IntPtr.Size, out need, filter)) return 0;
            int n = Math.Min(mods.Length, need / IntPtr.Size);
            for (int i = 0; i < n; i++)
            {
                var s = new StringBuilder(260);
                Native.GetModuleBaseName(p, mods[i], s, 260);
                if (string.Equals(s.ToString(), name, StringComparison.OrdinalIgnoreCase)) return mods[i].ToInt64();
            }
            return 0;
        }

        static uint ExportRva(string file, string name)
        {
            byte[] d = File.ReadAllBytes(file);
            Func<uint, int> i32 = o => BitConverter.ToInt32(d, (int)o);
            uint pe = (uint)i32(0x3C);
            int sections = BitConverter.ToUInt16(d, (int)pe + 6);
            uint optSize = BitConverter.ToUInt16(d, (int)pe + 20);
            uint opt = pe + 24;
            bool plus = BitConverter.ToUInt16(d, (int)opt) == 0x20B;
            uint secs = opt + optSize;
            Func<uint, uint> off = rva =>
            {
                for (uint i = 0; i < sections; i++)
                {
                    uint s = secs + i * 40, va = (uint)i32(s + 12), raw = (uint)i32(s + 16), ptr = (uint)i32(s + 20);
                    if (rva >= va && rva < va + raw) return rva - va + ptr;
                }
                throw new InvalidDataException("rva");
            };
            uint exp = off((uint)i32(opt + (plus ? 112u : 96u)));
            uint count = (uint)i32(exp + 24);
            uint funcs = off((uint)i32(exp + 28)), names = off((uint)i32(exp + 32)), ords = off((uint)i32(exp + 36));
            for (uint i = 0; i < count; i++)
            {
                int o = (int)off((uint)i32(names + i * 4)), e = o;
                while (d[e] != 0) e++;
                if (e - o == name.Length && Encoding.ASCII.GetString(d, o, e - o) == name)
                    return (uint)i32(funcs + (uint)BitConverter.ToUInt16(d, (int)(ords + i * 2)) * 4);
            }
            throw new InvalidDataException(name);
        }
    }

    /// <summary>Programs that must never be touched: games, because anti-cheat can ban for it.</summary>
    internal static class Guard
    {
        static readonly string[] Folders = {
            @"\steamapps\", @"\epic games\", @"\riot games\", @"\battle.net\", @"\wegameapps\", @"\wegame\",
            @"\ea games\", @"\ubisoft game launcher\games\", @"\xboxgames\", @"\rockstar games\",
            @"\genshin impact", @"\star rail", @"\zenlesszonezero", @"\mihoyo", @"\hoyoplay\games", @"\wuthering waves",
            @"\steam\steam.exe", @"\steam\bin\",     // the Steam client, because VAC watches it
            @"\easyanticheat", @"\battleye", @"\anticheatexpert", @"\riot vanguard" };
        // Ordinary applications that happen to be installed through Steam.
        static readonly string[] NotGames = { @"\steamapps\common\obs studio\", @"\steamapps\common\wallpaper_engine\" };

        static readonly ConcurrentDictionary<string, bool> cache = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        public static bool IsProtected(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return cache.GetOrAdd(path, Check);
        }

        /// <summary>Games that Windows itself has recognised (the list behind Game Bar and Game Mode).</summary>
        public static bool IsKnownGame(string path)
        {
            if (DateTime.UtcNow - read > TimeSpan.FromSeconds(30))
            {
                read = DateTime.UtcNow;
                var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children"))
                        if (k != null) foreach (var n in k.GetSubKeyNames())
                            using (var c = k.OpenSubKey(n)) { var p = c == null ? null : c.GetValue("MatchedExeFullPath") as string; if (p != null) found.Add(p); }
                }
                catch (System.Security.SecurityException) { }
                catch (IOException) { }
                games = found;
            }
            return games.Contains(path);
        }
        static HashSet<string> games = new HashSet<string>();
        static DateTime read;

        static bool Check(string path)
        {
            string l = path.ToLowerInvariant();
            foreach (var n in NotGames) if (l.Contains(n)) return false;
            foreach (var f in Folders) if (l.Contains(f)) return true;
            // Anti-cheat files beside the program, or one folder up, for games installed elsewhere.
            try
            {
                string dir = Path.GetDirectoryName(path);
                for (int i = 0; i < 2 && dir != null && dir.Length > 3; i++, dir = Path.GetDirectoryName(dir))
                    foreach (var a in new[] { "EasyAntiCheat", "BattlEye", "AntiCheatExpert", "TenProtect", "start_protected_game.exe", "steam_appid.txt", "UnityPlayer.dll", "GameAssembly.dll", "steam_api64.dll", "steam_api.dll" })
                    {
                        string q = Path.Combine(dir, a);
                        if (Directory.Exists(q) || File.Exists(q)) return true;
                    }
            }
            catch { }
            return false;
        }
    }
}
