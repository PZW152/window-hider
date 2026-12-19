using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows;

[assembly: AssemblyTitle("窗口隐身")]
[assembly: AssemblyProduct("窗口隐身")]
[assembly: AssemblyVersion("2.0.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace WindowHider
{
    internal static class Program
    {
        public static readonly string ExePath = Assembly.GetExecutingAssembly().Location;
        public static readonly uint ShowMessage = RegisterWindowMessage("WindowHider.Show.7c1e");
        public static bool Debug;           // keeps this tool's own window capturable, for testing
        public static string ObsLogs;
        static string settings, carried;    // arguments every later copy needs too

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string s);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern bool ChangeWindowMessageFilterEx(IntPtr h, uint m, uint a, IntPtr s);
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr h, out uint code);

        static string Arg(string[] a, string n) { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

        [STAThread]
        static void Main(string[] args)
        {
            Debug = args.Contains("--debug");
            settings = Arg(args, "--settings") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"WindowHider\settings.txt");
            ObsLogs = Arg(args, "--obslogs") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"obs-studio\logs");
            carried = "--settings \"" + settings + "\" --obslogs \"" + ObsLogs + "\"" + (Debug ? " --debug" : "");
            int revived; int.TryParse(Arg(args, "--revived") ?? "0", out revived);

            string watch = Arg(args, "--watch");
            if (watch != null) { Watch(uint.Parse(watch), revived); return; }

            bool mine = false; Mutex m = null;
            int tries = revived > 0 || args.Contains("--elevated") ? 80 : 1;
            for (int i = 0; i < tries && !mine; i++)
            {
                if (i > 0) Thread.Sleep(100);
                try { m = new Mutex(true, "WindowHider.Single.7c1e" + (Debug ? ".debug" : ""), out mine); if (!mine) m.Dispose(); }
                catch (UnauthorizedAccessException) { }     // an elevated copy is running
            }
            if (!mine)
            {
                AllowSetForegroundWindow(-1);
                PostMessage(new IntPtr(0xFFFF), ShowMessage, IntPtr.Zero, IntPtr.Zero);
                return;
            }

            // Anything unexpected ends this copy at once; the watcher starts a new one that takes over.
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Environment.Exit(3);
            Process.Start(new ProcessStartInfo(ExePath, "--watch " + Process.GetCurrentProcess().Id + " --revived " + revived + " " + carried) { UseShellExecute = false });

            var engine = new Engine(settings);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Autostart.Repair();
            var ui = new Ui(engine);
            engine.Start();
            if (!args.Contains("--tray")) ui.Show();
            if (engine.Recovered && revived > 0) ui.Say("窗口隐身刚才意外关闭，已经自动接回保护");
            app.Run();
            GC.KeepAlive(m);
        }

        /// <summary>A second, idle process. If the tool dies, hidden windows stay hidden, and this restores the rest.</summary>
        static void Watch(uint pid, int revived)
        {
            IntPtr p = Native.OpenProcess(0x101000, false, pid);    // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
            if (p == IntPtr.Zero) return;
            var up = Stopwatch.StartNew();
            Native.WaitForSingleObject(p, 0xFFFFFFFF);
            uint code;
            // 0 is a normal end. 1 is the user ending it in Task Manager: respect that.
            if (!GetExitCodeProcess(p, out code) || code == 0 || code == 1) return;
            if (up.Elapsed > TimeSpan.FromMinutes(2)) revived = 0;
            if (revived >= 5) return;       // it fails right after every start; do not loop for ever
            Process.Start(new ProcessStartInfo(ExePath, "--tray --revived " + (revived + 1) + " " + carried) { UseShellExecute = false });
        }

        public static bool Elevate()
        {
            try { Process.Start(new ProcessStartInfo(ExePath, "--elevated " + carried) { UseShellExecute = true, Verb = "runas" }); return true; }
            catch (System.ComponentModel.Win32Exception) { return false; }      // the user said no
        }
    }
}
