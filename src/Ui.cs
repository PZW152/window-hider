using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Text;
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

    /// <summary>What the keeper reports: everything the window shows comes from here.</summary>
    internal sealed class Snapshot
    {
        public bool Cover, NewHidden, GameCapture, Notify, Ime, Taskbar;
        public string Exposed = "", KeyCover = "", KeyWindow = "";
        public LiveState Live;
        public readonly List<AppEntry> Apps = new List<AppEntry>();

        public Snapshot(string text)
        {
            foreach (var row in text.Split(Wire.Record))
            {
                var f = row.Split(Wire.Field); int i = 1;
                Func<bool> yes = () => f[i++] == "1";
                if (f[0] == "all")
                {
                    Cover = yes(); NewHidden = yes(); Exposed = f[i++]; Live = (LiveState)int.Parse(f[i++]); GameCapture = yes();
                    KeyCover = f[i++]; KeyWindow = f[i++]; Notify = yes(); Ime = yes(); Taskbar = yes();
                }
                else if (f[0] == "app") Apps.Add(new AppEntry { Path = f[i++], Pid = uint.Parse(f[i++]), Rule = yes(), Protected = yes(), Problem = (HideResult)int.Parse(f[i++]) });
                else if (f[0] == "win") Apps[Apps.Count - 1].Windows.Add(new WinInfo { Handle = new IntPtr(long.Parse(f[i++])), Hidden = yes(), Wanted = yes(), Ours = yes(), Title = f[i++] });
            }
        }
    }

    /// <summary>The window's end of the line to the keeper. When the keeper ends, so does the window.</summary>
    internal sealed class Link
    {
        readonly StreamWriter output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        readonly ConcurrentDictionary<string, TaskCompletionSource<string>> open = new ConcurrentDictionary<string, TaskCompletionSource<string>>();
        int last;
        public event Action<string> Told;

        public Link()
        {
            var t = new Thread(() =>
            {
                string line; TaskCompletionSource<string> w;
                using (var r = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
                    while ((line = r.ReadLine()) != null)
                    {
                        int i = line.IndexOf(Wire.Record);
                        if (i < 0) continue;
                        string id = line.Substring(0, i).TrimStart('\uFEFF'), text = line.Substring(i + 1);
                        if (id == "0") { var e = Told; if (e != null) e(text); }
                        else if (open.TryRemove(id, out w)) w.TrySetResult(text);
                    }
                Environment.Exit(0);
            });
            t.IsBackground = true; t.Start();
        }

        public Task<string> Ask(string what, string arg = "", bool on = false)
        {
            string id = Interlocked.Increment(ref last).ToString();
            var w = open[id] = new TaskCompletionSource<string>();
            try { lock (output) output.WriteLine(id + Wire.Field + what + Wire.Field + Wire.Clean(arg) + Wire.Field + (on ? "1" : "0")); }
            catch (IOException) { Environment.Exit(0); }
            return w.Task;
        }
    }

    internal sealed class Ui
    {
        readonly Link link;
        Snapshot now;
        string seenState, note;      // the last report, and a message that replaces the description for a moment
        Scene scene;
        readonly Window win;
        readonly ObservableCollection<Entry> left = new ObservableCollection<Entry>(), right = new ObservableCollection<Entry>();
        readonly ConcurrentDictionary<string, ImageSource> pictures = new ConcurrentDictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        readonly DispatcherTimer timer, disarm, noteEnd;
        readonly ScreenView screen;
        readonly BitmapSource icon;
        readonly IntPtr handle;
        int refreshing, capturing;
        bool quitting, settling;
        string armed;

        T Find<T>(string n) where T : class { return (T)win.FindName(n); }

        public Ui(Link l0, Task<string> first)
        {
            link = l0;
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Ui.xaml")) win = (Window)XamlReader.Load(s);
            win.Height = Math.Min(win.Height, SystemParameters.WorkArea.Height - 24);
            var preview = Find<Border>("Preview");
            preview.Height = Math.Round(preview.Width * SystemParameters.PrimaryScreenHeight / SystemParameters.PrimaryScreenWidth);
            screen = new ScreenView(preview.Width);
            preview.Background = new ImageBrush(screen.Image) { Stretch = Stretch.Uniform };
            using (var calm = System.Drawing.Icon.ExtractAssociatedIcon(Program.ExePath)) icon = Imaging.CreateBitmapSourceFromHIcon(calm.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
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

            now = new Snapshot(first.Result);
            Find<TextBlock>("Keys").Text = (now.KeyCover == "" ? "遮住全部的快捷键被其他程序占用" : now.KeyCover + "  遮住全部") + "\n"
                + (now.KeyWindow == "" ? "藏窗口的快捷键被其他程序占用" : now.KeyWindow + "  藏起眼前的窗口");

            var l = Find<ItemsControl>("Left"); l.ItemsSource = left; l.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnRow));
            var r = Find<ItemsControl>("Right"); r.ItemsSource = right; r.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnRow));
            Find<Button>("CoverButton").Click += (s, a) => ToggleCover();
            Find<Button>("QuitButton").Click += (s, a) => { if (Confirm("quit")) { quitting = true; win.Hide(); link.Ask("quit"); } };
            Find<Button>("AdminButton").Click += (s, a) => link.Ask("admin");
            var start = Find<CheckBox>("AutoStart");
            start.IsChecked = Autostart.Get();
            OnTick(start, Autostart.Set);
            var fresh = Find<CheckBox>("NewHidden");
            fresh.IsChecked = now.NewHidden;
            OnTick(fresh, want =>
            {
                if (!want && !Confirm("new")) { Put(fresh, true); return; }
                Do("new", "", want);
            });

            win.Closing += (s, a) =>
            {
                if (quitting) return;
                a.Cancel = true; quitting = true; win.Hide();
                link.Ask("closed").ContinueWith(t => Environment.Exit(0));      // the keeper carries on alone
            };
            win.Activated += (s, a) => Pace(); win.Deactivated += (s, a) => Pace();
            // Without a taskbar button, minimizing means the same as closing: carry on from the tray.
            win.StateChanged += (s, a) => { if (win.WindowState == WindowState.Minimized) win.Close(); };
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            timer.Tick += (s, a) => { Refresh(); Capture(); };
            disarm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            disarm.Tick += (s, a) => Arm(null);
            noteEnd = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            noteEnd.Tick += (s, a) => { noteEnd.Stop(); note = null; Paint(scene); };

            // Filled before it is shown, so that it opens complete.
            Put(now, Build(now));
            if (screen.Grab()) screen.Show();
            link.Told += what => OnUi(() => { if (what == "refresh") { Refresh(); Capture(); } else { Show(); if (what == "quit") AskQuit(); } });
        }

        void OnUi(Action a) { win.Dispatcher.BeginInvoke(a); }
        void Do(string what, string arg = "", bool on = false) { link.Ask(what, arg, on).ContinueWith(t => OnUi(() => { if (t.Result != "") Say(t.Result); Refresh(); Capture(); })); }
        void Say(string text) { note = text; noteEnd.Stop(); noteEnd.Start(); Paint(scene); }
        void OnTick(CheckBox c, Action<bool> f) { c.Checked += (s, a) => { if (!settling) f(true); }; c.Unchecked += (s, a) => { if (!settling) f(false); }; }
        void Put(CheckBox c, bool v) { settling = true; c.IsChecked = v; settling = false; }

        public void Show()
        {
            win.Show();
            win.Activate();
            Pace(); Refresh(); Capture();
        }

        public void AskQuit() { Arm(null); Confirm("quit"); }

        // Behind another window it only ticks over.
        void Pace() { timer.Interval = TimeSpan.FromMilliseconds(win.IsActive ? 600 : 1500); timer.Start(); }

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
                if (now.Cover) { Say("先解除“全部遮住”"); return; }
                if (!Confirm(e.Key)) return;
            }
            bool hide = e.Lit && (!e.Bad || now.Cover);
            if (e.System != null) Do("system", e.System, hide);
            else if (e.IsSub) Do(hide ? "hide-window" : "show-window", e.Window.ToInt64().ToString());
            else Do(hide ? "hide-app" : "show-app", e.Path);
        }

        void ToggleCover() { if (!now.Cover) Cover(true); else if (Confirm("cover")) Cover(false); }

        void Cover(bool on)
        {
            Arm(null);
            Do("cover", "", on);
        }

        void PaintCover()
        {
            var c = Find<Button>("CoverButton");
            c.Content = !now.Cover ? "全部遮住" : armed == "cover" ? "再按一次解除" : "解除遮住";
            c.Tag = armed == "cover" ? "armed" : null;
        }

        // ---------- the two sides ----------

        sealed class Scene { public List<Entry> Left = new List<Entry>(), Right = new List<Entry>(); public int Hidden; public bool NeedAdmin; }

        Scene Build(Snapshot n)
        {
            var s = new Scene(); var asleep = new List<Entry>();
            bool cover = n.Cover;
            foreach (var a in n.Apps.OrderBy(x => Names.Of(x.Path), StringComparer.CurrentCultureIgnoreCase))
            {
                var look = new { Key = Names.Of(a.Path), Value = pictures.GetOrAdd(a.Path, p => Icons.For(p, a.Pid)) };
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
                        Note = a.Protected ? "不碰游戏和 Steam，以免被封号" : bad ? Wire.Explain(a.Problem) : many ? seen.Count + " 个窗口" : seen[0].Title == look.Key ? "1 个窗口" : seen[0].Title
                    });
                    if (many && !a.Protected) foreach (var w in seen) s.Left.Add(new Entry { Key = a.Path + "|" + w.Handle, Path = a.Path, Window = w.Handle, IsSub = true, Lit = true, Name = w.Title });
                }
                if (hid.Count > 0)
                {
                    s.Hidden++;
                    s.Right.Add(new Entry
                    {
                        Key = a.Path, Path = a.Path, Name = look.Key, Icon = look.Value,
                        Note = a.Rule ? "以后打开也会藏" : cover ? "遮住中" : hid.All(w => !w.Ours) ? "它自己藏的" : seen.Count > 0 ? "只藏了 " + hid.Count + " 个窗口"   : n.NewHidden ? "新打开的，先藏着" : "这次藏着"
                    });
                    if (many) foreach (var w in hid) s.Right.Add(new Entry { Key = a.Path + "|" + w.Handle, Path = a.Path, Window = w.Handle, IsSub = true, Name = w.Title });
                }
            }
            AddSystem(s, cover || n.Notify, Engine.Notify, "通知横幅", "\uEA8F", "消息弹出时的内容");
            AddSystem(s, cover || n.Ime, Engine.Ime, "输入法候选词", "\uE765", "你正在打的字");
            AddSystem(s, cover || n.Taskbar, Engine.Taskbar, "任务栏和开始菜单", "\uE90E", "打开了哪些程序、最近的文件");
            // This tool is listed as well, by what Windows reports, so that nobody has to take it on trust.
            bool self = Native.AffinityOf(handle) == Native.WDA_EXCLUDEFROMCAPTURE || (!Program.Debug && Affinity.Set(handle, true) == HideResult.Ok);
            (self || Program.Debug ? s.Right : s.Left).Add(new Entry { Key = "self", Lit = !self && !Program.Debug, Name = "窗口隐身", Icon = icon, Enabled = false, Bad = !self && !Program.Debug, Note = self || Program.Debug ? "就是这个工具，永远藏着" : "藏不起来，观众看得到" });
            s.Right.AddRange(asleep);
            foreach (var e in s.Right) e.Armed = e.Key == armed;
            return s;
        }

        static void AddSystem(Scene s, bool hidden, string id, string name, string glyph, string note)
        {
            (hidden ? s.Right : s.Left).Add(new Entry { Key = "system:" + id, System = id, Lit = !hidden, Name = name, Glyph = glyph, Note = note });
        }

        void Refresh()
        {
            if (!win.IsVisible || Interlocked.Exchange(ref refreshing, 1) == 1) return;
            link.Ask("state").ContinueWith(t =>
            {
                if (t.Result == seenState) return new KeyValuePair<Snapshot, Scene>();      // most of the time nothing has changed
                var n = new Snapshot(t.Result); var s = Build(n); seenState = t.Result;
                return new KeyValuePair<Snapshot, Scene>(n, s);
            }).ContinueWith(t =>
            {
                refreshing = 0;
                if (t.IsFaulted) { var ignored = t.Exception; return; }
                if (t.Result.Key != null) Put(t.Result.Key, t.Result.Value);
            }, CancellationToken.None, TaskContinuationOptions.None, new DispatcherScheduler(win.Dispatcher));
        }

        void Put(Snapshot n, Scene s)
        {
            now = n; scene = s;
            Sync(left, s.Left); Sync(right, s.Right);
            var fresh = Find<CheckBox>("NewHidden"); if (armed != "new" && fresh.IsChecked != n.NewHidden) Put(fresh, n.NewHidden);
            Paint(s);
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
            bool bad = now.Exposed != "" || s.Left.Any(e => e.Bad);
            head.Text = bad ? "有窗口露出来了" : now.Cover ? "全部遮住了" : s.Hidden > 0 ? "藏好了 " + s.Hidden + " 个程序" : "还没有藏任何程序";
            head.Foreground = (Brush)win.FindResource(bad ? "Alarm" : "Text");
            detail.Text = bad ? "下面红字的程序藏不起来，观众看得到。先关掉它最保险。"
                : now.Cover ? "除了游戏，观众看不到任何程序。"
                : now.Live != LiveState.Closed && now.GameCapture ? "OBS 里有“游戏采集”来源，它会绕过保护。请改用“显示器采集”。"
                : now.Live == LiveState.Live ? "OBS 正在直播，保护运作中。"
                : now.Live == LiveState.Idle ? "OBS 已打开，还没开播。" : "截图、录屏、直播和屏幕共享都看不到藏起来的窗口。";
            detail.Text = note ?? detail.Text + "\n左图是观众现在看到的画面。";
            detail.Foreground = (Brush)win.FindResource(note != null ? "Text" : "Muted");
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
}
