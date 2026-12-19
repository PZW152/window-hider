using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WindowHider
{
    internal sealed class WinInfo
    {
        public IntPtr Handle;
        public string Title;
        public bool Hidden;     // what Windows reports, not what was asked for
        public bool Wanted;
        public bool Ours;
    }

    internal sealed class AppEntry
    {
        public string Path;
        public uint Pid;
        public bool Rule, Protected;
        public HideResult Problem;
        public List<WinInfo> Windows = new List<WinInfo>();
    }

    /// <summary>Remembers what must be hidden and keeps it hidden, including windows that open later.</summary>
    internal sealed class Engine
    {
        public const string Notify = "notify", Ime = "ime", Taskbar = "taskbar";

        readonly string file, sessionFile;
        readonly object gate = new object(), sessionGate = new object();
        readonly HashSet<string> rules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // always hidden
        readonly HashSet<string> allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // visible although new programs start hidden
        readonly HashSet<string> system = new HashSet<string>();
        readonly ConcurrentDictionary<IntPtr, bool> pins = new ConcurrentDictionary<IntPtr, bool>();   // single windows
        readonly ConcurrentDictionary<IntPtr, bool> ours = new ConcurrentDictionary<IntPtr, bool>();   // everything this tool hid
        readonly ConcurrentDictionary<string, HideResult> problems = new ConcurrentDictionary<string, HideResult>(StringComparer.OrdinalIgnoreCase);
        readonly ConcurrentDictionary<uint, string> paths = new ConcurrentDictionary<uint, string>();
        readonly Dictionary<IntPtr, int> misses = new Dictionary<IntPtr, int>();
        Native.WinEventProc hookProc;
        Timer timer;
        int sweeping, ticks;
        volatile bool active, newHidden, coverAll, stopped, changed;
        string exposed = "", sessionText;

        /// <summary>Raised when a window that should be hidden can be seen; the text is its title, empty once solved.</summary>
        public event Action<string> Exposed;
        public event Action SaveFailed;
        public bool Recovered { get; private set; }
        public bool FirstRun { get; private set; }

        static readonly string Self = Assembly.GetExecutingAssembly().Location;
        static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
        static readonly HashSet<string> ExplorerOwn = new HashSet<string> { "CabinetWClass", "#32770", "OperationStatusWindow", "#32768" };
        static readonly HashSet<string> TaskbarClasses = new HashSet<string> {
            "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "XamlExplorerHostIslandWindow", "TaskListThumbnailWnd",
            "TopLevelWindowForOverflowXamlIsland", "tooltips_class32", "Xaml_WindowedPopupClass" };
        // Parts of Windows itself, each covered by one of the three system entries and never listed as a program.
        static readonly Dictionary<string, string> ShellParts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            { "ShellExperienceHost.exe", Notify }, { "TextInputHost.exe", Ime }, { "ChsIME.exe", Ime }, { "ChtIME.exe", Ime },
            { "SearchHost.exe", Taskbar }, { "StartMenuExperienceHost.exe", Taskbar }, { "ShellHost.exe", Taskbar }, { "LockApp.exe", "" } };

        // Blank helper windows of the Windows shell. They show nothing, and some builds draw them by mistake, so they are left alone.
        static readonly HashSet<string> Background = new HashSet<string> { "CrossDeviceResumeWindowClass", "ShellHost_BroadcastMessageListener", "WorkerW" };

        public Engine(string settingsFile)
        {
            file = settingsFile;
            sessionFile = settingsFile + ".session";
            Directory.CreateDirectory(Path.GetDirectoryName(settingsFile));
            Load();
            LoadSession();
        }

        public void Start()
        {
            ThreadPool.SetMinThreads(8, 8);
            foreach (var t in new[] { typeof(Affinity), typeof(Engine), typeof(Guard) })   // compile now, not while the first window opens
                foreach (var m in t.GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                    if (!m.IsAbstract && !m.ContainsGenericParameters) System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(m.MethodHandle);
            Update();
            var hooks = new Thread(() =>
            {
                hookProc = OnEvent;
                foreach (uint ev in new uint[] { 0x8000, 0x8002, 0x8018 })   // create, show, uncloak
                    Native.SetWinEventHook(ev, ev, IntPtr.Zero, hookProc, 0, 0, 2);
                System.Windows.Forms.Application.Run();
            });
            hooks.IsBackground = true;
            hooks.Priority = ThreadPriority.AboveNormal;
            hooks.SetApartmentState(ApartmentState.STA);
            hooks.Start();
            timer = new Timer(_ => Sweep(), null, 0, 400);
        }

        // ---------- what should be hidden ----------

        void OnEvent(IntPtr hook, uint ev, IntPtr h, int obj, int child, uint thread, uint time)
        {
            if (!active || obj != 0 || child != 0 || h == IntPtr.Zero) return;
            if (Native.GetAncestor(h, 2) != h) return;              // top-level only
            if (!Wanted(h)) return;
            ThreadPool.UnsafeQueueUserWorkItem(_ => Apply(h), null);
        }

        bool Wanted(IntPtr h)
        {
            if (stopped) return false;
            string cls = Native.ClassOf(h);
            if (cls == "IME" || cls == "MSCTFIME UI" || cls == "PseudoConsoleWindow") return false;     // never drawn
            if (Background.Contains(cls)) return false;
            string path = KeyOf(h, cls);
            if (path == null || Same(path, Self) || Guard.IsProtected(path)) return false;
            string part;
            lock (gate)
            {
                if (ShellParts.TryGetValue(Path.GetFileName(path), out part)) return part != "" && (coverAll || system.Contains(part));
                if (IsExplorer(path))
                {
                    if (TaskbarClasses.Contains(cls)) return coverAll || system.Contains(Taskbar);
                    if (!ExplorerOwn.Contains(cls)) return false;
                }
                if (rules.Contains(path)) return true;
            }
            if (pins.Count > 0 && BelongsToPin(h)) return true;
            if (!coverAll && !newHidden) return false;
            // The two broad modes reach programs the user never named, so they keep out of Windows' own
            // background windows and of everything that Windows has recorded as a game.
            if (path.StartsWith(WinDir, StringComparison.OrdinalIgnoreCase) && !IsMain(h)) return false;
            if (Guard.IsKnownGame(path)) return false;
            if (coverAll) return true;
            lock (gate) return !allow.Contains(path);
        }

        // Dialogs, menus and tooltips that a hidden window opens are hidden with it.
        bool BelongsToPin(IntPtr h)
        {
            IntPtr w = h;
            for (int i = 0; i < 16 && w != IntPtr.Zero; i++, w = Native.GetWindow(w, 4))
                if (pins.ContainsKey(w)) return true;
            long style = Native.GetWindowLongPtr(h, -16).ToInt64();
            bool popup = (style & 0x80000000L) != 0 && (style & 0xC00000L) != 0xC00000L;
            if (!popup) return false;
            uint pid, tid = Native.GetWindowThreadProcessId(h, out pid);
            foreach (var p in pins.Keys) { uint q; if (Native.GetWindowThreadProcessId(p, out q) == tid && tid != 0) return true; }
            return false;
        }

        HideResult Apply(IntPtr h) { lock (Affinity.Turn(h)) return ApplyNow(h); }

        HideResult ApplyNow(IntPtr h)
        {
            if (!Wanted(h)) return HideResult.Gone;
            if (ours.TryAdd(h, true)) changed = true;
            var r = Affinity.Set(h, true);
            HideResult old;
            if (r != HideResult.Gone && !Wanted(h)) { ours[h] = true; ReleaseOne(h); return HideResult.Gone; }     // the user changed their mind meanwhile
            if (r == HideResult.Gone) { Forget(h); return r; }
            string key = KeyOf(h, Native.ClassOf(h));
            if (key != null && Native.IsWindowVisible(h))
            {
                if (r != HideResult.Ok) problems[key] = r; else problems.TryRemove(key, out old);
            }
            return r;
        }

        /// <summary>Shows every given window that nothing asks to hide any more.</summary>
        void Release(IEnumerable<IntPtr> windows)
        {
            var all = windows.Distinct().ToLookup(h => Urgency(h) == 2);
            Parallel.ForEach(all[false].ToList(), h => ReleaseOne(h));
            var rest = all[true].ToList();      // as in ApplyAll: never wait for frozen programs
            if (rest.Count > 0) Task.Run(() => Parallel.ForEach(rest, h => ReleaseOne(h)));
        }

        void ReleaseOne(IntPtr h)
        {
            lock (Affinity.Turn(h))
            {
                if (Wanted(h)) return;
                var r = Affinity.Set(h, false);
                // Until it is certain, the window stays on the list and the next check tries again.
                if (r == HideResult.Ok || r == HideResult.Gone) Forget(h);
            }
        }

        void Forget(IntPtr h) { bool x; if (ours.TryRemove(h, out x)) changed = true; }

        void Sweep()
        {
            if (stopped || Interlocked.Exchange(ref sweeping, 1) == 1) return;
            try
            {
                if (++ticks % 10 == 0)
                {
                    paths.Clear();
                    bool x;
                    foreach (var h in pins.Keys) if (!Native.IsWindow(h) && pins.TryRemove(h, out x)) changed = true;
                    foreach (var h in ours.Keys) if (!Native.IsWindow(h)) Forget(h);
                    Update();
                    Release(ours.Keys.Where(h => !Wanted(h)));
                }
                if (active) Enforce(); else Report("");
                if (changed) SaveSession();
                if (ticks % 50 == 0) GC.Collect();      // the heap is tiny, but left alone it would grow to the size of the processor cache first
            }
            catch (Exception) { }       // a window can vanish at any step; the next pass starts afresh
            finally { Interlocked.Exchange(ref sweeping, 0); }
        }

        void Enforce()
        {
            var open = TopLevel().Where(h => Native.IsWindowVisible(h) && Native.AffinityOf(h) == 0 && Wanted(h)).ToList();      // cheapest test first
            // A window that keeps refusing is tried again every two seconds instead of every pass.
            ApplyTo(open.Where(h => { int n; return !misses.TryGetValue(h, out n) || n % 5 == 0; }));
            var still = open.Where(h => Native.IsWindow(h) && Native.AffinityOf(h) == 0 && Wanted(h)).ToList();
            foreach (var k in misses.Keys.Where(k => !still.Contains(k)).ToList()) misses.Remove(k);
            foreach (var h in still) { int n; misses.TryGetValue(h, out n); misses[h] = n + 1; }
            var bad = still.Where(h => misses[h] >= 2 && IsMain(h)).ToList();
            Report(bad.Count == 0 ? "" : Native.TitleOf(bad[0]));
        }

        void Report(string title)
        {
            if (title == exposed) return;
            exposed = title;
            var e = Exposed; if (e != null) e(title);
        }

        void ApplyAll()
        {
            Update();
            bool broad = coverAll || newHidden;
            var all = TopLevel().Where(h => Native.AffinityOf(h) == 0 && (!broad || Native.IsWindowVisible(h) || ByRule(h)) && Wanted(h)).ToLookup(Urgency);
            ApplyTo(all[0]); ApplyTo(all[1]);
            // Frozen background programs answer only when they wake up; nobody should wait for them.
            var rest = all[2].ToList();
            if (rest.Count > 0) Task.Run(() => ApplyTo(rest));
        }

        /// <summary>0: program windows on screen, 1: anything else on screen, 2: not on screen now.</summary>
        static int Urgency(IntPtr h)
        {
            if (IsMain(h)) return 0;
            int cloak;
            return Native.IsWindowVisible(h) && (Native.DwmGetWindowAttribute(h, 14, out cloak, 4) != 0 || cloak == 0) ? 1 : 2;
        }
        bool ByRule(IntPtr h) { string p = KeyOf(h, Native.ClassOf(h)); lock (gate) return p != null && rules.Contains(p); }

        void ApplyTo(IEnumerable<IntPtr> windows)
        {
            Parallel.ForEach(windows.ToList(), new ParallelOptions { MaxDegreeOfParallelism = 8 }, h => Apply(h));
        }

        void Update() { lock (gate) active = !stopped && (rules.Count > 0 || system.Count > 0 || pins.Count > 0 || coverAll || newHidden); }

        // ---------- commands ----------

        public HideResult HideApp(string path)
        {
            if (Guard.IsProtected(path)) return HideResult.Blocked;
            HideResult r;
            problems.TryRemove(path, out r);
            lock (gate) { rules.Add(path); allow.Remove(path); Save(); }
            ApplyAll();
            return problems.TryGetValue(path, out r) ? r : HideResult.Ok;
        }

        public void ShowApp(string path)
        {
            HideResult r; bool x;
            problems.TryRemove(path, out r);
            lock (gate) { rules.Remove(path); if (newHidden) allow.Add(path); Save(); }
            var mine = new List<IntPtr>();
            foreach (var h in TopLevel())
            {
                string cls = Native.ClassOf(h);
                if (!Same(KeyOf(h, cls), path) || (IsExplorer(path) && TaskbarClasses.Contains(cls))) continue;
                if (pins.TryRemove(h, out x)) changed = true;
                if (Native.AffinityOf(h) != 0 || ours.ContainsKey(h)) mine.Add(h);
            }
            Update();
            Release(mine);
        }

        public HideResult HideWindow(IntPtr h)
        {
            if (Guard.IsProtected(KeyOf(h, Native.ClassOf(h)))) return HideResult.Blocked;
            pins[h] = true; changed = true;
            Update();
            var r = Apply(h);
            ApplyAll();
            return r;
        }

        public void ShowWindow(IntPtr h)
        {
            string path = KeyOf(h, Native.ClassOf(h));
            bool whole = false, x;
            lock (gate) if (path != null) { whole = rules.Remove(path); if (newHidden) whole |= allow.Add(path); if (whole) Save(); }
            if (whole)      // the rest of the program stays hidden, one window at a time
                foreach (var a in Apps()) if (Same(a.Path, path))
                    foreach (var w in a.Windows) if (w.Handle != h) pins[w.Handle] = true;
            pins.TryRemove(h, out x); changed = true;
            Update();
            Release(ours.Keys.Concat(new[] { h }));
        }

        public bool SystemHidden(string id) { lock (gate) return system.Contains(id); }
        public void SetSystem(string id, bool hide)
        {
            lock (gate) { if (hide) system.Add(id); else system.Remove(id); Save(); }
            if (hide) ApplyAll(); else { Update(); Release(ours.Keys); }
        }

        /// <summary>Emergency cover: every program except games, whatever else is set.</summary>
        public bool CoverAll { get { return coverAll; } }
        public void SetCoverAll(bool on)
        {
            coverAll = on;
            if (on) ApplyAll(); else { Update(); Release(ours.Keys); }
            SaveSession();
        }

        /// <summary>Programs not seen before start hidden. What the audience sees at this moment stays allowed.</summary>
        public bool NewHidden { get { return newHidden; } }
        public void SetNewHidden(bool on)
        {
            var seen = on ? Apps().Where(a => a.Windows.Any(w => !w.Hidden)).Select(a => a.Path).ToList() : new List<string>();
            lock (gate)
            {
                allow.Clear();
                foreach (var p in seen) if (!rules.Contains(p)) allow.Add(p);
                newHidden = on;
                Save();
            }
            if (on) ApplyAll(); else { Update(); Release(ours.Keys); }
        }

        /// <summary>Ends on purpose: everything this tool hid becomes visible again.</summary>
        public void Stop()
        {
            stopped = true; active = false;
            if (timer != null) timer.Dispose();
            Parallel.ForEach(ours.Keys.ToList(), h => Affinity.Set(h, false));
            lock (sessionGate) try { File.Delete(sessionFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // ---------- listing ----------

        public List<AppEntry> Apps()
        {
            var map = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in TopLevel())
            {
                if (!IsMain(h)) continue;
                string cls = Native.ClassOf(h), path = KeyOf(h, cls);
                if (path == null || Same(path, Self) || ShellParts.ContainsKey(Path.GetFileName(path)) || (IsExplorer(path) && cls != "CabinetWClass")) continue;
                AppEntry a;
                if (!map.TryGetValue(path, out a)) map[path] = a = new AppEntry { Path = path, Pid = Native.PidOf(h), Protected = Guard.IsProtected(path) };
                a.Windows.Add(new WinInfo { Handle = h, Title = Native.TitleOf(h), Hidden = Native.AffinityOf(h) == Native.WDA_EXCLUDEFROMCAPTURE, Wanted = Wanted(h), Ours = ours.ContainsKey(h) });
            }
            lock (gate)
                foreach (var r in rules)
                {
                    AppEntry a;
                    if (!map.TryGetValue(r, out a)) map[r] = a = new AppEntry { Path = r };
                    a.Rule = true;
                }
            foreach (var a in map.Values)
            {
                HideResult p;
                if (a.Windows.Any(w => w.Wanted && !w.Hidden) && problems.TryGetValue(a.Path, out p)) a.Problem = p;
                a.Windows.Sort((x, y) => x.Handle.ToInt64().CompareTo(y.Handle.ToInt64()));
            }
            return map.Values.ToList();
        }

        public static bool IsMain(IntPtr h)
        {
            if (!Native.IsWindowVisible(h)) return false;
            long ex = Native.GetWindowLongPtr(h, -20).ToInt64();
            if ((ex & 0x40000) == 0 && ((ex & 0x80) != 0 || Native.GetWindow(h, 4) != IntPtr.Zero)) return false;
            int cloak;
            if (Native.DwmGetWindowAttribute(h, 14, out cloak, 4) == 0 && cloak != 0) return false;
            return Native.TitleOf(h).Length > 0;
        }

        public static bool IsExplorer(string path) { return path.EndsWith(@"\explorer.exe", StringComparison.OrdinalIgnoreCase); }
        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }

        /// <summary>The program a window belongs to. Store apps are drawn inside a frame owned by another process.</summary>
        public string KeyOf(IntPtr h, string cls)
        {
            uint pid = Native.PidOf(h);
            if (cls == "ApplicationFrameWindow")
            {
                uint inner = 0;
                Native.EnumChildWindows(h, (c, l) =>
                {
                    if (Native.ClassOf(c) != "Windows.UI.Core.CoreWindow") return true;
                    uint q = Native.PidOf(c);
                    if (q == pid) return true;
                    inner = q; return false;
                }, IntPtr.Zero);
                if (inner == 0) return null;
                pid = inner;
            }
            string path;
            if (paths.TryGetValue(pid, out path)) return path;
            path = Native.PathOf(pid);
            if (path != null) paths[pid] = path;
            return path;
        }

        /// <summary>EnumWindows leaves out notification, Start and input-method windows; FindWindowEx returns them.</summary>
        static List<IntPtr> TopLevel()
        {
            var seen = new HashSet<IntPtr>();
            Native.EnumWindows((h, l) => { seen.Add(h); return true; }, IntPtr.Zero);
            IntPtr x = IntPtr.Zero;
            for (int i = 0; i < 5000; i++)
            {
                x = Native2.FindWindowEx(IntPtr.Zero, x, null, null);
                if (x == IntPtr.Zero) break;
                seen.Add(x);
            }
            return seen.ToList();
        }

        // ---------- settings: one "key=value" per line ----------

        void Load()
        {
            if (!File.Exists(file)) { FirstRun = true; system.Add(Notify); return; }
            string[] lines = null;
            for (int i = 0; lines == null; i++)
                try { lines = File.ReadAllLines(file, Encoding.UTF8); }
                catch (IOException) { if (i == 50) throw; Thread.Sleep(40); }     // never start without the saved list
            foreach (var line in lines)
            {
                if (line.StartsWith("app=")) rules.Add(line.Substring(4));
                else if (line.StartsWith("allow=")) allow.Add(line.Substring(6));
                else if (line.StartsWith("system=")) system.Add(line.Substring(7));
                else if (line == "new=hidden") newHidden = true;
            }
        }

        void Save()
        {
            var l = rules.Select(r => "app=" + r).Concat(allow.Select(r => "allow=" + r)).Concat(system.Select(s => "system=" + s)).ToList();
            if (newHidden) l.Add("new=hidden");
            if (!Write(file, string.Join("\r\n", l.ToArray()))) { var e = SaveFailed; if (e != null) e(); }
        }

        static bool Write(string f, string text)
        {
            for (int i = 0; i < 12; i++)        // a virus scanner or a backup may hold the file for a moment
            {
                try
                {
                    File.WriteAllText(f + ".tmp", text, Encoding.UTF8);
                    if (File.Exists(f)) File.Replace(f + ".tmp", f, null); else File.Move(f + ".tmp", f);
                    return true;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                Thread.Sleep(40);
            }
            return false;
        }

        // ---------- session: lets a restarted copy take over the windows hidden right now ----------

        public void SaveSession()
        {
            lock (sessionGate)
            {
                if (stopped) return;
                changed = false;
                var l = pins.Keys.Select(h => "pin=" + h.ToInt64() + "," + Native.PidOf(h)).Concat(ours.Keys.Select(h => "our=" + h.ToInt64() + "," + Native.PidOf(h))).OrderBy(s => s).ToList();
                if (coverAll) l.Add("cover=all");
                string t = string.Join("\r\n", l.ToArray());
                if (t != sessionText) { if (Write(sessionFile, t)) sessionText = t; else changed = true; }
            }
        }

        void LoadSession()
        {
            if (!File.Exists(sessionFile)) return;
            try
            {
                foreach (var line in File.ReadAllLines(sessionFile))
                {
                    if (line == "cover=all") { coverAll = true; Recovered = true; continue; }
                    var p = line.Split('=', ',');
                    long h; uint pid;
                    if (p.Length != 3 || !long.TryParse(p[1], out h) || !uint.TryParse(p[2], out pid)) continue;
                    var w = new IntPtr(h);
                    if (pid == 0 || Native.PidOf(w) != pid) continue;       // the number belongs to another window by now
                    ours[w] = true; Recovered = true;
                    if (p[0] == "pin") pins[w] = true;
                }
            }
            catch (IOException) { }
        }
    }

    internal static class Native2
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    }
}
