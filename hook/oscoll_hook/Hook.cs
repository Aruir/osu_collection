using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using HarmonyLib;

public static class OsuCollHook
{
    const string Sentinel = "osu_filter_sync";
    const string LeaveSaveMethod = "#=zNqQFb4iQ_M4CK2zm5aFZeSM=";
    static string filterPath = "game_filter.txt";
    static string logPath = "hook_log.txt";

    static readonly object StateLock = new object();
    static readonly object LogLock = new object();

    static bool filterEnabled;
    static HashSet<string> filterSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static string collectionName = "";
    static volatile bool pending = true;
    static object appliedInstance;
    static long lastStamp = -1;
    static long lastLen = -1;
    static bool patched;

    static Type ssType;
    static Type beatmapType;
    static MethodInfo matcherMethod;
    static MethodInfo getterMethod;
    static MethodInfo refreshMethod;
    static FieldInfo md5Field;
    static FieldInfo treeMgrField;
    static FieldInfo tbField;
    static object ssInstance;
    static string dataDir = "";
    static string selectedPath = "selected.txt";
    static string statePath = "game_state.txt";
    static MethodInfo selectMethod;
    static MethodInfo select2Method;
    static string lastSelectedMd5 = "";
    [ThreadStatic] static bool matcherBypass;
    static MemberInfo loadingMember;
    static FieldInfo modeField;
    static bool lastStatePlaying;
    static bool stateWrittenOnce;
    static long lastStateWriteTicks;

    static int lastLogMinute = -1;
    static int inited;

    static void Log(string s)
    {
        lock (LogLock)
        {
            try { File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\n"); } catch { }
        }
    }

    static void LogOnce(string s)
    {
        int m = DateTime.Now.Minute;
        if (m != lastLogMinute) { lastLogMinute = m; Log(s); }
    }

    static void ScheduleLiveRefresh()
    {
        try
        {
            object ss;
            lock (StateLock) ss = ssInstance;
            if (ss == null || refreshMethod == null) return;
            Form form = null;
            try
            {
                foreach (Form f in Application.OpenForms)
                {
                    if (f == null || !f.IsHandleCreated) continue;
                    form = f;
                    if (string.Equals(f.Text, "osu!", StringComparison.Ordinal)) break;
                }
            }
            catch { }
            if (form == null) { LogOnce("no winforms form for live refresh"); return; }
            Action act = delegate
            {
                try
                {
                    lock (StateLock) { pending = false; appliedInstance = filterEnabled ? ss : null; }
                    refreshMethod.Invoke(ss, new object[] { true });
                    Log("live refresh enabled=" + filterEnabled + " md5=" + filterSet.Count);
                }
                catch (Exception e) { LogOnce("live refresh error " + e.Message); }
            };
            try { form.BeginInvoke(act); }
            catch (Exception e) { LogOnce("live refresh schedule error " + e.Message); }
        }
        catch (Exception e) { LogOnce("schedule error " + e.Message); }
    }

    static void SetPaths(string filter)
    {
        string dir = Path.GetDirectoryName(filter);
        if (!string.IsNullOrEmpty(dir)) { logPath = Path.Combine(dir, "hook_log.txt"); dataDir = dir; selectedPath = Path.Combine(dir, "selected.txt"); statePath = Path.Combine(dir, "game_state.txt"); }
        filterPath = filter;
    }

    public static int Initialize(string arg)
    {
        if (System.Threading.Interlocked.Exchange(ref inited, 1) == 1)
        {
            // 主程序换了文件夹（或重启）后再次注入：不重复打补丁，只改用新的数据目录
            if (!string.IsNullOrEmpty(arg) && !string.Equals(arg, filterPath, StringComparison.OrdinalIgnoreCase))
            {
                SetPaths(arg);
                Log("== already initialized, switched to " + arg);
                lastStamp = lastLen = -1;
            }
            else Log("already initialized, skip");
            return 0;
        }
        try
        {
            if (!string.IsNullOrEmpty(arg))
            {
                SetPaths(arg);
            }
            Log("== osu_coll_hook init pid=" + Process.GetCurrentProcess().Id + " filter=" + filterPath + " arg=" + arg);
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
            LoadFilter(true);
            try { if (File.Exists(filterPath)) { var fi = new FileInfo(filterPath); lastStamp = fi.LastWriteTimeUtc.Ticks; lastLen = fi.Length; } } catch { }
            new Thread(Work) { IsBackground = true }.Start();
            new Thread(Monitor) { IsBackground = true }.Start();
        }
        catch (Exception e) { Log("init fail " + e); }
        return 0;
    }

    static Assembly Resolve(object sender, ResolveEventArgs args)
    {
        try
        {
            string name = new AssemblyName(args.Name).Name;
            string ownDir = Path.GetDirectoryName(typeof(OsuCollHook).Assembly.Location ?? "");
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            foreach (var dir in new[] { ownDir, baseDir })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                string p = Path.Combine(dir, name + ".dll");
                if (File.Exists(p)) return Assembly.LoadFrom(p);
            }
        }
        catch { }
        return null;
    }

    // ---------- filter file ----------
    static void LoadFilter(bool initial)
    {
        try
        {
            bool en = false;
            string coll = "";
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(filterPath))
            {
                string text;
                using (var fs = new FileStream(filterPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8, true))
                {
                    text = sr.ReadToEnd();
                }
                string[] allLines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                bool complete = false;
                for (int i = allLines.Length - 1; i >= 0; i--)
                {
                    string t = allLines[i].Trim();
                    if (t.Length == 0) continue;
                    complete = t == "#end";
                    break;
                }
                if (!complete) return; // 文件正在写入（或不是本版本格式）：保持上一次筛选，写完后再载入
                foreach (var raw in allLines)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    if (k == "enabled") en = v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
                    else if (k == "collection") coll = v;
                    else if (k == "md5")
                    {
                        foreach (var t in v.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string x = t.Trim().ToLowerInvariant();
                            if (x.Length == 32) set.Add(x);
                        }
                    }
                }
            }
            bool changed = false;
            lock (StateLock)
            {
                changed = initial || en != filterEnabled || set.Count != filterSet.Count || !set.SetEquals(filterSet) || coll != collectionName;
                filterEnabled = en;
                filterSet = set;
                collectionName = coll;
                if (changed)
                {
                    pending = true;
                    appliedInstance = null;
                    Log("filter loaded enabled=" + en + " md5=" + set.Count + " collection=" + coll + " (changed)");
                }
            }
            if (changed && patched) ScheduleLiveRefresh();
        }
        catch (Exception e) { Log("LoadFilter error " + e.Message); }
    }

    static void Monitor()
    {
        while (true)
        {
            try
            {
                bool exists = File.Exists(filterPath);
                if (exists)
                {
                    var fi = new FileInfo(filterPath);
                    long st = fi.LastWriteTimeUtc.Ticks, ln = fi.Length;
                    if (st != lastStamp || ln != lastLen) { lastStamp = st; lastLen = ln; LoadFilter(false); }
                }
                else if (lastStamp != 0 || lastLen != 0)
                {
                    lastStamp = 0; lastLen = 0;
                    lock (StateLock)
                    {
                        if (filterEnabled || filterSet.Count > 0)
                        {
                            filterEnabled = false;
                            filterSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            collectionName = "";
                            pending = true;
                            appliedInstance = null;
                            Log("filter file gone -> disabled");
                        }
                    }
                }
            }
            catch (Exception e) { LogOnce("Monitor error " + e.Message); }
            try { PollGameState(); } catch { }
            Thread.Sleep(400);
        }
    }

    static void PollGameState()
    {
        try
        {
            bool playing = false;
            if (modeField != null)
            {
                object v = modeField.GetValue(null);
                if (v != null && string.Equals(v.ToString(), "Play", StringComparison.Ordinal)) playing = true;
            }
            long now = DateTime.UtcNow.Ticks;
            bool changed = !stateWrittenOnce || playing != lastStatePlaying;
            if (changed || now - lastStateWriteTicks >= TimeSpan.TicksPerSecond)
            {
                stateWrittenOnce = true;
                lastStatePlaying = playing;
                lastStateWriteTicks = now;
                string text = "playing=" + (playing ? "1" : "0") + "\npid=" + Process.GetCurrentProcess().Id + "\nhb=" + now + "\n#end\n";
                File.WriteAllText(statePath, text, new UTF8Encoding(false));
            }
        }
        catch (Exception e) { LogOnce("state write error " + e.Message); }
    }

    // ---------- IL helpers ----------
    class Ins { public OpCode Op; public int Token; }
    static readonly OpCode[] OneByte = new OpCode[256];
    static readonly OpCode[] TwoByte = new OpCode[256];

    static void InitOpCodes()
    {
        if (OneByte[0x20].Size != 0) return;
        foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            if (f.FieldType != typeof(OpCode)) continue;
            var op = (OpCode)f.GetValue(null);
            ushort v = (ushort)op.Value;
            if (v < 0x100) OneByte[v] = op; else TwoByte[v & 0xff] = op;
        }
    }

    static List<Ins> ReadIns(MethodBase m)
    {
        var list = new List<Ins>();
        MethodBody body;
        try { body = m.GetMethodBody(); } catch { return list; }
        if (body == null) return list;
        byte[] il = body.GetILAsByteArray();
        if (il == null) return list;
        int i = 0;
        while (i < il.Length)
        {
            OpCode op;
            byte b = il[i++];
            if (b == 0xfe) { if (i >= il.Length) break; op = TwoByte[il[i++]]; if (op.Size == 0) break; }
            else { op = OneByte[b]; if (op.Size == 0) break; }
            int tok = 0, size = 0;
            switch (op.OperandType)
            {
                case OperandType.InlineNone: size = 0; break;
                case OperandType.ShortInlineBrTarget: case OperandType.ShortInlineI: case OperandType.ShortInlineVar: size = 1; break;
                case OperandType.InlineVar: size = 2; break;
                case OperandType.InlineBrTarget: case OperandType.InlineField: case OperandType.InlineMethod:
                case OperandType.InlineSig: case OperandType.InlineString: case OperandType.InlineTok:
                case OperandType.InlineType: case OperandType.InlineI: case OperandType.ShortInlineR: size = 4; break;
                case OperandType.InlineSwitch: if (i + 4 > il.Length) return list; int n = BitConverter.ToInt32(il, i); size = 4 + 4 * n; break;
                case OperandType.InlineI8: case OperandType.InlineR: size = 8; break;
                default: size = 0; break;
            }
            if ((op.OperandType == OperandType.InlineString || op.OperandType == OperandType.InlineField || op.OperandType == OperandType.InlineMethod) && i + 4 <= il.Length) tok = BitConverter.ToInt32(il, i);
            i += size;
            list.Add(new Ins { Op = op, Token = tok });
        }
        return list;
    }

    // 方法里访问静态字段、调用方法的指令和元数据标记（CursorTracker 统计引用次数用）
    static List<KeyValuePair<OpCode, int>> FieldAndCallTokens(MethodBase m)
    {
        var list = new List<KeyValuePair<OpCode, int>>();
        foreach (var i in ReadIns(m))
            if (i.Op == OpCodes.Ldsfld || i.Op == OpCodes.Ldsflda || i.Op == OpCodes.Call || i.Op == OpCodes.Callvirt)
                list.Add(new KeyValuePair<OpCode, int>(i.Op, i.Token));
        return list;
    }

    static bool MatchSig(List<Ins> ins, OpCode[] sig)
    {
        int k = 0;
        for (int i = 0; i < ins.Count; i++)
        {
            if (ins[i].Op == sig[k]) { k++; if (k == sig.Length) return true; }
            else k = 0;
        }
        return false;
    }

    static string TN(Type t)
    {
        if (t == null) return "<null>";
        if (t.IsByRef) return TN(t.GetElementType()) + "&";
        if (t.IsArray) return TN(t.GetElementType()) + "[]";
        if (t.IsGenericType)
        {
            string n = t.Name; int idx = n.IndexOf('`'); if (idx > 0) n = n.Substring(0, idx);
            return n + "<" + string.Join(",", t.GetGenericArguments().Select(TN).ToArray()) + ">";
        }
        return t.Name;
    }

    static Type FindSongSelection()
    {
        OpCode[] sigChoose = new[] { OpCodes.Ldfld, OpCodes.Ldfld, OpCodes.Ldloc_0, OpCodes.Callvirt, OpCodes.Ldarg_0, OpCodes.Ldfld, OpCodes.Ldloc_0, OpCodes.Box, OpCodes.Ldc_I4_1, OpCodes.Callvirt };
        foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (a.IsDynamic || a.GetName().Name != "osu!") continue;
            Type[] ts;
            try { ts = a.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types.Where(x => x != null).ToArray(); }
            foreach (var t in ts)
            {
                if (t == null) continue;
                MethodInfo[] ms;
                try { ms = t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); } catch { continue; }
                foreach (var m in ms)
                {
                    var ins = ReadIns(m);
                    if (ins.Count < 5) continue;
                    if (MatchSig(ins, sigChoose)) return t;
                }
            }
        }
        return null;
    }

    // ---------- setup ----------
    static void Work()
    {
        try
        {
            InitOpCodes();
            DateTime deadline = DateTime.UtcNow.AddMinutes(10);
            while (DateTime.UtcNow < deadline)
            {
                try { ssType = FindSongSelection(); } catch { ssType = null; }
                if (ssType != null) break;
                Thread.Sleep(500);
            }
            if (ssType == null) { Log("SongSelection not found, abort"); return; }
            Log("SongSelection=" + ssType.FullName);

            foreach (var m in ssType.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var ps = m.GetParameters();
                if (ps.Length == 2 && ps[1].ParameterType == typeof(string) && m.ReturnType == typeof(bool))
                {
                    Log("candidate matcher: " + m.Name + "(" + TN(ps[0].ParameterType) + ", string)");
                    if (ps[0].ParameterType != typeof(string) && !ps[0].ParameterType.IsPrimitive)
                        matcherMethod = m;
                }
            }
            if (matcherMethod == null) { Log("no matcher candidate, abort"); return; }
            beatmapType = matcherMethod.GetParameters()[0].ParameterType;
            md5Field = beatmapType.GetField("#=zzeiYkIvhxE_anB2E2w==", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Log("md5Field=" + (md5Field == null ? "NOT FOUND" : "ok"));

            tbField = ssType.GetField("#=z6Sa2psaDuy99", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (tbField != null)
            {
                Type tbType = tbField.FieldType;
                getterMethod = tbType.GetMethod("#=zVSGQcFE=", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (getterMethod == null)
                {
                    var prop = tbType.GetProperty("Text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (prop != null) getterMethod = prop.GetGetMethod(true);
                }
            }
            if (getterMethod == null) { Log("textbox getter not found, abort"); return; }
            Log("getter=" + getterMethod.DeclaringType.Name + "." + getterMethod.Name);

            refreshMethod = ssType.GetMethod("#=z4l60fR8=", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly, null, new[] { typeof(bool) }, null);
            if (refreshMethod == null) { Log("refresh method not found, abort"); return; }

            foreach (var m in ssType.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                var ps = m.GetParameters();
                if (ps.Length == 2 && m.ReturnType == typeof(void) && beatmapType.IsAssignableFrom(ps[1].ParameterType) && !ps[0].ParameterType.IsPrimitive)
                {
                    if (m.Name == "#=zf1ZvroT7kWXFbDldswCh0J7DjJKGBGiqjg==" || selectMethod == null) selectMethod = m;
                }
                else if (ps.Length == 1 && m.ReturnType == typeof(void) && m.Name == "#=z5emUyfQ=" && beatmapType.IsAssignableFrom(ps[0].ParameterType))
                {
                    select2Method = m;
                }
            }
            Log("selectMethod=" + (selectMethod == null ? "NOT FOUND" : selectMethod.Name) + " select2=" + (select2Method == null ? "NOT FOUND" : select2Method.Name));

            treeMgrField = ssType.GetField("#=z9SKqesSyPGuj7WStlw==", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (treeMgrField != null)
            {
                Type tm = treeMgrField.FieldType;
                var p = tm.GetProperty("#=zsJUL5f6snypa", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (p != null && p.CanRead) loadingMember = p;
                else
                {
                    var f2 = tm.GetField("#=zsJUL5f6snypa", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (f2 != null) loadingMember = f2;
                }
            }
            Log("loadingMember=" + (loadingMember == null ? "NOT FOUND" : loadingMember.Name));

            try
            {
                Type st = null;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (a.IsDynamic || a.GetName().Name != "osu!") continue;
                    try { st = a.GetType("#=zm6VPhZOOuFJllBS_MQ=="); } catch { }
                    if (st != null) break;
                }
                if (st != null)
                    modeField = st.GetField("#=zFbIkQN8=", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            }
            catch { }
            Log("modeField=" + (modeField == null ? "NOT FOUND" : "ok"));

            var harmony = new Harmony("furo.oscoll.hook");
            harmony.Patch(getterMethod, postfix: new HarmonyMethod(typeof(OsuCollHook).GetMethod("GetterPostfix", BindingFlags.Static | BindingFlags.Public)));
            Log("patched getter");
            harmony.Patch(matcherMethod,
                prefix: new HarmonyMethod(typeof(OsuCollHook).GetMethod("MatcherPrefix", BindingFlags.Static | BindingFlags.Public)),
                postfix: new HarmonyMethod(typeof(OsuCollHook).GetMethod("MatcherPostfix", BindingFlags.Static | BindingFlags.Public)));
            Log("patched matcher " + matcherMethod.Name);
            harmony.Patch(refreshMethod, prefix: new HarmonyMethod(typeof(OsuCollHook).GetMethod("RefreshPrefix", BindingFlags.Static | BindingFlags.Public)));
            Log("patched refresh " + refreshMethod.Name);
            if (selectMethod != null)
            {
                harmony.Patch(selectMethod, prefix: new HarmonyMethod(typeof(OsuCollHook).GetMethod("SelectPrefix", BindingFlags.Static | BindingFlags.Public)));
                Log("patched select " + selectMethod.Name);
            }
            if (select2Method != null)
            {
                harmony.Patch(select2Method, prefix: new HarmonyMethod(typeof(OsuCollHook).GetMethod("SelectPrefix", BindingFlags.Static | BindingFlags.Public)));
                Log("patched select2 " + select2Method.Name);
            }

            patched = true;
            Log("ALL PATCHED");
            CursorTracker.Start(() => lastStatePlaying, Log, FieldAndCallTokens);
        }
        catch (Exception e) { Log("Work FATAL " + e); }
    }

    static bool IsLoading(object __instance)
    {
        try
        {
            if (treeMgrField == null || loadingMember == null) return false;
            object mgr = treeMgrField.GetValue(__instance);
            if (mgr == null) return false;
            object v = loadingMember is PropertyInfo ? ((PropertyInfo)loadingMember).GetValue(mgr, null) : ((FieldInfo)loadingMember).GetValue(mgr);
            return v is bool && (bool)v;
        }
        catch { return false; }
    }

    // ---------- Harmony patches ----------
    static bool IsLeaveSaveCaller()
    {
        try
        {
            var st = new StackTrace(false);
            int max = Math.Min(st.FrameCount, 10);
            for (int i = 0; i < max; i++)
            {
                var fm = st.GetFrame(i);
                if (fm == null) continue;
                var m = fm.GetMethod();
                if (m != null && m.Name == LeaveSaveMethod) return true;
            }
        }
        catch { }
        return false;
    }

    public static void GetterPostfix(object __instance, ref string __result)
    {
        try
        {
            if (!patched) return;
            bool en;
            lock (StateLock) en = filterEnabled;
            if (!en) return;
            if (IsLeaveSaveCaller()) return;
            object ss;
            lock (StateLock) ss = ssInstance;
            if (ss == null || tbField == null) return;
            try { if (!ReferenceEquals(tbField.GetValue(ss), __instance)) return; } catch { return; }
            if (string.IsNullOrEmpty(__result)) __result = Sentinel;
            else if (!(" " + __result + " ").Contains(" " + Sentinel + " ")) __result = Sentinel + " " + __result;
        }
        catch { }
    }

    static string GetMd5(object bm)
    {
        try
        {
            if (bm == null) return "";
            var f = md5Field;
            if (f != null)
            {
                string v = f.GetValue(bm) as string;
                if (!string.IsNullOrEmpty(v)) return v.ToLowerInvariant();
            }
            // fallback: first 32-hex string field
            foreach (var fi in beatmapType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (fi.FieldType != typeof(string)) continue;
                try
                {
                    string s = fi.GetValue(bm) as string;
                    if (string.IsNullOrEmpty(s) || s.Length != 32) continue;
                    bool hex = true;
                    foreach (char c in s) { if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) { hex = false; break; } }
                    if (hex) return s.ToLowerInvariant();
                }
                catch { }
            }
        }
        catch { }
        return "";
    }

    public static bool MatcherPrefix(object __0, string __1, ref bool __result)
    {
        try
        {
            if (matcherBypass) return true;
            if (!patched) return true;
            bool en; HashSet<string> set;
            lock (StateLock) { en = filterEnabled; set = filterSet; }
            if (!en) return true;
            if (__1 == Sentinel)
            {
                __result = set.Contains(GetMd5(__0));
                return false;
            }
            if (__1 != null && __1.StartsWith(Sentinel + " "))
            {
                string userText = __1.Substring(Sentinel.Length).Trim();
                bool inSet = set.Contains(GetMd5(__0));
                if (userText.Length == 0 || !inSet)
                {
                    __result = false;
                    return false;
                }
                bool r = false;
                matcherBypass = true;
                try { r = (bool)matcherMethod.Invoke(null, new object[] { __0, userText }); }
                catch { r = false; }
                finally { matcherBypass = false; }
                __result = r;
                return false;
            }
        }
        catch (Exception e) { LogOnce("MatcherPrefix error " + e.Message); }
        return true;
    }

    public static void MatcherPostfix(object __0, string __1, ref bool __result)
    {
        try
        {
            if (!patched) return;
            if (__1 == Sentinel) return;
            bool en; HashSet<string> set;
            lock (StateLock) { en = filterEnabled; set = filterSet; }
            if (!en || string.IsNullOrEmpty(__1)) return;
            if (__result) __result = set.Contains(GetMd5(__0));
        }
        catch { }
    }

    public static void SelectPrefix(object __instance, object[] __args)
    {
        try
        {
            if (!patched || __args == null || beatmapType == null) return;
            object bm = null;
            for (int i = 0; i < __args.Length; i++)
            {
                object a = __args[i];
                if (a != null && beatmapType.IsInstanceOfType(a)) { bm = a; break; }
            }
            if (bm == null) return;
            string md5 = GetMd5(bm);
            if (string.IsNullOrEmpty(md5)) return;
            if (md5 == lastSelectedMd5) return;
            lastSelectedMd5 = md5;
            try
            {
                File.WriteAllText(selectedPath, "md5=" + md5 + "\n", Encoding.ASCII);
            }
            catch (Exception e) { LogOnce("write selected error " + e.Message); }
            Log("selected md5=" + md5);
        }
        catch { }
    }

    public static void RefreshPrefix(object __instance, ref bool __0)
    {
        try
        {
            if (!patched) return;
            bool en, pend; object applied;
            lock (StateLock) { en = filterEnabled; pend = pending; applied = appliedInstance; }
            bool need = pend || (en && !ReferenceEquals(applied, __instance));
            if (!need) return;
            if (IsLoading(__instance)) return;
            lock (StateLock)
            {
                pending = false;
                appliedInstance = en ? __instance : null;
                ssInstance = __instance;
            }
            if (!__0) __0 = true;
            Log("force refresh enabled=" + en + " (inst=" + (__instance == null ? "null" : "ok") + ")");
        }
        catch (Exception e) { LogOnce("RefreshPrefix error " + e.Message); }
    }
}
