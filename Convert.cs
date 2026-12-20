using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace OsuFilterSync
{
    internal sealed class ConvertOptions
    {
        public int Mode;                  // 0 = 长条转 note (ln=0)，1 = note 转长条 (ln=1)
        public bool OverrideOdHp;
        public double Od = 8.0;
        public double Hp = 7.0;
        public int GapDenominator = 4;    // 1/1, 1/2, 1/3, 1/4, 1/5, 1/6, 1/7, 1/8, 1/9, 1/12, 1/16
        public bool UseCustomGap;         // true = 使用 GapMs 固定毫秒间隔
        public double GapMs = 120.0;
        public bool UseMinLength;         // true = 转化后长度低于 MinLengthMs 的 note 不转化
        public double MinLengthMs = 20.0;
        public bool AllObjects;           // false = 只转化 note；true = 所有物件转化填满
    }

    internal sealed class ConvertArgs
    {
        public List<BeatmapInfo> Maps;
        public ConvertOptions Options;
    }

    internal sealed class ConvertOutcome
    {
        public int Mode;
        public int Converted;
        public int HoldsRemoved;
        public int SlidersRemoved;
        public int NotesFilled;
        public int HoldsRefilled;
        public int SkippedNoLn;
        public int SkippedNoConvert;
        public int SkippedExisting;
        public int Failed;
        public List<string> CreatedFiles = new List<string>();
        public List<string> Errors = new List<string>();
    }

    internal static class LnConverter
    {
        private sealed class HitObj
        {
            public int LineIndex;
            public int Lane;
            public int Time;
            public int Type;
            public int NextTime = -1;
            public HitObj NextObj;
        }

        private sealed class BeatTime
        {
            public double Time;
            public double BeatLength;
        }

        public static ConvertOutcome ConvertSelected(List<BeatmapInfo> maps, ConvertOptions opt, BackgroundWorker worker)
        {
            if (opt == null) opt = new ConvertOptions();
            ConvertOutcome o = new ConvertOutcome();
            o.Mode = opt.Mode;
            long lastReport = Stopwatch.GetTimestamp();
            for (int i = 0; i < maps.Count; i++)
            {
                BeatmapInfo bi = maps[i];
                try
                {
                    bool skip = false;
                    if (opt.Mode == 0)
                    {
                        if (bi.Holds == 0 && bi.Sliders == 0) { o.SkippedNoLn++; skip = true; }
                    }
                    else if (bi.Total == 0)
                    {
                        o.SkippedNoConvert++; skip = true;
                    }
                    if (!skip)
                    {
                        if (string.IsNullOrEmpty(bi.FullPath) || !File.Exists(LongPath(bi.FullPath)))
                        {
                            o.Failed++;
                            if (o.Errors.Count < 20) o.Errors.Add((bi.FullPath ?? bi.DisplayTitle) + " : 找不到原始 .osu 文件");
                        }
                        else
                        {
                            string target = MakeTargetPath(bi.FullPath, opt);
                            if (File.Exists(LongPath(target)))
                            {
                                o.SkippedExisting++;
                            }
                            else
                            {
                                int h, s, nf, hr;
                                bool wrote = ConvertFile(bi.FullPath, target, opt, out h, out s, out nf, out hr);
                                if (wrote)
                                {
                                    o.Converted++;
                                    o.HoldsRemoved += h;
                                    o.SlidersRemoved += s;
                                    o.NotesFilled += nf;
                                    o.HoldsRefilled += hr;
                                    o.CreatedFiles.Add(target);
                                }
                                else
                                {
                                    o.SkippedNoConvert++;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    o.Failed++;
                    if (o.Errors.Count < 20) o.Errors.Add((bi.FullPath ?? bi.DisplayTitle) + " : " + ex.Message);
                }
                if (worker != null)
                {
                    long now = Stopwatch.GetTimestamp();
                    if (i == maps.Count - 1 || now - lastReport > Stopwatch.Frequency / 5)
                    {
                        lastReport = now;
                        int pct = maps.Count > 0 ? (int)((i + 1) * 100L / maps.Count) : 100;
                        if (pct > 100) pct = 100;
                        worker.ReportProgress(pct, string.Format("正在转化 {0} / {1}：{2}", i + 1, maps.Count, Path.GetFileName(bi.FullPath ?? "")));
                    }
                }
            }
            return o;
        }

        public static string BuildSuffix(ConvertOptions opt)
        {
            if (opt == null) opt = new ConvertOptions();
            if (opt.Mode == 0) return "ln_deleted";
            StringBuilder sb = new StringBuilder("noodle");
            if (opt.UseCustomGap)
            {
                sb.Append("_gap=").Append(FormatNum(opt.GapMs)).Append("ms");
            }
            else
            {
                int d = opt.GapDenominator > 0 ? opt.GapDenominator : 4;
                sb.Append("_1-").Append(d.ToString(CultureInfo.InvariantCulture));
            }
            if (opt.UseMinLength) sb.Append("_min=").Append(FormatNum(opt.MinLengthMs)).Append("ms");
            if (opt.AllObjects) sb.Append("_all");
            if (opt.OverrideOdHp) sb.Append("_od=").Append(FormatNum(opt.Od)).Append("_hp=").Append(FormatNum(opt.Hp));
            return sb.ToString();
        }

        public static string MakeTargetPath(string sourcePath, ConvertOptions opt)
        {
            string dir = Path.GetDirectoryName(sourcePath);
            string name = Path.GetFileNameWithoutExtension(sourcePath);
            return Path.Combine(dir, name + " " + BuildSuffix(opt) + ".osu");
        }

        public static string MakeNewVersion(string oldVersion, ConvertOptions opt)
        {
            string v = (oldVersion ?? "").Trim();
            string suf = BuildSuffix(opt);
            if (v.Length == 0) return suf;
            return v + " " + suf;
        }

        public static bool ParseConvertedFileName(string fileName, out string origFileName, out bool isNoteToLn)
        {
            origFileName = null;
            isNoteToLn = false;
            if (string.IsNullOrEmpty(fileName)) return false;
            if (!fileName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase)) return false;
            string stem = fileName.Substring(0, fileName.Length - 4);
            if (stem.EndsWith(" ln=0", StringComparison.OrdinalIgnoreCase))
            {
                origFileName = stem.Substring(0, stem.Length - 5) + ".osu";
                isNoteToLn = false;
                return true;
            }
            if (stem.EndsWith(" ln=1", StringComparison.OrdinalIgnoreCase))
            {
                origFileName = stem.Substring(0, stem.Length - 5) + ".osu";
                isNoteToLn = true;
                return true;
            }
            if (stem.EndsWith(" ln_deleted", StringComparison.OrdinalIgnoreCase))
            {
                origFileName = stem.Substring(0, stem.Length - 11) + ".osu";
                isNoteToLn = false;
                return true;
            }
            int idx = stem.LastIndexOf(" noodle_", StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
            {
                string rest = stem.Substring(idx + 8);
                if (rest.Length > 0 && ((rest[0] >= '0' && rest[0] <= '9') || rest.StartsWith("gap=", StringComparison.OrdinalIgnoreCase)))
                {
                    origFileName = stem.Substring(0, idx) + ".osu";
                    isNoteToLn = true;
                    return true;
                }
            }
            return false;
        }

        public sealed class TimingSection
        {
            public double Time;
            public double BeatLength;
            public double Bpm
            {
                get { return BeatLength > 0 ? 60000.0 / BeatLength : 0.0; }
            }
        }

        public static List<TimingSection> ReadTimingSections(string path)
        {
            List<TimingSection> list = new List<TimingSection>();
            try
            {
                byte[] raw = File.ReadAllBytes(LongPath(path));
                int off = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
                string text = Encoding.UTF8.GetString(raw, off, raw.Length - off);
                string[] lines = Regex.Split(text, "\\r\\n|\\n|\\r");
                bool inTp = false;
                for (int li = 0; li < lines.Length; li++)
                {
                    string t = lines[li].Trim();
                    if (t.Length >= 2 && t[0] == '[' && t[t.Length - 1] == ']')
                    {
                        inTp = (t == "[TimingPoints]");
                        continue;
                    }
                    if (!inTp || t.Length == 0 || t[0] == '/') continue;
                    string[] f = t.Split(',');
                    double tm, bl;
                    int unin = 1;
                    if (f.Length >= 2 &&
                        double.TryParse(f[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tm) &&
                        double.TryParse(f[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out bl))
                    {
                        if (f.Length >= 7) int.TryParse(f[6].Trim(), out unin);
                        if (unin != 0 && bl > 0)
                        {
                            TimingSection sc = new TimingSection();
                            sc.Time = tm;
                            sc.BeatLength = bl;
                            list.Add(sc);
                        }
                    }
                }
            }
            catch { }
            list.Sort(delegate(TimingSection a, TimingSection b) { return a.Time.CompareTo(b.Time); });
            if (list.Count == 0)
            {
                TimingSection def = new TimingSection();
                def.Time = 0;
                def.BeatLength = 500.0;
                list.Add(def);
            }
            return list;
        }

        public static bool ConvertFile(string src, string dst, ConvertOptions opt, out int holdsRemoved, out int slidersRemoved, out int notesFilled, out int holdsRefilled)
        {
            if (opt == null) opt = new ConvertOptions();
            byte[] raw = File.ReadAllBytes(LongPath(src));
            bool bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            int off = bom ? 3 : 0;
            string text = Encoding.UTF8.GetString(raw, off, raw.Length - off);
            string nl = text.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
            string[] lines = Regex.Split(text, "\\r\\n|\\n|\\r");

            string section = "";
            string oldVersion = "";
            List<BeatTime> tps = new List<BeatTime>();
            List<long[]> breaks = new List<long[]>();
            List<HitObj> objs = new List<HitObj>();
            Dictionary<int, List<HitObj>> lanes = new Dictionary<int, List<HitObj>>();
            for (int li = 0; li < lines.Length; li++)
            {
                string t = lines[li].Trim();
                if (t.Length >= 2 && t[0] == '[' && t[t.Length - 1] == ']')
                {
                    section = t.Substring(1, t.Length - 2);
                    continue;
                }
                if (section == "Metadata")
                {
                    if (oldVersion.Length == 0 && t.StartsWith("Version:", StringComparison.Ordinal))
                        oldVersion = t.Substring(8).Trim();
                }
                else if (section == "TimingPoints" && t.Length > 0 && t[0] != '/')
                {
                    string[] f = t.Split(',');
                    double tm, bl;
                    int unin = 1;
                    if (f.Length >= 2 &&
                        double.TryParse(f[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tm) &&
                        double.TryParse(f[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out bl))
                    {
                        if (f.Length >= 7) int.TryParse(f[6].Trim(), out unin);
                        if (unin != 0 && bl > 0) tps.Add(new BeatTime { Time = tm, BeatLength = bl });
                    }
                }
                else if (section == "Events" && t.Length > 0)
                {
                    string[] f = t.Split(',');
                    string kind = f[0].Trim();
                    if (f.Length >= 3 && (kind == "2" || string.Equals(kind, "Break", StringComparison.OrdinalIgnoreCase)))
                    {
                        long bs, be;
                        if (long.TryParse(f[1].Trim(), out bs) && long.TryParse(f[2].Trim(), out be) && be > bs)
                            breaks.Add(new long[] { bs, be });
                    }
                }
                else if (section == "HitObjects" && t.Length > 0)
                {
                    string[] f = lines[li].Split(',');
                    int type, tm, x;
                    if (f.Length >= 5 &&
                        int.TryParse(f[3].Trim(), out type) &&
                        int.TryParse(f[2].Trim(), out tm) &&
                        int.TryParse(f[0].Trim(), out x))
                    {
                        HitObj ob = new HitObj();
                        ob.LineIndex = li;
                        ob.Lane = x;
                        ob.Time = tm;
                        ob.Type = type;
                        objs.Add(ob);
                        List<HitObj> lane;
                        if (!lanes.TryGetValue(x, out lane))
                        {
                            lane = new List<HitObj>();
                            lanes[x] = lane;
                        }
                        lane.Add(ob);
                    }
                }
            }

            // 同列按时间排序，并记录下一个物件的头部时间
            foreach (KeyValuePair<int, List<HitObj>> kv in lanes)
            {
                List<HitObj> lane = kv.Value;
                lane.Sort(delegate(HitObj a, HitObj b)
                {
                    int c = a.Time.CompareTo(b.Time);
                    return c != 0 ? c : a.LineIndex.CompareTo(b.LineIndex);
                });
                for (int i = 0; i + 1 < lane.Count; i++)
                {
                    lane[i].NextTime = lane[i + 1].Time;
                    lane[i].NextObj = lane[i + 1];
                }
            }
            tps.Sort(delegate(BeatTime a, BeatTime b) { return a.Time.CompareTo(b.Time); });
            breaks.Sort(delegate(long[] a, long[] b) { return a[0].CompareTo(b[0]); });

            holdsRemoved = 0;
            slidersRemoved = 0;
            notesFilled = 0;
            holdsRefilled = 0;
            Dictionary<int, string> replaced = new Dictionary<int, string>();

            if (opt.Mode == 0)
            {
                // 长条/滑条 → 普通 note（保留原有行为）
                for (int i = 0; i < objs.Count; i++)
                {
                    HitObj ob = objs[i];
                    bool isHold = (ob.Type & 128) != 0;
                    bool isSlider = (ob.Type & 2) != 0;
                    if (!isHold && !isSlider) continue;
                    string[] f = lines[ob.LineIndex].Split(',');
                    if (f.Length < 5) continue;
                    int newType = (ob.Type & ~(2 | 128)) | 1;
                    StringBuilder sb = new StringBuilder();
                    sb.Append(f[0].Trim()).Append(',').Append(f[1].Trim()).Append(',').Append(f[2].Trim()).Append(',').Append(newType).Append(',').Append(f[4].Trim());
                    if (isHold)
                    {
                        if (f.Length >= 6)
                        {
                            string part = f[5];
                            int c = part.IndexOf(':');
                            if (c >= 0)
                            {
                                string hs = part.Substring(c + 1);
                                if (hs.Length > 0) sb.Append(',').Append(hs);
                            }
                        }
                        holdsRemoved++;
                    }
                    else
                    {
                        if (f.Length >= 11)
                        {
                            string hs = f[10];
                            if (hs.Length > 0) sb.Append(',').Append(hs);
                        }
                        slidersRemoved++;
                    }
                    replaced[ob.LineIndex] = sb.ToString();
                }
            }
            else
            {
                // note → 长条：按列找“同列下一个物件”；间隔不足以留出间隔时，前一个物件不转化；
                // 后一个物件会再与它后面的同列物件比较，间隔足够则转化
                int denom = opt.GapDenominator;
                if (denom <= 0) denom = 4;
                bool[] blocked = new bool[lines.Length];
                foreach (KeyValuePair<int, List<HitObj>> kv in lanes)
                {
                    List<HitObj> lane = kv.Value;
                    for (int i = 0; i + 1 < lane.Count; i++)
                    {
                        HitObj a = lane[i];
                        HitObj b = lane[i + 1];
                        double dist = (double)b.Time - (double)a.Time;
                        bool tooClose;
                        if (opt.UseCustomGap)
                        {
                            tooClose = dist <= opt.GapMs;
                        }
                        else
                        {
                            double bl = BeatLengthAt(tps, a.Time);
                            if (bl <= 0) bl = 500;
                            tooClose = dist <= bl / denom;
                        }
                        if (tooClose)
                        {
                            blocked[a.LineIndex] = true;
                        }
                    }
                }
                for (int i = 0; i < objs.Count; i++)
                {
                    HitObj ob = objs[i];
                    bool isHold = (ob.Type & 128) != 0;
                    bool isNote = (ob.Type & 1) != 0 && !isHold && (ob.Type & 2) == 0 && (ob.Type & 8) == 0;
                    if (isHold)
                    {
                        if (!opt.AllObjects) continue;
                    }
                    else if (!isNote)
                    {
                        continue;
                    }
                    if (blocked[ob.LineIndex]) continue;           // 与同列下一个物件间隔不足 → 不转化
                    if (InBreak(ob.Time, breaks)) continue;       // 休息段内不产生/改动长条
                    if (ob.NextTime < 0) continue;                 // 同列没有下一个物件 → 无法填满
                    double beatLength = BeatLengthAt(tps, ob.Time);
                    int gap = opt.UseCustomGap
                        ? (int)Math.Round(opt.GapMs, MidpointRounding.AwayFromZero)
                        : (int)Math.Round(beatLength / denom, MidpointRounding.AwayFromZero);
                    if (gap < 0) gap = 0;
                    long tail = (long)ob.NextTime - gap;
                    long breakStart = NextBreakStart(ob.Time, breaks);
                    if (breakStart >= 0 && tail >= breakStart) tail = breakStart - 1;  // 尾巴在休息段前停止
                    if (tail <= ob.Time) continue;                 // 间隔不足，放不下长条 → 保持原样
                    if (opt.UseMinLength && (double)(tail - ob.Time) < opt.MinLengthMs) continue;  // 低于最低长条长度 → 不转化
                    string[] f = lines[ob.LineIndex].Split(',');
                    if (f.Length < 5) continue;
                    if (isNote)
                    {
                        string hs = f.Length >= 6 ? f[5].Trim() : "";
                        if (hs.Length == 0) hs = "0:0:0:0:";
                        StringBuilder sb = new StringBuilder();
                        sb.Append(f[0].Trim()).Append(',').Append(f[1].Trim()).Append(',').Append(f[2].Trim()).Append(",128,").Append(f[4].Trim());
                        sb.Append(',').Append(tail.ToString(CultureInfo.InvariantCulture)).Append(':').Append(hs);
                        replaced[ob.LineIndex] = sb.ToString();
                        notesFilled++;
                    }
                    else
                    {
                        string part = f.Length >= 6 ? f[5] : "";
                        int c = part.IndexOf(':');
                        string hs = c >= 0 ? part.Substring(c + 1) : "";
                        if (hs.Length == 0) hs = "0:0:0:0:";
                        StringBuilder sb = new StringBuilder();
                        sb.Append(f[0].Trim()).Append(',').Append(f[1].Trim()).Append(',').Append(f[2].Trim()).Append(',').Append(f[3].Trim()).Append(',').Append(f[4].Trim());
                        sb.Append(',').Append(tail.ToString(CultureInfo.InvariantCulture)).Append(':').Append(hs);
                        replaced[ob.LineIndex] = sb.ToString();
                        holdsRefilled++;
                    }
                }
                if (notesFilled == 0 && holdsRefilled == 0) return false;   // 没有可转化的物件，不生成新文件
            }

            // 第二遍：写回（Version / BeatmapID / BeatmapSetID / OD / HP / HitObjects）
            string newVer = MakeNewVersion(oldVersion, opt);
            List<string> outLines = new List<string>(lines.Length);
            section = "";
            bool versionSet = false;
            bool odSet = !opt.OverrideOdHp;
            bool hpSet = !opt.OverrideOdHp;
            for (int li = 0; li < lines.Length; li++)
            {
                string line = lines[li];
                string t = line.Trim();
                if (t.Length >= 2 && t[0] == '[' && t[t.Length - 1] == ']')
                {
                    if (section == "Metadata" && !versionSet) { outLines.Add("Version: " + newVer); versionSet = true; }
                    if (section == "Difficulty" && opt.OverrideOdHp)
                    {
                        if (!odSet) { outLines.Add("OverallDifficulty:" + FormatNum(opt.Od)); odSet = true; }
                        if (!hpSet) { outLines.Add("HPDrainRate:" + FormatNum(opt.Hp)); hpSet = true; }
                    }
                    section = t.Substring(1, t.Length - 2);
                    outLines.Add(line);
                    continue;
                }
                if (section == "Metadata")
                {
                    if (t.StartsWith("Version:", StringComparison.Ordinal))
                    {
                        outLines.Add("Version: " + newVer);
                        versionSet = true;
                        continue;
                    }
                    if (t.StartsWith("BeatmapID:", StringComparison.Ordinal))
                    {
                        outLines.Add("BeatmapID:0");
                        continue;
                    }
                    if (t.StartsWith("BeatmapSetID:", StringComparison.Ordinal))
                    {
                        outLines.Add("BeatmapSetID:-1");
                        continue;
                    }
                }
                else if (section == "Difficulty" && opt.OverrideOdHp && t.Length > 0)
                {
                    if (t.StartsWith("OverallDifficulty:", StringComparison.Ordinal))
                    {
                        outLines.Add("OverallDifficulty:" + FormatNum(opt.Od));
                        odSet = true;
                        continue;
                    }
                    if (t.StartsWith("HPDrainRate:", StringComparison.Ordinal))
                    {
                        outLines.Add("HPDrainRate:" + FormatNum(opt.Hp));
                        hpSet = true;
                        continue;
                    }
                }
                else if (section == "HitObjects")
                {
                    string repl;
                    if (replaced.TryGetValue(li, out repl))
                    {
                        outLines.Add(repl);
                        continue;
                    }
                }
                outLines.Add(line);
            }
            if (section == "Metadata" && !versionSet) outLines.Add("Version: " + newVer);

            string result = string.Join(nl, outLines.ToArray());
            byte[] body = Encoding.UTF8.GetBytes(result);
            byte[] outBytes;
            if (bom)
            {
                outBytes = new byte[body.Length + 3];
                outBytes[0] = 0xEF;
                outBytes[1] = 0xBB;
                outBytes[2] = 0xBF;
                Buffer.BlockCopy(body, 0, outBytes, 3, body.Length);
            }
            else
            {
                outBytes = body;
            }
            File.WriteAllBytes(LongPath(dst), outBytes);
            return true;
        }

        public static string FormatNum(double v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static bool InBreak(int t, List<long[]> breaks)
        {
            for (int i = 0; i < breaks.Count; i++)
            {
                if (t >= breaks[i][0] && t < breaks[i][1]) return true;
            }
            return false;
        }

        private static long NextBreakStart(int t, List<long[]> breaks)
        {
            for (int i = 0; i < breaks.Count; i++)
            {
                if (breaks[i][0] > t) return breaks[i][0];
            }
            return -1;
        }

        private static double BeatLengthAt(List<BeatTime> tps, int t)
        {
            double bl = tps.Count > 0 ? tps[0].BeatLength : 500.0;
            for (int i = 0; i < tps.Count && tps[i].Time <= t; i++) bl = tps[i].BeatLength;
            return bl > 0 ? bl : 500.0;
        }

        private static string LongPath(string path)
        {
            if (path.Length < 248) return path;
            if (path.StartsWith(@"\\?\")) return path;
            if (path.StartsWith(@"\\")) return @"\\?\UNC\" + path.Substring(2);
            return @"\\?\" + path;
        }
    }

    // ========================================================================
    // osu!.db 增量同步：转化生成的新 .osu 需要写进 osu! stable 的谱面缓存，
    // 否则启动 osu! 后看不到新谱面（只能删掉 osu!.db 让它整库重扫，非常慢）。
    // 这里只读取、克隆原难度条目并追加新条目，其余字节保持不变。
    // ========================================================================


    /// <summary>自绘 timing 表（深色主题；替代 ListView 避免空白区颜色问题）。</summary>
    internal sealed class TimingTable : Control
    {
        public readonly List<string[]> Rows = new List<string[]>();
        public readonly string[] Headers = new string[] { "起始时间(ms)", "BPM", "当前间隔(ms)" };
        public readonly int[] ColWidths = new int[] { 130, 130, 200 };

        public TimingTable()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        public void ScaleColumns(float s)
        {
            for (int i = 0; i < ColWidths.Length; i++) ColWidths[i] = (int)Math.Round(ColWidths[i] * s);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Color bg = Color.FromArgb(28, 25, 44), bgAlt = Color.FromArgb(24, 21, 39), hbg = Color.FromArgb(42, 36, 66);
            Color fg = Color.FromArgb(240, 238, 252), hfg = Color.FromArgb(206, 198, 238), bd = Color.FromArgb(64, 56, 98);
            using (SolidBrush b = new SolidBrush(bg)) g.FillRectangle(b, ClientRectangle);
            int hh = Math.Min(Height, Font.Height + 10);
            using (SolidBrush b = new SolidBrush(hbg)) g.FillRectangle(b, 0, 0, Width, hh);
            int x = 0;
            for (int i = 0; i < Headers.Length && i < ColWidths.Length; i++)
            {
                Rectangle r = new Rectangle(x + 6, 0, Math.Max(1, ColWidths[i] - 8), hh);
                TextRenderer.DrawText(g, Headers[i], Font, r, hfg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                x += ColWidths[i];
            }
            using (Pen p = new Pen(bd)) g.DrawLine(p, 0, hh - 1, Width, hh - 1);
            int rowH = Font.Height + 6;
            int y = hh;
            for (int ri = 0; ri < Rows.Count; ri++)
            {
                if (y >= Height) break;
                Color rb = (ri % 2 == 0) ? bg : bgAlt;
                using (SolidBrush b = new SolidBrush(rb)) g.FillRectangle(b, 0, y, Width, rowH);
                x = 0;
                string[] row = Rows[ri];
                for (int ci = 0; ci < row.Length && ci < ColWidths.Length; ci++)
                {
                    Rectangle r = new Rectangle(x + 6, y, Math.Max(1, ColWidths[ci] - 8), rowH);
                    TextRenderer.DrawText(g, row[ci] ?? "", Font, r, fg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                    x += ColWidths[ci];
                }
                y += rowH;
            }
            using (Pen p = new Pen(bd)) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        }
    }

    internal sealed class ConvertDialog : Form
    {
        private RadioButton rbLnToNote;
        private RadioButton rbNoteToLn;
        private GroupBox grpLnOptions;
        private Label lblTarget;
        private Label lblBpm;
        private Label lblGapNow;
        private TimingTable lvTiming;
        private ComboBox cboGap;
        private CheckBox chkCustomGap;
        private NumericUpDown nudGapMs;
        private CheckBox chkMinLength;
        private NumericUpDown nudMin;
        private RadioButton rbOnlyNotes;
        private RadioButton rbAllObjects;
        private CheckBox chkOdHp;
        private NumericUpDown nudOd;
        private NumericUpDown nudHp;
        private Label lblSuffixPreview;

        private readonly int[] denoms = new int[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 12, 16 };
        private readonly string[] denomTexts = new string[] { "1/1", "1/2", "1/3", "1/4", "1/5", "1/6", "1/7", "1/8", "1/9", "1/12", "1/16" };
        private List<LnConverter.TimingSection> sections = new List<LnConverter.TimingSection>();
        private bool initDone;

        public ConvertOptions Options;

        public ConvertDialog(List<BeatmapInfo> maps)
        {
            Text = "转化谱面";
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(640, 690);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(245, 247, 250);

            Label lblMode = new Label();
            lblMode.Text = "选择转化方式（都会生成新 .osu，不覆盖原谱面）：";
            lblMode.AutoSize = true;
            lblMode.Location = new Point(18, 14);
            Controls.Add(lblMode);

            rbLnToNote = new RadioButton();
            rbLnToNote.Text = "长条转 note（新难度名后缀：ln_deleted）";
            rbLnToNote.AutoSize = true;
            rbLnToNote.Checked = true;
            rbLnToNote.Location = new Point(30, 42);
            rbLnToNote.CheckedChanged += new EventHandler(OptChanged);
            Controls.Add(rbLnToNote);

            rbNoteToLn = new RadioButton();
            rbNoteToLn.Text = "note 转长条（新难度名后缀：noodle_…）";
            rbNoteToLn.AutoSize = true;
            rbNoteToLn.Location = new Point(30, 72);
            rbNoteToLn.CheckedChanged += new EventHandler(OptChanged);
            Controls.Add(rbNoteToLn);

            grpLnOptions = new GroupBox();
            grpLnOptions.Text = "note 转长条选项（显示所选谱面的 BPM 与间隔）";
            grpLnOptions.Location = new Point(14, 108);
            grpLnOptions.Size = new Size(612, 360);
            Controls.Add(grpLnOptions);

            lblTarget = new Label();
            lblTarget.AutoSize = false;
            lblTarget.AutoEllipsis = true;
            lblTarget.Location = new Point(14, 24);
            lblTarget.Size = new Size(584, 20);
            lblTarget.ForeColor = Color.FromArgb(40, 46, 60);
            grpLnOptions.Controls.Add(lblTarget);

            lblBpm = new Label();
            lblBpm.AutoSize = true;
            lblBpm.Location = new Point(14, 48);
            lblBpm.ForeColor = Color.FromArgb(30, 60, 110);
            grpLnOptions.Controls.Add(lblBpm);

            lblGapNow = new Label();
            lblGapNow.AutoSize = false;
            lblGapNow.AutoEllipsis = true;
            lblGapNow.Location = new Point(14, 70);
            lblGapNow.Size = new Size(584, 20);
            lblGapNow.ForeColor = Color.FromArgb(30, 60, 110);
            grpLnOptions.Controls.Add(lblGapNow);

            lvTiming = new TimingTable();
            lvTiming.Location = new Point(14, 96);
            lvTiming.Size = new Size(584, 112);
            grpLnOptions.Controls.Add(lvTiming);

            Label lblGap = new Label();
            lblGap.Text = "间隔分度：";
            lblGap.AutoSize = true;
            lblGap.Location = new Point(14, 226);
            grpLnOptions.Controls.Add(lblGap);

            cboGap = new ComboBox();
            cboGap.DropDownStyle = ComboBoxStyle.DropDownList;
            cboGap.Items.AddRange(new object[] { "1/1", "1/2", "1/3", "1/4", "1/5", "1/6", "1/7", "1/8", "1/9", "1/12", "1/16" });
            cboGap.SelectedIndex = 3;
            cboGap.Location = new Point(92, 222);
            cboGap.Size = new Size(86, 23);
            cboGap.SelectedIndexChanged += new EventHandler(OptChanged);
            grpLnOptions.Controls.Add(cboGap);

            chkCustomGap = new CheckBox();
            chkCustomGap.Text = "使用自定义间隔：";
            chkCustomGap.AutoSize = true;
            chkCustomGap.Location = new Point(196, 226);
            chkCustomGap.CheckedChanged += new EventHandler(OptChanged);
            grpLnOptions.Controls.Add(chkCustomGap);

            nudGapMs = new NumericUpDown();
            nudGapMs.DecimalPlaces = 1;
            nudGapMs.Minimum = 1;
            nudGapMs.Maximum = 5000;
            nudGapMs.Increment = 5;
            nudGapMs.Value = 120;
            nudGapMs.Location = new Point(330, 222);
            nudGapMs.Size = new Size(64, 23);
            nudGapMs.ValueChanged += new EventHandler(OptChanged);
            grpLnOptions.Controls.Add(nudGapMs);

            Label lblGapUnit = new Label();
            lblGapUnit.Text = "ms";
            lblGapUnit.AutoSize = true;
            lblGapUnit.Location = new Point(402, 226);
            grpLnOptions.Controls.Add(lblGapUnit);

            chkMinLength = new CheckBox();
            chkMinLength.Text = "最低长条长度(ms)：";
            chkMinLength.AutoSize = true;
            chkMinLength.Location = new Point(14, 260);
            chkMinLength.CheckedChanged += new EventHandler(OptChanged);
            grpLnOptions.Controls.Add(chkMinLength);

            nudMin = new NumericUpDown();
            nudMin.DecimalPlaces = 1;
            nudMin.Minimum = 0;
            nudMin.Maximum = 10000;
            nudMin.Increment = 5;
            nudMin.Value = 20;
            nudMin.Location = new Point(176, 256);
            nudMin.Size = new Size(68, 23);
            nudMin.ValueChanged += new EventHandler(OptChanged);
            grpLnOptions.Controls.Add(nudMin);

            Label lblMinHint = new Label();
            lblMinHint.Text = "转化后长度低于该值的 note 不转化（不勾选＝不限制）";
            lblMinHint.AutoSize = true;
            lblMinHint.ForeColor = Color.FromArgb(120, 126, 140);
            lblMinHint.Location = new Point(256, 260);
            grpLnOptions.Controls.Add(lblMinHint);

            Label lblScope = new Label();
            lblScope.Text = "转化范围：";
            lblScope.AutoSize = true;
            lblScope.Location = new Point(14, 296);
            grpLnOptions.Controls.Add(lblScope);

            rbOnlyNotes = new RadioButton();
            rbOnlyNotes.Text = "只转化 note（原有长条保持不变）";
            rbOnlyNotes.AutoSize = true;
            rbOnlyNotes.Checked = true;
            rbOnlyNotes.Location = new Point(92, 294);
            grpLnOptions.Controls.Add(rbOnlyNotes);

            rbAllObjects = new RadioButton();
            rbAllObjects.Text = "所有物件填满（原有长条也重填尾巴）";
            rbAllObjects.AutoSize = true;
            rbAllObjects.Location = new Point(330, 294);
            grpLnOptions.Controls.Add(rbAllObjects);

            Label lblBreakHint = new Label();
            lblBreakHint.Text = "休息段内不出现长条：头在休息段的物件不转化；长条尾巴截到休息段开始前。";
            lblBreakHint.AutoSize = true;
            lblBreakHint.ForeColor = Color.FromArgb(120, 126, 140);
            lblBreakHint.Location = new Point(14, 326);
            grpLnOptions.Controls.Add(lblBreakHint);

            GroupBox grpOdHp = new GroupBox();
            grpOdHp.Text = "转化后的 OD / HP（两种转化都生效）";
            grpOdHp.Location = new Point(14, 476);
            grpOdHp.Size = new Size(612, 70);
            Controls.Add(grpOdHp);

            chkOdHp = new CheckBox();
            chkOdHp.Text = "设置转化后的 OD / HP";
            chkOdHp.AutoSize = true;
            chkOdHp.Location = new Point(14, 30);
            chkOdHp.CheckedChanged += new EventHandler(OdHpChanged);
            grpOdHp.Controls.Add(chkOdHp);

            Label lblOd = new Label();
            lblOd.Text = "OD：";
            lblOd.AutoSize = true;
            lblOd.Location = new Point(230, 32);
            grpOdHp.Controls.Add(lblOd);

            nudOd = new NumericUpDown();
            nudOd.DecimalPlaces = 1;
            nudOd.Minimum = 0;
            nudOd.Maximum = 10;
            nudOd.Increment = 0.5M;
            nudOd.Value = 8.0M;
            nudOd.Location = new Point(266, 28);
            nudOd.Size = new Size(64, 23);
            nudOd.ValueChanged += new EventHandler(OdHpChanged);
            grpOdHp.Controls.Add(nudOd);

            Label lblHp = new Label();
            lblHp.Text = "HP：";
            lblHp.AutoSize = true;
            lblHp.Location = new Point(356, 32);
            grpOdHp.Controls.Add(lblHp);

            nudHp = new NumericUpDown();
            nudHp.DecimalPlaces = 1;
            nudHp.Minimum = 0;
            nudHp.Maximum = 10;
            nudHp.Increment = 0.5M;
            nudHp.Value = 7.0M;
            nudHp.Location = new Point(392, 28);
            nudHp.Size = new Size(64, 23);
            nudHp.ValueChanged += new EventHandler(OdHpChanged);
            grpOdHp.Controls.Add(nudHp);

            lblSuffixPreview = new Label();
            lblSuffixPreview.AutoSize = true;
            lblSuffixPreview.Location = new Point(18, 556);
            lblSuffixPreview.ForeColor = Color.FromArgb(30, 60, 110);
            Controls.Add(lblSuffixPreview);

            Label lblNote = new Label();
            lblNote.Text = "新难度名 = 原难度名 + \" 后缀\"；新 .osu 生成在原谱面同一文件夹（原谱面不被修改，目标已存在则跳过）。\nWindows 文件名不能含 \"/\"，分度在文件名/难度名中写作 1-4 等（如 noodle_1-4_min=20ms、noodle_gap=120ms_min=30ms）；\n未设置的最低长度 / 自定义间隔不会写进后缀。";
            lblNote.AutoSize = false;
            lblNote.Location = new Point(18, 580);
            lblNote.Size = new Size(604, 56);
            lblNote.ForeColor = Color.FromArgb(90, 96, 110);
            Controls.Add(lblNote);

            Button btnOk = new Button();
            btnOk.Text = "确定";
            btnOk.Location = new Point(420, 648);
            btnOk.Size = new Size(84, 30);
            btnOk.Click += new EventHandler(btnOk_Click);
            Controls.Add(btnOk);

            Button btnCancel = new Button();
            btnCancel.Text = "取消";
            btnCancel.Location = new Point(514, 648);
            btnCancel.Size = new Size(88, 30);
            btnCancel.DialogResult = DialogResult.Cancel;
            Controls.Add(btnCancel);

            AcceptButton = btnOk;
            CancelButton = btnCancel;

            BeatmapInfo first = maps != null && maps.Count > 0 ? maps[0] : null;
            if (first != null)
            {
                string nm = (first.DisplayTitle ?? "") + (string.IsNullOrEmpty(first.Version) ? "" : "  [" + first.Version + "]");
                lblTarget.Text = (maps.Count > 1
                    ? "已选 " + maps.Count + " 个谱面；timing/BPM 仅显示第 1 个：" + nm + "（其它谱面按各自 BPM 计算）"
                    : "要转化的谱面：" + nm);
                if (!string.IsNullOrEmpty(first.FullPath))
                    sections = LnConverter.ReadTimingSections(first.FullPath);
            }
            if (sections == null || sections.Count == 0)
            {
                sections = new List<LnConverter.TimingSection>();
                LnConverter.TimingSection def = new LnConverter.TimingSection();
                def.Time = 0;
                def.BeatLength = 500.0;
                sections.Add(def);
            }

            float s = 1f;
            using (Graphics g = CreateGraphics()) s = g.DpiX / 96f;
            if (s > 1.02f)
            {
                SuspendLayout();
                ClientSize = new Size((int)Math.Round(ClientSize.Width * s), (int)Math.Round(ClientSize.Height * s));
                ScaleTree(this, s);
                lvTiming.ScaleColumns(s);
                ResumeLayout(true);
            }
            initDone = true;
            UpdateEnabledStates();
            OdHpChanged(null, EventArgs.Empty);
            RefreshGapInfo();
            UiTheme.Apply(this);
        }

        private static void ScaleTree(Control parent, float s)
        {
            foreach (Control c in parent.Controls)
            {
                bool autoSized = c.AutoSize && (c is Label || c is CheckBox || c is RadioButton);
                if (!autoSized) c.Size = new Size((int)Math.Round(c.Width * s), (int)Math.Round(c.Height * s));
                c.Location = new Point((int)Math.Round(c.Left * s), (int)Math.Round(c.Top * s));
                ScaleTree(c, s);
            }
        }

        private void OptChanged(object sender, EventArgs e)
        {
            if (!initDone) return;
            UpdateEnabledStates();
            RefreshGapInfo();
        }

        private void UpdateEnabledStates()
        {
            bool noteToLn = rbNoteToLn.Checked;
            grpLnOptions.Enabled = noteToLn;
            bool custom = chkCustomGap.Checked;
            chkCustomGap.Enabled = noteToLn;
            cboGap.Enabled = noteToLn && !custom;
            nudGapMs.Enabled = noteToLn && custom;
            chkMinLength.Enabled = noteToLn;
            nudMin.Enabled = noteToLn && chkMinLength.Checked;
        }

        private void OdHpChanged(object sender, EventArgs e)
        {
            if (nudOd == null) return;
            nudOd.Enabled = chkOdHp.Checked;
            nudHp.Enabled = chkOdHp.Checked;
            if (initDone && lblSuffixPreview != null) RefreshSuffixPreview();
        }

        private ConvertOptions CurrentOptions()
        {
            ConvertOptions o = new ConvertOptions();
            o.Mode = rbNoteToLn.Checked ? 1 : 0;
            o.OverrideOdHp = chkOdHp.Checked;
            o.Od = (double)nudOd.Value;
            o.Hp = (double)nudHp.Value;
            int gi = cboGap.SelectedIndex;
            if (gi < 0 || gi >= denoms.Length) gi = 3;
            o.GapDenominator = denoms[gi];
            o.AllObjects = rbAllObjects.Checked;
            o.UseCustomGap = chkCustomGap.Checked;
            o.GapMs = (double)nudGapMs.Value;
            o.UseMinLength = chkMinLength.Checked;
            o.MinLengthMs = (double)nudMin.Value;
            return o;
        }

        private void RefreshGapInfo()
        {
            if (lvTiming == null || !initDone) return;
            ConvertOptions o = CurrentOptions();
            int gi = cboGap.SelectedIndex;
            if (gi < 0 || gi >= denoms.Length) gi = 3;
            int denom = denoms[gi];
            double fixedGap = Math.Round((double)nudGapMs.Value, MidpointRounding.AwayFromZero);

            if (sections.Count <= 1)
            {
                double bl = sections[0].BeatLength;
                double bpm = bl > 0 ? 60000.0 / bl : 0.0;
                lblBpm.Text = string.Format(CultureInfo.InvariantCulture, "BPM：{0:0.##}（单段）", bpm);
            }
            else
            {
                lblBpm.Text = string.Format(CultureInfo.InvariantCulture, "BPM：多段，共 {0} 段（见下方 timing 表）", sections.Count);
            }

            lvTiming.Rows.Clear();
            for (int i = 0; i < sections.Count; i++)
            {
                LnConverter.TimingSection sc = sections[i];
                double gapVal = o.UseCustomGap ? fixedGap : Math.Round(sc.BeatLength / (double)denom, MidpointRounding.AwayFromZero);
                string[] row = new string[]
                {
                    Math.Round(sc.Time).ToString("0", CultureInfo.InvariantCulture),
                    sc.Bpm.ToString("0.##", CultureInfo.InvariantCulture),
                    gapVal.ToString("0", CultureInfo.InvariantCulture)
                };
                lvTiming.Rows.Add(row);
            }
            lvTiming.Invalidate();

            if (sections.Count <= 1)
            {
                LnConverter.TimingSection sc = sections[0];
                if (o.UseCustomGap)
                    lblGapNow.Text = string.Format(CultureInfo.InvariantCulture, "当前间隔：固定 {0:0.##} ms（该谱面全部使用这个间隔）", (double)nudGapMs.Value);
                else
                {
                    double g = Math.Round(sc.BeatLength / (double)denom, MidpointRounding.AwayFromZero);
                    lblGapNow.Text = string.Format(CultureInfo.InvariantCulture, "当前间隔：{0:0} ms（= 一拍 {1:0.##} ms ÷ {2}，四舍五入到整 ms）", g, sc.BeatLength, denom);
                }
            }
            else
            {
                if (o.UseCustomGap)
                    lblGapNow.Text = string.Format(CultureInfo.InvariantCulture, "当前间隔：固定 {0:0.##} ms（各段相同，见 timing 表）", (double)nudGapMs.Value);
                else
                    lblGapNow.Text = string.Format(CultureInfo.InvariantCulture, "当前分度 1/{0}：各 BPM 段对应的间隔见下表「当前间隔(ms)」", denom);
            }
            RefreshSuffixPreview();
        }

        private void RefreshSuffixPreview()
        {
            if (lblSuffixPreview == null || rbLnToNote == null || rbNoteToLn == null) return;
            ConvertOptions o = CurrentOptions();
            lblSuffixPreview.Text = "后缀预览： 原难度名 + \" " + LnConverter.BuildSuffix(o) + "\"";
        }

        private void btnOk_Click(object sender, EventArgs e)
        {
            Options = CurrentOptions();
            DialogResult = DialogResult.OK;
            Close();
        }

        public static ConvertOptions Choose(IWin32Window owner, List<BeatmapInfo> maps)
        {
            using (ConvertDialog dlg = new ConvertDialog(maps))
            {
                if (dlg.ShowDialog(owner) == DialogResult.OK) return dlg.Options;
            }
            return null;
        }
    }

}
