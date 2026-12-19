using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WindowHider
{
    /// <summary>One row on either side of the stage.</summary>
    internal sealed class Entry : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        public string Key, Path, System;
        public IntPtr Window;
        public bool Lit { get; set; }
        public bool IsSub { get; set; }
        public ImageSource Icon { get; set; }
        public string Glyph { get; set; }
        public string Name { get; set; }
        public string Note { get; set; }
        public bool Bad { get; set; }
        public bool Enabled { get; set; }
        public bool Armed { get; set; }
        public double IconOpacity { get; set; }
        public string Action { get { return Lit ? Bad ? "不藏了" : "藏起来" : Armed ? "再按一次" : "放出去"; } }
        public string Spoken { get { return (Lit ? Bad ? "不藏了：" : "藏起来：" : "放出去：") + Name; } }
        public Entry() { Enabled = true; IconOpacity = 1; }

        public void Take(Entry e)
        {
            if (Name == e.Name && Note == e.Note && Bad == e.Bad && Enabled == e.Enabled && Armed == e.Armed && IconOpacity == e.IconOpacity) return;
            Name = e.Name; Note = e.Note; Bad = e.Bad; Enabled = e.Enabled; Armed = e.Armed; IconOpacity = e.IconOpacity;
            var h = PropertyChanged; if (h != null) h(this, new PropertyChangedEventArgs(null));
        }
    }

    internal sealed class Ui
    {
        readonly Engine engine;
        readonly Window win;
        readonly ObservableCollection<Entry> left = new ObservableCollection<Entry>(), right = new ObservableCollection<Entry>();
        readonly ConcurrentDictionary<string, KeyValuePair<string, ImageSource>> looks = new ConcurrentDictionary<string, KeyValuePair<string, ImageSource>>(StringComparer.OrdinalIgnoreCase);
        readonly System.Windows.Forms.NotifyIcon tray;
        readonly System.Drawing.Icon calm, alarmed;
        readonly DispatcherTimer timer, disarm;
        readonly LiveWatch live;
        readonly ScreenView screen;
        readonly BitmapSource icon;
        readonly Osd osd = new Osd();
        readonly string keyWindow, keyCover;
        readonly IntPtr handle;
        int refreshing, capturing;
        bool quitting, toldTray, settling;
        string armed, exposed = "";
        IntPtr armedWindow;

        T Find<T>(string n) where T : class { return (T)win.FindName(n); }

        public Ui(Engine e)
        {
            engine = e;
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Ui.xaml")) win = (Window)XamlReader.Load(s);
            win.Height = Math.Min(win.Height, SystemParameters.WorkArea.Height - 24);
            var preview = Find<Border>("Preview");
            preview.Height = Math.Round(preview.Width * SystemParameters.PrimaryScreenHeight / SystemParameters.PrimaryScreenWidth);
            screen = new ScreenView(800, SystemParameters.PrimaryScreenHeight / SystemParameters.PrimaryScreenWidth);
            preview.Background = new ImageBrush(screen.Image) { Stretch = Stretch.Uniform };
            calm = System.Drawing.Icon.ExtractAssociatedIcon(Program.ExePath);
            alarmed = WithDot(calm);
            icon = Imaging.CreateBitmapSourceFromHIcon(calm.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            icon.Freeze();
            win.Icon = icon;

            handle = new WindowInteropHelper(win).EnsureHandle();
            if (!Program.Debug) Affinity.Set(handle, true);
            // Windows leaves a window out of Alt+Tab when its invisible owner is a tool window; its own title bar stays normal.
            var owner = Native.GetWindow(handle, 4);
            Native.SetWindowLongPtr(owner, -20, new IntPtr(Native.GetWindowLongPtr(owner, -20).ToInt64() & ~0x40000L | 0x80));
            int on = 1, bar = 0x29301F, text = 0xF1F6F3;     // title bar in the window's own green (0xBBGGRR)
            Native.DwmSetWindowAttribute(handle, 20, ref on, 4);
            Native.DwmSetWindowAttribute(handle, 35, ref bar, 4);
            Native.DwmSetWindowAttribute(handle, 36, ref text, 4);
            HwndSource.FromHwnd(handle).AddHook(Hook);
            Program.ChangeWindowMessageFilterEx(handle, Program.ShowMessage, 1, IntPtr.Zero);

            keyWindow = Key(1, 0x48, "H"); keyCover = Key(2, 0x42, "B");
            Find<TextBlock>("Keys").Text = (keyCover == null ? "遮住全部的快捷键被其他程序占用" : keyCover + "  遮住全部") + "\n"
                + (keyWindow == null ? "藏窗口的快捷键被其他程序占用" : keyWindow + "  藏起眼前的窗口");

            var l = Find<ItemsControl>("Left"); l.ItemsSource = left; l.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnRow));
            var r = Find<ItemsControl>("Right"); r.ItemsSource = right; r.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnRow));
            Find<Button>("CoverButton").Click += (s, a) => ToggleCover();
            Find<Button>("QuitButton").Click += (s, a) => { if (Confirm("quit")) Quit(); };
            Find<Button>("AdminButton").Click += (s, a) => { engine.SaveSession(); if (Program.Elevate()) { tray.Visible = false; Environment.Exit(0); } };
            var start = Find<CheckBox>("AutoStart");
            start.IsChecked = Autostart.Get();
            OnTick(start, Autostart.Set);
            var fresh = Find<CheckBox>("NewHidden");
            fresh.IsChecked = engine.NewHidden;
            OnTick(fresh, want =>
            {
                if (!want && !Confirm("new")) { Put(fresh, true); return; }
                Work(() => engine.SetNewHidden(want));
            });

            win.Closing += (s, a) =>
            {
                if (quitting) return;
                a.Cancel = true; win.Hide();
                if (!toldTray) { toldTray = true; Say("保护还在继续。要打开，点右下角的图标"); }
            };
            win.IsVisibleChanged += (s, a) => { Pace(); if (!win.IsVisible) Rest(); };
            win.Activated += (s, a) => Pace(); win.Deactivated += (s, a) => Pace();
            // Without a taskbar button, minimizing means the same as closing: carry on from the tray.
            win.StateChanged += (s, a) => { if (win.WindowState == WindowState.Minimized) { win.WindowState = WindowState.Normal; win.Close(); } else Pace(); };
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            timer.Tick += (s, a) => { Refresh(); Capture(); };
            disarm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            disarm.Tick += (s, a) => Arm(null);

            engine.Exposed += title => OnUi(() => Alarm(title));
            engine.SaveFailed += () => Say("设置没有存下来，请确认磁盘空间", true);
            live = new LiveWatch(engine);
            live.Started += seen => Say(live.GameCapture ? "开播了，但 OBS 用了“游戏采集”，它会绕过保护" : seen.Count == 0 ? "开播了。观众看不到任何程序" : "开播了。观众看得到：" + Names(seen), live.GameCapture, 7);
            live.Opened += a => Say("观众看得到刚打开的“" + Look(a).Key + "”" + (keyWindow == null ? "" : "。不想被看到就按 " + keyWindow), false, 5);
            live.Changed += () => OnUi(Refresh);

            var menu = new System.Windows.Forms.ContextMenuStrip();
            menu.HandleCreated += (s, a) => { if (!Program.Debug) Affinity.Set(menu.Handle, true); };
            var created = menu.Handle;      // created now, so that the menu is already hidden when it first opens
            menu.Items.Add("打开", null, (s, a) => Show());
            menu.Items.Add("全部遮住", null, (s, a) => Cover(true));
            menu.Items.Add("结束…", null, (s, a) => { Show(); Arm(null); Confirm("quit"); });
            tray = new System.Windows.Forms.NotifyIcon { Icon = calm, Text = "窗口隐身", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, a) => { if (a.Button == System.Windows.Forms.MouseButtons.Left) Show(); };
        }

        string Key(int id, uint vk, string name)
        {
            return Native.RegisterHotKey(handle, id, 0x4003, vk) ? "Ctrl+Alt+" + name : Native.RegisterHotKey(handle, id, 0x4007, vk) ? "Ctrl+Alt+Shift+" + name : null;
        }

        void OnUi(Action a) { win.Dispatcher.BeginInvoke(a); }
        void Work(Action a) { Task.Run(a).ContinueWith(t => { if (t.IsFaulted) { var ignored = t.Exception; } OnUi(() => { Refresh(); Capture(); }); }); }
        void OnTick(CheckBox c, Action<bool> f) { c.Checked += (s, a) => { if (!settling) f(true); }; c.Unchecked += (s, a) => { if (!settling) f(false); }; }
        void Put(CheckBox c, bool v) { settling = true; c.IsChecked = v; settling = false; }

        public void Show()
        {
            win.Show();
            if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
            win.Activate();
            Refresh(); Capture();
        }

        // Nothing is listed or captured while the window is closed, so games lose no frames.
        // Behind another window it only ticks over.
        void Pace() { timer.Interval = TimeSpan.FromMilliseconds(win.IsActive ? 600 : 1500); if (win.IsVisible && win.WindowState != WindowState.Minimized) timer.Start(); else timer.Stop(); }

        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr p, IntPtr min, IntPtr max);
        /// <summary>Gives the memory of the closed window back, so that games have it.</summary>
        static void Rest() { GC.Collect(); GC.WaitForPendingFinalizers(); SetProcessWorkingSetSize(new IntPtr(-1), new IntPtr(-1), new IntPtr(-1)); }

        void Quit()
        {
            quitting = true; tray.Visible = false; win.Hide();
            engine.Stop();
            Native.UnregisterHotKey(handle, 1); Native.UnregisterHotKey(handle, 2);
            Application.Current.Shutdown();
        }

        // ---------- hiding takes one step, showing always takes two ----------

        bool Confirm(string what)
        {
            if (armed == what) { Arm(null); return true; }
            Arm(what); return false;
        }

        void Arm(string what)
        {
            armed = what;
            disarm.Stop(); if (what != null) disarm.Start();
            var quit = Find<Button>("QuitButton"); quit.Tag = what == "quit" ? "armed" : null;
            quit.Content = what == "quit" ? "再按一次，观众就会全部看到" : "结束，全部放出去";
            Find<CheckBox>("NewHidden").Content = what == "new" ? "再按一次关闭，藏着的新程序会放出去" : "新打开的程序先藏起来";
            PaintCover();
            foreach (var e in right) e.Take(Copy(e, e.Key == what));
        }
        static Entry Copy(Entry e, bool arm) { return new Entry { Name = e.Name, Note = e.Note, Bad = e.Bad, Enabled = e.Enabled, IconOpacity = e.IconOpacity, Armed = arm }; }

        void OnRow(object sender, RoutedEventArgs a)
        {
            var b = a.OriginalSource as Button; var e = b == null ? null : b.DataContext as Entry;
            if (e == null || !e.Enabled) return;
            if (!e.Lit)
            {
                if (engine.CoverAll) { Say("先解除“全部遮住”"); return; }
                if (!Confirm(e.Key)) return;
            }
            if (e.Lit && e.Bad && !engine.CoverAll) { Work(() => engine.ShowApp(e.Path)); return; }
            Work(() =>
            {
                var r = HideResult.Ok;
                if (e.System != null) engine.SetSystem(e.System, e.Lit);
                else if (e.IsSub) { if (e.Lit) r = engine.HideWindow(e.Window); else engine.ShowWindow(e.Window); }
                else { if (e.Lit) r = engine.HideApp(e.Path); else engine.ShowApp(e.Path); }
                if (r != HideResult.Ok && r != HideResult.Gone) Say(Explain(r), true);
            });
        }

        void ToggleCover() { if (!engine.CoverAll) Cover(true); else if (Confirm("cover")) Cover(false); }

        void Cover(bool on)
        {
            Arm(null);
            Task.Run(() => engine.SetCoverAll(on)).ContinueWith(t =>
            {
                Say(on ? "已经全部遮住" + (keyCover == null ? "" : "。按两次 " + keyCover + " 解除") : "已解除，原本藏着的仍然藏着");
                OnUi(() => { PaintCover(); Refresh(); Capture(); });
            });
        }

        void PaintCover()
        {
            var c = Find<Button>("CoverButton");
            c.Content = !engine.CoverAll ? "全部遮住" : armed == "cover" ? "再按一次解除" : "解除遮住";
            c.Tag = armed == "cover" ? "armed" : null;
        }

        IntPtr Hook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if ((uint)msg == Program.ShowMessage) { Show(); handled = true; }
            else if (msg == 0x0312) { handled = true; if (w.ToInt32() == 2) CoverKey(); else WindowKey(w.ToInt32() == 101 && Program.Debug ? l : Native.GetForegroundWindow()); }   // 101: tests name the window
            return IntPtr.Zero;
        }

        void CoverKey()
        {
            if (!engine.CoverAll) { Cover(true); return; }
            if (Confirm("cover")) Cover(false); else Say("再按一次，观众就会看到你原本开着的程序");
        }

        void WindowKey(IntPtr h)
        {
            for (int i = 0; i < 16; i++) { IntPtr o = Native.GetWindow(h, 4); if (o == IntPtr.Zero) break; h = o; }
            if (Native.PidOf(h) == Native.PidOf(handle)) { Say("观众本来就看不到这个工具"); return; }
            string cls = Native.ClassOf(h), path = engine.KeyOf(h, cls), name = Short(Native.TitleOf(h));
            if (path == null || (Engine.IsExplorer(path) && cls != "CabinetWClass")) { Say("先点一下要藏的窗口，再按快捷键"); return; }
            bool hidden = Native.AffinityOf(h) != 0;
            if (hidden)
            {
                if (engine.CoverAll) { Say("现在是全部遮住。先解除，再放出单一窗口"); return; }
                bool again = armedWindow == h && armed == "key";
                armedWindow = h;
                if (!again) { Arm("key"); Say("再按一次，观众就会看到“" + name + "”"); return; }
                Arm(null);
            }
            Work(() =>
            {
                var a = engine.Apps().FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
                bool single = a == null || a.Windows.Count <= 1;
                if (hidden)
                {
                    if (single) engine.ShowApp(path); else engine.ShowWindow(h);
                    Say(Native.AffinityOf(h) == 0 ? "观众看得到“" + name + "”了" : "没有放出去：“" + name + "”仍然藏着");
                }
                else
                {
                    var r = single ? engine.HideApp(path) : engine.HideWindow(h);
                    if (r == HideResult.Ok) Say("藏好了：“" + name + "”"); else Say(Explain(r), true);
                }
            });
        }

        static string Explain(HideResult r)
        {
            switch (r)
            {
                case HideResult.Blocked: return "游戏不能藏：碰它可能被反作弊封号";
                case HideResult.Waiting: return "这个程序卡住了，观众还看得到。它一恢复就会藏起来";
                case HideResult.NeedAdmin: return "藏不起来，观众看得到：它用管理员身份运行";
                default: return "藏不起来，观众看得到";
            }
        }

        // ---------- messages and alarms ----------

        public void Say(string text, bool bad = false, double seconds = 2.6) { OnUi(() => osd.Say(text, bad, seconds)); }

        void Alarm(string title)
        {
            exposed = title;
            tray.Icon = title == "" ? calm : alarmed;
            tray.Text = title == "" ? "窗口隐身" : "窗口隐身：有窗口露出来了";
            osd.Hold(title == "" ? null : "观众看得到“" + Short(title) + "”，它藏不起来。请先关掉它");
            Refresh();
        }

        static string Short(string s) { return s.Length > 22 ? s.Substring(0, 22) + "…" : s; }
        string Names(List<AppEntry> l) { return string.Join("、", l.Take(4).Select(a => Look(a).Key).ToArray()) + (l.Count > 4 ? " 等 " + l.Count + " 个" : ""); }

        static System.Drawing.Icon WithDot(System.Drawing.Icon i)
        {
            using (var b = i.ToBitmap())
            {
                using (var g = System.Drawing.Graphics.FromImage(b))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    float s = b.Width;
                    g.FillEllipse(System.Drawing.Brushes.White, s * 0.44f, s * 0.44f, s * 0.56f, s * 0.56f);
                    g.FillEllipse(System.Drawing.Brushes.Red, s * 0.5f, s * 0.5f, s * 0.46f, s * 0.46f);
                }
                return System.Drawing.Icon.FromHandle(b.GetHicon());
            }
        }

        // ---------- the two sides ----------

        KeyValuePair<string, ImageSource> Look(AppEntry a)
        {
            return looks.GetOrAdd(a.Path, p =>
            {
                string name = null;
                if (Engine.IsExplorer(p)) name = "文件资源管理器";
                if (name == null) name = Icons.StoreName(p);
                if (name == null) try { name = (FileVersionInfo.GetVersionInfo(p).FileDescription ?? "").Trim(); } catch (FileNotFoundException) { }
                return new KeyValuePair<string, ImageSource>(string.IsNullOrEmpty(name) ? Path.GetFileNameWithoutExtension(p) : name, Icons.For(p, a.Pid));
            });
        }

        sealed class Scene { public List<Entry> Left = new List<Entry>(), Right = new List<Entry>(); public int Hidden; public bool NeedAdmin; }

        Scene Build()
        {
            var s = new Scene(); var asleep = new List<Entry>();
            bool cover = engine.CoverAll;
            foreach (var a in engine.Apps().OrderBy(x => Look(x).Key, StringComparer.CurrentCultureIgnoreCase))
            {
                var look = Look(a);
                var seen = a.Windows.Where(w => !w.Hidden).ToList(); var hid = a.Windows.Where(w => w.Hidden).ToList();
                bool many = a.Windows.Count > 1;
                if (a.Windows.Count == 0) { asleep.Add(new Entry { Key = a.Path, Path = a.Path, Name = look.Key, Icon = look.Value, Note = "没打开，一打开就会藏", IconOpacity = 0.45 }); continue; }
                if (seen.Count > 0)
                {
                    bool bad = a.Problem != HideResult.Ok && seen.Any(w => w.Wanted);
                    if (bad && a.Problem == HideResult.NeedAdmin) s.NeedAdmin = true;
                    s.Left.Add(new Entry
                    {
                        Key = a.Path, Path = a.Path, Lit = true, Name = look.Key, Icon = look.Value, Enabled = !a.Protected, Bad = bad,
                        Note = a.Protected ? "不碰游戏和 Steam，以免被封号" : bad ? Explain(a.Problem) : many ? seen.Count + " 个窗口" : seen[0].Title == look.Key ? "1 个窗口" : seen[0].Title
                    });
                    if (many && !a.Protected) foreach (var w in seen) s.Left.Add(new Entry { Key = a.Path + "|" + w.Handle, Path = a.Path, Window = w.Handle, IsSub = true, Lit = true, Name = w.Title });
                }
                if (hid.Count > 0)
                {
                    s.Hidden++;
                    s.Right.Add(new Entry
                    {
                        Key = a.Path, Path = a.Path, Name = look.Key, Icon = look.Value,
                        Note = a.Rule ? "以后打开也会藏" : cover ? "遮住中" : hid.All(w => !w.Ours) ? "它自己藏的" : seen.Count > 0 ? "只藏了 " + hid.Count + " 个窗口" : engine.NewHidden ? "新打开的，先藏着" : "这次藏着"
                    });
                    if (many) foreach (var w in hid) s.Right.Add(new Entry { Key = a.Path + "|" + w.Handle, Path = a.Path, Window = w.Handle, IsSub = true, Name = w.Title });
                }
            }
            AddSystem(s, cover, Engine.Notify, "通知横幅", "\uEA8F", "消息弹出时的内容");
            AddSystem(s, cover, Engine.Ime, "输入法候选词", "\uE765", "你正在打的字");
            AddSystem(s, cover, Engine.Taskbar, "任务栏和开始菜单", "\uE90E", "打开了哪些程序、最近的文件");
            // This tool is listed as well, by what Windows reports, so that nobody has to take it on trust.
            bool self = Native.AffinityOf(handle) == Native.WDA_EXCLUDEFROMCAPTURE || (!Program.Debug && Affinity.Set(handle, true) == HideResult.Ok);
            (self || Program.Debug ? s.Right : s.Left).Add(new Entry { Key = "self", Lit = !self && !Program.Debug, Name = "窗口隐身", Icon = icon, Enabled = false, Bad = !self && !Program.Debug, Note = self || Program.Debug ? "就是这个工具，永远藏着" : "藏不起来，观众看得到" });
            s.Right.AddRange(asleep);
            foreach (var e in s.Right) e.Armed = e.Key == armed;
            return s;
        }

        void AddSystem(Scene s, bool cover, string id, string name, string glyph, string note)
        {
            bool hidden = cover || engine.SystemHidden(id);
            (hidden ? s.Right : s.Left).Add(new Entry { Key = "system:" + id, System = id, Lit = !hidden, Name = name, Glyph = glyph, Note = note });
        }

        void Refresh()
        {
            if (!win.IsVisible || Interlocked.Exchange(ref refreshing, 1) == 1) return;
            Task.Run(() => Build()).ContinueWith(t =>
            {
                refreshing = 0;
                if (t.IsFaulted) { var ignored = t.Exception; return; }
                Sync(left, t.Result.Left); Sync(right, t.Result.Right);
                Paint(t.Result);
            }, CancellationToken.None, TaskContinuationOptions.None, new DispatcherScheduler(win.Dispatcher));
        }

        static void Sync(ObservableCollection<Entry> have, List<Entry> want)
        {
            for (int i = 0; i < want.Count; i++)
            {
                int at = -1;
                for (int j = i; j < have.Count; j++) if (have[j].Key == want[i].Key) { at = j; break; }
                if (at < 0) have.Insert(i, want[i]);
                else { if (at != i) have.Move(at, i); have[i].Take(want[i]); }
            }
            while (have.Count > want.Count) have.RemoveAt(have.Count - 1);
        }

        void Paint(Scene s)
        {
            var head = Find<TextBlock>("Headline"); var detail = Find<TextBlock>("Detail");
            bool bad = exposed != "" || s.Left.Any(e => e.Bad);
            head.Text = bad ? "有窗口露出来了" : engine.CoverAll ? "全部遮住了" : s.Hidden > 0 ? "藏好了 " + s.Hidden + " 个程序" : "还没有藏任何程序";
            head.Foreground = (Brush)win.FindResource(bad ? "Alarm" : "Text");
            detail.Text = bad ? "下面红字的程序藏不起来，观众看得到。先关掉它最保险。"
                : engine.CoverAll ? "除了游戏，观众看不到任何程序。"
                : live.State != LiveState.Closed && live.GameCapture ? "OBS 里有“游戏采集”来源，它会绕过保护。请改用“显示器采集”。"
                : live.State == LiveState.Live ? "OBS 正在直播，保护运作中。"
                : live.State == LiveState.Idle ? "OBS 已打开，还没开播。" : "截图、录屏、直播和屏幕共享都看不到藏起来的窗口。";
            detail.Text += "\n左图是观众现在看到的画面。";
            Find<Button>("AdminButton").Visibility = s.NeedAdmin && !IsAdmin() ? Visibility.Visible : Visibility.Collapsed;
            Find<TextBlock>("EmptyLeft").Visibility = left.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Find<TextBlock>("EmptyRight").Visibility = right.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            PaintCover();
        }

        static bool IsAdmin() { using (var i = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(i).IsInRole(WindowsBuiltInRole.Administrator); }

        void Capture()
        {
            if (!win.IsVisible || Interlocked.Exchange(ref capturing, 1) == 1) return;
            Task.Run(() => screen.Grab()).ContinueWith(t =>
            {
                capturing = 0;
                if (t.IsFaulted) { var ignored = t.Exception; return; }
                if (t.Result) screen.Show();
            }, CancellationToken.None, TaskContinuationOptions.None, new DispatcherScheduler(win.Dispatcher));
        }

        sealed class DispatcherScheduler : TaskScheduler
        {
            readonly Dispatcher d;
            public DispatcherScheduler(Dispatcher x) { d = x; }
            protected override void QueueTask(Task t) { d.BeginInvoke(new Action(() => TryExecuteTask(t))); }
            protected override bool TryExecuteTaskInline(Task t, bool queued) { return d.CheckAccess() && TryExecuteTask(t); }
            protected override IEnumerable<Task> GetScheduledTasks() { return null; }
        }
    }

    internal enum LiveState { Closed, Idle, Live }

    /// <summary>Knows whether OBS is streaming by reading the log OBS writes. It never touches OBS itself.</summary>
    internal sealed class LiveWatch
    {
        readonly Engine engine; readonly Timer timer;
        string log; long at; bool on; int busy;
        HashSet<string> known;
        public LiveState State { get; private set; }
        public bool GameCapture { get; private set; }   // the one OBS source that does not respect hidden windows
        string scenes; DateTime scenesAt;
        public event Action Changed;
        public event Action<List<AppEntry>> Started;    // programs the audience can see at that moment
        public event Action<AppEntry> Opened;           // a program that became visible while live

        public LiveWatch(Engine e) { engine = e; timer = new Timer(_ => Tick(), null, 500, 1500); }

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
                known.IntersectWith(seen.Select(a => a.Path));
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
                if (name == null && File.Exists(p)) name = File.ReadAllLines(p).Where(x => x.StartsWith("SceneCollectionFile=")).Select(x => x.Substring(20).Trim()).FirstOrDefault();
            }
            if (string.IsNullOrEmpty(name)) return;
            string f = Path.Combine(root, "basic", "scenes", name.EndsWith(".json") ? name : name + ".json");
            if (!File.Exists(f)) return;
            var at = File.GetLastWriteTimeUtc(f);
            if (f == scenes && at == scenesAt) return;
            GameCapture = System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), "\"id\"\\s*:\\s*\"game_capture\"");
            scenes = f; scenesAt = at;
        }

        LiveState Read()
        {
            var ps = Process.GetProcessesByName("obs64"); bool open = ps.Length > 0; foreach (var p in ps) p.Dispose();
            if (!open && !Program.Debug) { log = null; return LiveState.Closed; }
            var dir = new DirectoryInfo(Program.ObsLogs);
            var f = dir.Exists ? dir.GetFiles("*.txt").OrderByDescending(x => x.Name).FirstOrDefault() : null;
            if (f == null) return LiveState.Idle;
            if (f.FullName != log) { log = f.FullName; at = 0; on = false; }
            using (var s = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (s.Length < at) { at = 0; on = false; }
                s.Seek(at, SeekOrigin.Begin);
                var b = new byte[s.Length - at]; int n = 0, got;
                while (n < b.Length && (got = s.Read(b, n, b.Length - n)) > 0) n += got;
                int end = Array.LastIndexOf(b, (byte)'\n', Math.Max(0, n - 1), n);      // whole lines only
                if (end >= 0)
                {
                    foreach (var line in System.Text.Encoding.UTF8.GetString(b, 0, end).Split('\n'))
                        if (line.Contains("==== Streaming Start")) on = true; else if (line.Contains("==== Streaming Stop")) on = false;
                    at += end + 1;
                }
            }
            return on ? LiveState.Live : LiveState.Idle;
        }
    }

    /// <summary>Short on-screen message that only the user sees. An alarm stays until it is solved.</summary>
    internal sealed class Osd
    {
        readonly Window w; readonly TextBlock text; readonly Border box; readonly DispatcherTimer t;
        string held;
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);

        public Osd()
        {
            text = new TextBlock { Foreground = Brushes.White, FontSize = 18, FontWeight = FontWeights.Bold, FontFamily = new FontFamily("Noto Sans SC, Microsoft YaHei UI, Segoe UI"), TextWrapping = TextWrapping.Wrap, MaxWidth = 720 };
            box = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(24, 14, 24, 14), Child = text };
            w = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false, ShowActivated = false,
                SizeToContent = SizeToContent.WidthAndHeight, IsHitTestVisible = false, Title = "窗口隐身提示", Content = box
            };
            IntPtr h = new WindowInteropHelper(w).EnsureHandle();
            SetWindowLongPtr(h, -20, new IntPtr(Native.GetWindowLongPtr(h, -20).ToInt64() | 0x08000000 | 0x80 | 0x20));    // no focus, no taskbar, clicks pass through
            if (!Program.Debug) Affinity.Set(h, true);
            t = new DispatcherTimer();
            t.Tick += (s, e) => { t.Stop(); if (held != null) Put(held, true); else w.Hide(); };
        }

        public void Say(string s, bool bad, double seconds)
        {
            Put(s, bad);
            t.Stop(); t.Interval = TimeSpan.FromSeconds(seconds); t.Start();
        }

        public void Hold(string s)
        {
            held = s;
            if (s != null) { t.Stop(); Put(s, true); } else if (!t.IsEnabled) w.Hide();
        }

        void Put(string s, bool bad)
        {
            text.Text = s;
            box.Background = new SolidColorBrush(bad ? Color.FromRgb(0xA8, 0x2A, 0x1C) : Color.FromRgb(0x14, 0x20, 0x1A));
            w.Show(); w.UpdateLayout();
            var a = SystemParameters.WorkArea;
            w.Left = a.Left + (a.Width - w.ActualWidth) / 2; w.Top = a.Bottom - w.ActualHeight - 56;
        }
    }
}
