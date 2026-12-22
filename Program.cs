using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OsuFilterSync
{
    // =====================================================================
    // 谱面数据
    // =====================================================================
    internal sealed class BeatmapInfo
    {
        public string FullPath = "";
        public string Md5 = "";
        public string Folder = "";
        public string Title = "", TitleUnicode = "", Artist = "", ArtistUnicode = "", Version = "", Creator = "";
        public int Mode, Total, Sliders, Holds, LnPct;
        public double HP, CS, OD, AR, Bpm, LengthSec;
        public string DisplayTitle { get { return string.IsNullOrEmpty(TitleUnicode) ? Title : TitleUnicode; } }
        public bool Analyzed;
        public double SunnyStar;
        public string KeyType = "", KeyPatterns = "", DominantKey = "", EstDiff = "", ActualAlgo = "";
        public bool DominantKnown;
    }

    internal sealed class ScanResult
    {
        public int FilesTotal, Parsed, Empty, Failed;
        public List<BeatmapInfo> All = new List<BeatmapInfo>();
    }

    internal static class Scanner
    {
        public static string LongPath(string p)
        {
            if (p == null) return "";
            if (p.StartsWith(@"\\?\")) return p;
            if (p.StartsWith(@"\\")) return @"\\?\UNC\" + p.Substring(2);
            return @"\\?\" + p;
        }

        public static string UnLongPath(string p)
        {
            if (p == null) return "";
            if (p.StartsWith(@"\\?\UNC\")) return @"\\" + p.Substring(8);
            if (p.StartsWith(@"\\?\")) return p.Substring(4);
            return p;
        }

        public static string Md5Hex(byte[] data)
        {
            using (MD5 md5 = MD5.Create())
            {
                byte[] h = md5.ComputeHash(data);
                StringBuilder sb = new StringBuilder(32);
                for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static string KeyVal(string line)
        {
            int c = line.IndexOf(':');
            return c < 0 ? "" : line.Substring(c + 1).Trim();
        }

        public static BeatmapInfo ParseOsu(string path)
        {
            byte[] bytes = File.ReadAllBytes(LongPath(path));
            string text = Encoding.UTF8.GetString(bytes);
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            BeatmapInfo bi = new BeatmapInfo();
            bi.FullPath = UnLongPath(path);
            bi.Md5 = Md5Hex(bytes);
            bi.Folder = Path.GetDirectoryName(bi.FullPath) ?? "";
            bool inGeneral = false, inMetadata = false, inHit = false, inDiff = false, inTiming = false;
            int total = 0, sliders = 0, holds = 0;
            double hpV = 0, csV = 0, odV = 0, arV = 0, bpmV = 0, maxEndMs = 0;
            bool hasAr = false;
            string[] lines = text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                if (line[0] == '[' && line[line.Length - 1] == ']')
                {
                    string sec = line.Substring(1, line.Length - 2);
                    inGeneral = sec == "General";
                    inMetadata = sec == "Metadata";
                    inHit = sec == "HitObjects";
                    inDiff = sec == "Difficulty";
                    inTiming = sec == "TimingPoints";
                    continue;
                }
                if (inGeneral)
                {
                    if (line.StartsWith("Mode:", StringComparison.Ordinal)) int.TryParse(KeyVal(line), out bi.Mode);
                }
                else if (inMetadata)
                {
                    if (line.StartsWith("Title:", StringComparison.Ordinal)) bi.Title = KeyVal(line);
                    else if (line.StartsWith("TitleUnicode:", StringComparison.Ordinal)) bi.TitleUnicode = KeyVal(line);
                    else if (line.StartsWith("Artist:", StringComparison.Ordinal)) bi.Artist = KeyVal(line);
                    else if (line.StartsWith("ArtistUnicode:", StringComparison.Ordinal)) bi.ArtistUnicode = KeyVal(line);
                    else if (line.StartsWith("Version:", StringComparison.Ordinal)) bi.Version = KeyVal(line);
                    else if (line.StartsWith("Creator:", StringComparison.Ordinal)) bi.Creator = KeyVal(line);
                }
                else if (inDiff)
                {
                    int c = line.IndexOf(':');
                    string k = c < 0 ? line : line.Substring(0, c).Trim();
                    string v = KeyVal(line);
                    double d;
                    if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) continue;
                    if (k == "HPDrainRate") hpV = d;
                    else if (k == "CircleSize") csV = d;
                    else if (k == "OverallDifficulty") odV = d;
                    else if (k == "ApproachRate") { arV = d; hasAr = true; }
                }
                else if (inTiming)
                {
                    if (bpmV <= 0)
                    {
                        string[] p = line.Split(',');
                        if (p.Length >= 2)
                        {
                            double bl;
                            if (double.TryParse(p[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out bl) && bl > 0)
                                bpmV = 60000.0 / bl;
                        }
                    }
                }
                else if (inHit)
                {
                    string[] p = line.Split(',');
                    if (p.Length < 4) continue;
                    int type;
                    if (!int.TryParse(p[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out type)) continue;
                    total++;
                    if ((type & 2) != 0) sliders++;
                    if ((type & 128) != 0) holds++;
                    double tmMs;
                    if (double.TryParse(p[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tmMs) && tmMs > maxEndMs) maxEndMs = tmMs;
                    if (((type & 128) != 0 || (type & 8) != 0) && p.Length >= 6)
                    {
                        string es = p[5].Trim();
                        int cut = es.IndexOfAny(new char[] { ':', ',' });
                        if (cut >= 0) es = es.Substring(0, cut);
                        double eMs;
                        if (double.TryParse(es, NumberStyles.Float, CultureInfo.InvariantCulture, out eMs) && eMs > maxEndMs) maxEndMs = eMs;
                    }
                }
            }
            bi.Total = total;
            bi.HP = hpV; bi.CS = csV; bi.OD = odV; bi.AR = hasAr ? arV : odV; bi.Bpm = bpmV; bi.LengthSec = maxEndMs / 1000.0;
            bi.Sliders = sliders;
            bi.Holds = holds;
            bi.LnPct = total > 0 ? (int)Math.Round(100.0 * (sliders + holds) / total, MidpointRounding.AwayFromZero) : 0;
            return bi;
        }

        public static ScanResult Scan(string osuDir, BackgroundWorker worker)
        {
            ScanResult res = new ScanResult();
            string songs = Path.Combine(osuDir, "Songs");
            if (!Directory.Exists(songs)) throw new DirectoryNotFoundException("未找到 Songs 文件夹：" + songs);
            List<string> files = new List<string>();
            foreach (string f in Directory.EnumerateFiles(songs, "*.osu", SearchOption.AllDirectories)) files.Add(f);
            res.FilesTotal = files.Count;
            BeatmapInfo[] arr = new BeatmapInfo[files.Count];
            int parsed = 0, empty = 0, failed = 0, done = 0;
            Parallel.For(0, files.Count, delegate(int i)
            {
                try
                {
                    BeatmapInfo bi = ParseOsu(files[i]);
                    if (bi == null) { Interlocked.Increment(ref failed); }
                    else if (bi.Total == 0) { Interlocked.Increment(ref empty); }
                    else
                    {
                        Interlocked.Increment(ref parsed);
                        if (bi.Mode == 3) arr[i] = bi;
                    }
                }
                catch { Interlocked.Increment(ref failed); }
                int d = Interlocked.Increment(ref done);
                if (worker != null && (d % 400 == 0 || d == files.Count))
                {
                    worker.ReportProgress(d * 100 / Math.Max(1, files.Count), "正在扫描 " + d + " / " + files.Count);
                }
            });
            res.Parsed = parsed;
            res.Empty = empty;
            res.Failed = failed;
            Dictionary<string, BeatmapInfo> seen = new Dictionary<string, BeatmapInfo>(StringComparer.Ordinal);
            for (int i = 0; i < arr.Length; i++)
            {
                BeatmapInfo b = arr[i];
                if (b == null) continue;
                string k = b.Md5.ToLowerInvariant();
                if (!seen.ContainsKey(k)) seen[k] = b;
            }
            List<BeatmapInfo> all = new List<BeatmapInfo>(seen.Values);
            all.Sort(delegate(BeatmapInfo a, BeatmapInfo b)
            {
                int c = string.Compare(a.DisplayTitle, b.DisplayTitle, StringComparison.CurrentCultureIgnoreCase);
                if (c != 0) return c;
                c = string.Compare(a.Version, b.Version, StringComparison.CurrentCultureIgnoreCase);
                if (c != 0) return c;
                return string.Compare(a.Md5, b.Md5, StringComparison.Ordinal);
            });
            res.All = all;
            return res;
        }
    }

    // =====================================================================
    // ManiaMapAnalyser (Mixed) 批处理
    // =====================================================================
    internal static class ScanCacheStore
    {
        private static string Enc(string s)
        {
            if (s == null) s = "";
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
        }

        private static string Dec(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
            catch { return ""; }
        }

        public static string CachePath { get { return Path.Combine(AnalyzerService.BaseDir, "scan_cache.tsv"); } }

        public static void Save(string osuDir, ScanResult r)
        {
            try
            {
                if (r == null) return;
                string dir = (osuDir ?? "").Trim().TrimEnd('\\', '/');
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("OFS_SCAN_CACHE\t1\t" + Enc(dir) + "\t" + DateTime.Now.ToString("o", CultureInfo.InvariantCulture) + "\t" +
                    r.FilesTotal.ToString(CultureInfo.InvariantCulture) + "\t" + r.Parsed.ToString(CultureInfo.InvariantCulture) + "\t" +
                    r.Empty.ToString(CultureInfo.InvariantCulture) + "\t" + r.Failed.ToString(CultureInfo.InvariantCulture));
                for (int i = 0; i < r.All.Count; i++)
                {
                    BeatmapInfo b = r.All[i];
                    sb.AppendLine(string.Join("\t", new string[] {
                        (b.Md5 ?? "").ToLowerInvariant(), Enc(b.FullPath), Enc(b.Folder), Enc(b.Title), Enc(b.TitleUnicode),
                        Enc(b.Artist), Enc(b.ArtistUnicode), Enc(b.Version), Enc(b.Creator),
                        b.Mode.ToString(CultureInfo.InvariantCulture), b.Total.ToString(CultureInfo.InvariantCulture),
                        b.Sliders.ToString(CultureInfo.InvariantCulture), b.Holds.ToString(CultureInfo.InvariantCulture),
                        b.LnPct.ToString(CultureInfo.InvariantCulture),
                        b.HP.ToString("R", CultureInfo.InvariantCulture), b.CS.ToString("R", CultureInfo.InvariantCulture),
                        b.OD.ToString("R", CultureInfo.InvariantCulture), b.AR.ToString("R", CultureInfo.InvariantCulture),
                        b.Bpm.ToString("R", CultureInfo.InvariantCulture), b.LengthSec.ToString("R", CultureInfo.InvariantCulture)
                    }));
                }
                string path = CachePath;
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                File.Copy(tmp, path, true);
                try { File.Delete(tmp); } catch { }
            }
            catch { }
        }

        public static ScanResult TryLoad(string osuDir)
        {
            try
            {
                string want = (osuDir ?? "").Trim().TrimEnd('\\', '/');
                if (want.Length == 0) return null;
                string path = CachePath;
                if (!File.Exists(path)) return null;
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                if (lines.Length == 0) return null;
                string[] h = lines[0].Split('\t');
                if (h.Length < 8 || h[0] != "OFS_SCAN_CACHE" || h[1] != "1") return null;
                string cachedDir = Dec(h[2]).Trim().TrimEnd('\\', '/');
                if (!string.Equals(cachedDir, want, StringComparison.OrdinalIgnoreCase)) return null;
                ScanResult r = new ScanResult();
                int.TryParse(h[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out r.FilesTotal);
                int.TryParse(h[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out r.Parsed);
                int.TryParse(h[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out r.Empty);
                int.TryParse(h[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out r.Failed);
                for (int i = 1; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (string.IsNullOrEmpty(line)) continue;
                    string[] p = line.Split('\t');
                    if (p.Length < 20) continue;
                    if (p[0].Length != 32) continue;
                    BeatmapInfo b = new BeatmapInfo();
                    b.Md5 = p[0].ToLowerInvariant();
                    b.FullPath = Dec(p[1]);
                    b.Folder = Dec(p[2]);
                    b.Title = Dec(p[3]);
                    b.TitleUnicode = Dec(p[4]);
                    b.Artist = Dec(p[5]);
                    b.ArtistUnicode = Dec(p[6]);
                    b.Version = Dec(p[7]);
                    b.Creator = Dec(p[8]);
                    int.TryParse(p[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out b.Mode);
                    int.TryParse(p[10], NumberStyles.Integer, CultureInfo.InvariantCulture, out b.Total);
                    int.TryParse(p[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out b.Sliders);
                    int.TryParse(p[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out b.Holds);
                    int.TryParse(p[13], NumberStyles.Integer, CultureInfo.InvariantCulture, out b.LnPct);
                    double.TryParse(p[14], NumberStyles.Float, CultureInfo.InvariantCulture, out b.HP);
                    double.TryParse(p[15], NumberStyles.Float, CultureInfo.InvariantCulture, out b.CS);
                    double.TryParse(p[16], NumberStyles.Float, CultureInfo.InvariantCulture, out b.OD);
                    double.TryParse(p[17], NumberStyles.Float, CultureInfo.InvariantCulture, out b.AR);
                    double.TryParse(p[18], NumberStyles.Float, CultureInfo.InvariantCulture, out b.Bpm);
                    double.TryParse(p[19], NumberStyles.Float, CultureInfo.InvariantCulture, out b.LengthSec);
                    r.All.Add(b);
                }
                if (r.All.Count == 0) return null;
                return r;
            }
            catch { return null; }
        }
    }

    // =====================================================================
    // ManiaMapAnalyser (Mixed) 批处理
    // =====================================================================
    internal sealed class AnalyzerItem
    {
        public double Star;
        public int Pct;
        public string Actual = "";
        public string Category = "";
        public string ModeTag = "";
        public string EstDiff = "";
        public string KeyPatterns = "";
        public bool DominantKnown;
        public string DominantKey = "";
    }

    internal sealed class AnalyzeOutcome
    {
        public int Total, Done, Cached, Failed;
        public List<string> Errors = new List<string>();
    }

    internal static class AnalyzerService
    {
        private static Dictionary<string, AnalyzerItem> cache;
        private static readonly object cacheLock = new object();

        public static string BaseDir { get { return AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar); } }
        public static string AnalyzerDir { get { return Path.Combine(BaseDir, "analyzer"); } }
        public static string ScriptPath { get { return Path.Combine(AnalyzerDir, "analyze_batch.mjs"); } }
        public static string CachePath { get { return Path.Combine(BaseDir, "analyzer_cache.tsv"); } }

        public static string NodePath
        {
            get
            {
                try
                {
                    string[] cand = new string[] {
                        Path.Combine(BaseDir, "node", "node.exe"),
                        Path.Combine(BaseDir, "node.exe"),
                        Path.Combine(AnalyzerDir, "node.exe"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "nodejs", "node.exe"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe")
                    };
                    for (int i = 0; i < cand.Length; i++)
                        if (File.Exists(cand[i])) return cand[i];
                    string path = Environment.GetEnvironmentVariable("PATH") ?? "";
                    string[] dirs = path.Split(';');
                    for (int i = 0; i < dirs.Length; i++)
                    {
                        string d = (dirs[i] ?? "").Trim().Trim('"');
                        if (d.Length == 0) continue;
                        try
                        {
                            string exe = Path.Combine(d, "node.exe");
                            if (File.Exists(exe)) return exe;
                        }
                        catch { }
                    }
                }
                catch { }
                return null;
            }
        }

        public static bool Available(out string why)
        {
            why = "";
            if (!File.Exists(ScriptPath)) { why = "缺少分析器脚本：" + ScriptPath; return false; }
            if (!Directory.Exists(Path.Combine(AnalyzerDir, "node_modules"))) { why = "缺少分析器依赖（node_modules）：" + Path.Combine(AnalyzerDir, "node_modules"); return false; }
            if (NodePath == null) { why = "未找到 Node.js：请把便携版 node.exe 放到程序目录的 node\\ 文件夹，或安装 Node.js 并加入 PATH。"; return false; }
            return true;
        }

        private static string Enc(string s)
        {
            if (s == null) s = "";
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
        }

        private static string Dec(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
            catch { return ""; }
        }

        public static void EnsureCache()
        {
            if (cache != null) return;
            lock (cacheLock)
            {
                if (cache != null) return;
                Dictionary<string, AnalyzerItem> d = new Dictionary<string, AnalyzerItem>(StringComparer.Ordinal);
                try
                {
                    if (File.Exists(CachePath))
                    {
                        string[] lines = File.ReadAllLines(CachePath, Encoding.UTF8);
                        for (int i = 0; i < lines.Length; i++)
                        {
                            string line = lines[i];
                            if (line == null || line.Length == 0) continue;
                            string[] p = line.Split('\t');
                            if (p.Length < 7) continue;
                            if (p[0].Length != 32) continue;
                            AnalyzerItem it = new AnalyzerItem();
                            double st;
                            if (!double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out st)) continue;
                            int pc;
                            int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out pc);
                            it.Star = st;
                            it.Pct = pc;
                            it.Actual = Dec(p[3]);
                            it.Category = Dec(p[4]);
                            it.ModeTag = Dec(p[5]);
                            it.EstDiff = Dec(p[6]);
                            it.KeyPatterns = p.Length > 7 ? Dec(p[7]) : "";
                            it.DominantKnown = p.Length > 8;
                            it.DominantKey = p.Length > 8 ? Dec(p[8]) : "";
                            d[p[0].ToLowerInvariant()] = it;
                        }
                    }
                }
                catch { }
                cache = d;
            }
        }

        public static void ApplyCache(BeatmapInfo bi)
        {
            if (bi == null || string.IsNullOrEmpty(bi.Md5)) return;
            EnsureCache();
            AnalyzerItem it;
            bool hit;
            lock (cacheLock) hit = cache.TryGetValue(bi.Md5.ToLowerInvariant(), out it); // 后台分析可能正在写
            if (hit)
            {
                bi.Analyzed = true;
                bi.SunnyStar = it.Star;
                bi.KeyType = it.Category ?? "";
                bi.KeyPatterns = it.KeyPatterns ?? "";
                bi.DominantKnown = it.DominantKnown;
                bi.DominantKey = it.DominantKnown ? (it.DominantKey ?? "") : "";
                bi.EstDiff = it.EstDiff ?? "";
                bi.ActualAlgo = it.Actual ?? "";
            }
        }

        private static Dictionary<string, AnalyzerItem> SnapshotCache()
        {
            lock (cacheLock) return new Dictionary<string, AnalyzerItem>(cache, StringComparer.Ordinal);
        }

        private static void SaveCache()
        {
            try
            {
                List<string> lines = new List<string>();
                foreach (KeyValuePair<string, AnalyzerItem> kv in SnapshotCache())
                {
                    AnalyzerItem v = kv.Value;
                    lines.Add(kv.Key + "\t" + v.Star.ToString("R", CultureInfo.InvariantCulture) + "\t" +
                        v.Pct.ToString(CultureInfo.InvariantCulture) + "\t" + Enc(v.Actual) + "\t" +
                        Enc(v.Category) + "\t" + Enc(v.ModeTag) + "\t" + Enc(v.EstDiff) + "\t" + Enc(v.KeyPatterns) + "\t" +
                        Enc(v.DominantKey));
                }
                string tmp = CachePath + ".tmp";
                File.WriteAllLines(tmp, lines.ToArray(), new UTF8Encoding(false));
                if (File.Exists(CachePath)) File.Delete(CachePath);
                File.Move(tmp, CachePath);
            }
            catch { }
        }

        private static bool RunBatch(List<BeatmapInfo> todo, List<int> pending, int[] status, AnalyzeOutcome o, BackgroundWorker worker, Func<bool> cancel, int threads)
        {
            StringBuilder mb = new StringBuilder();
            Dictionary<string, int> pathToGlobal = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int k = 0; k < pending.Count; k++)
            {
                int gi = pending[k];
                string path = todo[gi].FullPath ?? "";
                mb.AppendLine(path);
                pathToGlobal[path] = gi;
                try { pathToGlobal[Scanner.LongPath(path)] = gi; } catch { }
            }
            string manifest = Path.Combine(BaseDir, "analyzer_manifest_" + Process.GetCurrentProcess().Id + ".txt");
            File.WriteAllText(manifest, mb.ToString(), new UTF8Encoding(false));
            Process p = null;
            int reported = 0;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = NodePath ?? "node";
                psi.Arguments = "\"" + ScriptPath + "\" \"" + manifest + "\"";
                psi.WorkingDirectory = AnalyzerDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = new UTF8Encoding(false);
                psi.StandardErrorEncoding = new UTF8Encoding(false);
                if (threads > 0) psi.EnvironmentVariables["OSU_FILTER_ANALYZE_WORKERS"] = threads.ToString(CultureInfo.InvariantCulture);
                try { p = Process.Start(psi); }
                catch (Exception ex) { throw new InvalidOperationException("无法启动分析器 node.exe（" + psi.FileName + "）：" + ex.Message); }
                if (p == null) throw new InvalidOperationException("无法启动分析器 node.exe（" + psi.FileName + "）。");
                if (cancel != null) { try { p.PriorityClass = ProcessPriorityClass.Idle; } catch { } }
                StringBuilder errBuf = new StringBuilder();
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (errBuf) { if (errBuf.Length < 4000) errBuf.AppendLine(e.Data); }
                };
                p.BeginErrorReadLine();
                object lineLock = new object();
                DateTime lastData = DateTime.UtcNow;
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (lineLock)
                    {
                        lastData = DateTime.UtcNow;
                        string[] f = e.Data.Split('\t');
                        if (f.Length == 0) return;
                        if (f[0] == "P" && f.Length >= 3)
                        {
                            int d1, t1;
                            int.TryParse(f[1], out d1);
                            int.TryParse(f[2], out t1);
                            if (worker != null && t1 > 0)
                            {
                                int processed = o.Done + o.Failed;
                                int pct = (int)((long)processed * 100 / Math.Max(1, o.Total));
                                if (pct > 100) pct = 100;
                                worker.ReportProgress(pct, string.Format("正在分析（Mixed） {0} / {1}", processed, o.Total));
                            }
                        }
                        else if (f[0] == "R" && f.Length >= 9)
                        {
                            int local;
                            if (!int.TryParse(f[1], out local) || local < 0 || local >= pending.Count) return;
                            int gi = pending[local];
                            if (status[gi] != 0) return;
                            string md5 = f[2].ToLowerInvariant();
                            double st;
                            if (!double.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out st)) return;
                            int pc;
                            int.TryParse(f[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out pc);
                            AnalyzerItem it = new AnalyzerItem();
                            it.Star = st;
                            it.Pct = pc;
                            it.Actual = Dec(f[5]);
                            it.Category = Dec(f[6]);
                            it.ModeTag = Dec(f[7]);
                            it.EstDiff = Dec(f[8]);
                            it.KeyPatterns = f.Length > 9 ? Dec(f[9]) : "";
                            it.DominantKey = f.Length > 10 ? Dec(f[10]) : "";
                            it.DominantKnown = f.Length > 10;
                            lock (cacheLock) { cache[md5] = it; }
                            BeatmapInfo bi = todo[gi];
                            bi.Analyzed = true;
                            bi.SunnyStar = st;
                            bi.KeyType = it.Category;
                            bi.KeyPatterns = it.KeyPatterns;
                            bi.DominantKnown = it.DominantKnown;
                            bi.DominantKey = it.DominantKey;
                            bi.EstDiff = it.EstDiff;
                            bi.ActualAlgo = it.Actual;
                            status[gi] = 1;
                            o.Done++;
                            reported++;
                        }
                        else if (f[0] == "E" && f.Length >= 3)
                        {
                            string epath = Dec(f[1]);
                            string emsg = Dec(f[2]);
                            int gi;
                            if (!pathToGlobal.TryGetValue(epath, out gi) && !pathToGlobal.TryGetValue(Scanner.LongPath(epath), out gi))
                            {
                                lock (errBuf) { if (errBuf.Length < 4000) errBuf.AppendLine("E " + emsg); }
                                return;
                            }
                            if (status[gi] != 0) return;
                            status[gi] = 2;
                            o.Failed++;
                            reported++;
                            if (o.Errors.Count < 20) o.Errors.Add(epath + " : " + emsg);
                        }
                    }
                };
                p.BeginOutputReadLine();
                bool exited = false;
                while (!(exited = p.WaitForExit(cancel != null ? 200 : 1000)))
                {
                    if (cancel != null && cancel())
                    {
                        try { p.Kill(); p.WaitForExit(2000); } catch { }
                        throw new OperationCanceledException();
                    }
                    DateTime ld;
                    lock (lineLock) { ld = lastData; }
                    if ((DateTime.UtcNow - ld).TotalMinutes > 10)
                    {
                        try { p.Kill(); } catch { }
                        throw new InvalidOperationException("分析器长时间无输出，已终止（可能卡在某个谱面上）。");
                    }
                }
                p.WaitForExit();
                if (p.ExitCode != 0 && reported == 0)
                {
                    string err = "";
                    lock (errBuf) err = errBuf.ToString();
                    throw new InvalidOperationException("分析器异常退出（exit " + p.ExitCode + "）：" + err.Trim());
                }
                return reported > 0;
            }
            finally
            {
                if (p != null) p.Dispose();
                try { File.Delete(manifest); } catch { }
            }
        }

        private static readonly object runLock = new object();

        public static AnalyzeOutcome Analyze(List<BeatmapInfo> items, BackgroundWorker worker)
        {
            return Analyze(items, worker, null, 0);
        }

        /// <summary>cancel 不为 null = 后台分析：低优先级、threads 个线程，返回 true 时立即停止并抛 OperationCanceledException（已完成的结果保留）。</summary>
        public static AnalyzeOutcome Analyze(List<BeatmapInfo> items, BackgroundWorker worker, Func<bool> cancel, int threads)
        {
            lock (runLock) return AnalyzeCore(items, worker, cancel, threads); // 同一时间只跑一个分析器；手动分析会让后台分析先停下
        }

        private static AnalyzeOutcome AnalyzeCore(List<BeatmapInfo> items, BackgroundWorker worker, Func<bool> cancel, int threads)
        {
            EnsureCache();
            AnalyzeOutcome o = new AnalyzeOutcome();
            if (items == null) return o;
            List<BeatmapInfo> todo = new List<BeatmapInfo>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < items.Count; i++)
            {
                BeatmapInfo bi = items[i];
                if (bi == null || bi.Md5 == null) continue;
                ApplyCache(bi);
                if (bi.Analyzed && bi.DominantKnown) { o.Cached++; continue; }
                if (string.IsNullOrEmpty(bi.FullPath) || !File.Exists(Scanner.LongPath(bi.FullPath)))
                {
                    o.Failed++;
                    if (o.Errors.Count < 20) o.Errors.Add((bi.FullPath ?? bi.DisplayTitle) + " : 文件不存在");
                    continue;
                }
                if (seen.Add(bi.Md5)) todo.Add(bi);
            }
            o.Total = todo.Count;
            if (todo.Count == 0) return o;
            string why = "";
            if (!Available(out why)) throw new InvalidOperationException(why);
            int[] status = new int[todo.Count];
            int chunkSize = 1000;
            int envChunk;
            if (int.TryParse(Environment.GetEnvironmentVariable("OSU_FILTER_ANALYZE_CHUNK"), out envChunk) && envChunk > 0)
                chunkSize = envChunk;
            int runs = 0;
            int emptyRounds = 0;
            try
            {
                while (true)
                {
                    List<int> pending = new List<int>();
                    for (int i = 0; i < todo.Count && pending.Count < chunkSize; i++)
                        if (status[i] == 0) pending.Add(i);
                    if (pending.Count == 0) break;
                    runs++;
                    bool progressed;
                    try { progressed = RunBatch(todo, pending, status, o, worker, cancel, threads); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        if (runs == 1) throw;
                        ErrLog.Write("analyze chunk failed: " + ex.Message);
                        progressed = false;
                    }
                    bool anyPending = false;
                    for (int i = 0; i < todo.Count; i++) if (status[i] == 0) { anyPending = true; break; }
                    if (!anyPending) break;
                    if (progressed)
                    {
                        emptyRounds = 0;
                        continue;
                    }
                    emptyRounds++;
                    if (runs == 1)
                        throw new InvalidOperationException("分析器未返回任何结果（异常退出或已崩溃）。");
                    if (emptyRounds >= 2) break;
                }
                for (int i = 0; i < todo.Count; i++)
                {
                    if (status[i] != 0) continue;
                    status[i] = 2;
                    o.Failed++;
                    if (o.Errors.Count < 20) o.Errors.Add((todo[i].FullPath ?? todo[i].DisplayTitle) + " : 分析器未返回结果（可能崩溃/超时）");
                }
            }
            finally
            {
                SaveCache();
            }
            return o;
        }
    }

    // =====================================================================
    // collection.db
    // =====================================================================
    internal sealed class CollectionEntry
    {
        public string Name = "";
        public List<string> Items = new List<string>();
    }

    internal sealed class CollectionDb
    {
        public int Version;
        public List<CollectionEntry> Collections = new List<CollectionEntry>();
    }

    internal sealed class SyncOutcome
    {
        public bool Changed;
        public bool Created;
        public int Total;
        public string BackupPath = "";
        public string Message = "";
    }

    internal static class Collector
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        private static bool HasOsuWindow()
        {
            bool found = false;
            EnumWindowsProc cb = delegate(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h)) return true;
                int len = GetWindowTextLength(h);
                if (len <= 0 || len > 64) return true;
                StringBuilder sb = new StringBuilder(len + 1);
                GetWindowText(h, sb, sb.Capacity);
                string t = sb.ToString();
                if (t == "osu!" || t == "osu!lazer") { found = true; return false; }
                return true;
            };
            try { EnumWindows(cb, IntPtr.Zero); } catch { }
            return found;
        }

        public static bool IsOsuRunning()
        {
            IntPtr snap = CreateToolhelp32Snapshot(0x2, 0);
            if (snap != IntPtr.Zero && snap != new IntPtr(-1))
            {
                try
                {
                    PROCESSENTRY32 pe = new PROCESSENTRY32();
                    pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                    bool ok = Process32First(snap, ref pe);
                    while (ok)
                    {
                        string n = pe.szExeFile;
                        if (n != null && string.Equals(n, "osu!.exe", StringComparison.OrdinalIgnoreCase)) return true;
                        ok = Process32Next(snap, ref pe);
                    }
                }
                finally { CloseHandle(snap); }
            }
            try { if (HasOsuWindow()) return true; } catch { }
            try
            {
                string[] names = new string[] { "osu!", "osu!lazer" };
                for (int k = 0; k < names.Length; k++)
                {
                    Process[] ps = Process.GetProcessesByName(names[k]);
                    bool any = ps.Length > 0;
                    for (int i = 0; i < ps.Length; i++) ps[i].Dispose();
                    if (any) return true;
                }
            }
            catch { }
            return false;
        }

        public static int FindOsuProcessId()
        {
            IntPtr snap = CreateToolhelp32Snapshot(0x2, 0);
            if (snap != IntPtr.Zero && snap != new IntPtr(-1))
            {
                try
                {
                    PROCESSENTRY32 pe = new PROCESSENTRY32();
                    pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                    bool ok = Process32First(snap, ref pe);
                    while (ok)
                    {
                        string n = pe.szExeFile;
                        if (n != null && string.Equals(n, "osu!.exe", StringComparison.OrdinalIgnoreCase)) return (int)pe.th32ProcessID;
                        ok = Process32Next(snap, ref pe);
                    }
                }
                finally { CloseHandle(snap); }
            }
            try
            {
                Process[] ps = Process.GetProcessesByName("osu!");
                if (ps.Length > 0)
                {
                    int id = ps[0].Id;
                    for (int i = 0; i < ps.Length; i++) ps[i].Dispose();
                    return id;
                }
            }
            catch { }
            return 0;
        }

        public static CollectionDb Parse(byte[] b)
        {
            int pos = 0;
            CollectionDb db = new CollectionDb();
            db.Version = ReadInt32(b, ref pos);
            int count = ReadInt32(b, ref pos);
            if (count < 0 || count > 1000000) throw new FormatException("收藏夹数量异常：" + count);
            for (int i = 0; i < count; i++)
            {
                CollectionEntry e = new CollectionEntry();
                e.Name = ReadOsuString(b, ref pos);
                int n = ReadInt32(b, ref pos);
                if (n < 0 || n > 100000000) throw new FormatException("收藏夹条目数量异常：" + n);
                for (int j = 0; j < n; j++) e.Items.Add(ReadOsuString(b, ref pos));
                db.Collections.Add(e);
            }
            if (pos != b.Length) throw new FormatException("collection.db 解析后还剩 " + (b.Length - pos) + " 字节未读");
            return db;
        }

        public static byte[] Serialize(CollectionDb db)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                WriteInt32(ms, db.Version);
                WriteInt32(ms, db.Collections.Count);
                for (int i = 0; i < db.Collections.Count; i++)
                {
                    CollectionEntry e = db.Collections[i];
                    WriteOsuString(ms, e.Name);
                    WriteInt32(ms, e.Items.Count);
                    for (int j = 0; j < e.Items.Count; j++) WriteOsuString(ms, e.Items[j]);
                }
                return ms.ToArray();
            }
        }

        public static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public static int CountMd5(CollectionEntry e)
        {
            int n = 0;
            for (int i = 0; i < e.Items.Count; i++) if (e.Items[i] != null) n++;
            return n;
        }

        private static bool SameItems(List<string> a, List<string> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
            return true;
        }

        // 用给定 md5 集合整体替换（或新建）收藏夹；其它收藏夹保持不变。
        public static SyncOutcome Sync(string dbPath, string collectionName, IEnumerable<string> md5s, bool ignoreOsuCheck)
        {
            if (string.IsNullOrEmpty(collectionName)) throw new ArgumentException("收藏夹名不能为空。");
            if (!ignoreOsuCheck && IsOsuRunning()) throw new InvalidOperationException("osu! 正在运行，请先完全退出 osu!。");
            if (!File.Exists(dbPath)) throw new FileNotFoundException("未找到 collection.db：" + dbPath);
            byte[] original = File.ReadAllBytes(dbPath);
            CollectionDb before = Parse(original);
            byte[] rt = Serialize(before);
            if (!BytesEqual(original, rt)) throw new InvalidOperationException("collection.db 往返校验不一致：文件结构不符合预期，已中止（未做修改）。");

            CollectionDb db = Parse(original);
            CollectionEntry target = null;
            for (int i = 0; i < db.Collections.Count; i++)
            {
                if (db.Collections[i].Name == collectionName) { target = db.Collections[i]; break; }
            }
            bool created = false;
            if (target == null)
            {
                target = new CollectionEntry();
                target.Name = collectionName;
                db.Collections.Add(target);
                created = true;
            }

            List<string> wanted = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string raw in md5s)
            {
                if (raw == null) continue;
                string m = raw.Trim().ToLowerInvariant();
                if (m.Length == 0) continue;
                if (seen.Add(m)) wanted.Add(m);
            }

            bool same = target.Items.Count == wanted.Count;
            if (same)
            {
                HashSet<string> cur = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < target.Items.Count; i++)
                {
                    string it = target.Items[i];
                    if (it == null) { same = false; break; }
                    cur.Add(it.ToLowerInvariant());
                }
                if (same)
                {
                    if (cur.Count != wanted.Count) same = false;
                    else
                    {
                        for (int i = 0; i < wanted.Count; i++) { if (!cur.Contains(wanted[i])) { same = false; break; } }
                    }
                }
            }

            SyncOutcome o = new SyncOutcome();
            if (same && !created)
            {
                o.Changed = false;
                o.Created = false;
                o.Total = wanted.Count;
                o.Message = "收藏夹「" + collectionName + "」已是最新（共 " + wanted.Count + " 个难度），无需修改。";
                return o;
            }

            if (created) db.Collections[db.Collections.Count - 1].Items = new List<string>(wanted);
            else target.Items = new List<string>(wanted);

            byte[] output = Serialize(db);
            // 校验：其它收藏夹字节级不变，目标收藏夹集合正确
            CollectionDb chk = Parse(output);
            if (chk.Collections.Count != db.Collections.Count) throw new InvalidOperationException("写入前校验失败（收藏夹数量异常），已中止（未修改）。");
            for (int i = 0; i < chk.Collections.Count; i++)
            {
                if (chk.Collections[i].Name == collectionName) continue;
                if (before.Collections[i].Name != chk.Collections[i].Name) throw new InvalidOperationException("写入前校验失败（其它收藏夹名称变化），已中止（未修改）。");
                if (!SameItems(before.Collections[i].Items, chk.Collections[i].Items)) throw new InvalidOperationException("写入前校验失败（其它收藏夹内容变化），已中止（未修改）。");
            }
            CollectionEntry chkTarget = null;
            for (int i = 0; i < chk.Collections.Count; i++) if (chk.Collections[i].Name == collectionName) { chkTarget = chk.Collections[i]; break; }
            if (chkTarget == null || chkTarget.Items.Count != wanted.Count) throw new InvalidOperationException("写入前校验失败（目标收藏夹数量不符），已中止（未修改）。");
            HashSet<string> chkSet = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < chkTarget.Items.Count; i++) { string it = chkTarget.Items[i]; if (it == null) throw new InvalidOperationException("写入前校验失败（空条目），已中止（未修改）。"); chkSet.Add(it.ToLowerInvariant()); }
            if (chkSet.Count != wanted.Count) throw new InvalidOperationException("写入前校验失败（目标收藏夹重复），已中止（未修改）。");

            // 备份：首次运行保留一份「最初」基线；每次写入保留上一版滚动备份
            string baseline = dbPath + ".bak_before_filter_sync";
            try { if (!File.Exists(baseline)) File.Copy(dbPath, baseline, false); } catch { }
            string rolling = dbPath + ".bak_filter_sync";
            try { File.Copy(dbPath, rolling, true); } catch (Exception ex) { throw new IOException("无法创建备份文件：" + rolling + "（" + ex.Message + "）", ex); }

            string tmp = dbPath + ".tmp_" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tmp, output);
            try { File.Replace(tmp, dbPath, null); }
            catch (IOException) { File.Copy(tmp, dbPath, true); File.Delete(tmp); }
            catch (UnauthorizedAccessException) { try { File.Delete(tmp); } catch { } throw; }

            byte[] again = File.ReadAllBytes(dbPath);
            CollectionDb db2 = Parse(again);
            bool ok = false;
            int total2 = -1;
            for (int i = 0; i < db2.Collections.Count; i++)
            {
                if (db2.Collections[i].Name == collectionName)
                {
                    total2 = db2.Collections[i].Items.Count;
                    HashSet<string> s2 = new HashSet<string>(StringComparer.Ordinal);
                    bool all = true;
                    for (int j = 0; j < db2.Collections[i].Items.Count; j++)
                    {
                        if (db2.Collections[i].Items[j] == null) { all = false; break; }
                        s2.Add(db2.Collections[i].Items[j].ToLowerInvariant());
                    }
                    ok = all && s2.Count == wanted.Count && s2.Count == total2;
                    break;
                }
            }
            if (!ok) throw new InvalidOperationException("写入后校验失败！已保留备份：" + rolling);

            o.Changed = true;
            o.Created = created;
            o.Total = total2;
            o.BackupPath = rolling;
            if (created) o.Message = "已新建收藏夹「" + collectionName + "」并写入 " + total2 + " 个难度。";
            else o.Message = "已更新收藏夹「" + collectionName + "」：现共 " + total2 + " 个难度（内容已按当前筛选结果替换）。";
            return o;
        }

        private static int ReadInt32(byte[] b, ref int pos)
        {
            if (pos + 4 > b.Length) throw new FormatException("collection.db 意外结束（int32）");
            int v = b[pos] | (b[pos + 1] << 8) | (b[pos + 2] << 16) | (b[pos + 3] << 24);
            pos += 4;
            return v;
        }

        private static string ReadOsuString(byte[] b, ref int pos)
        {
            if (pos >= b.Length) throw new FormatException("collection.db 意外结束（字符串标记）");
            byte tag = b[pos++];
            if (tag == 0) return null;
            if (tag != 0x0B) throw new FormatException("collection.db 未知字符串类型标记：0x" + tag.ToString("X2"));
            ulong len = 0;
            int shift = 0;
            while (true)
            {
                if (pos >= b.Length) throw new FormatException("collection.db 意外结束（ULEB128）");
                byte t = b[pos++];
                len |= ((ulong)(t & 0x7F)) << shift;
                if ((t & 0x80) == 0) break;
                shift += 7;
                if (shift > 49) throw new FormatException("collection.db ULEB128 过长");
            }
            if (len > (ulong)(b.Length - pos)) throw new FormatException("collection.db 字符串长度越界");
            string s = Encoding.UTF8.GetString(b, pos, (int)len);
            pos += (int)len;
            return s;
        }

        private static void WriteOsuString(Stream s, string v)
        {
            if (v == null) { s.WriteByte(0); return; }
            byte[] data = Encoding.UTF8.GetBytes(v);
            s.WriteByte(0x0B);
            uint x = (uint)data.Length;
            while (x >= 0x80) { s.WriteByte((byte)((x & 0x7F) | 0x80)); x >>= 7; }
            s.WriteByte((byte)x);
            s.Write(data, 0, data.Length);
        }

        private static void WriteInt32(Stream s, int v)
        {
            byte[] t = BitConverter.GetBytes(v);
            if (!BitConverter.IsLittleEndian) Array.Reverse(t);
            s.Write(t, 0, 4);
        }
    }

    // =====================================================================
    // 文件夹选择对话框（IFileOpenDialog，避免 FolderBrowserDialog 卡死）
    // =====================================================================
    internal static class FolderPicker
    {
        public static string LastError;

        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr hwndOwner);
            [PreserveSig] int SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            [PreserveSig] int SetFileTypeIndex(uint iFileType);
            [PreserveSig] int GetFileTypeIndex(out uint piFileType);
            [PreserveSig] int Advise(IntPtr pfde, out uint pdwCookie);
            [PreserveSig] int Unadvise(uint dwCookie);
            [PreserveSig] int SetOptions(uint fos);
            [PreserveSig] int GetOptions(out uint fos);
            [PreserveSig] int SetDefaultFolder(IShellItem psi);
            [PreserveSig] int SetFolder(IShellItem psi);
            [PreserveSig] int GetFolder(out IShellItem ppsi);
            [PreserveSig] int GetCurrentSelection(out IShellItem ppsi);
            [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            [PreserveSig] int GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            [PreserveSig] int GetResult(out IShellItem ppsi);
            [PreserveSig] int AddPlace(IShellItem psi, int fdap);
            [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            [PreserveSig] int Close(int hr);
            [PreserveSig] int SetClientGuid(ref Guid guid);
            [PreserveSig] int ClearClientData();
            [PreserveSig] int SetFilter(IntPtr pFilter);
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int GetParent(out IShellItem ppsi);
            [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
            [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbcReserved,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

        private const uint FOS_PICKFOLDERS = 0x00000020;
        private const uint FOS_FORCEFILESYSTEM = 0x00000040;
        private const uint FOS_NOCHANGEDIR = 0x00000008;
        private const uint FOS_PATHMUSTEXIST = 0x00000800;
        private const uint SIGDN_FILESYSPATH = 0x80058000;
        private const int ERROR_CANCELLED_HR = unchecked((int)0x800704C7);

        public static string PickFolder(IntPtr owner, string title, string initialDir)
        {
            string step = "create";
            LastError = "";
            try
            {
                Type t = Type.GetTypeFromCLSID(new Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7"));
                IFileDialog dlg = (IFileDialog)Activator.CreateInstance(t);
                try
                {
                    step = "GetOptions";
                    uint opts;
                    int hrOpt = dlg.GetOptions(out opts);
                    if (hrOpt != 0) { LastError = "GetOptions hr=0x" + hrOpt.ToString("X8"); return null; }
                    step = "SetOptions";
                    int hrSetOpt = dlg.SetOptions(opts | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_NOCHANGEDIR | FOS_PATHMUSTEXIST);
                    if (hrSetOpt != 0) { LastError = "SetOptions hr=0x" + hrSetOpt.ToString("X8"); return null; }
                    step = "SetTitle";
                    if (!string.IsNullOrEmpty(title)) dlg.SetTitle(title);
                    if (!string.IsNullOrEmpty(initialDir) && Directory.Exists(initialDir))
                    {
                        step = "SHCreateItemFromParsingName";
                        IShellItem start;
                        Guid iid = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
                        if (SHCreateItemFromParsingName(initialDir, IntPtr.Zero, ref iid, out start) == 0 && start != null)
                        {
                            step = "SetFolder";
                            dlg.SetFolder(start);
                        }
                    }
                    step = "Show";
                    int hr = dlg.Show(owner);
                    if (hr == ERROR_CANCELLED_HR) return "";
                    if (hr != 0) { LastError = "Show hr=0x" + hr.ToString("X8"); return null; }
                    step = "GetResult";
                    IShellItem item;
                    int hrRes = dlg.GetResult(out item);
                    if (hrRes != 0 || item == null) { LastError = "GetResult hr=0x" + hrRes.ToString("X8"); return null; }
                    step = "GetDisplayName";
                    IntPtr psz;
                    if (item.GetDisplayName(SIGDN_FILESYSPATH, out psz) != 0 || psz == IntPtr.Zero) return null;
                    try { return Marshal.PtrToStringUni(psz); }
                    finally { Marshal.FreeCoTaskMem(psz); }
                }
                finally { Marshal.ReleaseComObject(dlg); }
            }
            catch (Exception ex)
            {
                LastError = step + ": " + ex.Message;
                return null;
            }
        }
    }

    // =====================================================================
    // UI 缩放
    // =====================================================================
    internal static class UiScale
    {
        public static void Scale(Control root)
        {
            float s = 1f;
            using (Graphics g = root.CreateGraphics()) s = g.DpiX / 96f;
            if (s <= 1.02f) return;
            root.SuspendLayout();
            root.ClientSize = new Size((int)Math.Round(root.ClientSize.Width * s), (int)Math.Round(root.ClientSize.Height * s));
            ScaleChildren(root, s);
            root.ResumeLayout(true);
        }

        private static void ScaleChildren(Control parent, float s)
        {
            foreach (Control c in parent.Controls)
            {
                bool autoSized = c.AutoSize && (c is Label || c is CheckBox);
                if (!autoSized) c.Size = new Size((int)Math.Round(c.Width * s), (int)Math.Round(c.Height * s));
                c.Location = new Point((int)Math.Round(c.Left * s), (int)Math.Round(c.Top * s));
                ListView lv = c as ListView;
                if (lv != null)
                {
                    for (int i = 0; i < lv.Columns.Count; i++) lv.Columns[i].Width = (int)Math.Round(lv.Columns[i].Width * s);
                }
                ScaleChildren(c, s);
            }
        }
    }

    // =====================================================================
    // 列表单元格截断时悬停显示完整文字
    // =====================================================================
    internal sealed class ListViewCellTip
    {
        private readonly ListView _lv;
        private readonly ToolTip _tip = new ToolTip();
        private readonly Func<int, int, string> _text;
        private int _lastRow = -1, _lastCol = -1;
        private string _lastShown;

        [StructLayout(LayoutKind.Sequential)]
        private struct LVHITTESTINFO
        {
            public Point pt;
            public uint flags;
            public int iItem;
            public int iSubItem;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref LVHITTESTINFO lParam);

        private const int LVM_HITTEST = 0x1012;

        public ListViewCellTip(ListView lv, Func<int, int, string> textProvider)
        {
            _lv = lv;
            _text = textProvider;
            _tip.ShowAlways = true;
            _tip.InitialDelay = 350;
            _tip.ReshowDelay = 100;
            _tip.AutoPopDelay = 10000;
            _lv.MouseMove += Lv_MouseMove;
            _lv.MouseLeave += delegate { HideTip(); };
            _lv.MouseUp += delegate { HideTip(); };
            _lv.MouseWheel += delegate { HideTip(); };
            _lv.KeyDown += delegate { HideTip(); };
        }

        private void HideTip()
        {
            _tip.Hide(_lv);
            _lastRow = -1;
            _lastCol = -1;
            _lastShown = null;
        }

        private string CellText(int row, int col)
        {
            if (_text != null) return _text(row, col);
            if (!_lv.VirtualMode && row >= 0 && row < _lv.Items.Count)
            {
                ListViewItem it = _lv.Items[row];
                if (col >= 0 && col < it.SubItems.Count) return it.SubItems[col].Text;
            }
            return null;
        }

        private bool HitCell(Point pt, out int row, out int col)
        {
            row = -1;
            col = -1;
            if (_lv.Items.Count == 0) return false;
            LVHITTESTINFO info = new LVHITTESTINFO();
            info.pt = pt;
            SendMessage(_lv.Handle, LVM_HITTEST, IntPtr.Zero, ref info);
            if (info.iItem < 0) return false;
            row = info.iItem;
            col = info.iSubItem < 0 ? 0 : info.iSubItem;
            if (info.iSubItem <= 0 && _lv.Columns.Count > 1)
            {
                // 全行选中（FullRowSelect）时 LVM_HITTEST 的 iSubItem 恒为 0，这里按列宽自行判断
                int x0 = 0;
                for (int c = 0; c < _lv.Columns.Count; c++)
                {
                    int w = _lv.Columns[c].Width;
                    if (pt.X >= x0 && pt.X < x0 + w) { col = c; break; }
                    x0 += w;
                }
            }
            return row >= 0 && col >= 0 && col < _lv.Columns.Count;
        }

        private void Lv_MouseMove(object sender, MouseEventArgs e)
        {
            int row, col;
            if (!HitCell(e.Location, out row, out col))
            {
                HideTip();
                return;
            }
            if (row == _lastRow && col == _lastCol) return;
            _lastRow = row;
            _lastCol = col;
            _lastShown = null;
            string full = CellText(row, col);
            if (string.IsNullOrEmpty(full))
            {
                _tip.Hide(_lv);
                return;
            }
            int avail = _lv.Columns[col].Width;
            if (col == 0 && _lv.CheckBoxes) avail -= 22;
            Size sz = TextRenderer.MeasureText(full, _lv.Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
            if (sz.Width + 6 <= avail)
            {
                _tip.Hide(_lv);
                return;
            }
            _lastShown = full;
            _tip.Show(full, _lv, e.X + 14, e.Y + 18, 5000);
        }
    }

    // 下拉列表项悬停提示：当项文本比下拉列表宽（被截断）时，鼠标悬停显示完整文本
    internal sealed class ComboDropDownTip : IDisposable
    {
        private readonly ComboBox _combo;
        private readonly ToolTip _tip = new ToolTip();
        private readonly System.Windows.Forms.Timer _timer;
        private int _lastIndex = -2;
        private bool _disposed;

        [StructLayout(LayoutKind.Sequential)]
        private struct WINRECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct COMBOBOXINFO
        {
            public int cbSize;
            public WINRECT rcItem;
            public WINRECT rcButton;
            public int stateButton;
            public IntPtr hwndCombo;
            public IntPtr hwndItem;
            public IntPtr hwndList;
        }

        [DllImport("user32.dll")]
        private static extern bool GetComboBoxInfo(IntPtr hwndCombo, ref COMBOBOXINFO pcbi);
        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point lpPoint);
        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref Point lpPoint);
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out WINRECT lpRect);

        private const int LB_ITEMFROMPOINT = 0x01A9;

        public ComboDropDownTip(ComboBox combo)
        {
            _combo = combo;
            _tip.InitialDelay = 150;
            _tip.ReshowDelay = 100;
            _tip.AutoPopDelay = 15000;
            _tip.ShowAlways = true;
            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 120;
            _timer.Tick += Timer_Tick;
            _combo.DropDown += Combo_DropDown;
            _combo.DropDownClosed += Combo_DropDownClosed;
        }

        private void Combo_DropDown(object sender, EventArgs e)
        {
            _lastIndex = -2;
            HideTip();
            _timer.Start();
        }

        private void Combo_DropDownClosed(object sender, EventArgs e)
        {
            _timer.Stop();
            HideTip();
        }

        private void HideTip()
        {
            try { _tip.Hide(_combo); } catch { }
            _lastIndex = -2;
        }

        private void Timer_Tick(object sender, EventArgs e)
        {
            if (_disposed) return;
            if (!_combo.DroppedDown)
            {
                _timer.Stop();
                HideTip();
                return;
            }
            COMBOBOXINFO info = new COMBOBOXINFO();
            info.cbSize = Marshal.SizeOf(typeof(COMBOBOXINFO));
            if (!GetComboBoxInfo(_combo.Handle, ref info) || info.hwndList == IntPtr.Zero) return;
            Point screen;
            if (!GetCursorPos(out screen)) return;
            Point pt = screen;
            ScreenToClient(info.hwndList, ref pt);
            IntPtr lr = SendMessage(info.hwndList, LB_ITEMFROMPOINT, IntPtr.Zero,
                (IntPtr)(((pt.Y & 0xFFFF) << 16) | (pt.X & 0xFFFF)));
            long v = lr.ToInt64();
            int hit = (int)(v & 0xFFFF);
            bool outside = ((v >> 16) & 0xFFFF) != 0;
            if (outside || hit < 0 || hit >= _combo.Items.Count)
            {
                if (_lastIndex != -1) HideTip();
                return;
            }
            if (hit == _lastIndex) return;
            _lastIndex = hit;
            string text = _combo.GetItemText(_combo.Items[hit]);
            if (string.IsNullOrEmpty(text))
            {
                HideTip();
                return;
            }
            WINRECT rc;
            if (!GetClientRect(info.hwndList, out rc)) { HideTip(); return; }
            Size sz = TextRenderer.MeasureText(text, _combo.Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
            if (sz.Width + 6 <= rc.Right - rc.Left)
            {
                HideTip();
                return;
            }
            Point rel = _combo.PointToClient(screen);
            _tip.Show(text, _combo, rel.X + 16, rel.Y + 18, 12000);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _combo.DropDown -= Combo_DropDown;
            _combo.DropDownClosed -= Combo_DropDownClosed;
            _timer.Dispose();
            _tip.Dispose();
        }
    }

    // =====================================================================
    // 键型多选对话框
    // =====================================================================
    internal sealed class KeySelectDialog : Form
    {
        private List<string> result = null;
        private bool scaled;

        public KeySelectDialog(List<string> allKeys, List<string> current)
        {
            Text = "选择主键型（多选，匹配任一）";
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(660, 470);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Label lbl = new Label();
            lbl.Name = "lblKeyHint";
            lbl.Text = "勾选要匹配的主键型（多选，包含任一）：";
            lbl.AutoSize = true;
            lbl.Location = new Point(18, 14);
            Controls.Add(lbl);

            FlowLayoutPanel flow = new FlowLayoutPanel();
            flow.Name = "flowKeys";
            flow.Location = new Point(18, 44);
            flow.Size = new Size(624, 350);
            flow.FlowDirection = FlowDirection.TopDown;
            flow.WrapContents = true;
            flow.AutoScroll = true;
            flow.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(flow);

            HashSet<string> sel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (current != null) for (int i = 0; i < current.Count; i++) { string n = FilterHelpers.NormKey(current[i]); if (n.Length > 0) sel.Add(n); }
            List<string> keys = allKeys ?? new List<string>();
            if (keys.Count == 0)
            {
                Label none = new Label();
                none.Text = "（还没有分析过的谱面）";
                none.AutoSize = true;
                flow.Controls.Add(none);
            }
            flow.SuspendLayout();
            for (int i = 0; i < keys.Count; i++)
            {
                CheckBox cb = new CheckBox();
                cb.Name = "key_" + i;
                cb.Text = keys[i];
                cb.AutoSize = true;
                cb.Checked = sel.Contains(FilterHelpers.NormKey(keys[i]));
                cb.Margin = new Padding(3, 1, 3, 1);
                flow.Controls.Add(cb);
            }
            flow.ResumeLayout();

            Button btnAll = MakeBtn("btnKeyAll", "全选", 300, 406, 76);
            Button btnNone = MakeBtn("btnKeyNone", "清空", 382, 406, 76);
            Button btnOk = MakeBtn("btnKeyOk", "确定", 478, 406, 80);
            Button btnCancel = MakeBtn("btnKeyCancel", "取消", 564, 406, 78);
            Controls.Add(btnAll);
            Controls.Add(btnNone);
            Controls.Add(btnOk);
            Controls.Add(btnCancel);
            btnAll.Click += delegate { foreach (Control c in flow.Controls) { CheckBox cb = c as CheckBox; if (cb != null) cb.Checked = true; } };
            btnNone.Click += delegate { foreach (Control c in flow.Controls) { CheckBox cb = c as CheckBox; if (cb != null) cb.Checked = false; } };
            btnOk.Click += delegate
            {
                List<string> picked = new List<string>();
                foreach (Control c in flow.Controls)
                {
                    CheckBox cb = c as CheckBox;
                    if (cb != null && cb.Checked) picked.Add(cb.Text);
                }
                result = picked;
                DialogResult = DialogResult.OK;
                Close();
            };
            btnCancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            AcceptButton = btnOk;
            CancelButton = btnCancel;
            UiTheme.Apply(this);
        }

        private static Button MakeBtn(string name, string text, int x, int y, int w)
        {
            Button b = new Button();
            b.Name = name;
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, 30);
            return b;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (scaled) return;
            scaled = true;
            UiScale.Scale(this);
        }

        // scaled 为只读字段无法赋值？改为用静态标记防重入：见下方字段说明
        public static List<string> Choose(IWin32Window owner, List<string> allKeys, List<string> current)
        {
            List<string> res = null;
            using (KeySelectDialog dlg = new KeySelectDialog(allKeys, current))
            {
                if (dlg.ShowDialog(owner) == DialogResult.OK) res = dlg.result;
            }
            return res;
        }
    }

    // =====================================================================
    // 条件解析/匹配工具
    // =====================================================================
    internal static class FilterHelpers
    {
        public static string NormFilter(string s)
        {
            if (s == null) return "";
            string t = s.Trim().ToLowerInvariant();
            if (t == "不限") return "";
            return t;
        }

        public static string NormKey(string s)
        {
            if (s == null) return "";
            return s.Trim().ToLowerInvariant();
        }

        public static string DominantKeyOf(BeatmapInfo b)
        {
            if (b == null) return "";
            return b.DominantKnown ? (b.DominantKey ?? "") : (b.KeyType ?? "");
        }

        public static bool MatchOpInt(int v, string op, int target)
        {
            switch (op)
            {
                case "≥": return v >= target;
                case ">": return v > target;
                case "≤": return v <= target;
                case "<": return v < target;
            }
            return true;
        }

        public static bool MatchOpDbl(double v, string op, double target)
        {
            const double eps = 1e-9;
            switch (op)
            {
                case "≥": return v >= target - eps;
                case ">": return v > target + eps;
                case "≤": return v <= target + eps;
                case "<": return v < target - eps;
            }
            return true;
        }

        public static void SplitEstDiff(string estDiff, out string rc, out string ln)
        {
            rc = "";
            ln = "";
            if (string.IsNullOrEmpty(estDiff)) return;
            string[] parts = estDiff.Split(new string[] { "||" }, StringSplitOptions.None);
            if (parts.Length > 0) rc = parts[0].Trim();
            if (parts.Length > 1) ln = parts[1].Trim();
        }

        private static readonly string[] GreekWords = new string[] {
            "alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa",
            "lambda", "mu", "nu", "xi", "omicron", "pi", "rho"
        };

        private static bool TryParseBase(string s, out double value)
        {
            value = 0;
            string u = (s ?? "").Trim().ToLowerInvariant();
            if (u.Length == 0) return false;
            string m;
            if (TryMatchWordNum(u, "intro", out m)) { int n = int.Parse(m, CultureInfo.InvariantCulture); value = n - 3; return true; }
            if (TryMatchWordNum(u, "reform", out m)) { value = int.Parse(m, CultureInfo.InvariantCulture); return true; }
            if (TryMatchWordNum(u, "rework", out m)) { value = int.Parse(m, CultureInfo.InvariantCulture); return true; }
            if (TryMatchWordNum(u, "regular", out m)) { value = int.Parse(m, CultureInfo.InvariantCulture); return true; }
            if (TryMatchWordNum(u, "level", out m)) { value = int.Parse(m, CultureInfo.InvariantCulture); return true; }
            if (TryMatchWordNum(u, "wild", out m)) { value = 7 + int.Parse(m, CultureInfo.InvariantCulture); return true; }
            if (u.StartsWith("regular", StringComparison.Ordinal))
            {
                if (Regex.IsMatch(u, @"\bgamma\b")) { value = 11; return true; }
                if (Regex.IsMatch(u, @"\bazimuth\b")) { value = 12; return true; }
                if (Regex.IsMatch(u, @"\bzenith\b")) { value = 13; return true; }
                if (Regex.IsMatch(u, @"\bstellium\b")) { value = 14; return true; }
            }
            if (Regex.IsMatch(u, @"\blevel\s+xi\b")) { value = 11; return true; }
            if (Regex.IsMatch(u, @"\blevel\s+v\b")) { value = 12; return true; }
            Match lnm = Regex.Match(u, @"\bln\s*(\d+)\b");
            if (lnm.Success) { value = double.Parse(lnm.Groups[1].Value, CultureInfo.InvariantCulture); return true; }
            for (int i = 0; i < GreekWords.Length; i++)
            {
                string w = GreekWords[i];
                if (u == w || Regex.IsMatch(u, @"\b" + w + @"\b"))
                {
                    value = 11 + i;
                    return true;
                }
            }
            double d;
            if (double.TryParse(u, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) { value = d; return true; }
            // 6K 表的日文/中文段位名：地=10、天=11、玄=12、虚=13、终=14
            if (u.Contains("地")) { value = 10; return true; }
            if (u.Contains("天")) { value = 11; return true; }
            if (u.Contains("玄")) { value = 12; return true; }
            if (u.Contains("虚")) { value = 13; return true; }
            if (u.Contains("终") || u.Contains("終")) { value = 14; return true; }
            return false;
        }

        private static bool TryMatchWordNum(string s, string word, out string num)
        {
            num = null;
            if (!s.StartsWith(word, StringComparison.Ordinal)) return false;
            string rest = s.Substring(word.Length).Trim();
            if (rest.Length == 0) return false;
            for (int i = 0; i < rest.Length; i++) if (rest[i] < '0' || rest[i] > '9') return false;
            num = rest;
            return true;
        }

        private static bool TryParseTiered(string raw, out double value)
        {
            value = 0;
            string t = (raw ?? "").Trim().ToLowerInvariant();
            if (t.Length == 0) return false;
            t = Regex.Replace(t, @"\s*/\s*", "/");
            t = Regex.Replace(t, @"\s+", " ");
            double adj = 0;
            bool hasTier = false;
            string[] suffixes = new string[] { "mid/high", "mid/low", "low", "mid", "high" };
            double[] adjs = new double[] { 0.2, -0.2, -0.4, 0.0, 0.4 };
            for (int i = 0; i < suffixes.Length; i++)
            {
                if (t.Length > suffixes[i].Length && t.EndsWith(suffixes[i], StringComparison.Ordinal))
                {
                    t = t.Substring(0, t.Length - suffixes[i].Length).Trim().TrimEnd('/', '-').Trim();
                    adj = adjs[i];
                    hasTier = true;
                    break;
                }
            }
            if (t.Length == 0) return false;
            double baseVal;
            if (!TryParseBase(t, out baseVal)) return false;
            value = baseVal + (hasTier ? adj : 0);
            return true;
        }

        public static bool TryParseRcValue(string raw, out double value)
        {
            value = 0;
            string s = (raw ?? "").Trim().ToLowerInvariant();
            if (s.Length == 0) return false;
            double extra = 0;
            if (s.StartsWith("<", StringComparison.Ordinal)) { extra = -0.05; s = s.Substring(1).Trim(); }
            else if (s.StartsWith(">", StringComparison.Ordinal)) { extra = 0.05; s = s.Substring(1).Trim(); }
            double v;
            if (!TryParseTiered(s, out v)) return false;
            value = v + extra;
            return true;
        }

        public static bool TryParseLnValue(string raw, out double value)
        {
            value = 0;
            string s = (raw ?? "").Trim().ToLowerInvariant();
            if (s.Length == 0) return false;
            s = s.Replace("||", "|");
            int bar = s.IndexOf('|');
            if (bar >= 0) s = s.Substring(bar + 1).Trim();
            double extra = 0;
            if (s.StartsWith("<", StringComparison.Ordinal)) { extra = -0.05; s = s.Substring(1).Trim(); }
            s = Regex.Replace(s, @"^ln\s*", "");
            // 各键数 LN 表的专有基础名（LN Terra..Finish、LN Gamma..Stellium）
            s = Regex.Replace(s, @"\bterra\b", "10");
            s = Regex.Replace(s, @"\bcelestial\b", "11");
            s = Regex.Replace(s, @"\bmystery\b", "12");
            s = Regex.Replace(s, @"\bnihility\b", "13");
            s = Regex.Replace(s, @"\bfinish\b", "14");
            s = Regex.Replace(s, @"\bgamma\b", "11");
            s = Regex.Replace(s, @"\bazimuth\b", "12");
            s = Regex.Replace(s, @"\bzenith\b", "13");
            s = Regex.Replace(s, @"\bstellium\b", "14");
            double v;
            if (!TryParseTiered(s, out v)) return false;
            value = v + extra;
            return true;
        }
    }

    // =====================================================================
    // 搜索框：osu! 风格字段检索
    //   artist= creator= title= difficulty= ar= cs= od= hp= keys= stars= bpm= length= mode=
    //   运算符 = != > < >= <=；空格 = 且；逗号 = 多值；含空格的值用双引号
    // =====================================================================
    internal static class SearchFields
    {
        internal sealed class Cond
        {
            public string Field;
            public string Op;
            public List<string> Values = new List<string>();
        }
        internal sealed class Query
        {
            public string Raw = "";
            public bool HasFields;
            public bool NeedsAnalysis;
            public List<Cond> Conds = new List<Cond>();
        }

        private static readonly string[] NumFields = new string[] {
            "ar", "cs", "od", "hp", "keys", "stars", "bpm", "length", "mode"
        };

        private static string Canon(string f)
        {
            if (f == "mapper") return "creator";
            if (f == "version") return "difficulty";
            if (f == "key") return "keys";
            if (f == "sr") return "stars";
            return f;
        }

        private static bool KnownField(string f)
        {
            if (f == "artist" || f == "creator" || f == "title" || f == "difficulty") return true;
            for (int i = 0; i < NumFields.Length; i++) if (NumFields[i] == f) return true;
            return false;
        }

        private static List<string> Tokenize(string s)
        {
            List<string> list = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool inQ = false;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '"') { inQ = !inQ; cur.Append(ch); }
                else if (char.IsWhiteSpace(ch) && !inQ)
                {
                    if (cur.Length > 0) { list.Add(cur.ToString()); cur.Length = 0; }
                }
                else cur.Append(ch);
            }
            if (cur.Length > 0) list.Add(cur.ToString());
            return list;
        }

        private static List<string> SplitValues(string rest)
        {
            List<string> vals = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool inQ = false;
            for (int i = 0; i < rest.Length; i++)
            {
                char ch = rest[i];
                if (ch == '"') inQ = !inQ;
                else if (ch == ',' && !inQ)
                {
                    string v = cur.ToString().Trim();
                    if (v.Length > 0) vals.Add(v);
                    cur.Length = 0;
                }
                else cur.Append(ch);
            }
            string last = cur.ToString().Trim();
            if (last.Length > 0) vals.Add(last);
            return vals;
        }

        private static string Unquote(string t)
        {
            return (t ?? "").Replace("\"", "");
        }

        private static bool TryField(string token, out Cond c)
        {
            c = null;
            int i = 0;
            while (i < token.Length && char.IsLetter(token[i])) i++;
            if (i == 0 || i >= token.Length) return false;
            string name = Canon(token.Substring(0, i).ToLowerInvariant());
            if (!KnownField(name)) return false;
            string op;
            int opLen;
            if (i + 1 < token.Length && token[i + 1] == '=' && (token[i] == '>' || token[i] == '<' || token[i] == '!'))
            { op = token.Substring(i, 2); opLen = 2; }
            else if (token[i] == '=' || token[i] == '>' || token[i] == '<') { op = token.Substring(i, 1); opLen = 1; }
            else return false;
            string rest = token.Substring(i + opLen);
            if (rest.Length == 0) return false;
            List<string> vals = SplitValues(rest);
            if (vals.Count == 0) return false;
            c = new Cond();
            c.Field = name;
            c.Op = op;
            c.Values = vals;
            return true;
        }

        public static Query Parse(string text)
        {
            Query q = new Query();
            q.Raw = (text ?? "").Trim();
            if (q.Raw.Length == 0) return q;
            List<string> tokens = Tokenize(q.Raw);
            for (int i = 0; i < tokens.Count; i++)
            {
                Cond c;
                if (TryField(tokens[i], out c))
                {
                    q.HasFields = true;
                    if (c.Field == "stars") q.NeedsAnalysis = true;
                    q.Conds.Add(c);
                }
                else
                {
                    Cond p = new Cond();
                    p.Field = null;
                    p.Values.Add(Unquote(tokens[i]));
                    q.Conds.Add(p);
                }
            }
            return q;
        }

        private static string HayAll(BeatmapInfo b)
        {
            return (b.Title ?? "") + " " + (b.TitleUnicode ?? "") + " " + (b.Artist ?? "") + " " + (b.ArtistUnicode ?? "") + " " + (b.Version ?? "") + " " + (b.Creator ?? "");
        }

        public static bool Match(Query q, BeatmapInfo b)
        {
            if (q == null || q.Raw.Length == 0) return true;
            if (!q.HasFields)
            {
                string oldHay = (b.DisplayTitle ?? "") + " " + (b.Version ?? "") + " " + (b.Creator ?? "");
                return oldHay.IndexOf(q.Raw, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            string hay = HayAll(b);
            for (int i = 0; i < q.Conds.Count; i++)
            {
                if (!MatchCond(q.Conds[i], b, hay)) return false;
            }
            return true;
        }

        private static bool MatchCond(Cond c, BeatmapInfo b, string hay)
        {
            if (c.Field == null)
            {
                for (int i = 0; i < c.Values.Count; i++)
                    if (c.Values[i].Length > 0 && hay.IndexOf(c.Values[i], StringComparison.OrdinalIgnoreCase) < 0) return false;
                return true;
            }
            if (c.Field == "artist" || c.Field == "creator" || c.Field == "title" || c.Field == "difficulty")
                return MatchText(c.Field, c, b);
            string f = c.Field;
            double v = 0;
            if (f == "stars")
            {
                if (!b.Analyzed) return false;
                v = b.SunnyStar;
            }
            else if (f == "ar") v = b.AR;
            else if (f == "cs" || f == "keys") v = b.CS;
            else if (f == "od") v = b.OD;
            else if (f == "hp") v = b.HP;
            else if (f == "bpm") v = b.Bpm;
            else if (f == "length") v = b.LengthSec;
            else if (f == "mode") v = b.Mode;
            else return false;

            bool allPlain = true;
            for (int i = 0; i < c.Values.Count; i++) { if (StartsOp(c.Values[i])) { allPlain = false; break; } }
            if (allPlain && (c.Op == "=" || c.Op == "!="))
            {
                bool found = false;
                for (int i = 0; i < c.Values.Count; i++)
                {
                    double x;
                    if (TryFieldNum(f, c.Values[i], out x) && NumCmp(v, "=", x)) { found = true; break; }
                }
                return c.Op == "=" ? found : !found;
            }
            for (int i = 0; i < c.Values.Count; i++)
            {
                string item = c.Values[i];
                string op = c.Op;
                string val = item;
                if (StartsOp(item))
                {
                    int k = (item.StartsWith(">=") || item.StartsWith("<=") || item.StartsWith("!=")) ? 2 : 1;
                    op = item.Substring(0, k);
                    val = item.Substring(k).Trim();
                }
                double x;
                if (!TryFieldNum(f, val, out x) || !NumCmp(v, op, x)) return false;
            }
            return true;
        }

        private static bool MatchText(string f, Cond c, BeatmapInfo b)
        {
            string[] targets;
            if (f == "artist") targets = new string[] { b.Artist ?? "", b.ArtistUnicode ?? "" };
            else if (f == "creator") targets = new string[] { b.Creator ?? "" };
            else if (f == "title") targets = new string[] { b.Title ?? "", b.TitleUnicode ?? "" };
            else targets = new string[] { b.Version ?? "" };
            if (c.Op == "=")
            {
                for (int i = 0; i < c.Values.Count; i++)
                    for (int j = 0; j < targets.Length; j++)
                        if (targets[j].IndexOf(c.Values[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
                return false;
            }
            if (c.Op == "!=")
            {
                for (int i = 0; i < c.Values.Count; i++)
                    for (int j = 0; j < targets.Length; j++)
                        if (targets[j].IndexOf(c.Values[i], StringComparison.OrdinalIgnoreCase) >= 0) return false;
                return true;
            }
            return false;
        }

        private static bool StartsOp(string s)
        {
            return s.Length > 1 && (s[0] == '>' || s[0] == '<' || s[0] == '=' || s[0] == '!');
        }

        private static bool TryNum(string s, out double v)
        {
            return double.TryParse((s ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        }

        private static bool TryTime(string s, out double sec)
        {
            sec = 0;
            string[] p = (s ?? "").Trim().Split(':');
            if (p.Length != 2) return false;
            double m, ss;
            if (!TryNum(p[0], out m) || !TryNum(p[1], out ss)) return false;
            sec = m * 60.0 + ss;
            return true;
        }

        private static bool TryMode(string s, out double v)
        {
            v = 0;
            string t = (s ?? "").Trim().ToLowerInvariant();
            double d;
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) { v = d; return true; }
            if (t == "osu" || t == "osu!" || t == "standard" || t == "osu!standard") { v = 0; return true; }
            if (t == "taiko" || t == "osu!taiko") { v = 1; return true; }
            if (t == "catch" || t == "ctb" || t == "fruits" || t == "osu!catch") { v = 2; return true; }
            if (t == "mania" || t == "osu!mania") { v = 3; return true; }
            return false;
        }

        private static bool TryFieldNum(string f, string s, out double x)
        {
            if (f == "mode") return TryMode(s, out x);
            if (f == "length" && (s ?? "").Contains(":")) return TryTime(s, out x);
            return TryNum(s, out x);
        }

        private static bool NumCmp(double v, string op, double x)
        {
            switch (op)
            {
                case "=": return Math.Abs(v - x) < 0.005;
                case "!=": return Math.Abs(v - x) >= 0.005;
                case ">": return v > x;
                case "<": return v < x;
                case ">=": return v >= x - 1e-9;
                case "<=": return v <= x + 1e-9;
            }
            return false;
        }
    }

    // 简单错误日志：异常写入 exe 目录的 error.log，不用模态对话框（避免被全屏游戏遮住看起来像卡死）
    internal static class ErrLog
    {
        static readonly object gate = new object();
        public static void Write(string text)
        {
            try
            {
                lock (gate)
                {
                    File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "error.log"),
                        DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + "\r\n", new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }

    // 筛选文件写入器：在后台线程原地写文件（不用 File.Replace，避免 UI 线程在文件被读取/替换时被卡住）。
    // 最新内容覆盖旧请求；文件末尾带 #end 行，钩子读到不完整文件时会保留上一次筛选。
    internal static class FilterWriter
    {
        static readonly object gate = new object();
        static string pendingPath;
        static string pendingText;
        static string lastPath;
        static string lastText;
        static bool running;

        public static void Schedule(string path, string text)
        {
            lock (gate)
            {
                if (text == lastText && path == lastPath) return;
                lastPath = path; lastText = text;
                pendingPath = path; pendingText = text;
                if (!running)
                {
                    running = true;
                    Thread t = new Thread(Loop);
                    t.IsBackground = true;
                    t.Name = "FilterWriter";
                    t.Start();
                }
            }
        }

        public static void WaitIdle(int timeoutMs)
        {
            DateTime end = DateTime.Now.AddMilliseconds(timeoutMs);
            while (DateTime.Now < end)
            {
                bool idle;
                lock (gate) { idle = pendingText == null && !running; }
                if (idle) return;
                Thread.Sleep(15);
            }
        }

        static void Loop()
        {
            while (true)
            {
                string path, text;
                lock (gate)
                {
                    if (pendingText == null) { running = false; return; }
                    path = pendingPath; text = pendingText;
                    pendingPath = null; pendingText = null;
                }
                try
                {
                    File.WriteAllText(path, text, new UTF8Encoding(false));
                }
                catch (Exception ex) { ErrLog.Write("filter write failed: " + ex.Message); }
            }
        }
    }

    // =====================================================================
    // 方案3：游戏内实时筛选（DLL 注入 + Harmony 修补搜索入口；不改游戏目录）
    // =====================================================================
    internal static class GameHook
    {
        public static string BaseDir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
        public static string FilterPath { get { return Path.Combine(BaseDir, "game_filter.txt"); } }
        public static string HookDir { get { return Path.Combine(BaseDir, "hook"); } }

        public static bool FilesPresent()
        {
            try
            {
                return File.Exists(Path.Combine(HookDir, "inject.exe"))
                    && File.Exists(Path.Combine(HookDir, "osu_coll_hook.dll"))
                    && File.Exists(Path.Combine(HookDir, "0Harmony.dll"));
            }
            catch { return false; }
        }

        public static bool WriteFilter(List<string> md5s, bool enabled)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("enabled=" + (enabled ? "1" : "0"));
                if (enabled && md5s != null)
                {
                    for (int i = 0; i < md5s.Count; i++) sb.AppendLine("md5=" + md5s[i]);
                }
                sb.AppendLine("#end");
                FilterWriter.Schedule(FilterPath, sb.ToString());
                return true;
            }
            catch { return false; }
        }

        public static bool Inject(int pid, out string message)
        {
            message = "";
            try
            {
                string injectExe = Path.Combine(HookDir, "inject.exe");
                string hookDll = Path.Combine(HookDir, "osu_coll_hook.dll");
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = injectExe;
                psi.Arguments = string.Format("{0} \"{1}\" OsuCollHook Initialize \"{2}\"", pid, hookDll, FilterPath);
                psi.WorkingDirectory = HookDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string so = p.StandardOutput.ReadToEnd();
                    string se = p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(20000))
                    {
                        try { p.Kill(); } catch { }
                        message = "注入超时";
                        return false;
                    }
                    message = (so + " " + se).Trim().Replace("\r", " ").Replace("\n", " ");
                    if (message.Length > 300) message = message.Substring(0, 300) + "...";
                    return p.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return false;
            }
        }

        public static bool LaunchOsu(string osuDir, out string error)
        {
            error = "";
            string dir = osuDir ?? "";
            string exe = Path.Combine(dir, "osu!.exe");
            if (!File.Exists(exe)) { error = "未找到 " + exe; return false; }
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exe;
                psi.WorkingDirectory = dir;
                psi.UseShellExecute = false;
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    // =====================================================================
    // 主窗体
    // =====================================================================
    internal sealed partial class MainForm : Form
    {
        private TextBox txtPath, txtColl, txtSearch, txtRcSearch, txtLnSearch;
        private Button btnBrowse, btnScan, btnSync, btnKeySelect, btnInject, btnConvert, btnSpeedBatch, btnConvertCur, btnSpeedCur, btnPack, btnDan, btnZoomOut, btnZoomIn, btnSelectAll, btnClearSel, btnClearCond;
        private CheckBox chkAuto, chkOnlyAnalyzed, chkGameHook;
        private ComboBox cboLnMin, cboLnMax, cboStarMin, cboStarMax;
        private ComboBox cboKeyCount;
        private int lastKeyCountSel;
        private ComboBox cboRcMinOp, cboRcMinVal, cboRcMaxOp, cboRcMaxVal;
        private ComboBox cboDlnMinOp, cboDlnMinVal, cboDlnMaxOp, cboDlnMaxVal;
        private NumericUpDown nudLnMin, nudLnMax, nudStarMin, nudStarMax;
        private UiTheme.ThemeProgressBar prg;
        private Label lblOsuStatus, lblProgress, lblSummary, lblCur, lblCurInfo, lblZoom, lblSelected;
        private CheckBox chkTopMost, chkAutoHide;
        private Button btnSimple;
        private Label lblDrag;
        private bool simplified;
        private bool hiddenByGame;
        private ListView lst;
        private System.Windows.Forms.Timer timer;
        private List<BeatmapInfo> allItems;
        private List<BeatmapInfo> results = new List<BeatmapInfo>();
        private ScanResult lastResult;
        private readonly HashSet<string> selectedMd5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private List<string> selectedKeys = new List<string>();
        private bool suppressFilter, busy, pendingSync;
        private bool injecting;
        private int injectedPid = 0;
        private int lastInjectTryPid = 0;
        private DateTime lastInjectAttempt = DateTime.MinValue;
        private DateTime lastChange = DateTime.MinValue;
        private string dbCachePath = "";
        private DateTime dbCacheMtime = DateTime.MinValue;
        private bool dbCacheExists;
        private string dbCacheText = "";
        private readonly ToolTip tips = new ToolTip();
        private readonly List<ComboDropDownTip> comboTips = new List<ComboDropDownTip>();
        private const int SimpleW = 620;
        private const int SimpleH = 220;
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

        private string currentGameMd5 = "";
        private BeatmapInfo currentGameMap;
        private float dpiScale = 1f;
        private float zoomFactor = 1f;
        private readonly Dictionary<Control, Rectangle> baseBounds = new Dictionary<Control, Rectangle>();
        private readonly Dictionary<Control, float> baseFontSize = new Dictionary<Control, float>();
        private readonly Dictionary<Control, Size> baseMaxSize = new Dictionary<Control, Size>();
        private readonly Dictionary<Control, bool> baseAutoLabel = new Dictionary<Control, bool>();
        private int[] baseColWidths = new int[0];
        private Size baseClientSize = new Size(1020, 822);

        public MainForm()
        {
            Text = "osu_filter_sync — 游戏内实时筛选与转化";
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1020, 822);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            BuildUi();
            WireEvents();
            comboTips.Add(new ComboDropDownTip(cboRcMinVal));
            comboTips.Add(new ComboDropDownTip(cboRcMaxVal));
            comboTips.Add(new ComboDropDownTip(cboDlnMinVal));
            comboTips.Add(new ComboDropDownTip(cboDlnMaxVal));
            suppressFilter = true;
            txtColl.Text = "";
            cboLnMax.SelectedIndex = 0;
            string savedDir = LoadOsuDirSetting();
            if (savedDir.Length > 0 && Directory.Exists(savedDir)) txtPath.Text = savedDir;
            suppressFilter = false;
            CaptureBaseLayout();
            KeyPreview = true;
            KeyDown += form_KeyDown;
            UpdateOsuStatus();
            UpdateCurrentBeatmap();
            ApplyZoom(LoadZoomSetting());
            timer.Start();
            UiTheme.Apply(this, true);
            TryLoadScanCache();
            Shown += delegate { StartOverlay(); }; // 游戏内搜索面板（tosu 插件），见 Overlay.cs
        }

        // ---------------------------- UI ----------------------------
        private static Label MakeLabel(string name, string text, int x, int y, bool autoSize)
        {
            Label l = new Label();
            l.Name = name;
            l.Text = text;
            l.AutoSize = autoSize;
            l.Location = new Point(x, y);
            return l;
        }

        private static Label MakeGrayLabel(string name, string text, int x, int y)
        {
            Label l = MakeLabel(name, text, x, y, true);
            l.ForeColor = Color.FromArgb(120, 126, 140);
            return l;
        }

        private static Button MakeButton(string name, string text, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Name = name;
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            return b;
        }

        private static TextBox MakeTextBox(string name, int x, int y, int w, string text)
        {
            TextBox t = new TextBox();
            t.Name = name;
            t.Location = new Point(x, y);
            t.Size = new Size(w, 23);
            t.Text = text ?? "";
            return t;
        }

        private static ComboBox MakeOpCombo(string name, int x, int y, int w, bool minSide)
        {
            ComboBox c = new ComboBox();
            c.Name = name;
            c.Location = new Point(x, y);
            c.Size = new Size(w, 23);
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.Items.Add("不限");
            c.Items.Add(minSide ? "≥" : "≤");
            c.Items.Add(minSide ? ">" : "<");
            c.SelectedIndex = 0;
            return c;
        }

        private static ComboBox MakeValueCombo(string name, int x, int y, int w)
        {
            ComboBox c = new ComboBox();
            c.Name = name;
            c.Location = new Point(x, y);
            c.Size = new Size(w, 23);
            c.DropDownStyle = ComboBoxStyle.DropDown;
            c.Text = "";
            return c;
        }

        private static NumericUpDown MakeNud(string name, int x, int y, int w, decimal min, decimal max, int decimals, decimal increment, decimal val)
        {
            NumericUpDown n = new NumericUpDown();
            n.Name = name;
            n.Location = new Point(x, y);
            n.Size = new Size(w, 23);
            n.Minimum = min;
            n.Maximum = max;
            n.DecimalPlaces = decimals;
            n.Increment = increment;
            n.Value = val;
            return n;
        }

        private void BuildUi()
        {
            Label title = MakeLabel("lblTitle", "osu_filter_sync", 18, 10, true);
            title.Font = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold, GraphicsUnit.Point);
            Controls.Add(title);

            btnZoomOut = MakeButton("btnZoomOut", "−", 820, 10, 32, 26);
            lblZoom = MakeGrayLabel("lblZoom", "100%", 856, 15);
            btnZoomIn = MakeButton("btnZoomIn", "+", 906, 10, 32, 26);
            Controls.Add(btnZoomOut);
            Controls.Add(lblZoom);
            Controls.Add(btnZoomIn);

            chkTopMost = new CheckBox();
            chkTopMost.Name = "chkTopMost";
            chkTopMost.Text = "置顶";
            chkTopMost.AutoSize = true;
            chkTopMost.Location = new Point(752, 14);
            Controls.Add(chkTopMost);
            chkAutoHide = new CheckBox();
            chkAutoHide.Name = "chkAutoHide";
            chkAutoHide.Text = "游玩时隐藏";
            chkAutoHide.AutoSize = true;
            chkAutoHide.Checked = true;
            chkAutoHide.Location = new Point(618, 14);
            Controls.Add(chkAutoHide);
            btnSimple = MakeButton("btnSimple", "简化", 944, 10, 62, 26);
            Controls.Add(btnSimple);
            lblDrag = MakeGrayLabel("lblDrag", "≡ 拖动", 4, 5);
            lblDrag.Visible = false;
            Controls.Add(lblDrag);

            Label sub = MakeLabel("lblSub", "在软件里设定筛选条件：命中结果可写入游戏收藏夹；勾选「游戏内实时筛选」并注入后，选歌列表会实时只显示命中的谱面（不改动游戏目录）。", 18, 45, false);
            sub.Size = new Size(984, 32);
            Controls.Add(sub);

            Controls.Add(MakeLabel("lblPath", "osu! 目录：", 18, 86, true));
            txtPath = MakeTextBox("txtPath", 86, 82, 774, "");
            Controls.Add(txtPath);
            btnBrowse = MakeButton("btnBrowse", "浏览…", 868, 80, 134, 30);
            Controls.Add(btnBrowse);

            lblOsuStatus = MakeLabel("lblOsuStatus", "osu! 进程：检测中…", 86, 114, true);
            Controls.Add(lblOsuStatus);

            btnScan = MakeButton("btnScan", "扫描并分析", 18, 138, 190, 34);
            btnConvert = MakeButton("btnConvert", "转化谱面…", 214, 138, 110, 34);
            btnSpeedBatch = MakeButton("btnSpeedBatch", "倍速谱面…", 330, 138, 150, 34);
            btnPack = MakeButton("btnPack", "曲包打包…", 486, 138, 110, 34);
            btnDan = MakeButton("btnDan", "合成段位…", 602, 138, 110, 34);
            Controls.Add(btnScan);
            Controls.Add(btnConvert);
            Controls.Add(btnSpeedBatch);
            Controls.Add(btnPack);
            Controls.Add(btnDan);

            prg = new UiTheme.ThemeProgressBar();
            prg.Name = "prg";
            prg.Location = new Point(18, 182);
            prg.Size = new Size(520, 16);
            Controls.Add(prg);
            lblProgress = MakeLabel("lblProgress", "就绪", 546, 179, true);
            lblProgress.ForeColor = UiTheme.Muted;
            Controls.Add(lblProgress);

            Controls.Add(MakeLabel("lblColl", "收藏夹名：", 18, 214, true));
            txtColl = MakeTextBox("txtColl", 86, 209, 240, "");
            Controls.Add(txtColl);
            btnSync = MakeButton("btnSync", "同步到游戏收藏夹", 334, 205, 180, 30);
            Controls.Add(btnSync);
            chkAuto = new CheckBox();
            chkAuto.Name = "chkAuto";
            chkAuto.Text = "自动同步（改动即写入）";
            chkAuto.AutoSize = true;
            chkAuto.Location = new Point(524, 214);
            chkAuto.Checked = false;
            Controls.Add(chkAuto);
            Controls.Add(MakeGrayLabel("lblSchemeHint", "条件改动即时生效", 706, 214));

            // LN 占比行
            Controls.Add(MakeLabel("lblLn", "LN 占比：", 18, 250, true));
            cboLnMin = MakeOpCombo("cboLnMin", 100, 244, 66, true);
            nudLnMin = MakeNud("nudLnMin", 170, 244, 62, 0, 100, 0, 1, 0);
            cboLnMax = MakeOpCombo("cboLnMax", 294, 244, 66, false);
            nudLnMax = MakeNud("nudLnMax", 364, 244, 62, 0, 100, 0, 1, 10);
            Controls.Add(cboLnMin);
            Controls.Add(nudLnMin);
            Controls.Add(MakeLabel("lblLnPct1", "%", 239, 250, true));
            Controls.Add(MakeLabel("lblTo1", "至", 268, 250, true));
            Controls.Add(cboLnMax);
            Controls.Add(nudLnMax);
            Controls.Add(MakeLabel("lblLnPct2", "%", 433, 250, true));
            chkOnlyAnalyzed = new CheckBox();
            chkOnlyAnalyzed.Name = "chkOnlyAnalyzed";
            chkOnlyAnalyzed.Text = "仅看已分析";
            chkOnlyAnalyzed.AutoSize = true;
            chkOnlyAnalyzed.Location = new Point(470, 247);
            Controls.Add(chkOnlyAnalyzed);

            // 星数 + 主键型行
            Controls.Add(MakeLabel("lblStar", "Sunny 星数：", 18, 286, true));
            cboStarMin = MakeOpCombo("cboStarMin", 100, 280, 66, true);
            nudStarMin = MakeNud("nudStarMin", 170, 280, 62, 0, 30, 2, 0.05M, 0);
            cboStarMax = MakeOpCombo("cboStarMax", 262, 280, 66, false);
            nudStarMax = MakeNud("nudStarMax", 332, 280, 62, 0, 30, 2, 0.05M, 30);
            Controls.Add(cboStarMin);
            Controls.Add(nudStarMin);
            Controls.Add(MakeLabel("lblStarTo", "至", 239, 286, true));
            Controls.Add(cboStarMax);
            Controls.Add(nudStarMax);
            Controls.Add(MakeLabel("lblKeyCount", "键数：", 392, 286, true));
            cboKeyCount = new ComboBox();
            cboKeyCount.Name = "cboKeyCount";
            cboKeyCount.Location = new Point(438, 280);
            cboKeyCount.Size = new Size(64, 23);
            cboKeyCount.DropDownStyle = ComboBoxStyle.DropDownList;
            cboKeyCount.Items.Add("不限");
            for (int k = 1; k <= 10; k++) cboKeyCount.Items.Add(k + "K");
            cboKeyCount.SelectedIndex = 0;
            Controls.Add(cboKeyCount);
            Controls.Add(MakeLabel("lblKey", "主键型：", 508, 286, true));
            btnKeySelect = MakeButton("btnKeySelect", "不限（点击选择键型…）", 566, 279, 214, 27);
            Controls.Add(btnKeySelect);
            Controls.Add(MakeGrayLabel("lblKeyHint", "多选匹配任一主键型", 788, 286));

            // 常规难度行
            Controls.Add(MakeLabel("lblRc", "常规难度(估)：", 18, 322, true));
            cboRcMinOp = MakeOpCombo("cboRcMinOp", 114, 316, 62, true);
            cboRcMinVal = MakeValueCombo("cboRcMinVal", 180, 316, 148);
            cboRcMaxOp = MakeOpCombo("cboRcMaxOp", 354, 316, 62, false);
            cboRcMaxVal = MakeValueCombo("cboRcMaxVal", 420, 316, 148);
            Controls.Add(cboRcMinOp);
            Controls.Add(cboRcMinVal);
            Controls.Add(MakeLabel("lblRcTo", "至", 338, 322, true));
            Controls.Add(cboRcMaxOp);
            Controls.Add(cboRcMaxVal);
            Controls.Add(MakeLabel("lblRcSearch", "搜索：", 588, 322, true));
            txtRcSearch = MakeTextBox("txtRcSearch", 636, 316, 130, "");
            Controls.Add(txtRcSearch);
            Controls.Add(MakeGrayLabel("lblRcHint", "如 Alpha low / delta", 774, 322));

            // LN 难度行
            Controls.Add(MakeLabel("lblDln", "LN 难度(估)：", 18, 358, true));
            cboDlnMinOp = MakeOpCombo("cboDlnMinOp", 114, 352, 62, true);
            cboDlnMinVal = MakeValueCombo("cboDlnMinVal", 180, 352, 148);
            cboDlnMaxOp = MakeOpCombo("cboDlnMaxOp", 354, 352, 62, false);
            cboDlnMaxVal = MakeValueCombo("cboDlnMaxVal", 420, 352, 148);
            Controls.Add(cboDlnMinOp);
            Controls.Add(cboDlnMinVal);
            Controls.Add(MakeLabel("lblDlnTo", "至", 338, 358, true));
            Controls.Add(cboDlnMaxOp);
            Controls.Add(cboDlnMaxVal);
            Controls.Add(MakeLabel("lblDlnSearch", "搜索：", 588, 358, true));
            txtLnSearch = MakeTextBox("txtLnSearch", 636, 352, 130, "");
            Controls.Add(txtLnSearch);
            Controls.Add(MakeGrayLabel("lblDlnHint", "如 LN 12 mid / LN 12", 774, 358));

            // 搜索行
            Controls.Add(MakeLabel("lblSearch", "搜索谱面：", 18, 394, true));
            txtSearch = MakeTextBox("txtSearch", 88, 388, 210, "");
            Controls.Add(txtSearch);
            Controls.Add(MakeGrayLabel("lblSearchHint", "子串/字段", 304, 394));

            chkGameHook = new CheckBox();
            chkGameHook.Name = "chkGameHook";
            chkGameHook.Text = "游戏内实时筛选";
            chkGameHook.AutoSize = true;
            chkGameHook.Location = new Point(366, 394);
            chkGameHook.Checked = true;
            Controls.Add(chkGameHook);
            btnClearCond = MakeButton("btnClearCond", "清空条件", 600, 388, 110, 27);
            Controls.Add(btnClearCond);
            btnInject = MakeButton("btnInject", "注入 / 启动 osu!", 750, 388, 140, 27);
            Controls.Add(btnInject);
            tips.SetToolTip(txtRcSearch, "搜索常规难度标签（文本包含，如 delta）");
            tips.SetToolTip(txtLnSearch, "搜索 LN 难度标签（文本包含，如 LN 12）");
            tips.SetToolTip(chkGameHook, "勾选后注入 osu!，选歌列表只显示当前筛选命中的谱面。");
            tips.SetToolTip(txtSearch, "普通文字=子串匹配；也可用 osu! 风格字段：artist= creator= title= difficulty= ar= cs= od= hp= keys= stars= bpm= length= mode=（支持 >= > <= < !=；空格=同时满足；逗号=多值或范围，如 keys=4,7 / stars>5,<8；含空格的值用双引号，如 title=\"My Song\"）。");
            tips.SetToolTip(cboKeyCount, "按键数筛选：只显示所选键数（1K–10K）的谱面。");
            tips.SetToolTip(btnClearCond, "清空所有搜索与筛选条件（LN 占比、星数、键数、主键型、常规/LN 难度、搜索、仅看已分析）。");

            // 当前选中谱面行
            lblCur = MakeLabel("lblCur", "当前选中谱面：—", 18, 428, false);
            lblCur.Size = new Size(430, 22);
            lblCur.AutoEllipsis = true;
            Controls.Add(lblCur);
            lblCurInfo = MakeLabel("lblCurInfo", "主键型：— ｜ LN占比：— ｜ Sunny星数：— ｜ 常规难度：— ｜ LN难度：—", 18, 450, false);
            lblCurInfo.Size = new Size(984, 20);
            lblCurInfo.AutoEllipsis = true;
            Controls.Add(lblCurInfo);
            btnConvertCur = MakeButton("btnConvertCur", "转化当前谱面", 452, 424, 118, 27);
            btnSpeedCur = MakeButton("btnSpeedCur", "倍速当前谱面", 574, 424, 118, 27);
            Controls.Add(btnConvertCur);
            Controls.Add(btnSpeedCur);
            btnSelectAll = MakeButton("btnSelectAll", "全选", 700, 424, 64, 27);
            btnClearSel = MakeButton("btnClearSel", "清空已选", 768, 424, 84, 27);
            lblSelected = MakeGrayLabel("lblSelected", "已选：0 个", 860, 430);
            Controls.Add(btnSelectAll);
            Controls.Add(btnClearSel);
            Controls.Add(lblSelected);

            lblSummary = MakeLabel("lblSummary", "请选择 osu! 目录并点击「扫描并分析」。", 18, 476, false);
            lblSummary.Size = new Size(984, 40);
            Controls.Add(lblSummary);

            lst = new ListView();
            lst.Name = "lst";
            lst.Location = new Point(18, 520);
            lst.Size = new Size(984, 242);
            lst.View = View.Details;
            lst.VirtualMode = true;
            lst.FullRowSelect = true;
            lst.HideSelection = false;
            lst.MultiSelect = false;
            lst.CheckBoxes = true;
            lst.Columns.Add("谱面 (Artist - Title)", 250);
            lst.Columns.Add("难度 (Version)", 150);
            lst.Columns.Add("LN占比", 50);
            lst.Columns.Add("长条", 36);
            lst.Columns.Add("滑条", 36);
            lst.Columns.Add("物件", 40);
            lst.Columns.Add("Sunny星数", 56);
            lst.Columns.Add("主键型", 120);
            lst.Columns.Add("常规难度", 92);
            lst.Columns.Add("LN难度", 92);
            Controls.Add(lst);
            new ListViewCellTip(lst, MainCellText);

            Label hint = MakeLabel("lblHint", "提示：条件即时筛选；勾选后「同步」「转化谱面…」「倍速谱面…」「曲包打包…」「合成段位…」只处理勾选谱面（列表上方可全选/清空）；「转化/倍速当前谱面」针对游戏当前选中谱面，新谱面自动加入并分析。\r\n自动同步与实时筛选按当前筛选结果全部生效；右上角可缩放（Ctrl+0 复位）、「置顶」保持窗口最前、「简化」一键切小窗（Esc 退出）；「扫描并分析」同时完成扫描与星数/键型/难度分析。", 18, 768, false);
            hint.Size = new Size(984, 46);
            hint.ForeColor = Color.FromArgb(120, 126, 140);
            Controls.Add(hint);

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 1000;
        }

        private void WireEvents()
        {
            btnBrowse.Click += btnBrowse_Click;
            btnScan.Click += btnScan_Click;
            btnSync.Click += btnSync_Click;
            btnConvert.Click += btnConvert_Click;
            btnSpeedBatch.Click += btnSpeedBatch_Click;
            btnPack.Click += btnPack_Click;
            btnDan.Click += btnDan_Click;
            btnConvertCur.Click += btnConvertCur_Click;
            btnSpeedCur.Click += btnSpeedCur_Click;
            btnSelectAll.Click += btnSelectAll_Click;
            btnClearSel.Click += btnClearSel_Click;
            btnClearCond.Click += btnClearCond_Click;
            btnZoomOut.Click += btnZoomOut_Click;
            btnZoomIn.Click += btnZoomIn_Click;
            btnSimple.Click += btnSimple_Click;
            chkTopMost.CheckedChanged += delegate { TopMost = chkTopMost.Checked; };
            chkAutoHide.CheckedChanged += chkAutoHide_CheckedChanged;
            lblDrag.MouseDown += lblDrag_MouseDown;
            btnKeySelect.Click += btnKeySelect_Click;
            btnInject.Click += btnInject_Click;
            txtPath.TextChanged += delegate
            {
                bool changed = false;
                if (!suppressFilter)
                {
                    allItems = null;
                    results = new List<BeatmapInfo>();
                    selectedMd5s.Clear();
                    UpdateSelectedLabel();
                    lastResult = null;
                    pendingSync = false;
                    lst.VirtualListSize = 0;
                    lst.Invalidate();
                    lblSummary.Text = "目录已更改，请点击「扫描并分析」。";
                    prg.Value = 0;
                    UpdateButtonStates();
                    UpdateGameFilter();
                    changed = true;
                }
                string dirNow = (txtPath.Text ?? "").Trim();
                if (dirNow.Length > 0 && Directory.Exists(dirNow))
                {
                    SaveOsuDirSetting();
                    if (changed && !busy) TryLoadScanCache();
                }
                UpdateOsuStatus();
            };
            txtColl.TextChanged += OnConditionsEvent;
            txtSearch.TextChanged += OnConditionsEvent;
            txtRcSearch.TextChanged += OnConditionsEvent;
            txtLnSearch.TextChanged += OnConditionsEvent;
            chkOnlyAnalyzed.CheckedChanged += OnConditionsEvent;
            cboLnMin.SelectedIndexChanged += OnConditionsEvent;
            cboLnMax.SelectedIndexChanged += OnConditionsEvent;
            cboStarMin.SelectedIndexChanged += OnConditionsEvent;
            cboStarMax.SelectedIndexChanged += OnConditionsEvent;
            cboRcMinOp.SelectedIndexChanged += OnConditionsEvent;
            cboRcMaxOp.SelectedIndexChanged += OnConditionsEvent;
            cboDlnMinOp.SelectedIndexChanged += OnConditionsEvent;
            cboDlnMaxOp.SelectedIndexChanged += OnConditionsEvent;
            cboRcMinVal.TextChanged += OnConditionsEvent;
            cboRcMaxVal.TextChanged += OnConditionsEvent;
            cboDlnMinVal.TextChanged += OnConditionsEvent;
            cboDlnMaxVal.TextChanged += OnConditionsEvent;
            cboRcMinVal.TextChanged += OnDifficultyTextChanged;
            cboRcMaxVal.TextChanged += OnDifficultyTextChanged;
            cboDlnMinVal.TextChanged += OnDifficultyTextChanged;
            cboDlnMaxVal.TextChanged += OnDifficultyTextChanged;
            cboKeyCount.SelectedIndexChanged += cboKeyCount_SelectedIndexChanged;
            nudLnMin.ValueChanged += OnConditionsEvent;
            nudLnMax.ValueChanged += OnConditionsEvent;
            nudStarMin.ValueChanged += OnConditionsEvent;
            nudStarMax.ValueChanged += OnConditionsEvent;
            chkAuto.CheckedChanged += chkAuto_CheckedChanged;
            chkGameHook.CheckedChanged += chkGameHook_CheckedChanged;
            lst.RetrieveVirtualItem += lst_RetrieveVirtualItem;
            lst.MouseDown += lst_MouseDown;
            lst.KeyDown += lst_KeyDown;
            timer.Tick += timer_Tick;
            FormClosing += delegate
            {
                StopOverlay();
                timer.Stop();
                try { GameHook.WriteFilter(null, false); } catch { }
                try { FilterWriter.WaitIdle(1500); } catch { }
            };
        }

        private void OnConditionsEvent(object sender, EventArgs e)
        {
            OnConditionsChanged();
        }

        private void OnConditionsChanged()
        {
            if (suppressFilter || busy) return;
            ApplyFilters();
        }

        private static string GetOp(ComboBox cbo)
        {
            if (cbo.SelectedIndex <= 0) return null;
            return cbo.SelectedItem as string;
        }

        // ---------------------------- 主键型 ----------------------------
        private void UpdateKeyButton()
        {
            if (selectedKeys == null || selectedKeys.Count == 0) btnKeySelect.Text = (simplified || zoomFactor <= 0.501f) ? "选择主键型…" : "不限（点击选择键型…）";
            else btnKeySelect.Text = string.Join(" / ", selectedKeys.ToArray());
        }

        private List<string> CollectDominantKeys()
        {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (allItems != null)
            {
                for (int i = 0; i < allItems.Count; i++)
                {
                    BeatmapInfo b = allItems[i];
                    if (!b.Analyzed) continue;
                    string dk = FilterHelpers.DominantKeyOf(b);
                    if (string.IsNullOrEmpty(dk)) continue;
                    string n = FilterHelpers.NormKey(dk);
                    if (n.Length > 0 && !map.ContainsKey(n)) map[n] = dk;
                }
            }
            List<string> keys = new List<string>(map.Values);
            keys.Sort(StringComparer.OrdinalIgnoreCase);
            return keys;
        }

        private void btnKeySelect_Click(object sender, EventArgs e)
        {
            if (busy) return;
            List<string> keys = CollectDominantKeys();
            if (keys.Count == 0)
            {
                MessageBox.Show("还没有分析过的谱面。请先点「扫描并分析」得到主键型数据。", "选择主键型", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<string> picked = KeySelectDialog.Choose(this, keys, selectedKeys);
            if (picked == null) return;
            selectedKeys = picked;
            UpdateKeyButton();
            OnConditionsChanged();
        }

        // ---------------------------- 扫描/分析/同步 ----------------------------
        private static string DescribeCombo(ComboBox cbo)
        {
            return cbo.SelectedIndex > 0 ? (cbo.SelectedItem as string) ?? "" : "";
        }

        private void UpdateButtonStates()
        {
            btnScan.Enabled = !busy;
            btnBrowse.Enabled = !busy;
            btnSync.Enabled = !busy && allItems != null && selectedMd5s.Count > 0;
            btnConvert.Enabled = !busy && allItems != null && selectedMd5s.Count > 0;
            btnSpeedBatch.Enabled = !busy && allItems != null && selectedMd5s.Count > 0;
            btnPack.Enabled = !busy && allItems != null && selectedMd5s.Count > 0;
            btnDan.Enabled = !busy && allItems != null && selectedMd5s.Count > 0;
            btnSelectAll.Enabled = !busy && allItems != null && results != null && results.Count > 0;
            btnClearSel.Enabled = !busy && selectedMd5s.Count > 0;
            btnConvertCur.Enabled = !busy && currentGameMap != null;
            btnSpeedCur.Enabled = !busy && currentGameMap != null;
            btnKeySelect.Enabled = !busy;
            btnClearCond.Enabled = !busy;
            cboKeyCount.Enabled = !busy;
            txtColl.Enabled = !busy;
            chkAuto.Enabled = !busy;
            chkGameHook.Enabled = !busy && !injecting;
            btnInject.Enabled = !busy && !injecting;
        }

        private void SetBusy(bool b)
        {
            busy = b;
            UpdateButtonStates();
        }

        private void btnBrowse_Click(object sender, EventArgs e)
        {
            if (busy) return;
            string picked = FolderPicker.PickFolder(Handle, "选择 osu! 目录（包含 Songs 与 collection.db）", (txtPath.Text ?? "").Trim());
            if (picked == null && !string.IsNullOrEmpty(FolderPicker.LastError))
            {
                MessageBox.Show("打开文件夹选择框失败：" + FolderPicker.LastError + "\n可以直接在输入框中粘贴路径。", "选择目录", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!string.IsNullOrEmpty(picked)) txtPath.Text = picked;
        }

        private string SettingsPath { get { return Path.Combine(AnalyzerService.BaseDir, "ui_settings.txt"); } }

        private string LoadOsuDirSetting()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    string[] lines = File.ReadAllLines(SettingsPath, Encoding.UTF8);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string line = lines[i] ?? "";
                        if (line.StartsWith("osu_dir=", StringComparison.Ordinal))
                        {
                            string v = line.Substring(8).Trim();
                            if (v.Length > 0) return v;
                        }
                    }
                }
                string legacy = Path.Combine(AnalyzerService.BaseDir, "osu_dir.txt");
                if (File.Exists(legacy))
                {
                    string v = (File.ReadAllText(legacy, Encoding.UTF8) ?? "").Trim();
                    if (v.Length > 0) return v;
                }
            }
            catch { }
            return "";
        }

        private void SaveOsuDirSetting()
        {
            try
            {
                string dir = (txtPath.Text ?? "").Trim();
                Dictionary<string, string> kv = new Dictionary<string, string>(StringComparer.Ordinal);
                if (File.Exists(SettingsPath))
                {
                    string[] old = File.ReadAllLines(SettingsPath, Encoding.UTF8);
                    for (int i = 0; i < old.Length; i++)
                    {
                        string line = old[i] ?? "";
                        int eq = line.IndexOf('=');
                        if (eq > 0) kv[line.Substring(0, eq)] = line.Substring(eq + 1);
                    }
                }
                if (dir.Length == 0) kv.Remove("osu_dir"); else kv["osu_dir"] = dir;
                StringBuilder sb = new StringBuilder();
                foreach (KeyValuePair<string, string> p in kv) sb.AppendLine(p.Key + "=" + p.Value);
                File.WriteAllText(SettingsPath, sb.ToString(), new UTF8Encoding(false));
                // 与合并自 PR 的 Overlay / Launch / Library 共用目录记忆清单
                string legacy = Path.Combine(AnalyzerService.BaseDir, "osu_dir.txt");
                if (dir.Length == 0) { if (File.Exists(legacy)) File.Delete(legacy); }
                else File.WriteAllText(legacy, dir, new UTF8Encoding(false));
            }
            catch { }
        }

        private void TryLoadScanCache()
        {
            string dir = (txtPath.Text ?? "").Trim();
            if (dir.Length == 0 || !Directory.Exists(dir)) return;
            ScanResult r = ScanCacheStore.TryLoad(dir);
            if (r == null || r.All == null || r.All.Count == 0) return;
            lastResult = r;
            allItems = r.All;
            int analyzed = 0;
            for (int i = 0; i < allItems.Count; i++)
            {
                AnalyzerService.ApplyCache(allItems[i]);
                if (allItems[i].Analyzed) analyzed++;
            }
            selectedMd5s.Clear();
            UpdateSelectedLabel();
            PopulateDifficultyValues();
            ApplyFilters();
            prg.Value = 100;
            lblProgress.Text = string.Format("已加载本地缓存：{0} 个难度（已分析 {1} 个）", allItems.Count, analyzed);
        }

        private void btnScan_Click(object sender, EventArgs e)
        {
            if (busy) return;
            bool autoAnalyze = !libCallingScan; // Library 自动库触发的扫描交给 LibAnalyze 后台按空闲调度
            string dir = (txtPath.Text ?? "").Trim();
            if (dir.Length == 0 || !Directory.Exists(dir))
            {
                MessageBox.Show("请先选择有效的 osu! 目录（含 Songs 文件夹与 collection.db）。", "目录无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string songs = Path.Combine(dir, "Songs");
            if (!Directory.Exists(songs))
            {
                MessageBox.Show("该目录下没有 Songs 文件夹：\n" + songs, "目录无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            SaveOsuDirSetting();
            suppressFilter = true;
            SetBusy(true);
            prg.Value = 0;
            lblProgress.Text = "正在扫描谱面…";
            pendingSync = false;
            selectedMd5s.Clear();
            UpdateSelectedLabel();
            BackgroundWorker w = new BackgroundWorker();
            w.WorkerReportsProgress = true;
            w.DoWork += delegate(object s2, DoWorkEventArgs e2)
            {
                ScanResult sr = Scanner.Scan(dir, w);
                ScanCacheStore.Save(dir, sr);
                e2.Result = sr;
            };
            w.ProgressChanged += delegate(object s2, ProgressChangedEventArgs e2)
            {
                prg.Value = Math.Max(0, Math.Min(100, e2.ProgressPercentage));
                string m = e2.UserState as string;
                if (!string.IsNullOrEmpty(m)) lblProgress.Text = m;
            };
            w.RunWorkerCompleted += delegate(object s2, RunWorkerCompletedEventArgs e2)
            {
                if (e2.Error != null)
                {
                    suppressFilter = false;
                    SetBusy(false);
                    lblProgress.Text = "扫描失败";
                    MessageBox.Show("扫描失败：" + e2.Error.Message, "扫描失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                ScanResult r = (ScanResult)e2.Result;
                lastResult = r;
                allItems = r.All;
                for (int i = 0; i < allItems.Count; i++) AnalyzerService.ApplyCache(allItems[i]);
                PopulateDifficultyValues();
                suppressFilter = false;
                prg.Value = 100;
                lblProgress.Text = string.Format("扫描完成：{0} 个 .osu，去重后 {1} 个 mania 难度", r.FilesTotal, r.All.Count);
                ApplyFilters();
                if (autoAnalyze) StartAnalysis(allItems);
                else SetBusy(false);
            };
            w.RunWorkerAsync();
        }

        private void StartAnalysis(List<BeatmapInfo> items)
        {
            if (items == null || items.Count == 0) { SetBusy(false); return; }
            string why;
            if (!AnalyzerService.Available(out why))
            {
                SetBusy(false);
                lblProgress.Text = string.Format("扫描完成：{0} 个难度（未分析：分析器不可用 — {1}）", items.Count, why);
                return;
            }
            List<BeatmapInfo> todo = new List<BeatmapInfo>(items);
            suppressFilter = true;
            SetBusy(true);
            prg.Value = 0;
            lblProgress.Text = "正在分析（Mixed）…";
            pendingSync = false;
            BackgroundWorker w = new BackgroundWorker();
            w.WorkerReportsProgress = true;
            w.DoWork += delegate(object s2, DoWorkEventArgs e2) { e2.Result = AnalyzerService.Analyze(todo, w); };
            w.ProgressChanged += delegate(object s2, ProgressChangedEventArgs e2)
            {
                prg.Value = Math.Max(0, Math.Min(100, e2.ProgressPercentage));
                string m = e2.UserState as string;
                lblProgress.Text = string.IsNullOrEmpty(m) ? "正在分析…" : m;
            };
            w.RunWorkerCompleted += delegate(object s2, RunWorkerCompletedEventArgs e2)
            {
                suppressFilter = false;
                SetBusy(false);
                if (e2.Error != null)
                {
                    lblProgress.Text = "分析失败";
                    MessageBox.Show("分析失败：" + e2.Error.Message, "分析失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                AnalyzeOutcome o = (AnalyzeOutcome)e2.Result;
                prg.Value = 100;
                lblProgress.Text = o.Total == 0
                    ? string.Format("扫描并分析完成：无需分析（全部 {0} 个已有缓存）", o.Cached)
                    : string.Format("扫描并分析完成：新分析 {0} 个，缓存命中 {1} 个，失败 {2} 个", o.Done, o.Cached, o.Failed);
                PopulateDifficultyValues();
                ApplyFilters();
                if (o.Failed > 0)
                {
                    StringBuilder sb = new StringBuilder();
                    for (int i = 0; i < o.Errors.Count; i++) sb.AppendLine(o.Errors[i]);
                    MessageBox.Show("有 " + o.Failed + " 个谱面分析失败（其余已正常分析）：\n" + sb.ToString(), "部分分析失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            };
            w.RunWorkerAsync();
        }

        private void PopulateDifficultyValues()
        {
            if (allItems == null) return;
            Dictionary<int, List<string>> rcByKey = new Dictionary<int, List<string>>();
            Dictionary<int, List<string>> lnByKey = new Dictionary<int, List<string>>();
            for (int i = 0; i < allItems.Count; i++)
            {
                BeatmapInfo b = allItems[i];
                if (!b.Analyzed) continue;
                int k = MapKeys(b);
                if (k < 1 || k > 20) continue;
                string a, c;
                FilterHelpers.SplitEstDiff(b.EstDiff, out a, out c);
                if (IsUsableDifficultyLabel(a))
                {
                    List<string> la;
                    if (!rcByKey.TryGetValue(k, out la)) { la = new List<string>(); rcByKey[k] = la; }
                    if (!la.Contains(a)) la.Add(a);
                }
                if (IsUsableDifficultyLabel(c))
                {
                    List<string> lc;
                    if (!lnByKey.TryGetValue(k, out lc)) { lc = new List<string>(); lnByKey[k] = lc; }
                    if (!lc.Contains(c)) lc.Add(c);
                }
            }
            int filterKey = SelectedKeyCount();
            List<string> rcItems = BuildDifficultyOptionList(rcByKey, filterKey, false);
            List<string> lnItems = BuildDifficultyOptionList(lnByKey, filterKey, true);
            bool old = suppressFilter;
            suppressFilter = true;
            try
            {
                SetItemsKeepText(cboRcMinVal, rcItems);
                SetItemsKeepText(cboRcMaxVal, rcItems);
                SetItemsKeepText(cboDlnMinVal, lnItems);
                SetItemsKeepText(cboDlnMaxVal, lnItems);
            }
            finally { suppressFilter = old; }
            UpdateDifficultyTips();
        }

        private int SelectedKeyCount()
        {
            return cboKeyCount != null ? Math.Max(0, cboKeyCount.SelectedIndex) : 0;
        }

        private static int MapKeys(BeatmapInfo b)
        {
            return (int)Math.Round(b.CS, MidpointRounding.AwayFromZero);
        }

        private static int ParseDifficultyKeyPrefix(string text, out string rest)
        {
            rest = (text ?? "").Trim();
            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(rest, @"^\((\d+)\s*[kK]\)\s*(.*)$");
            if (!m.Success) return 0;
            int k;
            if (!int.TryParse(m.Groups[1].Value, out k)) return 0;
            rest = m.Groups[2].Value.Trim();
            return k;
        }

        private static bool IsUsableDifficultyLabel(string s)
        {
            string t = (s ?? "").Trim();
            if (t.Length == 0) return false;
            string low = t.ToLowerInvariant();
            return !(low.Contains("unknown") || low.Contains("unsupported") || low.Contains("invalid") || low == "none" || low == "-");
        }

        private static string FormatDifficultyOption(int keys, string label, bool withPrefix)
        {
            return withPrefix ? ("(" + keys.ToString(CultureInfo.InvariantCulture) + "k) " + label) : label;
        }

        private static List<string> BuildDifficultyOptionList(Dictionary<int, List<string>> byKey, int filterKey, bool ln)
        {
            List<string> list = new List<string>();
            List<int> keys = new List<int>(byKey.Keys);
            keys.Sort();
            for (int ki = 0; ki < keys.Count; ki++)
            {
                int k = keys[ki];
                if (filterKey > 0 && k != filterKey) continue;
                List<string> labels = new List<string>(byKey[k]);
                labels.Sort(delegate(string a, string b)
                {
                    double va, vb;
                    bool oa = ln ? FilterHelpers.TryParseLnValue(a, out va) : FilterHelpers.TryParseRcValue(a, out va);
                    bool ob = ln ? FilterHelpers.TryParseLnValue(b, out vb) : FilterHelpers.TryParseRcValue(b, out vb);
                    if (oa && ob)
                    {
                        int c = va.CompareTo(vb);
                        if (c != 0) return c;
                    }
                    else if (oa != ob) return oa ? -1 : 1;
                    return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                });
                bool withPrefix = filterKey == 0;
                for (int i = 0; i < labels.Count; i++) list.Add(FormatDifficultyOption(k, labels[i], withPrefix));
            }
            return list;
        }

        private static void SetItemsKeepText(ComboBox cbo, List<string> items)
        {
            string text = cbo.Text;
            cbo.BeginUpdate();
            try
            {
                cbo.Items.Clear();
                for (int i = 0; i < items.Count; i++) cbo.Items.Add(items[i]);
            }
            finally { cbo.EndUpdate(); }
            cbo.Text = text;
        }

        private void OnDifficultyTextChanged(object sender, EventArgs e)
        {
            UpdateDifficultyTips();
        }

        private void UpdateDifficultyTips()
        {
            if (tips == null) return;
            ComboBox[] cs = { cboRcMinVal, cboRcMaxVal, cboDlnMinVal, cboDlnMaxVal };
            for (int i = 0; i < cs.Length; i++)
            {
                if (cs[i] == null) continue;
                tips.SetToolTip(cs[i], (cs[i].Text ?? "").Trim());
            }
        }

        private void btnClearCond_Click(object sender, EventArgs e)
        {
            if (busy) return;
            suppressFilter = true;
            try
            {
                cboLnMin.SelectedIndex = 0;
                nudLnMin.Value = 0;
                cboLnMax.SelectedIndex = 0;
                nudLnMax.Value = 10;
                cboStarMin.SelectedIndex = 0;
                nudStarMin.Value = 0;
                cboStarMax.SelectedIndex = 0;
                nudStarMax.Value = 30;
                cboKeyCount.SelectedIndex = 0;
                lastKeyCountSel = 0;
                selectedKeys.Clear();
                UpdateKeyButton();
                cboRcMinOp.SelectedIndex = 0;
                cboRcMaxOp.SelectedIndex = 0;
                cboDlnMinOp.SelectedIndex = 0;
                cboDlnMaxOp.SelectedIndex = 0;
                cboRcMinVal.Text = "";
                cboRcMaxVal.Text = "";
                cboDlnMinVal.Text = "";
                cboDlnMaxVal.Text = "";
                txtRcSearch.Text = "";
                txtLnSearch.Text = "";
                txtSearch.Text = "";
                chkOnlyAnalyzed.Checked = false;
                PopulateDifficultyValues();
            }
            finally { suppressFilter = false; }
            ApplyFilters();
        }

        private void cboKeyCount_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (suppressFilter || busy) return;
            int oldK = lastKeyCountSel;
            int newK = SelectedKeyCount();
            if (newK == oldK) return;
            ComboBox[] cs = { cboRcMinVal, cboRcMaxVal, cboDlnMinVal, cboDlnMaxVal };
            bool conflict = false;
            int conflictKey = 0;
            for (int i = 0; i < cs.Length; i++)
            {
                string t = (cs[i].Text ?? "").Trim();
                if (t.Length == 0) continue;
                string rest;
                int pk = ParseDifficultyKeyPrefix(t, out rest);
                int bound = pk > 0 ? pk : oldK;
                if (bound > 0 && newK > 0 && bound != newK)
                {
                    conflict = true;
                    conflictKey = bound;
                    break;
                }
            }
            if (conflict)
            {
                suppressFilter = true;
                try { cboKeyCount.SelectedIndex = oldK; }
                finally { suppressFilter = false; }
                MessageBox.Show(this, "当前已选择的难度属于 " + conflictKey + "K，与所选键数 " + newK + "K 不一致。\n请先清空难度条件或改回 " + conflictKey + "K。", "键数筛选", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            suppressFilter = true;
            try
            {
                for (int i = 0; i < cs.Length; i++)
                {
                    string t = (cs[i].Text ?? "").Trim();
                    if (t.Length == 0) continue;
                    string rest;
                    int pk = ParseDifficultyKeyPrefix(t, out rest);
                    if (newK == 0 && oldK > 0 && pk == 0)
                        cs[i].Text = "(" + oldK.ToString(CultureInfo.InvariantCulture) + "k) " + t;
                    else if (newK > 0 && pk > 0 && pk == newK)
                        cs[i].Text = rest;
                }
                lastKeyCountSel = newK;
                PopulateDifficultyValues();
            }
            finally { suppressFilter = false; }
            ApplyFilters();
        }

        private void UpdateSelectedLabel()
        {
            if (lblSelected != null) lblSelected.Text = "已选：" + selectedMd5s.Count + " 个";
            UpdateButtonStates();
        }

        private List<BeatmapInfo> SelectedMaps()
        {
            List<BeatmapInfo> sel = new List<BeatmapInfo>();
            if (allItems == null) return sel;
            for (int i = 0; i < allItems.Count; i++)
                if (selectedMd5s.Contains(allItems[i].Md5)) sel.Add(allItems[i]);
            return sel;
        }

        private void ToggleItemSelection(int idx)
        {
            if (results == null || idx < 0 || idx >= results.Count) return;
            string md5 = results[idx].Md5;
            if (!selectedMd5s.Remove(md5)) selectedMd5s.Add(md5);
            lst.Invalidate();
            UpdateSelectedLabel();
        }

        private void btnSelectAll_Click(object sender, EventArgs e)
        {
            if (busy || results == null) return;
            for (int i = 0; i < results.Count; i++) selectedMd5s.Add(results[i].Md5);
            lst.Invalidate();
            UpdateSelectedLabel();
        }

        private void btnClearSel_Click(object sender, EventArgs e)
        {
            if (busy) return;
            selectedMd5s.Clear();
            lst.Invalidate();
            UpdateSelectedLabel();
        }

        private void lst_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || results == null) return;
            ListViewHitTestInfo hit = lst.HitTest(e.X, e.Y);
            if (hit.Item == null) return;
            if ((hit.Location & ListViewHitTestLocations.StateImage) == 0) return;
            ToggleItemSelection(hit.Item.Index);
        }

        private void lst_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space && results != null)
            {
                e.Handled = true;
                if (lst.SelectedIndices.Count > 0) ToggleItemSelection(lst.SelectedIndices[0]);
            }
        }

        private void btnSync_Click(object sender, EventArgs e)
        {
            if (busy) return;
            if (allItems == null)
            {
                MessageBox.Show("请先点击「扫描并分析」。", "同步", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string name = (txtColl.Text ?? "").Trim();
            if (name.Length == 0)
            {
                MessageBox.Show("请先填写收藏夹名字。", "同步", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            bool running = false;
            try { running = Collector.IsOsuRunning(); } catch { }
            if (running)
            {
                MessageBox.Show("osu! 正在运行。\n请先完全退出 osu!（让它把数据写完并关闭），再回来点击同步；\n或者勾选「自动同步」，退出后会自动写入。", "请先退出 osu!", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (selectedMd5s.Count == 0)
            {
                MessageBox.Show("请先在列表中勾选要加入收藏夹的谱面（可用「全选」选中当前筛选出的全部谱面）。", "尚未选择谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<BeatmapInfo> selMaps = SelectedMaps();
            if (selMaps.Count == 0)
            {
                MessageBox.Show("已选谱面不在当前扫描结果中，请重新扫描或重新勾选。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try
            {
                SyncOutcome o = SyncMd5s(selMaps);
                pendingSync = false;
                lblProgress.Text = "已同步：收藏夹「" + name + "」共 " + o.Total + " 个难度";
                UpdateOsuStatus();
                string backupLine = o.Changed ? ("备份文件：\n" + o.BackupPath) : "（未修改文件，无需备份）";
            MessageBox.Show(o.Message + "\n" + backupLine + "\n\n游戏内（请重新打开 osu!）：选歌 → Collections → 点击收藏夹「" + name + "」。", "同步完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                lblProgress.Text = "同步失败";
                MessageBox.Show("同步失败：" + ex.Message, "同步失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private string LaunchOsu()
        {
            string dir = (txtPath.Text ?? "").Trim();
            string exe = Path.Combine(dir, "osu!.exe");
            if (!File.Exists(exe)) return "\n\n（未找到 " + exe + "，未启动 osu!）";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = exe;
                psi.WorkingDirectory = dir;
                psi.UseShellExecute = false;
                Process.Start(psi);
                return "\n\n已启动 osu!。";
            }
            catch (Exception ex)
            {
                return "\n\n启动 osu! 失败：" + ex.Message;
            }
        }

        private SyncOutcome SyncCurrent()
        {
            string dir = (txtPath.Text ?? "").Trim();
            string dbPath = Path.Combine(dir, "collection.db");
            string name = (txtColl.Text ?? "").Trim();
            List<string> md5s = new List<string>(results.Count);
            for (int i = 0; i < results.Count; i++) md5s.Add(results[i].Md5);
            return Collector.Sync(dbPath, name, md5s, false);
        }

        private SyncOutcome SyncMd5s(List<BeatmapInfo> maps)
        {
            string dir = (txtPath.Text ?? "").Trim();
            string dbPath = Path.Combine(dir, "collection.db");
            string name = (txtColl.Text ?? "").Trim();
            List<string> md5s = new List<string>(maps.Count);
            for (int i = 0; i < maps.Count; i++) md5s.Add(maps[i].Md5);
            return Collector.Sync(dbPath, name, md5s, false);
        }

        private void ScheduleAutoSync()
        {
            if (!chkAuto.Checked || allItems == null || results == null || results.Count == 0) { pendingSync = false; return; }
            if (((txtColl.Text ?? "").Trim()).Length == 0) { pendingSync = false; return; }
            pendingSync = true;
            lastChange = DateTime.Now;
        }

        private void DoAutoSync()
        {
            if (!chkAuto.Checked) return;
            if (allItems == null || results == null || results.Count == 0) return;
            string name = (txtColl.Text ?? "").Trim();
            if (name.Length == 0) return;
            try
            {
                SyncOutcome o = SyncCurrent();
                lblProgress.Text = "自动同步：" + o.Message;
                UpdateOsuStatus();
            }
            catch (Exception ex)
            {
                bool running = false;
                try { running = Collector.IsOsuRunning(); } catch { }
                if (running)
                {
                    pendingSync = true;
                    lastChange = DateTime.Now;
                    lblProgress.Text = "有改动待同步：osu! 运行中，退出后自动写入收藏夹「" + name + "」";
                }
                else
                {
                    lblProgress.Text = "自动同步失败：" + ex.Message;
                }
            }
        }

        private void chkAuto_CheckedChanged(object sender, EventArgs e)
        {
            if (suppressFilter) return;
            if (chkAuto.Checked)
            {
                if (allItems != null) ApplyFilters();
                else lblProgress.Text = "已开启自动同步（扫描后生效）";
            }
            else
            {
                pendingSync = false;
                lblProgress.Text = "自动同步已关闭";
            }
        }

        private void chkGameHook_CheckedChanged(object sender, EventArgs e)
        {
            if (suppressFilter) return;
            UpdateGameFilter();
            if (chkGameHook.Checked) lblProgress.Text = allItems == null ? "已开启游戏内实时筛选（扫描后生效）" : "已开启游戏内实时筛选（改动即时写入，注入后生效）";
            else lblProgress.Text = "游戏内实时筛选已关闭";
        }

        private void UpdateGameFilter()
        {
            try
            {
                bool enabled = chkGameHook != null && chkGameHook.Checked && allItems != null && results != null;
                List<string> md5s = new List<string>();
                if (enabled)
                {
                    for (int i = 0; i < results.Count; i++) md5s.Add(results[i].Md5);
                }
                GameHook.WriteFilter(md5s, enabled);
            }
            catch { }
        }

        private void EndInject(int pid, bool ok, string text)
        {
            try
            {
                if (IsDisposed) return;
                BeginInvoke(new Action(delegate
                {
                    injecting = false;
                    if (ok) { injectedPid = pid; lastInjectTryPid = pid; }
                    lblProgress.Text = text;
                    UpdateOsuStatus();
                    UpdateButtonStates();
                }));
            }
            catch { injecting = false; }
        }

        private void WaitOsuWindow(int pid, int maxSeconds)
        {
            DateTime start = DateTime.Now;
            while ((DateTime.Now - start).TotalSeconds < maxSeconds)
            {
                bool ready = false;
                try
                {
                    Process p = Process.GetProcessById(pid);
                    ready = p.MainWindowHandle != IntPtr.Zero;
                    p.Dispose();
                }
                catch { }
                if (ready) return;
                Thread.Sleep(500);
            }
        }

        private void btnInject_Click(object sender, EventArgs e)
        {
            if (busy || injecting) return;
            if (!chkGameHook.Checked) chkGameHook.Checked = true;
            if (!GameHook.FilesPresent())
            {
                MessageBox.Show("未找到 hook 文件：\n" + GameHook.HookDir + "\n需要 inject.exe、osu_coll_hook.dll、0Harmony.dll。", "游戏内实时筛选", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            UpdateGameFilter();
            injecting = true;
            lblProgress.Text = "正在查找 osu! 进程…";
            UpdateButtonStates();
            string osuDir = (txtPath.Text ?? "").Trim();
            Thread t = new Thread(delegate()
            {
                try
                {
                    int pid = Collector.FindOsuProcessId();
                    if (pid == 0)
                    {
                        try { if (!IsDisposed) BeginInvoke(new Action(delegate { lblProgress.Text = "未发现 osu! 进程，正在启动 osu!…"; })); } catch { }
                        string err;
                        if (!GameHook.LaunchOsu(osuDir, out err))
                        {
                            EndInject(0, false, "启动 osu! 失败：" + err);
                            return;
                        }
                        DateTime start = DateTime.Now;
                        while ((DateTime.Now - start).TotalSeconds < 90 && pid == 0)
                        {
                            Thread.Sleep(500);
                            pid = Collector.FindOsuProcessId();
                        }
                    }
                    if (pid == 0) { EndInject(0, false, "启动后 90 秒仍未找到 osu! 进程"); return; }
                    WaitOsuWindow(pid, 120);
                    Thread.Sleep(1500);
                    string msg;
                    bool ok = GameHook.Inject(pid, out msg);
                    EndInject(pid, ok, ok ? "已注入游戏内实时筛选（PID " + pid + "）" : ("注入失败：" + msg));
                }
                catch (Exception ex) { EndInject(0, false, "注入失败：" + ex.Message); }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void TryAutoInject()
        {
            if (injecting || busy || !chkGameHook.Checked) return;
            if (!GameHook.FilesPresent()) return;
            int pid = 0;
            try { pid = Collector.FindOsuProcessId(); } catch { }
            if (pid == 0) return;
            if (pid == injectedPid) return;
            if (pid == lastInjectTryPid && (DateTime.Now - lastInjectAttempt).TotalSeconds < 8) return;
            lastInjectTryPid = pid;
            lastInjectAttempt = DateTime.Now;
            injecting = true;
            UpdateButtonStates();
            Thread t = new Thread(delegate()
            {
                try
                {
                    WaitOsuWindow(pid, 120);
                    Thread.Sleep(1500);
                    string msg;
                    bool ok = GameHook.Inject(pid, out msg);
                    EndInject(pid, ok, ok ? "已自动注入游戏内实时筛选（PID " + pid + "）" : ("自动注入失败：" + msg));
                }
                catch (Exception ex) { EndInject(pid, false, "自动注入失败：" + ex.Message); }
            });
            t.IsBackground = true;
            t.Start();
        }

        private void timer_Tick(object sender, EventArgs e)
        {
            try
            {
                UpdateOsuStatus();
                UpdateGameVisibility();
                if (pendingSync && !busy)
                {
                    bool running = false;
                    try { running = Collector.IsOsuRunning(); } catch { }
                    if (running)
                    {
                        lblProgress.Text = "有改动待同步：osu! 运行中，退出后自动写入收藏夹「" + (txtColl.Text ?? "").Trim() + "」";
                    }
                    else if ((DateTime.Now - lastChange).TotalMilliseconds >= 1200)
                    {
                        pendingSync = false;
                        DoAutoSync();
                    }
                }
                UpdateCurrentBeatmap();
                TryAutoInject();
            }
            catch (Exception ex) { ErrLog.Write("timer: " + ex); }
        }

        private void UpdateOsuStatus()
        {
            string dir = (txtPath.Text ?? "").Trim();
            bool running = false;
            try { running = Collector.IsOsuRunning(); } catch { }
            string dbPath = dir.Length > 0 ? Path.Combine(dir, "collection.db") : "";
            bool exists = dbPath.Length > 0 && File.Exists(dbPath);
            DateTime mt = DateTime.MinValue;
            if (exists) { try { mt = File.GetLastWriteTimeUtc(dbPath); } catch { } }
            if (dbCachePath != dbPath || dbCacheMtime != mt || dbCacheExists != exists || dbCacheText.Length == 0)
            {
                dbCachePath = dbPath;
                dbCacheMtime = mt;
                dbCacheExists = exists;
                if (exists)
                {
                    try
                    {
                        CollectionDb db = Collector.Parse(File.ReadAllBytes(dbPath));
                        dbCacheText = "collection.db：已找到（" + db.Collections.Count + " 个收藏夹）";
                    }
                    catch (Exception ex) { dbCacheText = "collection.db：读取失败（" + ex.Message + "）"; }
                }
                else dbCacheText = "collection.db：未找到";
            }
            lblOsuStatus.Text = "osu! 进程：" + (running ? "运行中" : "未运行") + "    " + dbCacheText;
            lblOsuStatus.ForeColor = running ? UiTheme.Danger : (exists ? UiTheme.Success : UiTheme.Danger);
            if (lblOsuStatus.Width > 0 && lblOsuStatus.AutoSize)
            {
                // AutoSize 标签会自动调整宽度
            }
        }

        private string GameStatePath { get { return Path.Combine(Path.GetDirectoryName(GameHook.FilterPath) ?? "", "game_state.txt"); } }

        private void chkAutoHide_CheckedChanged(object sender, EventArgs e)
        {
            if (!chkAutoHide.Checked) RestoreGameHidden();
        }

        private void RestoreGameHidden()
        {
            if (!hiddenByGame) return;
            hiddenByGame = false;
            try { if (!IsDisposed) Show(); } catch { }
        }

        /// <summary>hook 是否在线（4 秒内有心跳）。不在线时无法知道是否正在打图。</summary>
        private bool GameStateKnown()
        {
            try { return File.Exists(GameStatePath) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(GameStatePath)).TotalMilliseconds <= 4000; }
            catch { return false; }
        }

        private bool IsGamePlaying()
        {
            try
            {
                string path = GameStatePath;
                if (!File.Exists(path)) return false;
                DateTime mt;
                try { mt = File.GetLastWriteTimeUtc(path); } catch { return false; }
                if ((DateTime.UtcNow - mt).TotalMilliseconds > 4000) return false;
                string text = "";
                try
                {
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8, true))
                        text = sr.ReadToEnd();
                }
                catch { return false; }
                text = text.Replace("\r\n", "\n");
                if (!text.TrimEnd('\n').EndsWith("#end", StringComparison.Ordinal)) return false;
                foreach (string line in text.Split('\n'))
                {
                    string t = line.Trim();
                    if (t.StartsWith("playing=", StringComparison.OrdinalIgnoreCase))
                        return t.Substring(8).Trim() == "1";
                }
            }
            catch { }
            return false;
        }

        private void UpdateGameVisibility()
        {
            try
            {
                if (chkAutoHide == null) return;
                if (!chkAutoHide.Checked) { RestoreGameHidden(); return; }
                if (!Visible && !hiddenByGame) return; // 本来就藏在托盘里：打完图也不弹出来
                bool playing = IsGamePlaying();
                bool running = false;
                try { running = Collector.IsOsuRunning(); } catch { }
                bool wantHide = playing && running;
                if (wantHide && !hiddenByGame)
                {
                    Form af = Form.ActiveForm;
                    if (af != null && af != this) return; // 有对话框打开时不隐藏
                    hiddenByGame = true;
                    Hide();
                }
                else if (!wantHide && hiddenByGame)
                {
                    hiddenByGame = false;
                    Show();
                }
            }
            catch (Exception ex) { ErrLog.Write("game visibility: " + ex); }
        }

        // ---------------------------- 页面缩放 ----------------------------
        private string ZoomPath { get { return Path.Combine(AnalyzerService.BaseDir, "ui_zoom.txt"); } }

        private bool IsAutoLayout(Control c)
        {
            return c.AutoSize && (c is Label || c is CheckBox);
        }

        private void CaptureBaseLayout()
        {
            using (Graphics g = CreateGraphics()) dpiScale = g.DpiX / 96f;
            if (dpiScale < 0.5f) dpiScale = 1f;
            baseBounds.Clear();
            baseFontSize.Clear();
            baseMaxSize.Clear();
            baseAutoLabel.Clear();
            CaptureControlTree(this);
            baseClientSize = ClientSize;
            baseColWidths = new int[lst.Columns.Count];
            for (int i = 0; i < baseColWidths.Length; i++) baseColWidths[i] = lst.Columns[i].Width;
        }

        private void CaptureControlTree(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                baseBounds[c] = c.Bounds;
                baseFontSize[c] = c.Font.Size;
                bool auto = IsAutoLayout(c);
                baseAutoLabel[c] = auto;
                if (auto) baseMaxSize[c] = c.MaximumSize;
                CaptureControlTree(c);
            }
        }

        private int NonClientW() { return Math.Max(0, Width - ClientSize.Width); }
        private int NonClientH() { return Math.Max(0, Height - ClientSize.Height); }

        private float MaxAllowedZoom()
        {
            try
            {
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                int extraW = NonClientW() > 0 ? NonClientW() : 16;
                int extraH = NonClientH() > 0 ? NonClientH() : 48;
                float maxW = (float)(wa.Width - 16 - extraW) / (float)baseClientSize.Width / dpiScale;
                float maxH = (float)(wa.Height - 16 - extraH) / (float)baseClientSize.Height / dpiScale;
                float m = Math.Min(maxW, maxH);
                if (m < 0.55f) m = 0.55f;
                return m;
            }
            catch { return 2f; }
        }

        private float LoadZoomSetting()
        {
            float z = 1f;
            try
            {
                if (File.Exists(ZoomPath))
                    float.TryParse(File.ReadAllText(ZoomPath).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out z);
            }
            catch { }
            if (z < 0.099f || z > 2.0f) z = 1f;
            return z;
        }

        private void SaveZoomSetting()
        {
            try { File.WriteAllText(ZoomPath, zoomFactor.ToString("0.00", CultureInfo.InvariantCulture), new UTF8Encoding(false)); } catch { }
        }

        private void form_KeyDown(object sender, KeyEventArgs e)
        {
            if (simplified)
            {
                if (e.KeyCode == Keys.Escape) { ExitSimpleMode(); e.Handled = true; }
                return;
            }
            if (!e.Control) return;
            if (e.KeyCode == Keys.Oemplus || e.KeyCode == Keys.Add) { ChangeZoom(0.1f); e.Handled = true; }
            else if (e.KeyCode == Keys.OemMinus || e.KeyCode == Keys.Subtract) { ChangeZoom(-0.1f); e.Handled = true; }
            else if (e.KeyCode == Keys.D0 || e.KeyCode == Keys.NumPad0) { SetZoom(1f); e.Handled = true; }
        }

        private void btnZoomOut_Click(object sender, EventArgs e) { ChangeZoom(-0.1f); }
        private void btnZoomIn_Click(object sender, EventArgs e) { ChangeZoom(0.1f); }

        private void ChangeZoom(float delta)
        {
            if (busy || simplified) return;
            SetZoom(zoomFactor + delta);
        }

        private void SetZoom(float z)
        {
            if (z < 0.10f) z = 0.10f;
            if (z > 2.0f) z = 2.0f;
            zoomFactor = z;
            ApplyZoom(zoomFactor);
            SaveZoomSetting();
        }

        private Control CtlByName(string name)
        {
            foreach (Control c in Controls) if (c.Name == name) return c;
            return null;
        }

        private int DPI(int v) { return (int)Math.Round(v * dpiScale); }

        private int PutCtrl(string name, int x, int yLogical, int wLogical, int gapLogical)
        {
            Control c = CtlByName(name);
            if (c == null) return x;
            c.Location = new Point(x, DPI(yLogical));
            if (wLogical > 0) c.Size = new Size(DPI(wLogical), c.Height);
            return c.Right + DPI(gapLogical);
        }

        private int PutCtrlH(string name, int x, int yLogical, int wLogical, int hLogical, int gapLogical)
        {
            Control c = CtlByName(name);
            if (c == null) return x;
            c.Location = new Point(x, DPI(yLogical));
            if (wLogical > 0) c.Size = new Size(DPI(wLogical), DPI(hLogical));
            return c.Right + DPI(gapLogical);
        }

        private void SetVisibleByName(string name, bool vis)
        {
            Control c = CtlByName(name);
            if (c != null) c.Visible = vis;
        }

        private void ApplyZoom(float z)
        {
            if (baseBounds.Count == 0) return;
            if (z < 0.10f) z = 0.10f;
            if (z > 2.2f) z = 2.2f;
            zoomFactor = z;
            bool compact = z <= 0.501f;
            SuspendLayout();
            try
            {
                if (compact) ApplyCompactLayout(z);
                else ApplyNormalZoom(z);
            }
            finally { ResumeLayout(true); }
            lblZoom.Text = Math.Round(zoomFactor * 100) + "%";
            UpdateKeyButton();
            try { PerformLayout(); } catch { }
        }

        private void ApplyNormalZoom(float z)
        {
            float s = dpiScale * z;
            foreach (Control c in Controls) c.Visible = true;
            lblDrag.Visible = false;
            lblProgress.AutoSize = true;
            bool overflow = false;
            int desiredW = (int)Math.Round(baseClientSize.Width * s);
            int desiredH = (int)Math.Round(baseClientSize.Height * s);
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int extraW = NonClientW() > 0 ? NonClientW() : 16;
            int extraH = NonClientH() > 0 ? NonClientH() : 48;
            int fitW = Math.Max(400, wa.Width - 16 - extraW);
            int fitH = Math.Max(300, wa.Height - 16 - extraH);
            overflow = desiredW > fitW || desiredH > fitH;
            if (overflow)
            {
                AutoScroll = true;
                AutoScrollMinSize = new Size(desiredW, desiredH);
                ClientSize = new Size(Math.Min(desiredW, fitW), Math.Min(desiredH, fitH));
                AutoScrollPosition = new Point(0, 0);
            }
            else
            {
                AutoScroll = false;
                AutoScrollMinSize = Size.Empty;
                ClientSize = new Size(desiredW, desiredH);
            }
            foreach (KeyValuePair<Control, Rectangle> kv in baseBounds)
            {
                Control c = kv.Key;
                if (c == null || c.IsDisposed) continue;
                Rectangle r = kv.Value;
                float bs;
                if (!baseFontSize.TryGetValue(c, out bs)) bs = 0f;
                c.Location = new Point((int)Math.Round(r.X * s), (int)Math.Round(r.Y * s));
                bool auto;
                baseAutoLabel.TryGetValue(c, out auto);
                if (auto)
                {
                    Size mx;
                    if (baseMaxSize.TryGetValue(c, out mx) && (mx.Width > 0 || mx.Height > 0))
                        c.MaximumSize = new Size((int)Math.Round(mx.Width * s), mx.Height > 0 ? (int)Math.Round(mx.Height * s) : 0);
                    if (bs > 0) c.Font = new Font(c.Font.FontFamily, bs * z, c.Font.Style, GraphicsUnit.Point);
                }
                else
                {
                    c.Size = new Size((int)Math.Round(r.Width * s), (int)Math.Round(r.Height * s));
                    if (bs > 0) c.Font = new Font(c.Font.FontFamily, bs * z, c.Font.Style, GraphicsUnit.Point);
                }
            }
            for (int i = 0; i < lst.Columns.Count && i < baseColWidths.Length; i++)
                lst.Columns[i].Width = (int)Math.Round(baseColWidths[i] * s);
            if (overflow) lblProgress.Text = "界面已放大：窗口受屏幕限制，可拖动滚动条查看全部";
            else if (lblProgress.Text.StartsWith("界面已放大") || lblProgress.Text.StartsWith("紧凑布局")) lblProgress.Text = "就绪";
        }

        private void ApplyCompactLayout(float zoom)
        {
            int W = DPI(512);
            int H = DPI(584);
            foreach (Control c in Controls) c.Visible = true;
            string[] hides = { "lblSub", "lblSchemeHint", "lblKeyHint", "lblRcHint", "lblDlnHint", "lblSearchHint", "lblHint", "lblRcSearch", "lblDlnSearch", "lblDrag" };
            for (int i = 0; i < hides.Length; i++) SetVisibleByName(hides[i], false);

            foreach (KeyValuePair<Control, float> kv in baseFontSize)
            {
                Control c = kv.Key;
                if (c == null || c.IsDisposed) continue;
                float bs = kv.Value;
                if (bs > 0) c.Font = new Font(c.Font.FontFamily, bs, c.Font.Style, GraphicsUnit.Point);
            }
            bool overflow = false;
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int extraW = NonClientW() > 0 ? NonClientW() : 16;
            int extraH = NonClientH() > 0 ? NonClientH() : 48;
            int fitW = Math.Max(400, wa.Width - 16 - extraW);
            int fitH = Math.Max(300, wa.Height - 16 - extraH);
            overflow = W > fitW || H > fitH;
            if (overflow)
            {
                AutoScroll = true;
                AutoScrollMinSize = new Size(W, H);
                ClientSize = new Size(Math.Min(W, fitW), Math.Min(H, fitH));
                AutoScrollPosition = new Point(0, 0);
            }
            else
            {
                AutoScroll = false;
                AutoScrollMinSize = Size.Empty;
                ClientSize = new Size(W, H);
            }

            Control title = CtlByName("lblTitle");
            if (title != null)
            {
                title.Font = new Font(title.Font.FontFamily, 12F, FontStyle.Bold, GraphicsUnit.Point);
                title.Location = new Point(DPI(10), DPI(5));
            }
            Control zo = CtlByName("btnZoomOut");
            if (zo != null) { zo.Location = new Point(W - DPI(150), DPI(6)); zo.Size = new Size(DPI(28), DPI(24)); }
            Control lz = CtlByName("lblZoom");
            if (lz != null) lz.Location = new Point(W - DPI(118), DPI(9));
            Control zi = CtlByName("btnZoomIn");
            if (zi != null) { zi.Location = new Point(W - DPI(36), DPI(6)); zi.Size = new Size(DPI(28), DPI(24)); }
            Control ctm = CtlByName("chkTopMost");
            if (ctm != null) ctm.Location = new Point(DPI(120), DPI(10));
            Control cah = CtlByName("chkAutoHide");
            if (cah != null) cah.Location = new Point(DPI(166), DPI(10));
            Control bsimp = CtlByName("btnSimple");
            if (bsimp != null) { bsimp.Location = new Point(DPI(262), DPI(6)); bsimp.Size = new Size(DPI(58), DPI(24)); }

            int x = DPI(10);
            x = PutCtrl("lblPath", x, 37, 0, 6);
            int pathX = x;
            Control tp = CtlByName("txtPath");
            int browseW = DPI(94);
            if (tp != null) { tp.Location = new Point(x, DPI(34)); tp.Size = new Size(W - DPI(10) - browseW - DPI(6) - x, DPI(23)); }
            Control bb = CtlByName("btnBrowse");
            if (bb != null) { bb.Location = new Point(W - DPI(10) - browseW, DPI(32)); bb.Size = new Size(browseW, DPI(28)); }
            PutCtrl("lblOsuStatus", pathX, 60, 0, 4);

            x = DPI(10);
            x = PutCtrlH("btnScan", x, 86, 88, 28, 4);
            x = PutCtrlH("btnConvert", x, 86, 70, 28, 4);
            x = PutCtrlH("btnSpeedBatch", x, 86, 70, 28, 4);
            x = PutCtrlH("btnPack", x, 86, 66, 28, 4);
            x = PutCtrlH("btnDan", x, 86, 66, 28, 0);

            x = DPI(10);
            x = PutCtrlH("btnInject", x, 120, 112, 26, 8);

            Control pr = CtlByName("prg");
            if (pr != null) { pr.Location = new Point(DPI(10), DPI(152)); pr.Size = new Size(DPI(190), DPI(14)); }
            Label lp = CtlByName("lblProgress") as Label;
            if (lp != null) { lp.AutoSize = false; lp.Location = new Point(DPI(206), DPI(148)); lp.Size = new Size(W - DPI(206) - DPI(10), DPI(32)); }

            x = DPI(10);
            x = PutCtrl("lblColl", x, 184, 0, 6);
            Control tc = CtlByName("txtColl");
            if (tc != null) { tc.Location = new Point(x, DPI(180)); tc.Size = new Size(DPI(118), DPI(23)); x = tc.Right + DPI(4); }
            x = PutCtrlH("btnSync", x, 178, 118, 26, 4);
            PutCtrl("chkAuto", x, 184, 0, 0);

            x = DPI(10);
            x = PutCtrl("lblLn", x, 212, 0, 4);
            x = PutCtrlH("cboLnMin", x, 207, 56, 23, 2);
            x = PutCtrlH("nudLnMin", x, 207, 50, 23, 2);
            x = PutCtrl("lblLnPct1", x, 212, 0, 4);
            x = PutCtrl("lblTo1", x, 212, 0, 4);
            x = PutCtrlH("cboLnMax", x, 207, 56, 23, 2);
            x = PutCtrlH("nudLnMax", x, 207, 50, 23, 2);
            x = PutCtrl("lblLnPct2", x, 212, 0, 8);
            x = PutCtrl("chkOnlyAnalyzed", x, 208, 0, 4);

            x = DPI(10);
            x = PutCtrl("lblStar", x, 238, 0, 4);
            x = PutCtrlH("cboStarMin", x, 233, 58, 23, 2);
            x = PutCtrlH("nudStarMin", x, 233, 50, 23, 2);
            x = PutCtrl("lblStarTo", x, 238, 0, 4);
            x = PutCtrlH("cboStarMax", x, 233, 58, 23, 2);
            x = PutCtrlH("nudStarMax", x, 233, 50, 23, 2);
            x = PutCtrl("lblKey", x, 238, 0, 4);
            Control bk = CtlByName("btnKeySelect");
            if (bk != null) { bk.Location = new Point(x, DPI(231)); bk.Size = new Size(W - DPI(10) - x, DPI(27)); }

            x = DPI(10);
            x = PutCtrl("lblRc", x, 264, 0, 4);
            x = PutCtrlH("cboRcMinOp", x, 259, 58, 23, 2);
            x = PutCtrlH("cboRcMinVal", x, 259, 86, 23, 4);
            x = PutCtrl("lblRcTo", x, 264, 0, 4);
            x = PutCtrlH("cboRcMaxOp", x, 259, 58, 23, 2);
            x = PutCtrlH("cboRcMaxVal", x, 259, 86, 23, 4);
            Control trs = CtlByName("txtRcSearch");
            if (trs != null) { trs.Location = new Point(x, DPI(259)); trs.Size = new Size(Math.Max(DPI(40), W - DPI(10) - x), DPI(23)); }

            x = DPI(10);
            x = PutCtrl("lblDln", x, 290, 0, 4);
            x = PutCtrlH("cboDlnMinOp", x, 285, 58, 23, 2);
            x = PutCtrlH("cboDlnMinVal", x, 285, 86, 23, 4);
            x = PutCtrl("lblDlnTo", x, 290, 0, 4);
            x = PutCtrlH("cboDlnMaxOp", x, 285, 58, 23, 2);
            x = PutCtrlH("cboDlnMaxVal", x, 285, 86, 23, 4);
            Control tls = CtlByName("txtLnSearch");
            if (tls != null) { tls.Location = new Point(x, DPI(285)); tls.Size = new Size(Math.Max(DPI(40), W - DPI(10) - x), DPI(23)); }

            x = DPI(10);
            x = PutCtrl("lblSearch", x, 316, 0, 4);
            Control ts = CtlByName("txtSearch");
            if (ts != null) { ts.Location = new Point(x, DPI(312)); ts.Size = new Size(DPI(176), DPI(23)); x += DPI(176) + DPI(6); }
            x = PutCtrl("chkGameHook", x, 314, 0, 6);

            x = DPI(10);
            x = PutCtrlH("btnSelectAll", x, 340, 52, 24, 4);
            x = PutCtrlH("btnClearSel", x, 340, 70, 24, 4);
            PutCtrl("lblSelected", x, 344, 0, 4);
            int kcW = DPI(60), bcW = DPI(78);
            Control kcombo = CtlByName("cboKeyCount");
            if (kcombo != null)
            {
                kcombo.Location = new Point(W - DPI(10) - bcW - DPI(4) - kcW, DPI(340));
                kcombo.Size = new Size(kcW, DPI(23));
            }
            Control klabel = CtlByName("lblKeyCount");
            if (klabel != null)
                klabel.Location = new Point(W - DPI(10) - bcW - DPI(4) - kcW - DPI(4) - klabel.Width, DPI(344));
            Control bclear = CtlByName("btnClearCond");
            if (bclear != null)
            {
                bclear.Location = new Point(W - DPI(10) - bcW, DPI(340));
                bclear.Size = new Size(bcW, DPI(24));
            }

            Control lc = CtlByName("lblCur");
            if (lc != null) { lc.Location = new Point(DPI(10), DPI(374)); lc.Size = new Size(W - DPI(10) - DPI(186), DPI(22)); }
            Control lci = CtlByName("lblCurInfo");
            if (lci != null) { lci.Location = new Point(DPI(10), DPI(396)); lci.Size = new Size(W - DPI(20), DPI(18)); }
            Control bcc = CtlByName("btnConvertCur");
            if (bcc != null) { bcc.Location = new Point(W - DPI(10) - DPI(176), DPI(370)); bcc.Size = new Size(DPI(86), DPI(27)); }
            Control bsc = CtlByName("btnSpeedCur");
            if (bsc != null) { bsc.Location = new Point(W - DPI(10) - DPI(86), DPI(370)); bsc.Size = new Size(DPI(86), DPI(27)); }

            Control ls = CtlByName("lblSummary");
            if (ls != null) { ls.Location = new Point(DPI(10), DPI(418)); ls.Size = new Size(W - DPI(20), DPI(34)); }

            Control lv = CtlByName("lst");
            if (lv != null) { lv.Location = new Point(DPI(10), DPI(456)); lv.Size = new Size(W - DPI(20), DPI(118)); }
            int[] cw = { 126, 88, 40, 0, 0, 0, 42, 78, 48, 48 };
            for (int i = 0; i < lst.Columns.Count && i < cw.Length; i++) lst.Columns[i].Width = DPI(cw[i]);

            Label lp2 = CtlByName("lblProgress") as Label;
            if (overflow && lp2 != null) lp2.Text = "紧凑布局：窗口超出屏幕，可拖动滚动条查看全部";

            // 紧凑模式（<=50%）下允许继续缩小到 10%：以 50% 紧凑布局为基准等比缩小
            float k = zoom / 0.5f;
            if (k < 0.999f)
            {
                float kk = Math.Max(0.1f, k);
                foreach (Control c in Controls)
                {
                    c.Location = new Point((int)Math.Round(c.Left * kk), (int)Math.Round(c.Top * kk));
                    c.Size = new Size(Math.Max(1, (int)Math.Round(c.Width * kk)), Math.Max(1, (int)Math.Round(c.Height * kk)));
                    float fs = c.Font.SizeInPoints;
                    if (fs > 0)
                        try { c.Font = new Font(c.Font.FontFamily, Math.Max(1f, fs * kk), c.Font.Style, GraphicsUnit.Point); } catch { }
                }
                for (int i = 0; i < lst.Columns.Count; i++)
                    lst.Columns[i].Width = Math.Max(8, (int)Math.Round(lst.Columns[i].Width * kk));
                AutoScroll = false;
                AutoScrollMinSize = Size.Empty;
                int nW = Math.Max(80, (int)Math.Round(W * kk));
                int nH = Math.Max(80, (int)Math.Round(H * kk));
                ClientSize = new Size(nW, nH);
                // 缩放倍率只显示在右上角 lblZoom，不再写到进度标签
            }
        }

        // ---------------------------- 置顶 / 简化模式 ----------------------------
        private void lblDrag_MouseDown(object sender, MouseEventArgs e)
        {
            if (!simplified || e.Button != MouseButtons.Left) return;
            ReleaseCapture();
            SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
        }

        private void btnSimple_Click(object sender, EventArgs e)
        {
            if (busy) return;
            if (simplified) ExitSimpleMode(); else EnterSimpleMode();
        }

        private void EnterSimpleMode()
        {
            simplified = true;
            btnSimple.Text = "退出简化";
            SuspendLayout();
            try { ApplySimpleLayout(); }
            finally { ResumeLayout(true); }
            UpdateButtonStates();
        }

        private void ExitSimpleMode()
        {
            simplified = false;
            btnSimple.Text = "简化";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ApplyZoom(zoomFactor);
            UpdateButtonStates();
        }

        private void SimplePlace(string name, int xLogical, int yLogical, int wLogical, int hLogical)
        {
            Control c = CtlByName(name);
            if (c == null) return;
            c.Location = new Point(DPI(xLogical), DPI(yLogical));
            if (wLogical > 0) c.Size = new Size(DPI(wLogical), hLogical > 0 ? DPI(hLogical) : c.Height);
            else if (hLogical > 0) c.Size = new Size(c.Width, DPI(hLogical));
        }

        private void ApplySimpleLayout()
        {
            if (baseBounds.Count == 0) return;
            int W = DPI(SimpleW);
            int H = DPI(SimpleH);
            foreach (Control c in Controls) c.Visible = false;
            string[] keep = {
                "lblDrag","chkTopMost","chkAutoHide","btnSimple",
                "lblLn","cboLnMin","nudLnMin","lblLnPct1","lblTo1","cboLnMax","nudLnMax","lblLnPct2","lblKeyCount","cboKeyCount",
                "lblStar","cboStarMin","nudStarMin","lblStarTo","cboStarMax","nudStarMax","lblKey","btnKeySelect","btnClearCond",
                "lblRc","cboRcMinOp","cboRcMinVal","lblRcTo","cboRcMaxOp","cboRcMaxVal","txtRcSearch",
                "lblDln","cboDlnMinOp","cboDlnMinVal","lblDlnTo","cboDlnMaxOp","cboDlnMaxVal","txtLnSearch",
                "lblSearch","txtSearch","chkGameHook","lblCur","lblCurInfo","btnConvertCur","btnSpeedCur","lblSummary" };
            for (int i = 0; i < keep.Length; i++) SetVisibleByName(keep[i], true);

            foreach (KeyValuePair<Control, float> kv in baseFontSize)
            {
                Control c = kv.Key;
                if (c == null || c.IsDisposed) continue;
                float bs = kv.Value;
                if (bs > 0) c.Font = new Font(c.Font.FontFamily, bs, c.Font.Style, GraphicsUnit.Point);
            }

            FormBorderStyle = FormBorderStyle.None;
            AutoScroll = false;
            AutoScrollMinSize = Size.Empty;

            // 顶栏（拖动 + 置顶 + 退出简化）
            lblDrag.Location = new Point(DPI(4), DPI(4));
            chkTopMost.Location = new Point(DPI(56), DPI(5));
            SimplePlace("chkAutoHide", 112, 5, 0, 0);
            SimplePlace("btnClearCond", 438, 3, 88, 22);
            btnSimple.Location = new Point(W - DPI(88), DPI(3));
            btnSimple.Size = new Size(DPI(84), DPI(22));

            int x, y;
            // LN 占比行
            y = 24; x = 4;
            SimplePlace("lblLn", x, y + 2, 0, 0); x += 64;
            SimplePlace("cboLnMin", x, y, 77, 0); x += 85;
            SimplePlace("nudLnMin", x, y, 50, 0); x += 58;
            SimplePlace("lblLnPct1", x, y + 2, 0, 0); x += 20;
            SimplePlace("lblTo1", x, y + 2, 0, 0); x += 24;
            SimplePlace("cboLnMax", x, y, 77, 0); x += 85;
            SimplePlace("nudLnMax", x, y, 50, 0); x += 56;
            SimplePlace("lblLnPct2", x, y + 2, 0, 0);
            SimplePlace("cboKeyCount", SimpleW - 4 - 78, 24, 78, 0);
            SimplePlace("lblKeyCount", SimpleW - 4 - 78 - 4 - 50, 26, 0, 0);

            // Sunny 星数 + 主键型行
            y = 48; x = 4;
            SimplePlace("lblStar", x, y + 2, 0, 0); x += 80;
            SimplePlace("cboStarMin", x, y, 67, 0); x += 77;
            SimplePlace("nudStarMin", x, y, 44, 0); x += 54;
            SimplePlace("lblStarTo", x, y + 2, 0, 0); x += 24;
            SimplePlace("cboStarMax", x, y, 67, 0); x += 77;
            SimplePlace("nudStarMax", x, y, 44, 0); x += 56;
            SimplePlace("lblKey", x, y + 2, 0, 0); x += 60;
            SimplePlace("btnKeySelect", x, y - 1, (int)Math.Round((SimpleW - 4 - x) * 0.6), 22);

            // 常规难度行
            y = 72; x = 4;
            SimplePlace("lblRc", x, y + 2, 0, 0); x += 80 + 14;
            SimplePlace("cboRcMinOp", x, y, 88, 0); x += 88 + 14;
            SimplePlace("cboRcMinVal", x, y, 77, 0); x += 77 + 14;
            SimplePlace("lblRcTo", x, y + 2, 0, 0); x += 18 + 14;
            SimplePlace("cboRcMaxOp", x, y, 88, 0); x += 88 + 14;
            SimplePlace("cboRcMaxVal", x, y, 77, 0); x += 77 + 14;
            SimplePlace("txtRcSearch", x, y, Math.Max(50, SimpleW - 4 - x), 0);

            // LN 难度行
            y = 96; x = 4;
            SimplePlace("lblDln", x, y + 2, 0, 0); x += 88 + 12;
            SimplePlace("cboDlnMinOp", x, y, 88, 0); x += 88 + 12;
            SimplePlace("cboDlnMinVal", x, y, 77, 0); x += 77 + 12;
            SimplePlace("lblDlnTo", x, y + 2, 0, 0); x += 18 + 12;
            SimplePlace("cboDlnMaxOp", x, y, 88, 0); x += 88 + 12;
            SimplePlace("cboDlnMaxVal", x, y, 77, 0); x += 77 + 12;
            SimplePlace("txtLnSearch", x, y, Math.Max(50, SimpleW - 4 - x), 0);

            // 搜索 + 实时筛选行
            y = 120; x = 4;
            SimplePlace("lblSearch", x, y + 2, 0, 0); x += 74;
            SimplePlace("txtSearch", x, y, 180, 0); x += 186;
            SimplePlace("chkGameHook", x, y + 1, 0, 0);

            // 当前选中谱面行
            y = 144;
            SimplePlace("lblCur", 4, y + 2, 400, 20);
            SimplePlace("lblCurInfo", 4, y + 20, SimpleW - 8, 18);
            SimplePlace("btnConvertCur", SimpleW - 4 - 200, y, 96, 22);
            SimplePlace("btnSpeedCur", SimpleW - 4 - 96, y, 96, 22);

            // 统计行（字号略小，确保两行放得下）
            Control sumLbl = CtlByName("lblSummary");
            float sumBase;
            if (sumLbl != null && baseFontSize.TryGetValue(sumLbl, out sumBase) && sumBase > 0)
                sumLbl.Font = new Font(sumLbl.Font.FontFamily, Math.Max(7f, sumBase * 0.85f), sumLbl.Font.Style, GraphicsUnit.Point);
            SimplePlace("lblSummary", 4, 184, SimpleW - 8, 32);

            ClientSize = new Size(W, H);
            Rectangle wa = Screen.FromControl(this).WorkingArea;
            int left = wa.Left + Math.Max(0, (wa.Width - Width) / 2);
            int top = wa.Top + Math.Min(Math.Max(0, wa.Height - Height - 8), DPI(56));
            Location = new Point(left, top);
            UpdateKeyButton();
        }

        // ---------------------------- 当前选中谱面 ----------------------------
        private string SelectedFilePath
        {
            get
            {
                string dir = Path.GetDirectoryName(GameHook.FilterPath);
                return Path.Combine(dir ?? "", "selected.txt");
            }
        }

        private void UpdateCurrentBeatmap()
        {
            string md5 = "";
            try
            {
                string path = SelectedFilePath;
                if (File.Exists(path))
                {
                    string text;
                    using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8, true))
                    {
                        text = sr.ReadToEnd();
                    }
                    foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string t = line.Trim();
                        if (t.StartsWith("md5=", StringComparison.OrdinalIgnoreCase))
                        {
                            string v = t.Substring(4).Trim();
                            if (v.Length == 32) md5 = v.ToLowerInvariant();
                            break;
                        }
                    }
                }
            }
            catch { }
            if (!string.Equals(md5, currentGameMd5, StringComparison.OrdinalIgnoreCase))
            {
                currentGameMd5 = md5;
                currentGameMap = FindMapByMd5(md5);
                UpdateCurrentBeatmapLabel();
                UpdateButtonStates();
            }
        }

        private BeatmapInfo FindMapByMd5(string md5)
        {
            if (string.IsNullOrEmpty(md5) || allItems == null) return null;
            for (int i = 0; i < allItems.Count; i++)
            {
                string m = allItems[i].Md5 ?? "";
                if (string.Equals(m, md5, StringComparison.OrdinalIgnoreCase)) return allItems[i];
            }
            return null;
        }

        private void UpdateCurrentBeatmapLabel()
        {
            if (lblCur == null) return;
            if (string.IsNullOrEmpty(currentGameMd5))
            {
                lblCur.Text = "当前选中谱面：—（请先注入 osu! 并进入选歌界面选择谱面）";
                if (lblCurInfo != null) lblCurInfo.Text = CurInfoText(null);
                tips.SetToolTip(lblCur, lblCur.Text);
                if (lblCurInfo != null) tips.SetToolTip(lblCurInfo, lblCurInfo.Text);
                return;
            }
            if (currentGameMap == null) currentGameMap = FindMapByMd5(currentGameMd5);
            if (currentGameMap != null)
                lblCur.Text = "当前选中谱面：" + (currentGameMap.DisplayTitle ?? "") + " [" + (currentGameMap.Version ?? "") + "]";
            else
                lblCur.Text = "当前选中谱面：MD5 " + currentGameMd5 + "（不在当前列表，请重新扫描）";
            if (lblCurInfo != null)
            {
                lblCurInfo.Text = CurInfoText(currentGameMap);
                tips.SetToolTip(lblCurInfo, lblCurInfo.Text);
            }
            tips.SetToolTip(lblCur, lblCur.Text);
        }

        private static string CurInfoText(BeatmapInfo b)
        {
            if (b == null)
                return "主键型：— ｜ LN占比：— ｜ Sunny星数：— ｜ 常规难度：— ｜ LN难度：—";
            string key = "未分析", star = "未分析", rc = "未分析", ln = "未分析";
            if (b.Analyzed)
            {
                key = FilterHelpers.DominantKeyOf(b);
                if (string.IsNullOrEmpty(key)) key = "—";
                star = b.SunnyStar.ToString("0.00", CultureInfo.InvariantCulture);
                string rc2 = "", ln2 = "";
                FilterHelpers.SplitEstDiff(b.EstDiff ?? "", out rc2, out ln2);
                rc = string.IsNullOrEmpty(rc2) ? "—" : rc2;
                ln = string.IsNullOrEmpty(ln2) ? "—" : ln2;
            }
            return "主键型：" + key + " ｜ LN占比：" + b.LnPct + "% ｜ Sunny星数：" + star + " ｜ 常规难度：" + rc + " ｜ LN难度：" + ln;
        }

        // ---------------------------- 谱面转化 ----------------------------
        private void ConvertMaps(List<BeatmapInfo> maps)
        {
            if (busy) return;
            if (maps == null || maps.Count == 0)
            {
                MessageBox.Show("没有可转化的谱面。", "转化谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ConvertOptions opt = ConvertDialog.Choose(this, maps);
            if (opt == null) return;
            if (MessageBox.Show("将为 " + maps.Count + " 个难度生成转化后的新 .osu 文件（原文件不会被修改）。\n\n继续？", "确认转化", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            suppressFilter = true;
            SetBusy(true);
            prg.Value = 0;
            lblProgress.Text = "正在转化谱面…";
            pendingSync = false;
            BackgroundWorker w = new BackgroundWorker();
            w.WorkerReportsProgress = true;
            w.DoWork += delegate(object s2, DoWorkEventArgs e2) { e2.Result = LnConverter.ConvertSelected(maps, opt, w); };
            w.ProgressChanged += delegate(object s2, ProgressChangedEventArgs e2)
            {
                prg.Value = Math.Max(0, Math.Min(100, e2.ProgressPercentage));
                string m = e2.UserState as string;
                if (!string.IsNullOrEmpty(m)) lblProgress.Text = m;
            };
            w.RunWorkerCompleted += delegate(object s2, RunWorkerCompletedEventArgs e2)
            {
                suppressFilter = false;
                if (e2.Error != null)
                {
                    SetBusy(false);
                    lblProgress.Text = "转化失败";
                    MessageBox.Show("转化失败：" + e2.Error.Message, "转化失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                ConvertOutcome o = (ConvertOutcome)e2.Result;
                prg.Value = 100;
                lblProgress.Text = string.Format("转化完成：成功 {0} 个，跳过已存在 {1} 个，失败 {2} 个", o.Converted, o.SkippedExisting, o.Failed);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine(o.Mode == 0 ? "模式：长条转 note" : "模式：note 转长条");
                sb.AppendLine("已生成：" + o.Converted + " 个" + (o.Mode == 1 ? "（填满 note " + o.NotesFilled + "，重填原长条 " + o.HoldsRefilled + "）" : "（转化长条/滑条 " + (o.HoldsRemoved + o.SlidersRemoved) + " 个）"));
                if (o.SkippedExisting > 0) sb.AppendLine("跳过（目标文件已存在）：" + o.SkippedExisting);
                if (o.SkippedNoLn > 0) sb.AppendLine("跳过（不含长条/滑条，无需转化）：" + o.SkippedNoLn);
                if (o.SkippedNoConvert > 0) sb.AppendLine("跳过（无可转化内容或长度不足）：" + o.SkippedNoConvert);
                if (o.Failed > 0) sb.AppendLine("失败：" + o.Failed);
                if (o.Errors.Count > 0)
                {
                    sb.AppendLine();
                    for (int i = 0; i < o.Errors.Count && i < 10; i++) sb.AppendLine(o.Errors[i]);
                }
                sb.AppendLine();
                sb.AppendLine("新 .osu 生成在原谱面同一文件夹（原文件未改）。");
                sb.AppendLine("新谱面会自动加入本软件列表并分析；游戏内按 F5 刷新（或等游戏提示有新谱面后刷新）即可看到（若开启了「游戏内实时筛选」，新谱面需命中当前筛选条件才会显示）。");
                CompleteGeneratedBatch(o.CreatedFiles, "转化", "转化完成", sb.ToString());
            };
            w.RunWorkerAsync();
        }

        private void btnConvert_Click(object sender, EventArgs e)
        {
            if (busy) return;
            if (allItems == null)
            {
                MessageBox.Show("请先点击「扫描并分析」。", "转化谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (selectedMd5s.Count == 0)
            {
                MessageBox.Show("请先在列表中勾选要转化的谱面（可用「全选」选中当前筛选出的全部谱面）。", "尚未选择谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<BeatmapInfo> sel = SelectedMaps();
            if (sel.Count == 0)
            {
                MessageBox.Show("已选谱面不在当前扫描结果中，请重新扫描或重新勾选。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ConvertMaps(sel);
        }

        private void btnConvertCur_Click(object sender, EventArgs e)
        {
            if (busy) return;
            if (string.IsNullOrEmpty(currentGameMd5))
            {
                MessageBox.Show("还没有从游戏读取到当前选中的谱面。\n请先勾选「游戏内实时筛选」、点击「注入 / 启动 osu!」，在选歌界面选择一张谱面。", "转化当前谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            BeatmapInfo b = currentGameMap ?? FindMapByMd5(currentGameMd5);
            if (b == null)
            {
                MessageBox.Show("当前选中的谱面不在本软件的列表中。\n请先点击「扫描并分析」再试。", "转化当前谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ConvertMaps(new List<BeatmapInfo> { b });
        }

        private void btnSpeedBatch_Click(object sender, EventArgs e)
        {
            if (busy) return;
            if (allItems == null)
            {
                MessageBox.Show("请先点击「扫描并分析」。", "倍速谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (selectedMd5s.Count == 0)
            {
                MessageBox.Show("请先在列表中勾选要倍速的谱面（可用「全选」选中当前筛选出的全部谱面）。", "尚未选择谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<BeatmapInfo> sel = SelectedMaps();
            if (sel.Count == 0)
            {
                MessageBox.Show("已选谱面不在当前扫描结果中，请重新扫描或重新勾选。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            SpeedMaps(sel);
        }

        private void btnPack_Click(object sender, EventArgs e)
        {
            if (busy) return;
            if (allItems == null)
            {
                MessageBox.Show("请先点击「扫描并分析」。", "曲包打包", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (selectedMd5s.Count == 0)
            {
                MessageBox.Show("请先在列表中勾选要打包的谱面（可用「全选」选中当前筛选出的全部谱面）。", "尚未选择谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<BeatmapInfo> sel = SelectedMaps();
            if (sel.Count == 0)
            {
                MessageBox.Show("已选谱面不在当前扫描结果中，请重新扫描或重新勾选。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            PackMaps(sel);
        }

        private void btnDan_Click(object sender, EventArgs e)
        {
            if (busy) return;
            if (allItems == null)
            {
                MessageBox.Show("请先点击「扫描并分析」。", "合成段位", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (selectedMd5s.Count == 0)
            {
                MessageBox.Show("请先在列表中勾选要合成的谱面（至少 2 个，可用「全选」选中当前筛选出的全部谱面）。", "尚未选择谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            List<BeatmapInfo> sel = SelectedMaps();
            if (sel.Count == 0)
            {
                MessageBox.Show("已选谱面不在当前扫描结果中，请重新扫描或重新勾选。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (sel.Count < 2)
            {
                MessageBox.Show("合成段位至少需要勾选 2 个谱面。", "合成段位", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DanMaps(sel);
        }

        // ---------------------------- 曲包打包 ----------------------------
        private void PackMaps(List<BeatmapInfo> maps)
        {
            if (busy) return;
            if (maps == null || maps.Count == 0)
            {
                MessageBox.Show("没有可打包的谱面。", "曲包打包", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            PackOptions opt = PackDialog.Choose(this, maps);
            if (opt == null) return;
            if (MessageBox.Show("将把 " + maps.Count + " 个谱面打包到新文件夹（原谱面不会被修改）。\n\n继续？", "确认曲包打包", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            suppressFilter = true;
            SetBusy(true);
            prg.Value = 0;
            lblProgress.Text = "正在打包曲包…";
            pendingSync = false;
            BackgroundWorker w = new BackgroundWorker();
            w.WorkerReportsProgress = true;
            w.DoWork += delegate(object s2, DoWorkEventArgs e2) { e2.Result = PackBuilder.BuildPack(txtPath.Text.Trim(), opt, w); };
            w.ProgressChanged += delegate(object s2, ProgressChangedEventArgs e2)
            {
                prg.Value = Math.Max(0, Math.Min(100, e2.ProgressPercentage));
                string m = e2.UserState as string;
                if (!string.IsNullOrEmpty(m)) lblProgress.Text = m;
            };
            w.RunWorkerCompleted += delegate(object s2, RunWorkerCompletedEventArgs e2)
            {
                suppressFilter = false;
                if (e2.Error != null)
                {
                    SetBusy(false);
                    lblProgress.Text = "曲包打包失败";
                    MessageBox.Show("曲包打包失败：" + e2.Error.Message, "曲包打包失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                PackOutcome o = (PackOutcome)e2.Result;
                prg.Value = 100;
                lblProgress.Text = string.Format("曲包打包完成：成功 {0} 个，跳过 {1} 个", o.Converted, o.Skipped);
                StringBuilder sb = new StringBuilder();
                if (!string.IsNullOrEmpty(o.Folder)) sb.AppendLine("曲包文件夹：" + o.Folder);
                sb.AppendLine("打包谱面：" + o.Converted + " 个");
                if (o.Skipped > 0) sb.AppendLine("跳过：" + o.Skipped + " 个");
                if (o.DeleteDurationMs > 0) sb.AppendLine("delete.mp3：" + string.Format(CultureInfo.InvariantCulture, "{0:0.###}", o.DeleteDurationMs / 1000.0) + " 秒");
                if (o.Errors.Count > 0)
                {
                    sb.AppendLine();
                    for (int i = 0; i < o.Errors.Count && i < 10; i++) sb.AppendLine(o.Errors[i]);
                }
                sb.AppendLine();
                sb.AppendLine("新文件夹生成在 谱面目录\\Songs\\<曲包名>（重名自动加 (2)…），含 1.osu…N.osu、对应音频/背景、delete.mp3 与 delete.osu。");
                sb.AppendLine("新谱面会自动加入本软件列表并分析；游戏内按 F5 刷新（或等游戏提示有新谱面后刷新）即可看到。");
                CompleteGeneratedBatch(o.CreatedFiles, "曲包打包", "曲包打包完成", sb.ToString());
            };
            w.RunWorkerAsync();
        }

        // ---------------------------- 合成段位 ----------------------------
        private void DanMaps(List<BeatmapInfo> maps)
        {
            if (busy) return;
            if (maps == null || maps.Count < 2)
            {
                MessageBox.Show("合成段位至少需要 2 个谱面。", "合成段位", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DanOptions opt = DanDialog.Choose(this, maps);
            if (opt == null) return;
            if (MessageBox.Show("将把 " + opt.Maps.Count + " 个谱面按顺序合成一个段位（生成新音频与新 .osu，原谱面不会被修改）。\n\n继续？", "确认合成段位", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            suppressFilter = true;
            SetBusy(true);
            prg.Value = 0;
            lblProgress.Text = "正在合成段位…";
            pendingSync = false;
            BackgroundWorker w = new BackgroundWorker();
            w.WorkerReportsProgress = true;
            w.DoWork += delegate(object s2, DoWorkEventArgs e2) { e2.Result = DanBuilder.Build(txtPath.Text.Trim(), opt, w); };
            w.ProgressChanged += delegate(object s2, ProgressChangedEventArgs e2)
            {
                prg.Value = Math.Max(0, Math.Min(100, e2.ProgressPercentage));
                string m = e2.UserState as string;
                if (!string.IsNullOrEmpty(m)) lblProgress.Text = m;
            };
            w.RunWorkerCompleted += delegate(object s2, RunWorkerCompletedEventArgs e2)
            {
                suppressFilter = false;
                if (e2.Error != null)
                {
                    SetBusy(false);
                    lblProgress.Text = "合成段位失败";
                    MessageBox.Show("合成段位失败：" + e2.Error.Message, "合成段位失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                DanOutcome o = (DanOutcome)e2.Result;
                prg.Value = 100;
                lblProgress.Text = string.Format("合成段位完成：合并 {0} 个，跳过 {1} 个", o.Merged, o.Skipped);
                StringBuilder sb = new StringBuilder();
                if (!string.IsNullOrEmpty(o.Folder)) sb.AppendLine("段位文件夹：" + o.Folder);
                sb.AppendLine("合并谱面：" + o.Merged + " 个");
                if (o.Skipped > 0) sb.AppendLine("跳过：" + o.Skipped + " 个");
                string bpmDesc;
                if (o.Unified)
                {
                    string modeName = o.MultiBpmMode == "strict" ? "严格统一" : (o.MultiBpmMode == "proportional" ? "等比缩放" : "只改标注");
                    bpmDesc = "统一 BPM：" + string.Format(CultureInfo.InvariantCulture, "{0:0.##}", o.BaseBpm) + "（" + modeName + "）";
                }
                else
                {
                    bpmDesc = "基准 BPM：" + string.Format(CultureInfo.InvariantCulture, "{0:0.##}", o.BaseBpm);
                }
                sb.AppendLine("总时长：" + string.Format(CultureInfo.InvariantCulture, "{0:0.###}", o.TotalMs / 1000.0) + " 秒（" + bpmDesc + "）");
                if (o.FadeInSec > 0 || o.FadeOutSec > 0)
                {
                    string fade = "";
                    if (o.FadeInSec > 0) fade += "渐入 " + string.Format(CultureInfo.InvariantCulture, "{0:0.###}", o.FadeInSec) + " 秒（起始音量 " + o.FadeInPct + "%）";
                    if (o.FadeOutSec > 0)
                    {
                        if (fade.Length > 0) fade += "；";
                        fade += "渐出 " + string.Format(CultureInfo.InvariantCulture, "{0:0.###}", o.FadeOutSec) + " 秒（结束音量 " + o.FadeOutPct + "%）";
                    }
                    sb.AppendLine(fade);
                }
                if (o.Errors.Count > 0)
                {
                    sb.AppendLine();
                    for (int i = 0; i < o.Errors.Count && i < 10; i++) sb.AppendLine(o.Errors[i]);
                }
                sb.AppendLine();
                sb.AppendLine("段位内含 audio.mp3 与合成 .osu（BeatmapID=0、BeatmapSetID=-1，可直接上传）。");
                sb.AppendLine("新谱面会自动加入本软件列表并分析；游戏内按 F5 刷新（或等游戏提示有新谱面后刷新）即可看到。");
                CompleteGeneratedBatch(o.CreatedFiles, "合成段位", "合成段位完成", sb.ToString());
            };
            w.RunWorkerAsync();
        }

        // ---------------------------- 倍速谱面 ----------------------------
        private void btnSpeedCur_Click(object sender, EventArgs e)
        {
            if (busy) return;
            if (string.IsNullOrEmpty(currentGameMd5))
            {
                MessageBox.Show("还没有从游戏读取到当前选中的谱面。\n请先勾选「游戏内实时筛选」、点击「注入 / 启动 osu!」，在选歌界面选择一张谱面。", "倍速当前谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            BeatmapInfo b = currentGameMap ?? FindMapByMd5(currentGameMd5);
            if (b == null)
            {
                MessageBox.Show("当前选中的谱面不在本软件的列表中。\n请先点击「扫描并分析」再试。", "倍速当前谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            SpeedMaps(new List<BeatmapInfo> { b });
        }

        private void SpeedMaps(List<BeatmapInfo> maps)
        {
            if (busy) return;
            if (maps == null || maps.Count == 0)
            {
                MessageBox.Show("没有可倍速的谱面。", "倍速谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            SpeedOptions opt = SpeedDialog.Choose(this, maps);
            if (opt == null) return;
            bool rateChanged = SpeedConverter.IsRateChanged(opt.Rate);
            if (!rateChanged && !opt.OverrideOdHp)
            {
                MessageBox.Show("倍速为 1.00 且未勾选 OD / HP 修改，无需生成新谱面。", "倍速谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (rateChanged && string.IsNullOrEmpty(SpeedConverter.FindFfmpeg()))
            {
                MessageBox.Show("未找到 ffmpeg。倍速需要 ffmpeg 生成变速音频：\n请安装 ffmpeg 并加入 PATH，或设置环境变量 FFMPEG_PATH 指向 ffmpeg.exe。", "倍速谱面", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (MessageBox.Show("将为 " + maps.Count + " 个难度生成倍速后的新 .osu 与变速音频（原文件不会被修改）。\n\n继续？", "确认倍速", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            suppressFilter = true;
            SetBusy(true);
            prg.Value = 0;
            lblProgress.Text = "正在生成倍速谱面…";
            pendingSync = false;
            BackgroundWorker w = new BackgroundWorker();
            w.WorkerReportsProgress = true;
            w.DoWork += delegate(object s2, DoWorkEventArgs e2) { e2.Result = SpeedConverter.ConvertSelected(maps, opt, w); };
            w.ProgressChanged += delegate(object s2, ProgressChangedEventArgs e2)
            {
                prg.Value = Math.Max(0, Math.Min(100, e2.ProgressPercentage));
                string m = e2.UserState as string;
                if (!string.IsNullOrEmpty(m)) lblProgress.Text = m;
            };
            w.RunWorkerCompleted += delegate(object s2, RunWorkerCompletedEventArgs e2)
            {
                suppressFilter = false;
                if (e2.Error != null)
                {
                    SetBusy(false);
                    lblProgress.Text = "倍速失败";
                    MessageBox.Show("倍速失败：" + e2.Error.Message, "倍速失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                SpeedOutcome o = (SpeedOutcome)e2.Result;
                prg.Value = 100;
                lblProgress.Text = string.Format("倍速完成：成功 {0} 个，跳过已存在 {1} 个，失败 {2} 个", o.Converted, o.SkippedExisting, o.Failed);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("倍速 Rate：" + SpeedConverter.FormatRate(o.Rate) + "x");
                sb.AppendLine("已生成：" + o.Converted + " 个");
                if (o.SkippedExisting > 0) sb.AppendLine("跳过（目标文件已存在）：" + o.SkippedExisting);
                if (o.SkippedNoAudio > 0) sb.AppendLine("跳过（音频文件不存在或无 AudioFilename）：" + o.SkippedNoAudio);
                if (o.SkippedNoChange > 0) sb.AppendLine("跳过（无需生成）：" + o.SkippedNoChange);
                if (o.Failed > 0) sb.AppendLine("失败：" + o.Failed);
                if (o.Errors.Count > 0)
                {
                    sb.AppendLine();
                    for (int i = 0; i < o.Errors.Count && i < 10; i++) sb.AppendLine(o.Errors[i]);
                }
                sb.AppendLine();
                sb.AppendLine("新 .osu 与变速音频生成在原谱面同一文件夹（原文件未改）。");
                sb.AppendLine("新谱面会自动加入本软件列表并分析；游戏内按 F5 刷新（或等游戏提示有新谱面后刷新）即可看到（若开启了「游戏内实时筛选」，新谱面需命中当前筛选条件才会显示）。");
                CompleteGeneratedBatch(o.CreatedFiles, "倍速", "倍速完成", sb.ToString());
            };
            w.RunWorkerAsync();
        }

        // 生成新谱面后的统一收尾：先把新谱面加入列表并立即刷新「游戏内实时筛选」文件
        // （写 game_filter.txt），再做（异步）分析，最后才弹完成提示框。
        // 这样生成的谱面不需要等用户点完弹窗确定，游戏内一刷新就能按当前条件看到。
        private void CompleteGeneratedBatch(List<string> files, string label, string title, string message)
        {
            List<BeatmapInfo> added = new List<BeatmapInfo>();
            HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (allItems != null)
                for (int i = 0; i < allItems.Count; i++) if (!string.IsNullOrEmpty(allItems[i].Md5)) known.Add(allItems[i].Md5);
            if (files != null)
            {
                for (int i = 0; i < files.Count; i++)
                {
                    try
                    {
                        if (string.IsNullOrEmpty(files[i]) || !File.Exists(Scanner.LongPath(files[i]))) continue;
                        BeatmapInfo bi = Scanner.ParseOsu(files[i]);
                        if (bi == null || bi.Mode != 3 || bi.Total <= 0) continue;
                        if (!known.Add(bi.Md5)) continue;
                        AnalyzerService.ApplyCache(bi);
                        added.Add(bi);
                    }
                    catch (Exception ex) { ErrLog.Write("auto add generated: " + ex.Message); }
                }
            }
            if (added.Count > 0)
            {
                if (allItems == null) allItems = new List<BeatmapInfo>();
                allItems.AddRange(added);
                allItems.Sort(delegate(BeatmapInfo a, BeatmapInfo b)
                {
                    int c = string.Compare(a.DisplayTitle, b.DisplayTitle, StringComparison.CurrentCultureIgnoreCase);
                    if (c != 0) return c;
                    c = string.Compare(a.Version, b.Version, StringComparison.CurrentCultureIgnoreCase);
                    if (c != 0) return c;
                    return string.Compare(a.Md5, b.Md5, StringComparison.Ordinal);
                });
                if (lastResult != null) { lastResult.FilesTotal += added.Count; lastResult.Parsed += added.Count; }
            }
            // 先把新谱面加入当前列表并更新游戏内实时筛选（写 game_filter.txt），不等弹窗/分析
            PopulateDifficultyValues();
            ApplyFilters();
            List<BeatmapInfo> todo = new List<BeatmapInfo>();
            for (int i = 0; i < added.Count; i++) if (!(added[i].Analyzed && added[i].DominantKnown)) todo.Add(added[i]);
            string why = "";
            if (todo.Count > 0 && AnalyzerService.Available(out why))
            {
                lblProgress.Text = "正在分析新生成的谱面（" + todo.Count + " 个）…";
                prg.Value = 0;
                BackgroundWorker aw = new BackgroundWorker();
                aw.WorkerReportsProgress = true;
                aw.DoWork += delegate(object s3, DoWorkEventArgs e3) { e3.Result = AnalyzerService.Analyze(todo, aw); };
                aw.ProgressChanged += delegate(object s3, ProgressChangedEventArgs e3)
                {
                    prg.Value = Math.Max(0, Math.Min(100, e3.ProgressPercentage));
                    string m3 = e3.UserState as string;
                    if (!string.IsNullOrEmpty(m3)) lblProgress.Text = m3;
                };
                aw.RunWorkerCompleted += delegate(object s3, RunWorkerCompletedEventArgs e3)
                {
                    SetBusy(false);
                    PopulateDifficultyValues();
                    ApplyFilters();
                    if (e3.Error != null)
                    {
                        ErrLog.Write("auto analyze: " + e3.Error);
                        MessageBox.Show(label + "完成，新谱面已加入列表 " + added.Count + " 个；但自动分析失败：" + e3.Error.Message + "\n星数/键型/难度筛选需先分析。", label + "完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    else
                    {
                        prg.Value = 100;
                        lblProgress.Text = label + "完成：已自动加入 " + added.Count + " 个新谱面并分析（按当前条件筛选）";
                        if (!string.IsNullOrEmpty(message)) MessageBox.Show(message, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                };
                aw.RunWorkerAsync();
            }
            else
            {
                SetBusy(false);
                PopulateDifficultyValues();
                ApplyFilters();
                prg.Value = 100;
                lblProgress.Text = added.Count > 0
                    ? (label + "完成：已自动加入 " + added.Count + " 个新谱面（按当前条件筛选）")
                    : (label + "完成");
                if (!string.IsNullOrEmpty(message)) MessageBox.Show(message, title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (todo.Count > 0)
                    MessageBox.Show(label + "完成，新谱面已加入列表 " + added.Count + " 个；但未能自动分析（" + (why ?? "") + "）。\n星数/键型/难度筛选需先分析。", label + "完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // ---------------------------- 筛选 ----------------------------
        private void ApplyFilters()
        {
            if (suppressFilter) return;
            if (allItems == null)
            {
                results = new List<BeatmapInfo>();
                lst.VirtualListSize = 0;
                lst.Invalidate();
                lblSummary.Text = "请选择 osu! 目录并点击「扫描并分析」。";
                UpdateButtonStates();
                UpdateGameFilter();
                return;
            }
            string search = (txtSearch.Text ?? "").Trim();
            SearchFields.Query sq = SearchFields.Parse(search);
            string rcSearch = FilterHelpers.NormFilter(txtRcSearch.Text);
            string lnSearch = FilterHelpers.NormFilter(txtLnSearch.Text);
            string lnMinOp = GetOp(cboLnMin);
            string lnMaxOp = GetOp(cboLnMax);
            int lnMin = (int)nudLnMin.Value;
            int lnMax = (int)nudLnMax.Value;
            string starMinOp = GetOp(cboStarMin);
            string starMaxOp = GetOp(cboStarMax);
            double starMin = (double)nudStarMin.Value;
            double starMax = (double)nudStarMax.Value;
            string rcMinOp = GetOp(cboRcMinOp);
            string rcMaxOp = GetOp(cboRcMaxOp);
            string dlnMinOp = GetOp(cboDlnMinOp);
            string dlnMaxOp = GetOp(cboDlnMaxOp);
            string rcMinRest, rcMaxRest, dlnMinRest, dlnMaxRest;
            int rcMinBoundKey = ParseDifficultyKeyPrefix(cboRcMinVal.Text, out rcMinRest);
            int rcMaxBoundKey = ParseDifficultyKeyPrefix(cboRcMaxVal.Text, out rcMaxRest);
            int dlnMinBoundKey = ParseDifficultyKeyPrefix(cboDlnMinVal.Text, out dlnMinRest);
            int dlnMaxBoundKey = ParseDifficultyKeyPrefix(cboDlnMaxVal.Text, out dlnMaxRest);
            double rcMinNum = 0, rcMaxNum = 0, dlnMinNum = 0, dlnMaxNum = 0;
            bool rcMinValid = rcMinOp == null || FilterHelpers.TryParseRcValue(rcMinRest, out rcMinNum);
            bool rcMaxValid = rcMaxOp == null || FilterHelpers.TryParseRcValue(rcMaxRest, out rcMaxNum);
            bool dlnMinValid = dlnMinOp == null || FilterHelpers.TryParseLnValue(dlnMinRest, out dlnMinNum);
            bool dlnMaxValid = dlnMaxOp == null || FilterHelpers.TryParseLnValue(dlnMaxRest, out dlnMaxNum);
            if (rcMinOp != null && !rcMinValid) rcMinNum = 0;
            if (rcMaxOp != null && !rcMaxValid) rcMaxNum = 0;
            if (dlnMinOp != null && !dlnMinValid) dlnMinNum = 0;
            if (dlnMaxOp != null && !dlnMaxValid) dlnMaxNum = 0;

            HashSet<string> keySet = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < selectedKeys.Count; i++) keySet.Add(FilterHelpers.NormKey(selectedKeys[i]));
            int keyFilterCount = SelectedKeyCount();
            bool needAnalyzed = chkOnlyAnalyzed.Checked || keySet.Count > 0 || starMinOp != null || starMaxOp != null
                || rcMinOp != null || rcMaxOp != null || dlnMinOp != null || dlnMaxOp != null
                || rcSearch.Length > 0 || lnSearch.Length > 0 || sq.NeedsAnalysis;

            List<BeatmapInfo> outList = new List<BeatmapInfo>();
            for (int i = 0; i < allItems.Count; i++)
            {
                BeatmapInfo b = allItems[i];
                if (needAnalyzed && !b.Analyzed) continue;
                if (search.Length > 0 && !SearchFields.Match(sq, b)) continue;
                if (lnMinOp != null && !FilterHelpers.MatchOpInt(b.LnPct, lnMinOp, lnMin)) continue;
                if (lnMaxOp != null)
                {
                    if (lnMaxOp == "≤" && lnMax == 0)
                    {
                        if ((b.Holds + b.Sliders) != 0) continue;
                    }
                    else if (lnMaxOp == "<" && lnMax == 0)
                    {
                        continue;
                    }
                    else if (!FilterHelpers.MatchOpInt(b.LnPct, lnMaxOp, lnMax)) continue;
                }
                if (starMinOp != null && !FilterHelpers.MatchOpDbl(b.SunnyStar, starMinOp, starMin)) continue;
                if (starMaxOp != null && !FilterHelpers.MatchOpDbl(b.SunnyStar, starMaxOp, starMax)) continue;
                if (keyFilterCount > 0 && MapKeys(b) != keyFilterCount) continue;
                if (rcMinOp != null && rcMinValid && rcMinBoundKey > 0 && MapKeys(b) != rcMinBoundKey) continue;
                if (rcMaxOp != null && rcMaxValid && rcMaxBoundKey > 0 && MapKeys(b) != rcMaxBoundKey) continue;
                if (dlnMinOp != null && dlnMinValid && dlnMinBoundKey > 0 && MapKeys(b) != dlnMinBoundKey) continue;
                if (dlnMaxOp != null && dlnMaxValid && dlnMaxBoundKey > 0 && MapKeys(b) != dlnMaxBoundKey) continue;
                if (keySet.Count > 0)
                {
                    string dk = FilterHelpers.NormKey(FilterHelpers.DominantKeyOf(b));
                    if (!keySet.Contains(dk)) continue;
                }
                if (rcMinOp != null || rcMaxOp != null || rcSearch.Length > 0 || dlnMinOp != null || dlnMaxOp != null || lnSearch.Length > 0)
                {
                    string rcText, lnText;
                    FilterHelpers.SplitEstDiff(b.EstDiff, out rcText, out lnText);
                    if (rcSearch.Length > 0 && FilterHelpers.NormFilter(rcText).IndexOf(rcSearch, StringComparison.Ordinal) < 0) continue;
                    if (lnSearch.Length > 0 && FilterHelpers.NormFilter(lnText).IndexOf(lnSearch, StringComparison.Ordinal) < 0) continue;
                    if (rcMinOp != null && rcMinValid)
                    {
                        double v;
                        if (!FilterHelpers.TryParseRcValue(rcText, out v) || !FilterHelpers.MatchOpDbl(v, rcMinOp, rcMinNum)) continue;
                    }
                    if (rcMaxOp != null && rcMaxValid)
                    {
                        double v;
                        if (!FilterHelpers.TryParseRcValue(rcText, out v) || !FilterHelpers.MatchOpDbl(v, rcMaxOp, rcMaxNum)) continue;
                    }
                    if (dlnMinOp != null && dlnMinValid)
                    {
                        double v;
                        if (!FilterHelpers.TryParseLnValue(lnText, out v) || !FilterHelpers.MatchOpDbl(v, dlnMinOp, dlnMinNum)) continue;
                    }
                    if (dlnMaxOp != null && dlnMaxValid)
                    {
                        double v;
                        if (!FilterHelpers.TryParseLnValue(lnText, out v) || !FilterHelpers.MatchOpDbl(v, dlnMaxOp, dlnMaxNum)) continue;
                    }
                }
                outList.Add(b);
            }
            results = outList;
            lst.VirtualListSize = results.Count;
            lst.Invalidate();

            // 条件描述
            List<string> conds = new List<string>();
            if (lnMinOp != null || lnMaxOp != null)
            {
                string a = lnMinOp != null ? "LN 占比 " + lnMinOp + " " + lnMin.ToString(CultureInfo.InvariantCulture) + "%" : null;
                string c = null;
                if (lnMaxOp != null)
                {
                    if (lnMaxOp == "≤" && lnMax == 0) c = "LN 数量 = 0";
                    else if (lnMaxOp == "<" && lnMax == 0) c = "LN 数量 < 0（无匹配）";
                    else c = "LN 占比 " + lnMaxOp + " " + lnMax.ToString(CultureInfo.InvariantCulture) + "%";
                }
                conds.Add(a != null && c != null ? (a + " 且 " + c) : (a ?? c));
            }
            if (starMinOp != null || starMaxOp != null)
            {
                string a = starMinOp != null ? "Sunny 星数 " + starMinOp + " " + starMin.ToString("0.00", CultureInfo.InvariantCulture) : null;
                string c = starMaxOp != null ? "Sunny 星数 " + starMaxOp + " " + starMax.ToString("0.00", CultureInfo.InvariantCulture) : null;
                conds.Add(a != null && c != null ? (a + " 且 " + c) : (a ?? c));
            }
            if (keyFilterCount > 0) conds.Add("键数 = " + keyFilterCount + "K");
            if (keySet.Count > 0) conds.Add("主键型 ∈ {" + string.Join(" / ", selectedKeys.ToArray()) + "}");
            if (rcMinOp != null || rcMaxOp != null)
            {
                string a = rcMinOp != null ? "常规难度 " + rcMinOp + " " + (cboRcMinVal.Text ?? "").Trim() : null;
                string c = rcMaxOp != null ? "常规难度 " + rcMaxOp + " " + (cboRcMaxVal.Text ?? "").Trim() : null;
                conds.Add(a != null && c != null ? (a + " 且 " + c) : (a ?? c));
            }
            if (rcSearch.Length > 0) conds.Add("常规难度搜索「" + (txtRcSearch.Text ?? "").Trim() + "」");
            if (dlnMinOp != null || dlnMaxOp != null)
            {
                string a = dlnMinOp != null ? "LN 难度 " + dlnMinOp + " " + (cboDlnMinVal.Text ?? "").Trim() : null;
                string c = dlnMaxOp != null ? "LN 难度 " + dlnMaxOp + " " + (cboDlnMaxVal.Text ?? "").Trim() : null;
                conds.Add(a != null && c != null ? (a + " 且 " + c) : (a ?? c));
            }
            if (lnSearch.Length > 0) conds.Add("LN 难度搜索「" + (txtLnSearch.Text ?? "").Trim() + "」");
            if (search.Length > 0) conds.Add("搜索「" + search + "」");
            if (chkOnlyAnalyzed.Checked) conds.Add("仅看已分析");
            string condText = conds.Count == 0 ? "不限" : string.Join("；", conds.ToArray());

            HashSet<string> folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < results.Count; i++) folders.Add(results[i].Folder ?? "");
            int analyzedCount = 0;
            for (int i = 0; i < results.Count; i++) if (results[i].Analyzed) analyzedCount++;
            int files = lastResult != null ? lastResult.FilesTotal : 0;
            int parsed = lastResult != null ? lastResult.Parsed : 0;
            int empty = lastResult != null ? lastResult.Empty : 0;
            int failed = lastResult != null ? lastResult.Failed : 0;
            string coll = (txtColl.Text ?? "").Trim();
            lblSummary.Text = string.Format("共 {0} 个 .osu（有效 {1}、空 {2}、失败 {3}）；仅 mania、MD5 去重；条件：{4} → 命中 {5} 个难度（{6} 个谱面集；已分析 {7}、未分析 {8}）。目标收藏夹：「{9}」。",
                files, parsed, empty, failed, condText, results.Count, folders.Count, analyzedCount, results.Count - analyzedCount, coll.Length > 0 ? coll : "（未填）");

            currentGameMap = FindMapByMd5(currentGameMd5);
            UpdateCurrentBeatmapLabel();
            UpdateButtonStates();
            if (chkAuto.Checked) ScheduleAutoSync(); else pendingSync = false;
            UpdateGameFilter();
        }

        private void lst_RetrieveVirtualItem(object sender, RetrieveVirtualItemEventArgs e)
        {
            if (results == null || e.ItemIndex < 0 || e.ItemIndex >= results.Count)
            {
                e.Item = new ListViewItem("");
                return;
            }
            BeatmapInfo b = results[e.ItemIndex];
            ListViewItem it = new ListViewItem(b.DisplayTitle ?? "");
            it.SubItems.Add(b.Version ?? "");
            it.SubItems.Add(b.LnPct.ToString(CultureInfo.InvariantCulture) + "%");
            it.SubItems.Add(b.Holds.ToString(CultureInfo.InvariantCulture));
            it.SubItems.Add(b.Sliders.ToString(CultureInfo.InvariantCulture));
            it.SubItems.Add(b.Total.ToString(CultureInfo.InvariantCulture));
            it.SubItems.Add(b.Analyzed ? b.SunnyStar.ToString("0.00", CultureInfo.InvariantCulture) : "-");
            it.SubItems.Add(FilterHelpers.DominantKeyOf(b));
            string rc, ln;
            FilterHelpers.SplitEstDiff(b.EstDiff, out rc, out ln);
            it.SubItems.Add(rc);
            it.SubItems.Add(ln);
            bool sel = selectedMd5s.Contains(b.Md5);
            it.Checked = sel;
            it.StateImageIndex = sel ? 1 : 0;
            e.Item = it;
        }

        private string MainCellText(int row, int col)
        {
            if (results == null || row < 0 || row >= results.Count) return null;
            BeatmapInfo b = results[row];
            switch (col)
            {
                case 0: return b.DisplayTitle ?? "";
                case 1: return b.Version ?? "";
                case 2: return b.LnPct.ToString(CultureInfo.InvariantCulture) + "%";
                case 3: return b.Holds.ToString(CultureInfo.InvariantCulture);
                case 4: return b.Sliders.ToString(CultureInfo.InvariantCulture);
                case 5: return b.Total.ToString(CultureInfo.InvariantCulture);
                case 6: return b.Analyzed ? b.SunnyStar.ToString("0.00", CultureInfo.InvariantCulture) : "-";
                case 7: return FilterHelpers.DominantKeyOf(b);
                case 8:
                case 9:
                    string rc, ln;
                    FilterHelpers.SplitEstDiff(b.EstDiff, out rc, out ln);
                    return col == 8 ? rc : ln;
            }
            return null;
        }
    }

    // =====================================================================
    // 入口
    // =====================================================================
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [STAThread]
        private static void Main(string[] args)
        {
            if (args != null && args.Length > 0)
            {
                if (args[0] == "--verify" && args.Length > 1)
                {
                    try
                    {
                        CollectionDb db = Collector.Parse(File.ReadAllBytes(args[1]));
                        Console.WriteLine("version=" + db.Version + " collections=" + db.Collections.Count);
                        for (int i = 0; i < db.Collections.Count; i++) Console.WriteLine(db.Collections[i].Name + "\t" + Collector.CountMd5(db.Collections[i]));
                        return;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("ERROR " + ex.Message);
                        Environment.ExitCode = 1;
                        return;
                    }
                }
                if (args[0] == "--watch") { AutoStart.Watch(); return; }
                if (args[0] == "--install-autostart" || args[0] == "--uninstall-autostart")
                {
                    AutoStart.Set(args[0] == "--install-autostart");
                    return;
                }
                if (args[0] == "--help" || args[0] == "-h")
                {
                    Console.WriteLine("osu_filter_sync — 筛选方案 → osu! 收藏夹");
                    Console.WriteLine("用法：双击运行图形界面；--launch 一起启动 tosu、osu! 和本软件；--tray 在托盘运行；--verify <collection.db> 打印收藏夹列表。");
                    return;
                }
            }

            bool tray = args != null && args.Length > 0 && args[0] == "--tray";
            if (args != null && args.Length > 0 && args[0] == "--launch")
            {
                if (!Launcher.Run()) return;
                tray = true;
            }
            bool created;
            using (Mutex mutex = new Mutex(true, AutoStart.AppMutex, out created))
            {
                if (!created)
                {
                    if (tray || MainForm.ShowRunning()) return;
                    try
                    {
                        Process cur = Process.GetCurrentProcess();
                        Process[] ps = Process.GetProcessesByName("osu_filter_sync");
                        for (int i = 0; i < ps.Length; i++)
                        {
                            if (ps[i].Id != cur.Id)
                            {
                                try
                                {
                                    IntPtr h = ps[i].MainWindowHandle;
                                    if (h != IntPtr.Zero) { ShowWindow(h, 9); SetForegroundWindow(h); }
                                }
                                catch { }
                            }
                            ps[i].Dispose();
                        }
                        cur.Dispose();
                    }
                    catch { }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
                {
                    ErrLog.Write("ui exception: " + e.Exception);
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
                {
                    ErrLog.Write("unhandled exception: " + e.ExceptionObject);
                };
                try { AutoStart.Refresh(); Application.Run(new MainForm(tray)); }
                finally { GC.KeepAlive(mutex); }
            }
        }
    }
}
