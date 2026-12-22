using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// 读取 osu! 自己的光标位置，写进共享内存给主程序用。
// 为什么需要：osu! 开了 Raw Input 或灵敏度不是 1.0x 时，游戏光标由 osu! 自己累加计算，和 Windows 光标不在同一位置。
//
// osu! 的类名、字段名是混淆的而且每次更新都会变，所以不写死名字，按行为识别：
//   1. 扫描全部方法的 IL，找出被引用次数最多的“静态二维坐标”（光标位置是全程序引用最多的坐标之一）；只看元数据，不会触发静态构造函数。
//   2. 只对前几名取样，和 Windows 光标的移动对比：鼠标动它也动、方向一致、鼠标停它也停的，是光标类坐标。
//   3. 同类坐标可能有几份，用“鼠标停住时的位置”区分：去掉别的坐标的缩小版（640×480 之类虚拟坐标），
//      再优先选“不是 Windows 光标副本”的那个；只剩副本说明没开 Raw Input 且灵敏度 1.0x，两者本来就一致。
// 只读，不修改 osu! 的任何状态。
static class CursorTracker
{
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);

    public const string MapName = "Local\\osu_filter_sync_cursor";
    public const int Magic = 0x4346534F;

    sealed class Cand
    {
        public string Name;
        public int Refs;
        public FieldInfo Field;    // 静态坐标字段
        public MethodInfo Getter;  // 或返回坐标的静态无参方法
        public FieldInfo X, Y;
        public float Vx, Vy, Px, Py;
        public float MinX = float.MaxValue, MinY = float.MaxValue, MaxX = float.MinValue, MaxY = float.MinValue;
        public int Moved, Same, StillMoved;
        public double Path;
        public readonly List<float[]> Rests = new List<float[]>(); // 鼠标停住时的 {x, y}，和 osRests 一一对应

        public bool Read()
        {
            object v = Field != null ? Field.GetValue(null) : Getter.Invoke(null, null);
            if (v == null) return false;
            Vx = Convert.ToSingle(X.GetValue(v));
            Vy = Convert.ToSingle(Y.GetValue(v));
            return !float.IsNaN(Vx) && !float.IsNaN(Vy);
        }
        public void Mark() { Px = Vx; Py = Vy; }
        public float Span { get { return Math.Max(MaxX - MinX, MaxY - MinY); } }
    }

    static Func<bool> isPlaying;
    static Action<string> log;
    static Func<MethodBase, List<KeyValuePair<OpCode, int>>> readTokens;

    public static void Start(Func<bool> playing, Action<string> logger, Func<MethodBase, List<KeyValuePair<OpCode, int>>> tokens)
    {
        isPlaying = playing;
        log = logger;
        readTokens = tokens;
        new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "osc_cursor" }.Start();
    }

    static void Run()
    {
        try
        {
            using (var map = MemoryMappedFile.CreateOrOpen(MapName, 64))
            using (var view = map.CreateViewAccessor())
            {
                Publish(view, null);
                List<Cand> cands = Scan();
                if (cands.Count == 0) { log("cursor: no candidates"); while (true) { Publish(view, null); Thread.Sleep(500); } }
                Cand best = null;
                while (best == null) best = Identify(cands, view);
                log("cursor: using " + Describe(best));
                int errors = 0;
                while (true)
                {
                    if (isPlaying()) { Publish(view, null); Thread.Sleep(200); continue; }
                    try { if (best.Read()) Publish(view, best); errors = 0; }
                    catch (Exception e) { if (++errors == 100) { log("cursor: read failed " + e.Message); return; } }
                    Thread.Sleep(4);
                }
            }
        }
        catch (Exception e) { log("cursor FATAL " + e); }
    }

    static int seq;
    // 布局：0 magic | 4 序号（奇数 = 正在写）| 8 x | 12 y | 16 TickCount | 20 1=已识别 0=识别中
    static void Publish(MemoryMappedViewAccessor v, Cand c)
    {
        v.Write(4, ++seq);
        Thread.MemoryBarrier();
        v.Write(8, c != null ? c.Vx : 0f);
        v.Write(12, c != null ? c.Vy : 0f);
        v.Write(16, Environment.TickCount);
        v.Write(20, c != null ? 1 : 0);
        v.Write(0, Magic);
        Thread.MemoryBarrier();
        v.Write(4, ++seq);
    }

    // ---------- 1. 静态扫描 ----------
    const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    // 恰好两个数值实例字段 X / Y 的结构体（Vector2、Point、PointF…）
    static bool IsXY(Type t, out FieldInfo x, out FieldInfo y)
    {
        x = y = null;
        if (t == null || !t.IsValueType || t.IsPrimitive || t.IsEnum || t.ContainsGenericParameters) return false;
        FieldInfo[] fs = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (fs.Length != 2) return false;
        foreach (var f in fs)
        {
            if (f.FieldType != typeof(float) && f.FieldType != typeof(int) && f.FieldType != typeof(double)) return false;
            if (string.Equals(f.Name, "X", StringComparison.OrdinalIgnoreCase)) x = f;
            else if (string.Equals(f.Name, "Y", StringComparison.OrdinalIgnoreCase)) y = f;
        }
        return x != null && y != null;
    }

    static List<Cand> Scan()
    {
        var refs = new Dictionary<int, int>();
        var fields = new Dictionary<int, Cand>();
        var getters = new List<KeyValuePair<int, Cand>>();
        Assembly asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => !a.IsDynamic && a.GetName().Name == "osu!");
        if (asm == null) return new List<Cand>();
        Type[] types;
        try { types = asm.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
        foreach (Type t in types)
        {
            try
            {
                if (t.ContainsGenericParameters) continue;
                FieldInfo x, y;
                foreach (FieldInfo f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (!f.IsLiteral && !f.IsInitOnly && IsXY(f.FieldType, out x, out y))
                        fields[f.MetadataToken] = new Cand { Name = t.Name + "." + f.Name, Field = f, X = x, Y = y };
                var methods = t.GetMethods(All).Cast<MethodBase>().Concat(t.GetConstructors(All));
                foreach (MethodBase m in methods)
                {
                    foreach (var ins in readTokens(m))
                    {
                        int n;
                        refs.TryGetValue(ins.Value, out n);
                        refs[ins.Value] = n + 1;
                    }
                    var mi = m as MethodInfo;
                    if (mi != null && mi.IsStatic && !mi.ContainsGenericParameters && mi.GetParameters().Length == 0 && IsXY(mi.ReturnType, out x, out y))
                        getters.Add(new KeyValuePair<int, Cand>(mi.MetadataToken, new Cand { Name = t.Name + "." + mi.Name + "()", Getter = mi, X = x, Y = y }));
                }
            }
            catch { }
        }
        // 字段通过取值方法间接使用时，把取值方法的引用次数算到字段头上
        var list = new List<Cand>();
        foreach (var kv in getters)
        {
            int n;
            refs.TryGetValue(kv.Key, out n);
            var body = readTokens(kv.Value.Getter);
            Cand f;
            if (body.Count == 1 && body[0].Key == OpCodes.Ldsfld && fields.TryGetValue(body[0].Value, out f)) f.Refs += n;
            else if (body.Count <= 3) { kv.Value.Refs = n; list.Add(kv.Value); } // 只接受极简单的取值方法
        }
        foreach (var kv in fields)
        {
            int n;
            refs.TryGetValue(kv.Key, out n);
            kv.Value.Refs += n;
            list.Add(kv.Value);
        }
        list = list.Where(c => c.Refs >= 4).OrderByDescending(c => c.Refs).Take(16).ToList();
        log("cursor: scanned types=" + types.Length + " candidates=" + string.Join(", ", list.Select(c => c.Name + "×" + c.Refs)));
        return list;
    }

    // ---------- 2. 行为识别 ----------
    static Cand Identify(List<Cand> cands, MemoryMappedViewAccessor view)
    {
        foreach (var c in cands)
        {
            c.Moved = c.Same = c.StillMoved = 0;
            c.Path = 0;
            c.Rests.Clear();
            c.MinX = c.MinY = float.MaxValue;
            c.MaxX = c.MaxY = float.MinValue;
        }
        POINT last, now;
        GetCursorPos(out last);
        foreach (var c in cands) { try { c.Read(); } catch { } c.Mark(); }
        int moves = 0, still = 0, quiet = 0;
        bool movedSinceRest = false;
        var osRests = new List<POINT>();
        DateTime nextLog = DateTime.UtcNow.AddSeconds(120);
        while (true)
        {
            Publish(view, null);
            Thread.Sleep(isPlaying() ? 300 : 40); // 40ms 一个窗口，盖过游戏光标晚一两帧的影响
            GetCursorPos(out now);
            int dx = now.X - last.X, dy = now.Y - last.Y;
            last = now;
            bool moving = Math.Abs(dx) + Math.Abs(dy) >= 6;
            bool stopped = dx == 0 && dy == 0;
            quiet = stopped ? quiet + 1 : 0;
            if (moving) moves++;
            if (quiet >= 2) still++;
            foreach (var c in cands)
            {
                try { if (!c.Read()) continue; } catch { continue; }
                float cx = c.Vx - c.Px, cy = c.Vy - c.Py;
                c.Mark();
                bool changed = Math.Abs(cx) + Math.Abs(cy) > 0.5f;
                c.MinX = Math.Min(c.MinX, c.Vx); c.MaxX = Math.Max(c.MaxX, c.Vx);
                c.MinY = Math.Min(c.MinY, c.Vy); c.MaxY = Math.Max(c.MaxY, c.Vy);
                if (moving && changed) { c.Moved++; c.Path += Math.Sqrt(cx * cx + cy * cy); if (cx * dx + cy * dy > 0) c.Same++; }
                if (quiet >= 2 && changed) c.StillMoved++;
            }
            if (quiet == 2 && movedSinceRest)
            {
                osRests.Add(now);
                foreach (var c in cands) c.Rests.Add(new[] { c.Vx, c.Vy });
                movedSinceRest = false;
            }
            if (moving) movedSinceRest = true;
            if (moves >= 25 && still >= 8 && osRests.Count >= 6)
            {
                var ok = cands.Where(c => c.Moved >= moves * 0.5 && c.Same >= c.Moved * 0.85 && c.StillMoved <= still * 0.15
                    && c.Span > 60 && c.MinX > -50 && c.MinY > -50 && c.MaxX < 20000 && c.MaxY < 20000).ToList();
                var left = ok.Where(b => !ok.Any(a => a != b && IsSmaller(b, a, IsOsCopy(a, osRests)))).ToList();
                var own = left.Where(c => !IsOsCopy(c, osRests)).ToList();
                // 只剩 Windows 光标的副本时多收集些证据再定，避免真正的游戏光标只是暂时没达标
                var pick = own.Count > 0 ? own : (moves >= 150 && osRests.Count >= 18 ? left : own);
                if (pick.Count > 0)
                {
                    double top = pick.Max(c => c.Path);
                    log("cursor: matched " + string.Join(" | ", ok.Select(Describe)));
                    return pick.Where(c => c.Path >= top * 0.97).OrderByDescending(c => c.Refs).First();
                }
            }
            if (moves >= 600 || DateTime.UtcNow > nextLog)
            {
                if (moves >= 25) log("cursor: not identified yet, moves=" + moves + " still=" + still + " " + string.Join(" | ", cands.Take(8).Select(Describe)));
                return null; // 清零重来
            }
        }
    }

    // 和 Windows 光标始终只差一个固定偏移（窗口左上角）
    static bool IsOsCopy(Cand c, List<POINT> os)
    {
        for (int axis = 0; axis < 2; axis++)
        {
            float min = float.MaxValue, max = float.MinValue;
            for (int i = 0; i < os.Count; i++)
            {
                float d = c.Rests[i][axis] - (axis == 0 ? os[i].X : os[i].Y);
                min = Math.Min(min, d);
                max = Math.Max(max, d);
            }
            if (max - min > 3) return false;
        }
        return true;
    }

    // b 是不是 a 的等比缩小版。a 是 Windows 光标副本时还要求没有偏移，否则灵敏度低于 1 的游戏光标也会被误判
    static bool IsSmaller(Cand b, Cand a, bool aIsOsCopy)
    {
        var k = new double[2];
        for (int axis = 0; axis < 2; axis++)
        {
            int n = a.Rests.Count;
            double ma = 0, mb = 0, va = 0, cov = 0, worst = 0;
            for (int i = 0; i < n; i++) { ma += a.Rests[i][axis] / n; mb += b.Rests[i][axis] / n; }
            for (int i = 0; i < n; i++)
            {
                double da = a.Rests[i][axis] - ma;
                va += da * da;
                cov += da * (b.Rests[i][axis] - mb);
            }
            if (va < 900) return false; // 这个方向几乎没动过，无法判断
            k[axis] = cov / va;
            double offset = mb - k[axis] * ma;
            for (int i = 0; i < n; i++) worst = Math.Max(worst, Math.Abs(b.Rests[i][axis] - k[axis] * a.Rests[i][axis] - offset));
            float span = b.Rests.Max(r => r[axis]) - b.Rests.Min(r => r[axis]);
            if (k[axis] <= 0.05 || k[axis] >= 0.97 || worst > 1 + 0.01 * span || (aIsOsCopy && Math.Abs(offset) > 2)) return false;
        }
        return Math.Abs(k[0] / k[1] - 1) < 0.05;
    }

    static string Describe(Cand c)
    {
        return new StringBuilder(c.Name).Append(" refs=").Append(c.Refs).Append(" moved=").Append(c.Moved).Append(" same=").Append(c.Same)
            .Append(" still=").Append(c.StillMoved).Append(" path=").Append((int)c.Path)
            .Append(" x=").Append((int)c.MinX).Append("..").Append((int)c.MaxX).Append(" y=").Append((int)c.MinY).Append("..").Append((int)c.MaxY).ToString();
    }
}
