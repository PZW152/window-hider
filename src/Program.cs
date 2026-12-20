using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

[assembly: AssemblyTitle("窗口隐身")]
[assembly: AssemblyProduct("窗口隐身")]
[assembly: AssemblyVersion("2.3.0.0")]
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
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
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
            // Anything unexpected ends this copy at once; the watcher starts a new one that takes over.
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Environment.Exit(3);
            if (args.Contains("--window")) { RunWindow(args.Contains("--ask-quit")); return; }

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

            Process.Start(new ProcessStartInfo(ExePath, "--watch " + Process.GetCurrentProcess().Id + " --revived " + revived + " " + carried) { UseShellExecute = false });

            RunKeeper(!args.Contains("--tray"), revived > 0);
            GC.KeepAlive(m);
        }

        // Each role has a method of its own, so that a process loads only what its role needs.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RunKeeper(bool open, bool revived)
        {
            System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.ThrowException);
            var engine = new Engine(settings);
            var keeper = new Keeper(engine);
            engine.Start();
            Autostart.Repair();
            if (open) keeper.Open(false);
            if (engine.Recovered && revived) keeper.Say("窗口隐身刚才意外关闭，已经自动接回保护");
            var settle = new Timer(_ => Native.Trim(), null, 5000, Timeout.Infinite);
            System.Windows.Forms.Application.Run();
            GC.KeepAlive(settle);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RunWindow(bool askQuit)
        {
            var link = new Link(); var first = link.Ask("state");     // asked before WPF loads, so that the answer is there in time
            var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            // Drawn without the graphics card: a third less memory, and games keep all of the card.
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            var ui = new Ui(link, first);
            ui.Show();
            if (askQuit) ui.AskQuit();
            app.Run();
        }

        /// <summary>A second, idle process. If the tool dies, hidden windows stay hidden, and this restores the rest.</summary>
        static void Watch(uint pid, int revived)
        {
            IntPtr p = Native.OpenProcess(0x101000, false, pid);    // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
            if (p == IntPtr.Zero) return;
            var up = Stopwatch.StartNew();
            Native.Trim();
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
