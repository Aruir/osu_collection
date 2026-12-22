using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// 游戏内搜索面板（tosu 插件）的主程序侧。
// tosu 的游戏内覆盖层不会把鼠标 / 键盘事件转给插件页面，所以分工是：
//   本文件用低级钩子读取鼠标 / 键盘，把落在面板上的鼠标操作和搜索框里的按键转发给网页，
//   并负责修改筛选条件；tosu-plugin\ 里的网页负责画面板、光标，判断点到了什么。
//   两边通过 127.0.0.1 上的小型 HTTP 服务通信（主程序 → 网页用 SSE，网页 → 主程序用 POST）。
namespace OsuFilterSync
{
    // =====================================================================
    // 配置：exe 同目录 overlay.ini
    // =====================================================================
    internal sealed class OverlayConfig
    {
        public bool Enabled = true;
        public int Port = 24151;
        public int TosuPort = 24050;
        public string Hotkey = "Ctrl+F";
        public bool Auto = true;

        public static OverlayConfig Load(string path)
        {
            OverlayConfig c = new OverlayConfig();
            try
            {
                if (!File.Exists(path))
                {
                    File.WriteAllText(path,
                        "# 游戏内搜索面板（tosu 插件）设置，修改后重启本软件生效\r\n" +
                        "enabled=1\r\n" +
                        "# 呼出 / 关闭面板的热键，如 Ctrl+F、Ctrl+Shift+S、F9、Insert\r\n" +
                        "hotkey=Ctrl+F\r\n" +
                        "# 自动扫描、发现新谱面并在后台分析（打图时暂停），0 = 关闭\r\n" +
                        "auto=1\r\n" +
                        "# 本机接口端口；改动后要在 tosu 的插件设置里改成一样的\r\n" +
                        "port=24151\r\n" +
                        "# tosu 的 SERVER_PORT\r\n" +
                        "tosu_port=24050\r\n", new UTF8Encoding(false));
                    return c;
                }
                foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0 || line[0] == '#') continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    int n;
                    if (k == "enabled") c.Enabled = v != "0";
                    else if (k == "auto") c.Auto = v != "0";
                    else if (k == "hotkey" && v.Length > 0) c.Hotkey = v;
                    else if (k == "port" && int.TryParse(v, out n) && n > 0 && n < 65536) c.Port = n;
                    else if (k == "tosu_port" && int.TryParse(v, out n) && n > 0 && n < 65536) c.TosuPort = n;
                }
            }
            catch (Exception ex) { ErrLog.Write("overlay config: " + ex.Message); }
            return c;
        }
    }

    internal sealed class OverlayHotkey
    {
        public bool Ctrl, Shift, Alt;
        public int Vk;
        public string Text = "";

        public static bool TryParse(string s, out OverlayHotkey hk)
        {
            hk = new OverlayHotkey();
            foreach (string part in (s ?? "").Split('+'))
            {
                string p = part.Trim().ToUpperInvariant();
                if (p == "CTRL" || p == "CONTROL") { hk.Ctrl = true; continue; }
                if (p == "SHIFT") { hk.Shift = true; continue; }
                if (p == "ALT") { hk.Alt = true; continue; }
                if (hk.Vk != 0) return false;
                int n;
                if (p.Length == 1 && ((p[0] >= 'A' && p[0] <= 'Z') || (p[0] >= '0' && p[0] <= '9'))) hk.Vk = p[0];
                else if (p.Length >= 2 && p[0] == 'F' && int.TryParse(p.Substring(1), out n) && n >= 1 && n <= 24) hk.Vk = 0x70 + n - 1;
                else if (p == "INSERT") hk.Vk = 0x2D;
                else if (p == "HOME") hk.Vk = 0x24;
                else if (p == "END") hk.Vk = 0x23;
                else if (p == "PAGEUP") hk.Vk = 0x21;
                else if (p == "PAGEDOWN") hk.Vk = 0x22;
                else if (p == "PAUSE") hk.Vk = 0x13;
                else return false;
            }
            if (hk.Vk == 0) return false;
            // 单个字母 / 数字会和打图、游戏内搜索冲突，必须带 Ctrl 或 Alt
            bool plain = hk.Vk >= 0x30 && hk.Vk <= 0x5A;
            if (plain && !hk.Ctrl && !hk.Alt) return false;
            hk.Text = (s ?? "").Trim();
            return true;
        }
    }

    internal struct OverlayInput
    {
        // '\0' 无；k 按键；b 结束输入；t 开关面板；m 移动；d 按下；u 抬起；w 滚轮；l 离开面板；c 校准：记录当前点
        public char Type;
        public int Vk;
        public bool Ctrl;
        public char Ch;
        public int X, Y, Delta;
    }

    // =====================================================================
    // 判断每个输入归面板还是归游戏（不含任何系统调用，方便测试）。只在钩子线程上调用。
    // 原则：默认全部归游戏。鼠标只拦落在面板矩形里的点击和滚轮；键盘只在搜索框输入时才拦。
    // =====================================================================
    internal sealed class OverlayGate
    {
        public volatile bool Online;  // 插件正显示在游戏里
        public volatile bool Playing; // 正在打图
        public volatile bool Open;    // 面板已打开
        public volatile bool Typing;  // 搜索框正在输入
        public volatile bool Calibrating; // 正在校准光标：空格记录一个点，Esc 取消
        public volatile int[] Rect;   // 可点区域 {左, 上, 宽, 高}，osu! 客户区像素；null = 没有
        private readonly OverlayHotkey hotkey;
        private readonly HashSet<int> swallowed = new HashSet<int>();
        private int eatenButtons;
        private bool pressed, inside;

        public OverlayGate(OverlayHotkey hk) { hotkey = hk; }

        /// <summary>现在是否需要安装钩子（另外还要求 osu! 在前台）。</summary>
        public bool Wanted { get { return Online && !Playing; } }

        /// <summary>钩子卸载后调用：之后的抬起事件收不到了，清掉按下状态。</summary>
        public void Reset()
        {
            swallowed.Clear();
            eatenButtons = 0;
            pressed = inside = false;
            Typing = Calibrating = false;
        }

        /// <summary>返回 true = 拦下，不交给游戏。</summary>
        public bool Key(int vk, bool down, bool ctrl, bool shift, bool alt, bool win, bool osuForeground, out OverlayInput e)
        {
            e = new OverlayInput();
            // 只拦“按下时也被拦过”的抬起：之前就按住的键，抬起必须交还给游戏，否则游戏会以为它一直按着
            if (!down) return swallowed.Remove(vk);
            if (IsModifier(vk) || !osuForeground || !Wanted) return false;
            bool repeat = swallowed.Contains(vk);

            if (Calibrating && (vk == 0x20 || vk == 0x1B))
            {
                swallowed.Add(vk);
                if (repeat) return true;
                if (vk == 0x1B) Calibrating = false;
                e.Type = vk == 0x20 ? 'c' : 't';
                return true;
            }
            if (vk == hotkey.Vk && ctrl == hotkey.Ctrl && shift == hotkey.Shift && alt == hotkey.Alt && !win)
            {
                swallowed.Add(vk);
                if (repeat) return true;
                Open = !Open;
                Typing = Calibrating = false;
                e.Type = 't';
                return true;
            }
            if (!Open || alt || win) return false;
            if (vk == 0x1B)
            {
                // Esc：先退出输入，再按一次关面板。直接在钩子线程生效，界面线程卡住也不会占着键盘
                swallowed.Add(vk);
                if (Typing) { Typing = false; e.Type = 'b'; }
                else { Open = false; e.Type = 't'; }
                return true;
            }
            if (!Typing) return false;                                 // 没在输入：键盘全部归游戏
            if (vk == 0x2C || (vk >= 0xAD && vk <= 0xB7)) return false; // 截图、音量、媒体键
            swallowed.Add(vk);
            if (vk == 0x0D) { Typing = false; e.Type = 'b'; return true; }
            e.Type = 'k';
            e.Vk = vk;
            e.Ctrl = ctrl;
            e.Ch = ctrl ? '\0' : ToChar(vk, shift);
            return true;
        }

        private bool Hit(int x, int y, bool osuForeground)
        {
            int[] r = Rect;
            return osuForeground && Wanted && r != null && x >= r[0] && y >= r[1] && x < r[0] + r[2] && y < r[1] + r[3];
        }

        /// <summary>msg 是 WM_* 鼠标消息；返回 true = 拦下。移动从不拦，否则光标会卡住。</summary>
        public bool Mouse(int msg, int x, int y, int delta, bool osuForeground, out OverlayInput e)
        {
            e = new OverlayInput();
            e.X = x;
            e.Y = y;
            int button = 0;
            bool up = false;
            switch (msg)
            {
                case 0x0201: button = 1; break;
                case 0x0202: button = 1; up = true; break;
                case 0x0204: button = 2; break;
                case 0x0205: button = 2; up = true; break;
                case 0x0207: button = 4; break;
                case 0x0208: button = 4; up = true; break;
                case 0x020B: button = 8; break;
                case 0x020C: button = 8; up = true; break;
            }
            if (up)
            {
                if ((eatenButtons & button) == 0) return false;
                eatenButtons &= ~button;
                if (button == 1) { pressed = false; e.Type = 'u'; }
                return true;
            }
            bool hit = Hit(x, y, osuForeground);
            if (button != 0)
            {
                if (!hit)
                {
                    if (Typing) { Typing = false; e.Type = 'b'; } // 点到面板外面：结束输入，点击照常给游戏
                    return false;
                }
                eatenButtons |= button;
                if (button == 1) { pressed = true; e.Type = 'd'; }
                return true;
            }
            if (msg == 0x0200)
            {
                if (hit || pressed) e.Type = 'm';
                else if (inside) e.Type = 'l';
                inside = hit || pressed;
                return false;
            }
            if (msg == 0x020A && hit) { e.Type = 'w'; e.Delta = delta; return true; }
            return msg == 0x020E && hit;
        }

        private static bool IsModifier(int vk)
        {
            return (vk >= 0x10 && vk <= 0x12) || (vk >= 0xA0 && vk <= 0xA5) || vk == 0x5B || vk == 0x5C || vk == 0x14;
        }

        /// <summary>按美式键盘布局把虚拟键转成字符。</summary>
        public static char ToChar(int vk, bool shift)
        {
            if (vk >= 0x41 && vk <= 0x5A) return (char)(shift ? vk : vk + 32);
            if (vk >= 0x30 && vk <= 0x39) return shift ? ")!@#$%^&*("[vk - 0x30] : (char)vk;
            if (vk >= 0x60 && vk <= 0x69) return (char)('0' + vk - 0x60);
            switch (vk)
            {
                case 0x20: return ' ';
                case 0x6A: return '*';
                case 0x6B: return '+';
                case 0x6D: return '-';
                case 0x6E: return '.';
                case 0x6F: return '/';
                case 0xBA: return shift ? ':' : ';';
                case 0xBB: return shift ? '+' : '=';
                case 0xBC: return shift ? '<' : ',';
                case 0xBD: return shift ? '_' : '-';
                case 0xBE: return shift ? '>' : '.';
                case 0xBF: return shift ? '?' : '/';
                case 0xC0: return shift ? '~' : '`';
                case 0xDB: return shift ? '{' : '[';
                case 0xDC: return shift ? '|' : '\\';
                case 0xDD: return shift ? '}' : ']';
                case 0xDE: return shift ? '"' : '\'';
            }
            return '\0';
        }
    }

    // =====================================================================
    // 光标位置：换算成覆盖层像素（= osu! 画面像素）
    //   首选 hook 从 osu! 内部读到的游戏光标（Raw Input、灵敏度、黑边都已经算在内）；
    //   还没识别出来时退回 Windows 光标（没开 Raw Input 且灵敏度 1.0x 时两者一致）。
    // 单位仍对不上的特殊环境可以校准：每种来源 + 窗口大小各存一组缩放和偏移（overlay_cursor.ini）。
    // =====================================================================
    internal sealed class OverlayCursor
    {
        private const int Magic = 0x4346534F;
        private MemoryMappedFile map;
        private MemoryMappedViewAccessor view;
        private DateTime nextOpen = DateTime.MinValue;
        private readonly object readLock = new object();
        private readonly string file;
        private readonly Dictionary<string, double[]> calib = new Dictionary<string, double[]>(StringComparer.Ordinal);
        public volatile string Source = "none"; // game / os / none（正在识别）
        public volatile int SurfaceW, SurfaceH; // 覆盖层大小（页面上报）；0 = 未知

        public OverlayCursor(string calibFile)
        {
            file = calibFile;
            try
            {
                if (file != null && File.Exists(file))
                    foreach (string line in File.ReadAllLines(file))
                    {
                        string[] kv = line.Split('=');
                        double[] v = kv.Length == 2 ? ParseDoubles(kv[1], 4) : null;
                        if (v != null) calib[kv[0].Trim()] = v;
                    }
            }
            catch (Exception ex) { ErrLog.Write("overlay calib: " + ex.Message); }
        }

        public static double[] ParseDoubles(string s, int count)
        {
            string[] p = s.Split(',');
            if (p.Length != count) return null;
            double[] r = new double[count];
            for (int i = 0; i < count; i++)
                if (!double.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out r[i]) || double.IsNaN(r[i]) || double.IsInfinity(r[i])) return null;
            return r;
        }

        /// <summary>读游戏光标。返回 1 = 有效，0 = hook 在线但还没识别出光标，-1 = 没有 hook。</summary>
        private int ReadGame(out float x, out float y)
        {
            x = y = 0;
            if (view == null)
            {
                if (DateTime.UtcNow < nextOpen) return -1;
                nextOpen = DateTime.UtcNow.AddSeconds(1);
                try { map = MemoryMappedFile.OpenExisting("Local\\osu_filter_sync_cursor", MemoryMappedFileRights.Read); view = map.CreateViewAccessor(0, 64, MemoryMappedFileAccess.Read); }
                catch { return -1; }
            }
            for (int i = 0; i < 20; i++)
            {
                int s = view.ReadInt32(4);
                Thread.MemoryBarrier();
                if ((s & 1) != 0) { Thread.SpinWait(50); continue; }
                int magic = view.ReadInt32(0), tick = view.ReadInt32(16), found = view.ReadInt32(20);
                x = view.ReadSingle(8);
                y = view.ReadSingle(12);
                Thread.MemoryBarrier();
                if (view.ReadInt32(4) != s) continue;
                if (magic != Magic || unchecked(Environment.TickCount - tick) > 2000)
                {
                    // osu! 已退出：放开映射，下次重新打开
                    view.Dispose(); map.Dispose(); view = null; map = null;
                    return -1;
                }
                return found == 1 ? 1 : 0;
            }
            return 0;
        }

        /// <summary>取当前光标。cx, cy 是 Windows 光标在 osu! 客户区里的位置，cw, ch 是客户区大小（物理像素）。</summary>
        public bool Get(int cx, int cy, int cw, int ch, out int x, out int y, out double rawX, out double rawY)
        {
            lock (readLock) return GetCore(cx, cy, cw, ch, out x, out y, out rawX, out rawY); // 跟踪线程和钩子线程都会调用
        }

        private bool GetCore(int cx, int cy, int cw, int ch, out int x, out int y, out double rawX, out double rawY)
        {
            float gx, gy;
            int st = ReadGame(out gx, out gy);
            Source = st == 1 ? "game" : st == 0 ? "none" : "os";
            rawX = st == 1 ? gx : cx;
            rawY = st == 1 ? gy : cy;
            x = y = 0;
            double[] k;
            lock (calib) calib.TryGetValue(Key(cw, ch), out k);
            if (k == null) k = st == 1 ? new double[] { 1, 0, 1, 0 } : SurfaceScale(cw, ch, SurfaceW, SurfaceH);
            x = (int)Math.Round(rawX * k[0] + k[1]);
            y = (int)Math.Round(rawY * k[2] + k[3]);
            return true;
        }

        // 画面分辨率和窗口实际大小不同时（系统放大、低分辨率拉伸）按比例换算；差别很小或数值不可信就按 1:1
        public static double[] SurfaceScale(int cw, int ch, int sw, int sh)
        {
            if (cw > 0 && ch > 0 && sw > 100 && sh > 100)
            {
                double a = (double)sw / cw, b = (double)sh / ch;
                if (Math.Abs(a - 1) > 0.02 && Math.Abs(a / b - 1) < 0.03 && a > 0.3 && a < 4) return new double[] { a, 0, b, 0 };
            }
            return new double[] { 1, 0, 1, 0 };
        }

        private string Key(int cw, int ch) { return (Source == "game" ? "game" : "os") + "_" + cw + "x" + ch; }

        /// <summary>用两个点（光标原始坐标 → 画面坐标）算出缩放和偏移；null = 点太近或结果离谱。</summary>
        public static double[] Solve(double[] p)
        {
            if (p == null || p.Length != 8) return null;
            double dx = p[4] - p[0], dy = p[5] - p[1];
            if (Math.Abs(dx) < 20 || Math.Abs(dy) < 20) return null;
            double sx = (p[6] - p[2]) / dx, sy = (p[7] - p[3]) / dy;
            if (sx < 0.1 || sx > 10 || sy < 0.1 || sy > 10) return null;
            return new double[] { sx, p[2] - p[0] * sx, sy, p[3] - p[1] * sy };
        }

        public bool Calibrate(double[] points, int cw, int ch)
        {
            double[] k = Solve(points);
            if (k == null) return false;
            lock (calib)
            {
                calib[Key(cw, ch)] = k;
                try
                {
                    List<string> lines = new List<string>();
                    foreach (KeyValuePair<string, double[]> kv in calib)
                        lines.Add(kv.Key + "=" + string.Join(",", Array.ConvertAll(kv.Value, delegate(double d) { return d.ToString("R", CultureInfo.InvariantCulture); })));
                    if (file != null) File.WriteAllLines(file, lines.ToArray());
                }
                catch (Exception ex) { ErrLog.Write("overlay calib save: " + ex.Message); }
            }
            return true;
        }
    }

    // =====================================================================
    // 低级鼠标 / 键盘钩子（独立线程 + 消息循环，回调里只做判断和投递）
    // 只有“插件在线、osu! 在前台、没在打图”时才安装，打图时完全不经过本程序，不增加按键延迟。
    // =====================================================================
    internal sealed class OverlayHooks
    {
        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out RECT r);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint threadId);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);

        private readonly OverlayGate gate;
        private readonly OverlayCursor cursor;
        private readonly Action<OverlayInput> onInput;
        private volatile bool active; // 钩子已安装
        private volatile bool stopping;
        private int lastX = int.MinValue, lastY;
        public int ClientW, ClientH;
        public double RawX, RawY; // 最近一次的原始光标坐标（校准用）
        private HookProc keyProc, mouseProc; // 必须保持引用，防止委托被回收
        private IntPtr keyHook = IntPtr.Zero, mouseHook = IntPtr.Zero;
        private uint threadId;
        private IntPtr lastWnd = IntPtr.Zero;
        private bool lastIsOsu, failed;

        public OverlayHooks(OverlayGate g, OverlayCursor c, Action<OverlayInput> handler) { gate = g; cursor = c; onInput = handler; }

        public void Start()
        {
            Thread t = new Thread(Run);
            t.IsBackground = true;
            t.Name = "OverlayHooks";
            t.Start();
            Thread m = new Thread(TrackCursor);
            m.IsBackground = true;
            m.Name = "OverlayCursor";
            m.Start();
        }

        public void Stop()
        {
            gate.Online = false;
            stopping = true;
            if (threadId != 0) PostThreadMessage(threadId, 0x0012, IntPtr.Zero, IntPtr.Zero); // WM_QUIT
        }

        private void Run()
        {
            try
            {
                threadId = GetCurrentThreadId();
                // 鼠标钩子给的是物理像素，让本线程的窗口坐标也用物理像素（Win10 1703+，旧系统忽略）
                PhysicalPixels();
                keyProc = KeyCallback;
                mouseProc = MouseCallback;
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                t.Interval = 100;
                t.Tick += delegate { Update(gate.Wanted && OsuForeground()); };
                t.Start();
                Application.Run();
                t.Stop();
            }
            catch (Exception ex) { ErrLog.Write("overlay hooks: " + ex); }
            finally { Update(false); }
        }

        private static void PhysicalPixels()
        {
            try { if (SetThreadDpiAwarenessContext(new IntPtr(-4)) == IntPtr.Zero) SetThreadDpiAwarenessContext(new IntPtr(-3)); }
            catch (EntryPointNotFoundException) { }
        }

        // 移动不从鼠标钩子取：钩子触发时 osu! 还没更新自己的光标。改为每 5ms 读一次，位置变了才通知页面
        private void TrackCursor()
        {
            PhysicalPixels();
            bool fast = false;
            try
            {
                while (!stopping)
                {
                    bool want = active && (gate.Rect != null || gate.Calibrating);
                    if (want != fast) { fast = want; if (want) timeBeginPeriod(1); else timeEndPeriod(1); }
                    if (!want) { lastX = int.MinValue; Thread.Sleep(50); continue; }
                    POINT p;
                    int x, y;
                    if (GetCursorPos(out p) && Locate(p.X, p.Y, out x, out y) && (x != lastX || y != lastY))
                    {
                        lastX = x;
                        lastY = y;
                        OverlayInput e;
                        lock (gate) gate.Mouse(0x0200, x, y, 0, true, out e);
                        if (e.Type != '\0') onInput(e);
                    }
                    Thread.Sleep(5);
                }
            }
            catch (Exception ex) { ErrLog.Write("overlay cursor: " + ex); }
            finally { if (fast) timeEndPeriod(1); }
        }

        // 屏幕坐标 → 覆盖层坐标
        private bool Locate(int sx, int sy, out int x, out int y)
        {
            x = y = 0;
            IntPtr w = GetForegroundWindow();
            POINT o = new POINT();
            RECT r;
            if (w == IntPtr.Zero || w != lastWnd || !lastIsOsu || !ClientToScreen(w, ref o) || !GetClientRect(w, out r)) return false;
            ClientW = r.R - r.L;
            ClientH = r.B - r.T;
            double rx, ry;
            bool ok = cursor.Get(sx - o.X, sy - o.Y, ClientW, ClientH, out x, out y, out rx, out ry);
            RawX = rx;
            RawY = ry;
            return ok;
        }

        private void Update(bool want)
        {
            if (want == (keyHook != IntPtr.Zero) || (want && failed)) return;
            if (want)
            {
                IntPtr mod = GetModuleHandle(null);
                keyHook = SetWindowsHookEx(13, keyProc, mod, 0);
                mouseHook = SetWindowsHookEx(14, mouseProc, mod, 0);
                if (keyHook != IntPtr.Zero && mouseHook != IntPtr.Zero) { active = true; return; }
                failed = true;
                ErrLog.Write("overlay hook failed: " + Marshal.GetLastWin32Error());
            }
            if (keyHook != IntPtr.Zero) UnhookWindowsHookEx(keyHook);
            if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
            keyHook = mouseHook = IntPtr.Zero;
            active = false;
            lock (gate) gate.Reset();
        }

        /// <summary>前台窗口是不是 osu!（任意线程可调用）。</summary>
        public static bool ForegroundIsOsu()
        {
            try
            {
                uint pid;
                GetWindowThreadProcessId(GetForegroundWindow(), out pid);
                if (pid == 0) return false;
                using (Process p = Process.GetProcessById((int)pid)) return string.Equals(p.ProcessName, "osu!", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static bool IsDown(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

        private bool OsuForeground()
        {
            IntPtr w = GetForegroundWindow();
            if (w == IntPtr.Zero) return false;
            if (w == lastWnd) return lastIsOsu;
            bool isOsu = false;
            try
            {
                uint pid;
                GetWindowThreadProcessId(w, out pid);
                using (Process p = Process.GetProcessById((int)pid)) isOsu = string.Equals(p.ProcessName, "osu!", StringComparison.OrdinalIgnoreCase);
            }
            catch { }
            lastWnd = w;
            lastIsOsu = isOsu;
            return isOsu;
        }

        private IntPtr KeyCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code == 0)
            {
                try
                {
                    int vk = Marshal.ReadInt32(lParam);
                    int msg = wParam.ToInt32();
                    bool down = msg == 0x0100 || msg == 0x0104; // WM_KEYDOWN / WM_SYSKEYDOWN
                    OverlayInput e;
                    bool eat;
                    lock (gate) eat = gate.Key(vk, down, IsDown(0x11), IsDown(0x10), IsDown(0x12), IsDown(0x5B) || IsDown(0x5C), down && OsuForeground(), out e);
                    if (e.Type != '\0') onInput(e);
                    if (eat) return new IntPtr(1);
                }
                catch (Exception ex) { gate.Typing = false; ErrLog.Write("overlay key: " + ex.Message); }
            }
            return CallNextHookEx(keyHook, code, wParam, lParam);
        }

        private IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code == 0)
            {
                try
                {
                    // 移动由 TrackCursor 处理。MSLLHOOKSTRUCT：pt.x, pt.y, mouseData（高 16 位是滚轮量）
                    int msg = wParam.ToInt32();
                    if (msg == 0x0200) return CallNextHookEx(mouseHook, code, wParam, lParam);
                    int x = 0, y = 0;
                    bool fg = OsuForeground() && Locate(Marshal.ReadInt32(lParam), Marshal.ReadInt32(lParam, 4), out x, out y);
                    OverlayInput e;
                    bool eat;
                    lock (gate) eat = gate.Mouse(msg, x, y, Marshal.ReadInt32(lParam, 8) >> 16, fg, out e);
                    if (e.Type != '\0') onInput(e);
                    if (eat) return new IntPtr(1);
                }
                catch (Exception ex) { gate.Rect = null; ErrLog.Write("overlay mouse: " + ex.Message); }
            }
            return CallNextHookEx(mouseHook, code, wParam, lParam);
        }
    }

    // =====================================================================
    // 只监听 127.0.0.1 的小型 HTTP 服务
    //   GET  /events?embed=1   SSE：state / lists 主题只推最新值；in 是转发给覆盖层页面的鼠标、按键
    //                          （embed=1 表示页面正显示在游戏里）
    //   POST /cmd?op=...       页面操作
    // 只接受来自 tosu 页面（Origin 为本机 tosu 端口）的请求，其它网页一律 403。
    // =====================================================================
    internal sealed class OverlayServer
    {
        private readonly int port;
        private readonly HashSet<string> origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Action<Dictionary<string, string>> onCommand;
        private readonly object gate = new object();
        private TcpListener listener;
        private volatile bool stopping;
        private readonly Dictionary<string, string> topics = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly List<List<string>> embeds = new List<List<string>>(); // 每个覆盖层页面一个待发输入队列
        private int connections;

        public OverlayServer(int port, int tosuPort, Action<Dictionary<string, string>> onCommand)
        {
            this.port = port;
            this.onCommand = onCommand;
            origins.Add("http://localhost:" + tosuPort);
            origins.Add("http://127.0.0.1:" + tosuPort);
        }

        public int EmbedClients { get { lock (gate) return embeds.Count; } }

        public void Start()
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            Thread t = new Thread(AcceptLoop);
            t.IsBackground = true;
            t.Name = "OverlayServer";
            t.Start();
        }

        public void Stop()
        {
            stopping = true;
            try { if (listener != null) listener.Stop(); } catch { }
            lock (gate) Monitor.PulseAll(gate);
        }

        /// <summary>更新一个主题；内容没变就不推送。</summary>
        public void Publish(string topic, string json)
        {
            lock (gate)
            {
                string old;
                if (topics.TryGetValue(topic, out old) && old == json) return;
                topics[topic] = json;
                Monitor.PulseAll(gate);
            }
        }

        /// <summary>把一次输入发给游戏里的页面；连续的移动只保留最后一个。</summary>
        public void PushInput(string json, bool isMove)
        {
            lock (gate)
            {
                foreach (List<string> q in embeds)
                {
                    int last = q.Count - 1;
                    if (isMove && last >= 0 && q[last].StartsWith("{\"t\":\"m\"", StringComparison.Ordinal)) q[last] = json;
                    else if (q.Count < 500) q.Add(json);
                }
                Monitor.PulseAll(gate);
            }
        }

        private void AcceptLoop()
        {
            while (!stopping)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch { if (stopping) return; Thread.Sleep(200); continue; }
                Thread t = new Thread(delegate() { Serve(c); });
                t.IsBackground = true;
                t.Start();
            }
        }

        private void Serve(TcpClient c)
        {
            bool counted = false;
            try
            {
                lock (gate)
                {
                    if (connections >= 32) return;
                    connections++;
                    counted = true;
                }
                c.NoDelay = true;
                c.ReceiveTimeout = 5000;
                c.SendTimeout = 5000;
                NetworkStream s = c.GetStream();
                string head = ReadHead(s);
                if (head == null) return;
                string[] lines = head.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                string[] req = lines[0].Split(' ');
                if (req.Length < 3) return;
                string host = "", origin = "";
                for (int i = 1; i < lines.Length; i++)
                {
                    int p = lines[i].IndexOf(':');
                    if (p <= 0) continue;
                    string name = lines[i].Substring(0, p).Trim().ToLowerInvariant();
                    string value = lines[i].Substring(p + 1).Trim();
                    if (name == "host") host = value;
                    else if (name == "origin") origin = value;
                }
                bool hostOk = host == "127.0.0.1:" + port || string.Equals(host, "localhost:" + port, StringComparison.OrdinalIgnoreCase);
                if (!hostOk || !origins.Contains(origin)) { Reply(s, "403 Forbidden", null, "{\"error\":\"forbidden\"}"); return; }

                string path = req[1], query = "";
                int q = path.IndexOf('?');
                if (q >= 0) { query = path.Substring(q + 1); path = path.Substring(0, q); }
                Dictionary<string, string> args = ParseQuery(query);
                if (req[0] == "GET" && path == "/events") Events(c, s, origin, args.ContainsKey("embed") && args["embed"] == "1");
                else if (req[0] == "POST" && path == "/cmd")
                {
                    onCommand(args);
                    Reply(s, "200 OK", origin, "{\"ok\":true}");
                }
                else Reply(s, "404 Not Found", origin, "{\"error\":\"not found\"}");
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { ErrLog.Write("overlay server: " + ex.Message); }
            finally
            {
                if (counted) lock (gate) connections--;
                try { c.Close(); } catch { }
            }
        }

        private static string ReadHead(NetworkStream s)
        {
            byte[] buf = new byte[8192];
            int len = 0;
            while (len < buf.Length)
            {
                int n = s.Read(buf, len, buf.Length - len);
                if (n <= 0) return null;
                len += n;
                string t = Encoding.ASCII.GetString(buf, 0, len);
                int end = t.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0) return t.Substring(0, end);
            }
            return null;
        }

        public static Dictionary<string, string> ParseQuery(string query)
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string pair in (query ?? "").Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                d[Uri.UnescapeDataString(pair.Substring(0, eq))] = Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
            }
            return d;
        }

        private static string Headers(string status, string origin, string type)
        {
            return "HTTP/1.1 " + status + "\r\nContent-Type: " + type + "; charset=utf-8\r\nCache-Control: no-store\r\nConnection: close\r\nVary: Origin\r\n" +
                (origin != null ? "Access-Control-Allow-Origin: " + origin + "\r\n" : "");
        }

        private static void Write(NetworkStream s, string text)
        {
            byte[] b = Encoding.UTF8.GetBytes(text);
            s.Write(b, 0, b.Length);
        }

        private static void Reply(NetworkStream s, string status, string origin, string body)
        {
            Write(s, Headers(status, origin, "application/json") + "Content-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\n\r\n" + body);
        }

        private void Events(TcpClient c, NetworkStream s, string origin, bool embed)
        {
            List<string> queue = new List<string>();
            Dictionary<string, string> sent = new Dictionary<string, string>(StringComparer.Ordinal);
            if (embed) lock (gate) embeds.Add(queue);
            try
            {
                Write(s, Headers("200 OK", origin, "text/event-stream") + "\r\nretry: 1000\n\n");
                int idle = 0;
                StringBuilder sb = new StringBuilder();
                while (!stopping)
                {
                    sb.Length = 0;
                    lock (gate)
                    {
                        Collect(sb, sent, queue);
                        if (sb.Length == 0) { Monitor.Wait(gate, 500); Collect(sb, sent, queue); }
                    }
                    if (sb.Length > 0) { Write(s, sb.ToString()); idle = 0; }
                    else if (++idle >= 10) { Write(s, ": ping\n\n"); idle = 0; }
                    // 对端关闭连接：可读但没有数据。尽快发现，才能及时停止拦截鼠标键盘
                    if (c.Client.Poll(0, SelectMode.SelectRead) && c.Client.Available == 0) return;
                }
            }
            finally { if (embed) lock (gate) embeds.Remove(queue); }
        }

        private void Collect(StringBuilder sb, Dictionary<string, string> sent, List<string> queue)
        {
            foreach (KeyValuePair<string, string> kv in topics)
            {
                string old;
                if (sent.TryGetValue(kv.Key, out old) && ReferenceEquals(old, kv.Value)) continue;
                sent[kv.Key] = kv.Value;
                sb.Append("event: ").Append(kv.Key).Append("\ndata: ").Append(kv.Value).Append("\n\n");
            }
            for (int i = 0; i < queue.Count; i++) sb.Append("event: in\ndata: ").Append(queue[i]).Append("\n\n");
            queue.Clear();
        }
    }

    // =====================================================================
    // 面板逻辑：直接操作主窗体现有的筛选控件，两边始终一致
    // =====================================================================
    internal sealed partial class MainForm
    {
        private OverlayConfig ovConfig = new OverlayConfig();
        private OverlayServer ovServer;
        private OverlayHooks ovHooks;
        private OverlayCursor ovCursor;
        private OverlayGate ovGate;
        private OverlayHotkey ovHotkey;
        private System.Windows.Forms.Timer ovTimer;
        private string ovMsg = "";
        private DateTime ovMsgUntil = DateTime.MinValue;
        private int ovTick;
        private bool ovStarted, ovHooked;

        private void StartOverlay()
        {
            if (ovStarted) return; // 托盘启动后第一次打开窗口时 Shown 还会再触发一次
            ovStarted = true;
            try
            {
                ovConfig = OverlayConfig.Load(Path.Combine(AnalyzerService.BaseDir, "overlay.ini"));
                StartLibrary();
                if (!ovConfig.Enabled) return;
                if (!OverlayHotkey.TryParse(ovConfig.Hotkey, out ovHotkey))
                {
                    ErrLog.Write("overlay.ini hotkey 无效：" + ovConfig.Hotkey + "，改用 Ctrl+F");
                    OverlayHotkey.TryParse("Ctrl+F", out ovHotkey);
                }
                ovGate = new OverlayGate(ovHotkey);
                ovCursor = new OverlayCursor(Path.Combine(AnalyzerService.BaseDir, "overlay_cursor.ini"));
                ovServer = new OverlayServer(ovConfig.Port, ovConfig.TosuPort, OvOnCommand);
                try { ovServer.Start(); }
                catch (SocketException ex)
                {
                    ovServer = null;
                    ErrLog.Write("overlay port " + ovConfig.Port + ": " + ex.Message);
                    lblProgress.Text = "游戏内搜索面板未启动：端口 " + ovConfig.Port + " 被占用（可在 overlay.ini 修改）";
                    return;
                }
                ovHooks = new OverlayHooks(ovGate, ovCursor, OvOnInput);
                ovHooks.Start();
                ovTimer = new System.Windows.Forms.Timer();
                ovTimer.Interval = 150;
                ovTimer.Tick += delegate { OvTimerTick(); };
                ovTimer.Start();
            }
            catch (Exception ex) { ErrLog.Write("overlay start: " + ex); }
        }

        private void StopOverlay()
        {
            try { StopLibrary(); } catch { }
            try { if (ovTimer != null) ovTimer.Stop(); } catch { }
            try { if (ovHooks != null) ovHooks.Stop(); } catch { }
            try { if (ovServer != null) ovServer.Stop(); } catch { }
        }

        private void OvPost(MethodInvoker action)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new MethodInvoker(delegate
                {
                    try { action(); OvPublish(); }
                    catch (Exception ex) { ErrLog.Write("overlay: " + ex); }
                }));
            }
            catch (InvalidOperationException) { }
        }

        private void OvTimerTick()
        {
            try
            {
                if (++ovTick % 3 == 0 || ovGate.Open) ovGate.Playing = IsGamePlaying();
                // 没有注入 hook 时不知道是否在打图，也改不了选歌列表：不装钩子，面板不启用
                ovHooked = GameStateKnown();
                int clients = ovServer.EmbedClients;
                ovGate.Online = clients > 0 && ovHooked;
                if (clients == 0) ovGate.Rect = null;
                if (!ovGate.Wanted && ovGate.Open) { ovGate.Typing = ovGate.Calibrating = false; ovGate.Open = false; }
                if (ovTick % 7 == 0) OvPublishLists();
                OvPublish();
            }
            catch (Exception ex) { ErrLog.Write("overlay tick: " + ex); }
        }

        private void OvSay(string msg)
        {
            ovMsg = msg ?? "";
            ovMsgUntil = DateTime.UtcNow.AddSeconds(4);
        }

        // ---------------------------- 输入（钩子线程） ----------------------------
        private void OvOnInput(OverlayInput e)
        {
            if (e.Type == 'k' && e.Ctrl)
            {
                if (e.Vk == 0x56) OvPost(OvPaste);                       // Ctrl+V
                else if (e.Vk == 0x08) OvPushKey(e.Vk, "", true);        // Ctrl+Backspace：清空输入框
                return;
            }
            if (e.Type == 'c')
            {
                ovServer.PushInput("{\"t\":\"c\",\"rx\":" + ovHooks.RawX.ToString("R", CultureInfo.InvariantCulture) + ",\"ry\":" + ovHooks.RawY.ToString("R", CultureInfo.InvariantCulture) + "}", false);
                return;
            }
            if (e.Type == 'k') { OvPushKey(e.Vk, e.Ch == '\0' ? "" : e.Ch.ToString(), false); return; }
            if (e.Type != 't')
                ovServer.PushInput("{\"t\":\"" + e.Type + "\",\"x\":" + e.X + ",\"y\":" + e.Y + ",\"d\":" + e.Delta + "}", e.Type == 'm');
            if (e.Type == 't' || e.Type == 'b') OvPost(delegate { });    // 状态变了，立刻推送
        }

        private void OvPushKey(int vk, string text, bool ctrl)
        {
            ovServer.PushInput("{\"t\":\"k\",\"vk\":" + vk + ",\"v\":" + OvJson(text) + ",\"ctrl\":" + (ctrl ? "true" : "false") + "}", false);
        }

        private void OvPaste()
        {
            string clip = "";
            try { clip = Clipboard.ContainsText() ? Clipboard.GetText() : ""; } catch { }
            clip = clip.Replace("\r", " ").Replace("\n", " ").Trim();
            if (clip.Length > 200) clip = clip.Substring(0, 200);
            if (clip.Length > 0) OvPushKey(0, clip, false);
        }

        // ---------------------------- 页面命令（服务线程） ----------------------------
        private void OvOnCommand(Dictionary<string, string> a)
        {
            string op, row, v;
            a.TryGetValue("op", out op);
            a.TryGetValue("row", out row);
            a.TryGetValue("v", out v);
            v = v ?? "";
            // 下面三个只影响钩子，直接在这里生效，不等界面线程
            if (op == "rect")
            {
                string size;
                if (a.TryGetValue("size", out size))
                {
                    double[] wh = OverlayCursor.ParseDoubles(size, 2);
                    if (wh != null) { ovCursor.SurfaceW = (int)wh[0]; ovCursor.SurfaceH = (int)wh[1]; }
                }
                ovGate.Rect = OvParseRect(v);
                return;
            }
            if (op == "calib")
            {
                // v=1 开始；v=0 取消；v=八个数 完成
                ovGate.Calibrating = v == "1" && ovGate.Open;
                if (v.Length > 1)
                {
                    bool done = ovCursor.Calibrate(OverlayCursor.ParseDoubles(v, 8), ovHooks.ClientW, ovHooks.ClientH);
                    OvPost(delegate { OvSay(done ? "光标已校准" : "校准失败：两个点对得不准，请重试"); });
                }
                else OvPost(delegate { });
                return;
            }
            if (op == "focus") { ovGate.Typing = v == "1" && ovGate.Open; OvPost(delegate { }); return; }
            if (op == "open") { ovGate.Typing = ovGate.Calibrating = false; ovGate.Open = v == "1" && ovGate.Wanted; OvPost(delegate { }); return; }
            OvPost(delegate
            {
                if (op == "scan") OvScan();
                else if (allItems == null) OvSay("还没有扫描谱面");
                else if (busy) OvSay("正在扫描或分析，请稍候");
                else if (op == "clear") btnClearCond_Click(this, EventArgs.Empty);
                else if (op == "type") OvToggleKeyType(v);
                else if (op == "set" && row != null) OvSay(OvSet(row, v));
            });
        }

        public static int[] OvParseRect(string v)
        {
            string[] p = v.Split(',');
            if (p.Length != 4) return null;
            int[] r = new int[4];
            for (int i = 0; i < 4; i++) if (!int.TryParse(p[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out r[i])) return null;
            return r[2] > 0 && r[3] > 0 ? r : null;
        }

        private void OvScan()
        {
            if (busy) return;
            string dir = (txtPath.Text ?? "").Trim();
            if (dir.Length == 0) dir = LibDetectOsuDir();
            if (dir.Length == 0 || !Directory.Exists(Path.Combine(dir, "Songs"))) { OvSay("请先在 osu_filter_sync 窗口里选择 osu! 目录"); return; }
            if (txtPath.Text != dir) txtPath.Text = dir;
            LibScan(dir);
        }

        // ---------------------------- 修改条件 ----------------------------
        // 返回提示文字，null = 成功
        private string OvApply(MethodInvoker change)
        {
            suppressFilter = true;
            try { change(); }
            finally { suppressFilter = false; }
            ApplyFilters();
            return null;
        }

        private string OvSet(string row, string text)
        {
            string t = text.Trim();
            switch (row)
            {
                case "search":
                    if (txtSearch.Text != text) txtSearch.Text = text; // 触发原有的即时筛选
                    return null;
                case "starMin": return OvSetNumber(cboStarMin, nudStarMin, t);
                case "starMax": return OvSetNumber(cboStarMax, nudStarMax, t);
                case "lnMin": return OvSetNumber(cboLnMin, nudLnMin, t);
                case "lnMax": return OvSetNumber(cboLnMax, nudLnMax, t);
                case "keys":
                    int k = 0;
                    if (t.Length > 0 && (!int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out k) || k >= cboKeyCount.Items.Count)) return "键数无效";
                    return OvSetKeys(k);
                case "rcMin": return OvSetDifficulty(cboRcMinOp, cboRcMinVal, t);
                case "rcMax": return OvSetDifficulty(cboRcMaxOp, cboRcMaxVal, t);
                case "dlnMin": return OvSetDifficulty(cboDlnMinOp, cboDlnMinVal, t);
                case "dlnMax": return OvSetDifficulty(cboDlnMaxOp, cboDlnMaxVal, t);
            }
            return null;
        }

        private string OvSetNumber(ComboBox op, NumericUpDown nud, string t)
        {
            decimal v = 0;
            if (t.Length > 0 && !decimal.TryParse(t.TrimEnd('%'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out v)) return "请输入数字";
            return OvSetNumber(op, nud, t.Length > 0 ? (decimal?)v : null);
        }

        private string OvSetNumber(ComboBox op, NumericUpDown nud, decimal? v)
        {
            return OvApply(delegate
            {
                if (v == null) { op.SelectedIndex = 0; return; }
                if (op.SelectedIndex <= 0) op.SelectedIndex = 1; // ≥ / ≤；原来选的是 > / < 就保留
                nud.Value = Math.Max(nud.Minimum, Math.Min(nud.Maximum, v.Value));
            });
        }

        // 主窗口里键数与难度冲突会弹框；游戏里不能弹框，改为自动去掉不属于新键数的难度条件
        private string OvSetKeys(int newK)
        {
            int oldK = SelectedKeyCount();
            if (newK == oldK) return null;
            ComboBox[] vals = { cboRcMinVal, cboRcMaxVal, cboDlnMinVal, cboDlnMaxVal };
            ComboBox[] ops = { cboRcMinOp, cboRcMaxOp, cboDlnMinOp, cboDlnMaxOp };
            bool dropped = false;
            OvApply(delegate
            {
                for (int i = 0; i < vals.Length; i++)
                {
                    string t = (vals[i].Text ?? "").Trim(), rest;
                    if (t.Length == 0) continue;
                    int pk = ParseDifficultyKeyPrefix(t, out rest);
                    int bound = pk > 0 ? pk : oldK;
                    if (newK > 0 && bound > 0 && bound != newK)
                    {
                        if (ops[i].SelectedIndex > 0) dropped = true;
                        ops[i].SelectedIndex = 0;
                        vals[i].Text = "";
                    }
                    else if (newK > 0) vals[i].Text = rest;
                    else if (pk == 0 && oldK > 0) vals[i].Text = FormatDifficultyOption(oldK, t, true);
                }
                cboKeyCount.SelectedIndex = newK;
                lastKeyCountSel = newK;
                PopulateDifficultyValues();
            });
            return dropped ? "已去掉不属于 " + newK + "K 的难度条件" : null;
        }

        // 主键型：点一下加入，再点一下去掉；空 = 不限
        private void OvToggleKeyType(string key)
        {
            OvApply(delegate
            {
                List<string> next = new List<string>();
                bool had = false;
                for (int i = 0; key.Length > 0 && i < selectedKeys.Count; i++)
                {
                    if (FilterHelpers.NormKey(selectedKeys[i]) == FilterHelpers.NormKey(key)) had = true;
                    else next.Add(selectedKeys[i]);
                }
                if (key.Length > 0 && !had) next.Add(key);
                selectedKeys = next;
                UpdateKeyButton();
            });
        }

        private string OvSetDifficulty(ComboBox op, ComboBox val, string t)
        {
            if (t.Length > 0 && val.Items.IndexOf(t) < 0) return "列表里没有难度「" + t + "」";
            return OvPickDifficulty(op, val, t);
        }

        private string OvPickDifficulty(ComboBox op, ComboBox val, string pick)
        {
            return OvApply(delegate
            {
                val.Text = pick;
                if (pick.Length == 0) op.SelectedIndex = 0;
                else if (op.SelectedIndex <= 0) op.SelectedIndex = 1;
            });
        }

        // ---------------------------- 状态 ----------------------------
        private static string OvNumber(ComboBox op, NumericUpDown nud)
        {
            return GetOp(op) == null ? "null" : nud.Value.ToString(CultureInfo.InvariantCulture);
        }

        private static string OvDifficulty(ComboBox op, ComboBox val)
        {
            return OvJson(GetOp(op) == null ? "" : (val.Text ?? "").Trim());
        }

        private static string OvArray(IEnumerable<string> items)
        {
            StringBuilder sb = new StringBuilder("[");
            foreach (string s in items) sb.Append(sb.Length > 1 ? "," : "").Append(OvJson(s));
            return sb.Append(']').ToString();
        }

        public static string OvJson(string s)
        {
            StringBuilder sb = new StringBuilder("\"");
            foreach (char c in s ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20 || c == 0x2028 || c == 0x2029 || char.IsSurrogate(c)) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        private string OvCurrentText()
        {
            BeatmapInfo b = currentGameMap;
            if (b == null) return "";
            string t = b.DisplayTitle + " [" + b.Version + "]  " + MapKeys(b) + "K · LN " + b.LnPct + "%";
            if (!b.Analyzed) return t + " · 未分析";
            string key = FilterHelpers.DominantKeyOf(b);
            return t + " · " + b.SunnyStar.ToString("0.00", CultureInfo.InvariantCulture) + "★" + (key.Length > 0 ? " · " + key : "") +
                (string.IsNullOrEmpty(b.EstDiff) ? "" : " · " + b.EstDiff.Replace("||", "/"));
        }

        // 可选项（键数、键型、难度列表），变化不频繁，单独推送
        private void OvPublishLists()
        {
            if (ovServer == null) return;
            SortedSet<int> keys = new SortedSet<int>();
            if (allItems != null)
                for (int i = 0; i < allItems.Count; i++)
                {
                    int k = MapKeys(allItems[i]);
                    if (k > 0 && k < cboKeyCount.Items.Count) keys.Add(k);
                }
            List<string> rc = new List<string>(), ln = new List<string>();
            foreach (object x in cboRcMinVal.Items) rc.Add(x as string);
            foreach (object x in cboDlnMinVal.Items) ln.Add(x as string);
            ovServer.Publish("lists", "{\"keys\":[" + string.Join(",", keys) + "],\"types\":" + OvArray(CollectDominantKeys()) +
                ",\"rc\":" + OvArray(rc) + ",\"dln\":" + OvArray(ln) + "}");
        }

        private void OvPublish()
        {
            if (ovServer == null || ovGate == null) return;
            if (ovMsg.Length > 0 && DateTime.UtcNow > ovMsgUntil) ovMsg = "";
            string msg = ovMsg;
            if (busy) msg = lblProgress.Text ?? "";
            else if (msg.Length == 0 && allItems != null)
            {
                if (!chkGameHook.Checked) msg = "「游戏内实时筛选」没有勾选，条件不会作用到选歌列表";
                else if (injectedPid == 0) msg = "还没有注入 osu!，条件暂时不会作用到选歌列表";
                else if (results.Count == 0) msg = "没有符合条件的谱面，请放宽条件";
            }
            StringBuilder sb = new StringBuilder("{");
            sb.Append("\"open\":").Append(ovGate.Open ? "true" : "false");
            sb.Append(",\"typing\":").Append(ovGate.Typing ? "true" : "false");
            sb.Append(",\"hooked\":").Append(ovHooked ? "true" : "false");
            sb.Append(",\"calib\":").Append(ovGate.Calibrating ? "true" : "false");
            sb.Append(",\"cursor\":").Append(OvJson(ovCursor.Source));
            sb.Append(",\"playing\":").Append(ovGate.Playing ? "true" : "false");
            sb.Append(",\"ready\":").Append(allItems != null ? "true" : "false");
            sb.Append(",\"busy\":").Append(busy ? "true" : "false");
            sb.Append(",\"hits\":").Append(results != null ? results.Count : 0);
            sb.Append(",\"total\":").Append(allItems != null ? allItems.Count : 0);
            sb.Append(",\"hotkey\":").Append(OvJson(ovHotkey.Text));
            sb.Append(",\"msg\":").Append(OvJson(msg));
            sb.Append(",\"lib\":").Append(OvJson(busy ? "" : libText));
            sb.Append(",\"cur\":").Append(OvJson(OvCurrentText()));
            sb.Append(",\"v\":{\"search\":").Append(OvJson(txtSearch.Text));
            sb.Append(",\"keys\":").Append(SelectedKeyCount());
            sb.Append(",\"types\":").Append(OvArray(selectedKeys));
            sb.Append(",\"starMin\":").Append(OvNumber(cboStarMin, nudStarMin));
            sb.Append(",\"starMax\":").Append(OvNumber(cboStarMax, nudStarMax));
            sb.Append(",\"lnMin\":").Append(OvNumber(cboLnMin, nudLnMin));
            sb.Append(",\"lnMax\":").Append(OvNumber(cboLnMax, nudLnMax));
            sb.Append(",\"rcMin\":").Append(OvDifficulty(cboRcMinOp, cboRcMinVal));
            sb.Append(",\"rcMax\":").Append(OvDifficulty(cboRcMaxOp, cboRcMaxVal));
            sb.Append(",\"dlnMin\":").Append(OvDifficulty(cboDlnMinOp, cboDlnMinVal));
            sb.Append(",\"dlnMax\":").Append(OvDifficulty(cboDlnMaxOp, cboDlnMaxVal));
            sb.Append("}}");
            ovServer.Publish("state", sb.ToString());
        }
    }
}
