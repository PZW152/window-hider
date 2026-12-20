using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace WindowHider
{
    // EngineTest.exe target        -> magenta window A, yellow window B, and a cyan dialog owned by A after a click message
    // EngineTest.exe <target exe>  -> runs the checks against a separate copy of itself
    static class EngineTest
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr v);
        [System.Runtime.InteropServices.DllImport("advapi32.dll")] static extern bool SetKernelObjectSecurity(IntPtr h, int what, byte[] sd);
        static int failed;
        static void Check(string what, bool ok) { if (!ok) failed++; Console.WriteLine((ok ? "PASS " : "FAIL ") + what); }

        static Form Make(string title, Color c, int x, Form owner)
        {
            return new Form { Text = title, BackColor = c, StartPosition = FormStartPosition.Manual, Location = new Point(x, 60), Size = new Size(260, 220), TopMost = true, Owner = owner };
        }

        [STAThread]
        static int Main(string[] a)
        {
            SetProcessDpiAwarenessContext(new IntPtr(-4));
            if (a[0] == "target")
            {
                // "locked": nobody may open this process, so hiding it must fail
                if (a.Length > 2 && a[2] == "locked")
                {
                    var sd = new System.Security.AccessControl.RawSecurityDescriptor("D:(A;;0x101001;;;WD)"); var bin = new byte[sd.BinaryLength]; sd.GetBinaryForm(bin, 0);
                    SetKernelObjectSecurity(new IntPtr(-1), 4, bin);
                }
                // A window that is never shown, as every larger program has. It must never be touched.
                var helper = new NativeWindow(); helper.CreateHandle(new CreateParams { Caption = "EngineTest Helper", Style = 0xCF0000, Width = 400, Height = 300 });
                var f = Make("EngineTest A", Color.Magenta, 60, null);
                f.Shown += (s, e) =>
                {
                    Make("EngineTest B", Color.Yellow, 360, null).Show();
                    var go = new System.Windows.Forms.Timer { Interval = 50 };
                    go.Tick += (s2, e2) => { if (File.Exists(a[1])) { go.Stop(); Make("EngineTest Dialog", Color.Cyan, 660, f).Show(); } };
                    go.Start();
                };
                Application.Run(f);
                GC.KeepAlive(helper);
                return 0;
            }

            string dir = Path.GetDirectoryName(a[0]), set = Path.Combine(dir, "engine-test.txt"), flag = Path.Combine(dir, "dialog.flag");
            File.Delete(set); File.Delete(flag);
            var before = new HashSet<IntPtr>(Surfaces(Engine.Notify).Where(h => Native.AffinityOf(h) != 0));     // an installed copy may have hidden these
            var en = new Engine(set);
            en.SetSystem(Engine.Notify, false);
            en.Start();

            // one window out of two, then a dialog that the hidden window opens
            var p = Start(a[0], flag);
            Check("both windows visible at first", Wait(() => Is(150, Color.Magenta) && Is(450, Color.Yellow)));
            IntPtr wa = Find("EngineTest A"), wb = Find("EngineTest B");
            Check("hide A only: result", en.HideWindow(wa) == HideResult.Ok);
            Check("A invisible, B still visible", Wait(() => !Is(150, Color.Magenta)) && Is(450, Color.Yellow));
            File.WriteAllText(flag, "");
            int seen = Watch(() => Find("EngineTest Dialog") != IntPtr.Zero && Native.IsWindowVisible(Find("EngineTest Dialog")), 800, Color.Cyan, 750);
            Check("dialog of A hidden too (seen in " + seen + " samples)", seen == 0 && Native.AffinityOf(Find("EngineTest Dialog")) == 0x11);
            en.ShowWindow(wa);
            Check("A and its dialog come back", Wait(() => Is(150, Color.Magenta) && Is(750, Color.Cyan)));

            // whole program, then split back to one window
            Check("hide program: result", en.HideApp(a[0]) == HideResult.Ok);
            Check("all three invisible", Wait(() => !Is(150, Color.Magenta) && !Is(450, Color.Yellow) && !Is(750, Color.Cyan)));
            Check("its never-shown window is not touched", Find("EngineTest Helper") != IntPtr.Zero && Native.AffinityOf(Find("EngineTest Helper")) == 0);
            Check("rule saved", File.ReadAllText(set).Contains(a[0]));
            en.ShowWindow(wb);
            Thread.Sleep(900);      // two sweeps must not hide it again
            Check("B alone comes back and stays, A hidden", Is(450, Color.Yellow) && !Is(150, Color.Magenta));
            en.HideApp(a[0]); en.ShowApp(a[0]);
            Check("show program: all back", Wait(() => Is(150, Color.Magenta) && Is(450, Color.Yellow) && Is(750, Color.Cyan)));
            p.Kill(); p.WaitForExit(); File.Delete(flag);

            // remembered program: does a fresh start ever flash on the capture?
            en.HideApp(a[0]);
            Check("screen clear before counting", Wait(() => !Is(150, Color.Magenta)));
            int flashes = 0, touched = 0, starts = 40;
            for (int i = 0; i < starts; i++)
            {
                var q = Start(a[0], flag);
                int n = Watch(() => Find("EngineTest B") != IntPtr.Zero && Native.IsWindowVisible(Find("EngineTest B")), 250, Color.Magenta, 150);
                if (n > 0) { flashes++; Console.WriteLine("  start " + i + ": magenta in " + n + " samples"); }
                if (Native.AffinityOf(Find("EngineTest Helper")) != 0) touched++;
                q.Kill(); q.WaitForExit();
            }
            Check("never-shown windows of fresh starts touched: " + touched, touched == 0);
            Check("new windows of a remembered program: " + flashes + " of " + starts + " starts flashed", flashes == 0);

            // console programs: the window exists before the program has loaded anything, and must not be crashed
            int died = 0, shown = 0, consoles = 0, rounds = 24;
            for (int i = 0; i < rounds; i++)
            {
                // half in the classic console host, half in whatever terminal Windows uses
                Process q = i % 2 == 0 ? Process.Start("conhost.exe", "\"" + a[0] + "\" target \"" + flag + "\"") : Process.Start(new ProcessStartInfo(a[0], "target \"" + flag + "\"") { UseShellExecute = true });
                if (!Wait(() => Find("EngineTest B") != IntPtr.Zero)) died++;
                else if (!Wait(() => Native.AffinityOf(Find("EngineTest A")) == 0x11 && Native.AffinityOf(Find("EngineTest B")) == 0x11)) shown++;
                uint real = Native.PidOf(Find("EngineTest A"));
                for (IntPtr x = IntPtr.Zero; (x = Native2.FindWindowEx(IntPtr.Zero, x, "ConsoleWindowClass", null)) != IntPtr.Zero; )
                    if (Native.PidOf(x) == real && Native.IsWindowVisible(x)) { consoles++; if (!Wait(() => Native.AffinityOf(x) == 0x11)) shown++; }
                if (real != 0) using (var r = Process.GetProcessById((int)real)) { r.Kill(); r.WaitForExit(); }
                if (!q.HasExited) q.WaitForExit(3000);
                Wait(() => Find("EngineTest A") == IntPtr.Zero);
            }
            Check(rounds + " console starts: " + died + " crashed, " + shown + " not hidden, " + consoles + " console windows checked", died == 0 && shown == 0 && consoles > 0);
            en.ShowApp(a[0]);

            // shell surfaces
            int shell = (int)Native.PidOf(Native2.FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null));
            en.SetSystem(Engine.Notify, true);
            int seenHidden, seenOpen;
            ToastSeen(out seenHidden, out seenOpen);
            Check("real notification: hidden in " + seenHidden + " samples, open in " + seenOpen, seenHidden > 0 && seenOpen == 0);
            for (int i = 0; i < 3; i++) { en.SetSystem(Engine.Notify, false); en.SetSystem(Engine.Notify, true); }      // quick changes of mind
            en.SetSystem(Engine.Notify, false);
            ToastSeen(out seenHidden, out seenOpen);
            Func<List<IntPtr>> left = () => Surfaces(Engine.Notify).Where(h => Native.AffinityOf(h) != 0 && !before.Contains(h)).ToList();
            bool back = Wait(() => left().Count == 0);
            Check("the next one after switching off: hidden in " + seenHidden + " samples, open in " + seenOpen + ", still hidden: " + string.Join(", ", left().Select(h => h.ToString("X") + " " + Native.ClassOf(h)).ToArray()) + " (" + before.Count + " were hidden before the test)", seenOpen > 0 && back);
            Process visible = Start(a[0], flag);
            Wait(() => Is(450, Color.Yellow));
            var clock = Stopwatch.StartNew(); en.SetCoverAll(true); long took = clock.ElapsedMilliseconds;
            var open = en.Apps().Where(x => !x.Protected).SelectMany(x => x.Windows).ToList();
            Check("first cover of " + open.Count + " open windows took " + took + " ms", took < 200 && open.All(x => x.Hidden));
            for (int i = 0; i < 20; i++) { en.SetCoverAll(false); en.SetCoverAll(true); }
            Check("20 quick changes ending covered: all hidden", Wait(() => en.Apps().Where(x => !x.Protected).SelectMany(x => x.Windows).All(x => x.Hidden)));
            for (int i = 0; i < 20; i++) { en.SetCoverAll(true); en.SetCoverAll(false); }
            Check("20 quick changes ending uncovered: all back", Wait(() => en.Apps().SelectMany(x => x.Windows).All(x => !x.Hidden || !x.Ours)) && Is(150, Color.Magenta) && Is(450, Color.Yellow));
            visible.Kill(); visible.WaitForExit();
            foreach (var id in new[] { Engine.Ime, Engine.Taskbar })
            {
                en.SetSystem(id, true);
                Wait(() => Surfaces(id).All(h => Native.AffinityOf(h) == 0x11));
                var hit = Surfaces(id);
                Check(id + " hidden: " + hit.Count(h => Native.AffinityOf(h) == 0x11) + "/" + hit.Count, hit.Count > 0 && hit.All(h => Native.AffinityOf(h) == 0x11));
                en.SetSystem(id, false);
                Check(id + " restored", Wait(() => Surfaces(id).All(h => Native.AffinityOf(h) == 0)));
            }
            Check("explorer still the same process", shell == (int)Native.PidOf(Native2.FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null)));

            Check("games refused", en.HideApp(@"D:\SteamLibrary\steamapps\common\Deadlock\game\bin\win64\deadlock.exe") == HideResult.Blocked);
            Check("Steam's OBS is not treated as a game", !Guard.IsProtected(@"D:\SteamLibrary\steamapps\common\OBS Studio\bin\64bit\obs64.exe"));
            en.Stop();
            File.Delete(set);
            Console.WriteLine(failed == 0 ? "ALL PASS" : failed + " FAILED");
            return failed;
        }

        static void ToastSeen(out int hidden, out int open)
        {
            Wait(() => !Surfaces(Engine.Notify).Any(Shown), 9000);      // let the previous one go away
            Toast(); hidden = open = 0; long first = -1;
            for (var s = Stopwatch.StartNew(); s.ElapsedMilliseconds < 8000 && (first < 0 || s.ElapsedMilliseconds - first < 1000); Thread.Sleep(5))
                foreach (var h in Surfaces(Engine.Notify).Where(Shown))
                {
                    if (first < 0) first = s.ElapsedMilliseconds;
                    if (Native.AffinityOf(h) == 0x11) hidden++; else open++;
                }
        }
        static bool Shown(IntPtr h) { int cloak; Native.DwmGetWindowAttribute(h, 14, out cloak, 4); return cloak == 0 && Native.IsWindowVisible(h); }

        static void Toast()
        {
            string ps = "[void][Windows.UI.Notifications.ToastNotificationManager,Windows.UI.Notifications,ContentType=WindowsRuntime];$x=[Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent(0);[void]$x.GetElementsByTagName('text').Item(0).AppendChild($x.CreateTextNode('Claude test notification'));[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\\WindowsPowerShell\\v1.0\\powershell.exe').Show([Windows.UI.Notifications.ToastNotification]::new($x))";
            Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -Command \"" + ps + "\"") { UseShellExecute = false, CreateNoWindow = true });
        }

        static Process Start(string exe, string flag) { return Process.Start(new ProcessStartInfo(exe, "target \"" + flag + "\"") { UseShellExecute = false }); }
        static IntPtr Find(string t) { return Native2.FindWindowEx(IntPtr.Zero, IntPtr.Zero, null, t); }

        static List<IntPtr> Surfaces(string id)
        {
            var r = new List<IntPtr>(); IntPtr x = IntPtr.Zero;
            while ((x = Native2.FindWindowEx(IntPtr.Zero, x, null, null)) != IntPtr.Zero)
            {
                string c = Native.ClassOf(x), e = Path.GetFileName(Native.PathOf(Native.PidOf(x)) ?? "").ToLowerInvariant();
                if (id == Engine.Taskbar ? c == "Shell_TrayWnd" : c == "Windows.UI.Core.CoreWindow" && e == (id == Engine.Ime ? "textinputhost.exe" : "shellexperiencehost.exe")) r.Add(x);
            }
            return r;
        }

        static bool Wait(Func<bool> f, int ms = 3000) { var s = Stopwatch.StartNew(); while (s.ElapsedMilliseconds < ms) { if (f()) return true; Thread.Sleep(5); } return false; }

        // Samples the screen without pause until the window is up, then a little longer.
        static int Watch(Func<bool> up, int after, Color c, int x)
        {
            int n = 0; var s = Stopwatch.StartNew(); long t = -1;
            while (s.ElapsedMilliseconds < 5000 && (t < 0 || s.ElapsedMilliseconds - t < after)) { if (Is(x, c)) n++; if (t < 0 && up()) t = s.ElapsedMilliseconds; }
            if (t < 0) Console.WriteLine("  (window never came up)");
            return t < 0 ? 999 : n;
        }

        static readonly Bitmap bmp = new Bitmap(1, 1);
        static bool Is(int x, Color want)
        {
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(x, 200, 0, 0, new Size(1, 1));
            var c = bmp.GetPixel(0, 0);
            return Math.Abs(c.R - want.R) + Math.Abs(c.G - want.G) + Math.Abs(c.B - want.B) < 40;
        }
    }
}
