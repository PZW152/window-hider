using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindowHider
{
    /// <summary>
    /// The part that stays: protection, hotkeys, tray icon and messages. It never loads WPF, which is what keeps it small.
    /// The window is a separate process that asks for what it shows and goes away completely when closed.
    /// </summary>
    internal sealed class Keeper : NativeWindow
    {
        readonly Engine engine;
        readonly LiveWatch live;
        readonly Osd osd = new Osd();
        readonly NotifyIcon tray;
        readonly Icon calm, alarmed;
        readonly System.Windows.Forms.Timer disarm = new System.Windows.Forms.Timer { Interval = 3000 };
        readonly string keyWindow, keyCover;
        readonly object sending = new object();
        Process window; StreamWriter toWindow;
        string armed, exposed = "";
        IntPtr armedWindow;
        bool toldTray, toldCover;

        public Keeper(Engine e)
        {
            engine = e;
            CreateHandle(new CreateParams { Caption = "WindowHider.Keeper", Style = unchecked((int)0x80000000) });
            Program.ChangeWindowMessageFilterEx(Handle, Program.ShowMessage, 1, IntPtr.Zero);
            keyWindow = Key(1, 0x48, "H"); keyCover = Key(2, 0x42, "B");
            disarm.Tick += (s, a) => Arm(null);

            engine.Exposed += title => OnUi(() => Alarm(title));
            engine.SaveFailed += () => Say("设置没有存下来，请确认磁盘空间", true, 6);
            live = new LiveWatch(engine);
            live.Started += seen => Say(live.GameCapture ? "开播了，但 OBS 用了“游戏采集”，它会绕过保护" : seen.Count == 0 ? "开播了。观众看不到任何程序" : "开播了。观众看得到：" + List(seen), live.GameCapture, seen.Count == 0 && !live.GameCapture ? 3 : 6);
            live.Opened += a => Say("观众看得到“" + Names.Of(a.Path) + "”" + (keyWindow == null ? "" : "，按 " + keyWindow + " 藏起来"), false, 4);
            live.Changed += Poke;

            calm = Icon.ExtractAssociatedIcon(Program.ExePath);
            alarmed = WithDot(calm);
            var menu = new ContextMenuStrip();
            menu.HandleCreated += (s, a) => { if (!Program.Debug) Affinity.Set(menu.Handle, true); };
            var created = menu.Handle;      // created now, so that the menu is already hidden when it first opens
            menu.Items.Add("打开", null, (s, a) => Open(false));
            menu.Items.Add("全部遮住", null, (s, a) => Cover(true));
            menu.Items.Add("结束…", null, (s, a) => Open(true));
            tray = new NotifyIcon { Icon = calm, Text = "窗口隐身", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, a) => { if (a.Button == MouseButtons.Left) Open(false); };
        }

        string Key(int id, uint vk, string name)
        {
            return Native.RegisterHotKey(Handle, id, 0x4003, vk) ? "Ctrl+Alt+" + name : Native.RegisterHotKey(Handle, id, 0x4007, vk) ? "Ctrl+Alt+Shift+" + name : null;
        }

        void OnUi(Action a) { osd.BeginInvoke(a); }

        protected override void WndProc(ref Message m)
        {
            if ((uint)m.Msg == Program.ShowMessage) Open(false);
            else if (m.Msg == 0x0312)
            {
                int id = m.WParam.ToInt32();
                if (id == 2) CoverKey(); else WindowKey(id == 101 && Program.Debug ? m.LParam : Native.GetForegroundWindow());    // 101: tests name the window
            }
            else base.WndProc(ref m);
        }

        // ---------- the window: a child process, reachable only through its own input and output ----------

        public void Open(bool wantsToQuit)
        {
            if (window != null && !window.HasExited)
            {
                Program.AllowSetForegroundWindow(window.Id);
                Send("0", wantsToQuit ? "quit" : "show");
                return;
            }
            var p = Process.Start(new ProcessStartInfo(Program.ExePath, "--window" + (wantsToQuit ? " --ask-quit" : "") + (Program.Debug ? " --debug" : ""))
                { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 });
            Program.AllowSetForegroundWindow(p.Id);
            lock (sending) toWindow = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            window = p;
            var t = new Thread(() => Listen(p), 256 * 1024) { IsBackground = true };
            t.Start();
        }

        void Listen(Process p)
        {
            string line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                var part = line.Split(Wire.Field);
                if (part.Length < 2) continue;
                Task.Run(() => Send(part[0], Answer(part)));
            }
            OnUi(() => { if (window == p) { window = null; lock (sending) toWindow = null; } p.Dispose(); Native.Trim(); });
        }

        void Send(string id, string text)
        {
            lock (sending)
                if (toWindow != null) try { toWindow.WriteLine(id + Wire.Record + text); } catch (IOException) { } catch (ObjectDisposedException) { }
        }

        void Poke() { Send("0", "refresh"); }

        /// <summary>The answer to a command is what the window should say about it; nothing pops up while the window is there to say it.</summary>
        string Answer(string[] a)
        {
            string arg = a.Length > 2 ? a[2] : ""; bool on = a.Length > 3 && a[3] == "1";
            switch (a[1])
            {
                case "state": return State();
                case "hide-app": return Problem(engine.HideApp(arg));
                case "show-app": engine.ShowApp(arg); break;
                case "hide-window": return Problem(engine.HideWindow(new IntPtr(long.Parse(arg))));
                case "show-window": engine.ShowWindow(new IntPtr(long.Parse(arg))); break;
                case "system": engine.SetSystem(arg, on); break;
                case "new": engine.SetNewHidden(on); break;
                case "cover": engine.SetCoverAll(on); break;
                case "closed": if (engine.FirstRun && !toldTray) { toldTray = true; Say("保护还在继续。要打开，点右下角的图标", false, 4); } break;
                case "admin": OnUi(() => { engine.SaveSession(); if (Program.Elevate()) { tray.Visible = false; Environment.Exit(0); } }); break;
                case "quit": OnUi(Quit); break;
            }
            return "";
        }

        string State()
        {
            var b = new StringBuilder();
            Wire.Row(b, "all", engine.CoverAll, engine.NewHidden, exposed, (int)live.State, live.GameCapture, keyCover, keyWindow,
                engine.SystemHidden(Engine.Notify), engine.SystemHidden(Engine.Ime), engine.SystemHidden(Engine.Taskbar));
            foreach (var a in engine.Apps())
            {
                Wire.Row(b, "app", a.Path, a.Pid, a.Rule, a.Protected, (int)a.Problem);
                foreach (var w in a.Windows) Wire.Row(b, "win", w.Handle.ToInt64(), w.Hidden, w.Wanted, w.Ours, w.Title);
            }
            return b.ToString();
        }

        void Quit()
        {
            tray.Visible = false;
            engine.Stop();
            Application.Exit();
        }

        // ---------- hotkeys: hiding takes one step, showing always takes two ----------

        void Arm(string what) { armed = what; disarm.Stop(); if (what != null) disarm.Start(); }

        void CoverKey()
        {
            if (!engine.CoverAll) { Cover(true); return; }
            if (armed == "cover") { Arm(null); Cover(false); }
            else { Arm("cover"); Say("再按一次，解除全部遮住", false, 3); }
        }

        void Cover(bool on) { Task.Run(() => { engine.SetCoverAll(on); SayCover(on); Poke(); }); }
        void SayCover(bool on)
        {
            bool explain = on && !toldCover && keyCover != null;      // how to undo it is said once, not every time
            if (on) toldCover = true;
            Say(!on ? "已解除全部遮住" : explain ? "已全部遮住，按两次 " + keyCover + " 解除" : "已全部遮住", false, explain ? 3 : 1.5);
        }

        void WindowKey(IntPtr h)
        {
            for (int i = 0; i < 16; i++) { IntPtr o = Native.GetWindow(h, 4); if (o == IntPtr.Zero) break; h = o; }
            string cls = Native.ClassOf(h), path = engine.KeyOf(h, cls), name = Short(Native.TitleOf(h));
            if (string.Equals(path, Program.ExePath, StringComparison.OrdinalIgnoreCase)) { Say("观众本来就看不到这个工具"); return; }
            if (path == null || (Engine.IsExplorer(path) && cls != "CabinetWClass")) { Say("先点一下要藏的窗口，再按快捷键"); return; }
            bool hidden = Native.AffinityOf(h) != 0;
            if (hidden)
            {
                if (engine.CoverAll) { Say("现在是全部遮住。先解除，再放出单一窗口"); return; }
                bool again = armedWindow == h && armed == "key";
                armedWindow = h;
                if (!again) { Arm("key"); Say("再按一次，放出“" + name + "”", false, 3); return; }
                Arm(null);
            }
            Task.Run(() =>
            {
                var a = engine.Apps().FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
                bool single = a == null || a.Windows.Count <= 1;
                if (hidden)
                {
                    if (single) engine.ShowApp(path); else engine.ShowWindow(h);
                    if (Native.AffinityOf(h) == 0) Say("已放出“" + name + "”"); else Say("没有放出去，“" + name + "”仍然藏着", false, 3);
                }
                else
                {
                    var r = single ? engine.HideApp(path) : engine.HideWindow(h);
                    if (r == HideResult.Ok) Say("已藏“" + name + "”"); else Say(Problem(r), true, 5);
                }
                Poke();
            });
        }

        // ---------- messages and alarms ----------

        public void Say(string text, bool bad = false, double seconds = 1.5) { OnUi(() => osd.Say(text, bad, seconds)); }
        static string Problem(HideResult r) { return r == HideResult.Ok || r == HideResult.Gone ? "" : Wire.Explain(r); }

        void Alarm(string title)
        {
            exposed = title;
            tray.Icon = title == "" ? calm : alarmed;
            tray.Text = title == "" ? "窗口隐身" : "窗口隐身：有窗口露出来了";
            osd.Hold(title == "" ? null : "观众看得到“" + Short(title) + "”，它藏不起来。请先关掉它");
            Poke();
        }

        static string Short(string s) { return s.Length > 22 ? s.Substring(0, 22) + "…" : s; }
        static string List(List<AppEntry> l) { return string.Join("、", l.Take(4).Select(a => Names.Of(a.Path)).ToArray()) + (l.Count > 4 ? " 等 " + l.Count + " 个" : ""); }

        static Icon WithDot(Icon i)
        {
            using (var b = i.ToBitmap())
            {
                using (var g = Graphics.FromImage(b))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float s = b.Width;
                    g.FillEllipse(Brushes.White, s * 0.44f, s * 0.44f, s * 0.56f, s * 0.56f);
                    g.FillEllipse(Brushes.Red, s * 0.5f, s * 0.5f, s * 0.46f, s * 0.46f);
                }
                return Icon.FromHandle(b.GetHicon());
            }
        }
    }

    /// <summary>What the two processes say to each other: one line per message, rows of fields inside it.</summary>
    internal static class Wire
    {
        public const char Field = '\x1F', Record = '\x1E';

        public static void Row(StringBuilder b, params object[] fields)
        {
            if (b.Length > 0) b.Append(Record);
            for (int i = 0; i < fields.Length; i++)
            {
                if (i > 0) b.Append(Field);
                object f = fields[i];
                if (f is bool) b.Append((bool)f ? '1' : '0'); else if (f != null) b.Append(Clean(f.ToString()));
            }
        }

        /// <summary>A window title is foreign text: it must not be able to end a line or start a field.</summary>
        public static string Clean(string s)
        {
            if (!s.Any(char.IsControl)) return s;
            return new string(s.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        }

        public static string Explain(HideResult r)
        {
            switch (r)
            {
                case HideResult.Blocked: return "游戏不能藏：碰它可能被反作弊封号";
                case HideResult.Waiting: return "这个程序卡住了，观众还看得到。它一恢复就会藏起来";
                case HideResult.NeedAdmin: return "藏不起来，观众看得到：它用管理员身份运行";
                default: return "藏不起来，观众看得到";
            }
        }
    }

    internal enum LiveState { Closed, Idle, Live }

    /// <summary>Knows whether OBS is streaming by reading the log OBS writes. It never touches OBS itself.</summary>
    internal sealed class LiveWatch
    {
        readonly Engine engine; readonly System.Threading.Timer timer;
        Process obs; int rest;
        string log; long at; bool on; int busy;
        HashSet<string> known;
        string scenes; DateTime scenesAt;
        public LiveState State { get; private set; }
        public bool GameCapture { get; private set; }   // the one OBS source that does not respect hidden windows
        public event Action Changed;
        public event Action<List<AppEntry>> Started;    // programs the audience can see at that moment
        public event Action<AppEntry> Opened;           // a program that became visible while live

        public LiveWatch(Engine e) { engine = e; timer = new System.Threading.Timer(_ => Tick(), null, 500, 1500); }

        void Tick()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try
            {
                var now = Read();
                if (now != LiveState.Closed) CheckSources();
                if (now != State)
                {
                    State = now;
                    if (Changed != null) Changed();
                    known = null;
                }
                if (State != LiveState.Live) return;
                var seen = engine.Apps().Where(a => a.Windows.Any(w => !w.Hidden)).ToList();
                if (known == null) { known = new HashSet<string>(seen.Select(a => a.Path)); Started(seen); return; }
                foreach (var a in seen) if (known.Add(a.Path) && !a.Protected && !a.Windows.Any(w => w.Wanted)) Opened(a);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally { Interlocked.Exchange(ref busy, 0); }
        }

        void CheckSources()
        {
            string root = Path.GetDirectoryName(Program.ObsLogs), name = null;
            foreach (var ini in new[] { "user.ini", "global.ini" })
            {
                string p = Path.Combine(root, ini);
                if (name == null && File.Exists(p)) name = File.ReadLines(p).Where(x => x.StartsWith("SceneCollectionFile=")).Select(x => x.Substring(20).Trim()).FirstOrDefault();
            }
            if (string.IsNullOrEmpty(name)) return;
            string f = Path.Combine(root, "basic", "scenes", name.EndsWith(".json") ? name : name + ".json");
            if (!File.Exists(f)) return;
            var changed = File.GetLastWriteTimeUtc(f);
            if (f == scenes && changed == scenesAt) return;
            GameCapture = Regex.IsMatch(File.ReadAllText(f), "\"id\"\\s*:\\s*\"game_capture\"");
            scenes = f; scenesAt = changed;
        }

        /// <summary>Listing every process is the costly part, so it is done only while OBS is closed, and not on every tick.</summary>
        bool ObsOpen()
        {
            if (obs != null)
            {
                if (Native.WaitForSingleObject(obs.Handle, 0) != 0) return true;
                obs.Dispose(); obs = null; rest = 0;
            }
            if (rest-- > 0) return false;
            rest = 2;
            foreach (var p in Process.GetProcessesByName("obs64"))
            {
                if (obs == null) try { var h = p.Handle; obs = p; continue; } catch (System.ComponentModel.Win32Exception) { } catch (InvalidOperationException) { }
                p.Dispose();
            }
            log = null;
            return obs != null;
        }

        LiveState Read()
        {
            if (!Program.Debug && !ObsOpen()) { log = null; return LiveState.Closed; }
            if (log == null)        // OBS starts a new log each time it opens
            {
                var dir = new DirectoryInfo(Program.ObsLogs);
                var f = dir.Exists ? dir.GetFiles("*.txt").OrderByDescending(x => x.Name).FirstOrDefault() : null;
                if (f == null) return LiveState.Idle;
                if (obs != null && f.LastWriteTime < obs.StartTime) return LiveState.Idle;      // the new one is not there yet
                log = f.FullName; at = 0; on = false;
            }
            using (var s = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (s.Length < at) { at = 0; on = false; }
                if (s.Length == at) return on ? LiveState.Live : LiveState.Idle;
                s.Seek(at, SeekOrigin.Begin);
                var b = new byte[s.Length - at]; int n = 0, got;
                while (n < b.Length && (got = s.Read(b, n, b.Length - n)) > 0) n += got;
                int end = Array.LastIndexOf(b, (byte)'\n', Math.Max(0, n - 1), n);      // whole lines only
                if (end >= 0)
                {
                    foreach (var line in Encoding.UTF8.GetString(b, 0, end).Split('\n'))
                        if (line.Contains("==== Streaming Start")) on = true; else if (line.Contains("==== Streaming Stop")) on = false;
                    at += end + 1;
                }
            }
            return on ? LiveState.Live : LiveState.Idle;
        }
    }

    /// <summary>
    /// Small translucent message in the corner that only the user sees. It fades, never takes the focus and lets clicks through.
    /// An alarm is shown in full for a moment, then stays as a short red label until it is solved.
    /// </summary>
    internal sealed class Osd : Form
    {
        [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
        const TextFormatFlags Flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        static readonly Color Calm = Color.FromArgb(0x14, 0x20, 0x1A), Alarm = Color.FromArgb(0xA8, 0x2A, 0x1C), Gold = Color.FromArgb(0xF0, 0xC0, 0x4F);
        readonly System.Windows.Forms.Timer stay = new System.Windows.Forms.Timer(), fade = new System.Windows.Forms.Timer { Interval = 15 };
        readonly Font font; readonly float scale;
        string text = "", held;
        int alpha, goal;

        public Osd()
        {
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; Text = "窗口隐身提示";
            DoubleBuffered = true; ForeColor = Color.White;
            foreach (var name in new[] { "Noto Sans SC", "Microsoft YaHei UI", "Segoe UI" })
            {
                font = new Font(name, 13 * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                if (font.Name == name) break;
            }
            stay.Tick += (s, e) => { stay.Stop(); if (held != null) Put("有窗口露出来了", true); else FadeTo(0); };
            fade.Tick += (s, e) =>
            {
                alpha += Math.Max(-24, Math.Min(40, goal - alpha));
                SetLayeredWindowAttributes(Handle, 0, (byte)alpha, 2);
                if (alpha == goal) { fade.Stop(); if (goal == 0) Hide(); }
            };
            CreateHandle();
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get { var p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x80000 | 0x80 | 0x20 | 0x8; return p; }    // no focus, no taskbar, clicks pass through, on top
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2;
            SetLayeredWindowAttributes(Handle, 0, (byte)alpha, 2);
            Native.DwmSetWindowAttribute(Handle, 33, ref round, 4);
            if (!Program.Debug) Affinity.Set(Handle, true);
        }

        int Px(double n) { return (int)Math.Round(n * scale); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(BackColor == Alarm ? Color.White : Gold)) e.Graphics.FillEllipse(b, Px(12), Px(8) + (font.Height - Px(6)) / 2, Px(6), Px(6));
            TextRenderer.DrawText(e.Graphics, text, font, new Rectangle(Px(26), Px(8), ClientSize.Width - Px(38), ClientSize.Height - Px(16)), ForeColor, Flags);
        }

        public void Say(string s, bool bad, double seconds)
        {
            Put(s, bad);
            stay.Stop(); stay.Interval = (int)(seconds * 1000); stay.Start();
        }

        public void Hold(string s)
        {
            held = s;
            if (s != null) Say(s, true, 6); else { stay.Stop(); FadeTo(0); }
        }

        void Put(string s, bool bad)
        {
            text = s;
            BackColor = bad ? Alarm : Calm;
            var n = TextRenderer.MeasureText(s, font, new Size(Px(340), 0), Flags);
            int w = n.Width + Px(38) + 2, h = n.Height + Px(16);
            var a = Screen.PrimaryScreen.WorkingArea;
            Bounds = new Rectangle(a.Right - w - Px(14), a.Bottom - h - Px(14), w, h);
            Invalidate();
            if (!Visible) Show();
            FadeTo(bad ? 235 : 200);
        }

        void FadeTo(int x) { goal = x; if (alpha != goal) fade.Start(); }
    }
}
