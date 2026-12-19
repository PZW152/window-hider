using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace WindowHider
{
    internal static class Autostart
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "WindowHider";
        public static bool Get() { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k != null && k.GetValue(Name) != null; }
        /// <summary>The program is one file that may be moved; the entry follows it.</summary>
        public static void Repair() { if (Get()) Set(true); }

        public static void Set(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(Key))
                if (on) k.SetValue(Name, "\"" + Program.ExePath + "\" --tray"); else k.DeleteValue(Name, false);
        }
    }

    /// <summary>Small live copy of the main screen as a capture sees it. One bitmap is reused for every picture.</summary>
    internal sealed class ScreenView
    {
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr d);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr d);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr d, ref HEADER h, uint use, out IntPtr bits, IntPtr s, uint o);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr d, IntPtr o);
        [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr d, int m);
        [DllImport("gdi32.dll")] static extern bool GdiFlush();
        [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, int sw, int sh, uint op);
        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)] static extern int memcmp(IntPtr a, IntPtr b, UIntPtr n);
        [StructLayout(LayoutKind.Sequential)] struct HEADER { public int Size, W, H; public short Planes, Bpp; public int Compression, ImageSize, Xppm, Yppm, Used, Important; }

        readonly int w, h; readonly IntPtr dc, bits;
        public readonly WriteableBitmap Image;

        /// <summary>Takes the width it is shown at, and copies exactly as many pixels as that needs.</summary>
        public ScreenView(double width)
        {
            w = (int)Math.Round(width * GetSystemMetrics(0) / SystemParameters.PrimaryScreenWidth); h = w * GetSystemMetrics(1) / GetSystemMetrics(0);
            var head = new HEADER { Size = 40, W = w, H = -h, Planes = 1, Bpp = 32 };
            dc = CreateCompatibleDC(IntPtr.Zero);
            SelectObject(dc, CreateDIBSection(dc, ref head, 0, out bits, IntPtr.Zero, 0));
            SetStretchBltMode(dc, 4);
            Image = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);    // Bgr32: a screen copy has alpha 0 everywhere
        }

        /// <summary>Copies the screen; any thread.</summary>
        public bool Grab()
        {
            IntPtr s = GetDC(IntPtr.Zero);
            try { bool ok = StretchBlt(dc, 0, 0, w, h, s, 0, 0, GetSystemMetrics(0), GetSystemMetrics(1), 0x00CC0020); GdiFlush(); return ok; }
            finally { ReleaseDC(IntPtr.Zero, s); }
        }

        /// <summary>Puts the last copy on the window; window thread only.</summary>
        public void Show()
        {
            if (memcmp(bits, Image.BackBuffer, new UIntPtr((uint)(w * h * 4))) != 0) Image.WritePixels(new Int32Rect(0, 0, w, h), bits, w * h * 4, w * 4);
        }
    }
    /// <summary>The name people know a program by.</summary>
    internal static class Names
    {
        static readonly ConcurrentDictionary<string, string> known = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetApplicationUserModelId(IntPtr h, ref uint n, StringBuilder s);

        public static string Of(string path)
        {
            return known.GetOrAdd(path, p =>
            {
                string name = Engine.IsExplorer(p) ? "文件资源管理器" : StoreName(p);
                if (name == null) try { name = (FileVersionInfo.GetVersionInfo(p).FileDescription ?? "").Trim(); } catch (System.IO.FileNotFoundException) { }
                return string.IsNullOrEmpty(name) ? System.IO.Path.GetFileNameWithoutExtension(p) : name;
            });
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem { void A(); void B(); [PreserveSig] int GetDisplayName(int kind, out IntPtr name); }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHCreateItemFromParsingName")] static extern int CreateItem(string p, IntPtr c, ref Guid id, [MarshalAs(UnmanagedType.Interface)] out IShellItem o);

        static string StoreName(string path)
        {
            try
            {
                string store = StoreId(path, 0);
                if (store == null) return null;
                var id = typeof(IShellItem).GUID; IShellItem it; IntPtr n;
                if (CreateItem(@"shell:AppsFolder\" + store, IntPtr.Zero, ref id, out it) != 0 || it.GetDisplayName(0, out n) != 0) return null;
                try { return Marshal.PtrToStringUni(n); } finally { Marshal.FreeCoTaskMem(n); }
            }
            catch { return null; }
        }

        public static string StoreId(string path, uint pid)
        {
            if (path.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) < 0 && path.IndexOf(@"\SystemApps\", StringComparison.OrdinalIgnoreCase) < 0 && path.IndexOf(@"\ImmersiveControlPanel\", StringComparison.OrdinalIgnoreCase) < 0) return null;
            foreach (var p in Process.GetProcessesByName(System.IO.Path.GetFileNameWithoutExtension(path)))
                using (p)
                {
                    IntPtr h = Native.OpenProcess(0x1000, false, (uint)p.Id);
                    if (h == IntPtr.Zero) continue;
                    try { uint n = 512; var s = new StringBuilder(512); if (GetApplicationUserModelId(h, ref n, s) == 0) return s.ToString(); }
                    finally { Native.CloseHandle(h); }
                }
            return null;
        }
    }

    internal static class Icons
    {
        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory { [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr bmp); }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int W, H; }
        [StructLayout(LayoutKind.Sequential)] struct BITMAP { public int Type, W, H, Stride; public ushort Planes, Bpp; public IntPtr Bits; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)] static extern int SHCreateItemFromParsingName(string p, IntPtr c, ref Guid id, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory o);
        [DllImport("gdi32.dll", EntryPoint = "GetObjectW")] static extern int GetObject(IntPtr h, int n, out BITMAP b);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);

        public static ImageSource For(string path, uint pid)
        {
            try
            {
                string store = pid == 0 ? null : Names.StoreId(path, pid);
                return (store == null ? null : Load(@"shell:AppsFolder\" + store)) ?? Load(path);
            }
            catch { return null; }
        }

        static ImageSource Load(string name)
        {
            var id = typeof(IShellItemImageFactory).GUID; IShellItemImageFactory f; IntPtr h;
            if (SHCreateItemFromParsingName(name, IntPtr.Zero, ref id, out f) != 0) return null;
            if (f.GetImage(new SIZE { W = 64, H = 64 }, 4, out h) != 0) return null;
            try
            {
                BITMAP b; GetObject(h, Marshal.SizeOf(typeof(BITMAP)), out b);
                if (b.Bpp != 32 || b.Bits == IntPtr.Zero) return null;
                // shell bitmaps are stored bottom row first
                var px = new byte[b.Stride * b.H];
                for (int y = 0; y < b.H; y++) Marshal.Copy(new IntPtr(b.Bits.ToInt64() + (long)(b.H - 1 - y) * b.Stride), px, y * b.Stride, b.Stride);
                var r = BitmapSource.Create(b.W, b.H, 96, 96, PixelFormats.Pbgra32, null, px, b.Stride);
                r.Freeze();
                return r;
            }
            finally { DeleteObject(h); }
        }
    }
}
