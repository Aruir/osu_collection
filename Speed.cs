using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace OsuFilterSync
{
    internal sealed class SpeedOptions
    {
        public double Rate = 1.0;
        public bool ChangePitch;
        public bool OverrideOdHp;
        public double Od = 8.0;
        public double Hp = 7.0;
    }

    internal sealed class SpeedOutcome
    {
        public double Rate = 1.0;
        public int Converted, SkippedExisting, SkippedNoAudio, SkippedNoChange, Failed;
        public List<string> CreatedFiles = new List<string>();
        public List<string> Errors = new List<string>();
    }

    internal static class SpeedConverter
    {
        public const double MinRate = 0.5;
        public const double MaxRate = 2.0;

        public static bool IsRateChanged(double rate)
        {
            return Math.Abs(rate - 1.0) > 0.0005;
        }

        public static string FindFfmpeg()
        {
            string env = Environment.GetEnvironmentVariable("FFMPEG_PATH");
            if (!string.IsNullOrEmpty(env))
            {
                env = env.Trim().Trim('"');
                if (env.Length > 0 && File.Exists(env)) return env;
            }
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] parts = path.Split(';');
            for (int i = 0; i < parts.Length; i++)
            {
                string d = parts[i].Trim().Trim('"');
                if (d.Length == 0) continue;
                try
                {
                    string cand = Path.Combine(d, "ffmpeg.exe");
                    if (File.Exists(cand)) return cand;
                }
                catch { }
            }
            string[] common = new string[]
            {
                @"C:\ffmpeg\bin\ffmpeg.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\ffmpeg\bin\ffmpeg.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"ffmpeg\bin\ffmpeg.exe")
            };
            for (int i = 0; i < common.Length; i++)
            {
                try { if (File.Exists(common[i])) return common[i]; }
                catch { }
            }
            return null;
        }

        private static bool SameKey(string key, string expected)
        {
            return string.Equals(key, expected, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryPair(string line, out string key, out string value)
        {
            key = ""; value = "";
            int c = line.IndexOf(':');
            if (c <= 0) return false;
            key = line.Substring(0, c).Trim();
            value = line.Substring(c + 1).Trim();
            return true;
        }

        private static string Fmt(double v, string fmt)
        {
            return v.ToString(fmt, CultureInfo.InvariantCulture);
        }

        private static double ClampRate(double r)
        {
            if (double.IsNaN(r)) return 1.0;
            if (r < MinRate) return MinRate;
            if (r > MaxRate) return MaxRate;
            return r;
        }

        public static string FormatRate(double rate)
        {
            return Fmt(ClampRate(rate), "0.##");
        }

        public static string BuildSuffix(double rate, double oldBpm, SpeedOptions opt)
        {
            StringBuilder sb = new StringBuilder();
            if (IsRateChanged(rate))
            {
                double nb = oldBpm > 0 ? oldBpm * rate : 0;
                sb.Append(" ").Append(FormatRate(rate)).Append("x (");
                sb.Append(nb > 0 ? Math.Round(nb, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) : "?").Append("bpm)");
                if (opt != null && opt.ChangePitch)
                    sb.Append(rate >= 1.0 ? " NC" : " DC");
            }
            if (opt != null && opt.OverrideOdHp)
            {
                sb.Append(" HP").Append(Fmt(opt.Hp, "0.##")).Append(" OD").Append(Fmt(opt.Od, "0.##"));
            }
            return sb.ToString();
        }

        private static string QuoteArg(string s)
        {
            return "\"" + (s ?? "").Replace("\"", "\\\"") + "\"";
        }

        private static bool RunFfmpeg(string ffmpeg, string src, string dst, double rate, bool changePitch, out string error)
        {
            error = "";
            List<string> filters = new List<string>();
            if (changePitch)
            {
                // 重采样变速变调（Nightcore / Daycore 效果）：统一到 44100Hz → 按倍率解释采样率 → 再重采样回 44100Hz
                filters.Add("aresample=44100");
                filters.Add("asetrate=" + Fmt(44100.0 * rate, "0.######"));
                filters.Add("aresample=44100");
            }
            else
            {
                double r = rate;
                while (r < 0.5 - 1e-9) { filters.Add("atempo=0.5"); r /= 0.5; }
                while (r > 2.0 + 1e-9) { filters.Add("atempo=2.0"); r /= 2.0; }
                filters.Add("atempo=" + Fmt(r, "0.######"));
            }
            string filter = string.Join(",", filters.ToArray());
            string ext = (Path.GetExtension(dst) ?? "").ToLowerInvariant();
            string codec = "";
            if (ext == ".mp3") codec = " -c:a libmp3lame -q:a 2";
            else if (ext == ".ogg" || ext == ".oga") codec = " -c:a libvorbis -q:a 5";
            else if (ext == ".flac") codec = " -c:a flac";
            else if (ext == ".wav") codec = " -c:a pcm_s16le";
            string args = "-y -hide_banner -loglevel error -i " + QuoteArg(src) + " -vn -filter:a " + QuoteArg(filter) + codec + " " + QuoteArg(dst);
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = ffmpeg;
                psi.Arguments = args;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardError = true;
                psi.StandardErrorEncoding = new UTF8Encoding(false);
                using (Process p = Process.Start(psi))
                {
                    if (p == null) { error = "无法启动 ffmpeg"; return false; }
                    StringBuilder errBuf = new StringBuilder();
                    p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data == null) return;
                        lock (errBuf) { if (errBuf.Length < 2000) errBuf.AppendLine(e.Data); }
                    };
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(180000))
                    {
                        try { p.Kill(); } catch { }
                        error = "ffmpeg 处理超时（180 秒）";
                        return false;
                    }
                    try { p.WaitForExit(); } catch { }
                    string err;
                    lock (errBuf) err = errBuf.ToString();
                    if (p.ExitCode != 0)
                    {
                        err = (err ?? "").Trim();
                        if (err.Length > 300) err = err.Substring(0, 300);
                        error = "ffmpeg 退出码 " + p.ExitCode + (err.Length > 0 ? "：" + err : "");
                        try { if (File.Exists(dst)) File.Delete(dst); } catch { }
                        return false;
                    }
                }
                try
                {
                    FileInfo fi = new FileInfo(dst);
                    if (!fi.Exists || fi.Length == 0) { error = "ffmpeg 未生成输出音频"; return false; }
                }
                catch (Exception ex) { error = ex.Message; return false; }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        private static string RescaleTimingPoint(string line, double rate)
        {
            string[] f = line.Split(',');
            if (f.Length < 2) return null;
            double tm, bl;
            if (!double.TryParse(f[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tm)) return null;
            if (!double.TryParse(f[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out bl)) return null;
            long ntm = (long)Math.Round(tm / rate, MidpointRounding.AwayFromZero);
            StringBuilder sb = new StringBuilder();
            sb.Append(ntm.ToString(CultureInfo.InvariantCulture));
            sb.Append(',').Append(bl > 0 ? Fmt(bl / rate, "0.############") : f[1].Trim());
            for (int i = 2; i < f.Length; i++) sb.Append(',').Append(f[i]);
            return sb.ToString();
        }

        private static string RescaleHitObject(string line, double rate)
        {
            string[] f = line.Split(',');
            if (f.Length < 5) return null;
            int type;
            if (!int.TryParse(f[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out type)) return null;
            double tm;
            if (!double.TryParse(f[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tm)) return null;
            f[2] = (Math.Round(tm / rate, MidpointRounding.AwayFromZero)).ToString("0", CultureInfo.InvariantCulture);
            if ((type & 128) != 0 || (type & 8) != 0)
            {
                if (f.Length >= 6)
                {
                    string part = f[5];
                    int cut = part.IndexOfAny(new char[] { ':', ',' });
                    string endS = cut >= 0 ? part.Substring(0, cut) : part;
                    string rest = cut >= 0 ? part.Substring(cut) : "";
                    double et;
                    if (double.TryParse(endS.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out et))
                        f[5] = Math.Round(et / rate, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + rest;
                }
            }
            return string.Join(",", f);
        }

        private static string RescaleEventLine(string line, double rate)
        {
            string t = line.Trim();
            if (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal)) return null;
            string lead = line.Substring(0, line.Length - line.TrimStart().Length);
            string[] f = t.Split(',');
            if (f.Length < 2) return null;
            string kind = f[0].Trim();
            string low = kind.ToLowerInvariant();
            // 故事板 Animation：Animation,layer,origin,"file",x,y,frameCount,frameDelay,loop
            if (low == "animation")
            {
                if (f.Length < 9) return null;
                double fd;
                if (double.TryParse(f[7].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out fd))
                    f[7] = ScaleTimeValue(fd, rate);
                return lead + string.Join(",", f);
            }
            // 故事板命令：F/M/S/V/R/C/P 含起止时间；L 含起始时间；T 含触发起止时间
            if (low.Length == 1 && (low == "f" || low == "m" || low == "s" || low == "v" || low == "r" || low == "c" || low == "p"))
            {
                // 格式：F,缓动,开始,结束,…（结束时间可以为空）；f[1] 是缓动编号，不能缩放
                if (f.Length < 4) return null;
                f[2] = ScaleTimeText(f[2], rate);
                f[3] = ScaleTimeText(f[3], rate);
                return lead + string.Join(",", f);
            }
            if (low == "l")
            {
                if (f.Length < 2) return null;
                f[1] = ScaleTimeText(f[1], rate);
                return lead + string.Join(",", f);
            }
            if (low == "t")
            {
                if (f.Length < 4) return null;
                f[2] = ScaleTimeText(f[2], rate);
                f[3] = ScaleTimeText(f[3], rate);
                return lead + string.Join(",", f);
            }
            // 采样事件：5,time,"file",volume 或 Sample,time,"file",volume
            if (kind == "5" || low == "sample")
            {
                f[1] = ScaleTimeText(f[1], rate);
                return lead + string.Join(",", f);
            }
            bool isBreak = kind == "2" || low == "break";
            bool isVisual = kind == "0" || kind == "1" || low == "video";
            if (!isBreak && !isVisual) return null;
            double tm;
            if (!double.TryParse(f[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tm)) return null;
            f[1] = Math.Round(tm / rate, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
            if (isBreak && f.Length >= 3)
            {
                double te;
                if (double.TryParse(f[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out te))
                    f[2] = Math.Round(te / rate, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
            }
            return lead + string.Join(",", f);
        }

        private static string ScaleTimeText(string s, double rate)
        {
            double tm;
            if (!double.TryParse((s ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tm)) return s;
            return ScaleTimeValue(tm, rate);
        }

        private static string ScaleTimeValue(double ms, double rate)
        {
            double nv = ms / rate;
            if (Math.Abs(nv - Math.Round(nv)) < 1e-6) return Math.Round(nv).ToString("0", CultureInfo.InvariantCulture);
            return nv.ToString("0.###", CultureInfo.InvariantCulture);
        }

        // 返回：0=已生成；1=目标已存在跳过；2=无音频信息跳过；3=无需生成跳过；-1=失败
        public static int ConvertFile(string src, SpeedOptions opt, string ffmpeg, double fallbackBpm, out string targetPath, out string error)
        {
            targetPath = null; error = null;
            if (opt == null) opt = new SpeedOptions();
            double rate = ClampRate(opt.Rate);
            bool rateChanged = IsRateChanged(rate);
            byte[] raw = File.ReadAllBytes(Scanner.LongPath(src));
            bool bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            int off = bom ? 3 : 0;
            string text = Encoding.UTF8.GetString(raw, off, raw.Length - off);
            string nl = text.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";

            string[] lines = text.Split(new string[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);

            // 第一遍：读取原谱面信息
            string section = "";
            string oldVersion = "", audioRel = "";
            double origOd = 0, origHp = 0, origBpm = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string t = line.Trim();
                if (t.Length == 0) continue;
                if (t[0] == '[' && t[t.Length - 1] == ']')
                {
                    section = t.Substring(1, t.Length - 2);
                    continue;
                }
                if (section == "General")
                {
                    string k, v;
                    if (TryPair(t, out k, out v))
                    {
                        if (SameKey(k, "AudioFilename")) audioRel = v;
                    }
                }
                else if (section == "Metadata")
                {
                    string k, v;
                    if (TryPair(t, out k, out v) && SameKey(k, "Version")) oldVersion = v;
                }
                else if (section == "Difficulty")
                {
                    string k, v;
                    if (TryPair(t, out k, out v))
                    {
                        double d;
                        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d))
                        {
                            if (SameKey(k, "OverallDifficulty")) origOd = d;
                            else if (SameKey(k, "HPDrainRate")) origHp = d;
                        }
                    }
                }
                else if (section == "TimingPoints")
                {
                    if (origBpm <= 0 && t[0] != '/')
                    {
                        string[] p = t.Split(',');
                        double bl;
                        if (p.Length >= 2 && double.TryParse(p[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out bl) && bl > 0) origBpm = 60000.0 / bl;
                    }
                }
            }
            double bpm = origBpm > 0 ? origBpm : fallbackBpm;
            string suffix = BuildSuffix(rate, bpm, opt);
            if (suffix.Length == 0) return 3;
            string newVersion = (oldVersion ?? "").Trim() + suffix;
            targetPath = Path.Combine(Path.GetDirectoryName(src) ?? "", Path.GetFileNameWithoutExtension(src) + suffix + ".osu");
            if (File.Exists(Scanner.LongPath(targetPath))) return 1;

            string newAudioRel = audioRel;
            if (rateChanged)
            {
                if (string.IsNullOrEmpty(audioRel)) return 2;
                string cleanRel = audioRel.Replace('\\', '/').Trim();
                int slash = cleanRel.LastIndexOf('/');
                string relDir = slash >= 0 ? cleanRel.Substring(0, slash) : "";
                string fileName = slash >= 0 ? cleanRel.Substring(slash + 1) : cleanRel;
                string baseName = Path.GetFileNameWithoutExtension(fileName);
                string ext = Path.GetExtension(fileName);
                string newName = baseName + " " + Fmt(rate, "0.000") + "x" + (opt.ChangePitch ? (rate >= 1.0 ? "_nc" : "_dc") : "") + ext;
                newAudioRel = relDir.Length > 0 ? relDir + "/" + newName : newName;
                string origAudioFull = Path.Combine(Path.GetDirectoryName(src) ?? "", cleanRel.Replace('/', '\\'));
                string newAudioFull = Path.Combine(Path.GetDirectoryName(src) ?? "", (relDir.Length > 0 ? relDir.Replace('/', '\\') + "\\" : "") + newName);
                if (!File.Exists(Scanner.LongPath(origAudioFull))) return 2;
                if (!File.Exists(Scanner.LongPath(newAudioFull)) || new FileInfo(Scanner.LongPath(newAudioFull)).Length == 0)
                {
                    if (string.IsNullOrEmpty(ffmpeg)) { error = "未找到 ffmpeg（请安装并加入 PATH，或设置 FFMPEG_PATH）"; return -1; }
                    string ffErr;
                    if (!RunFfmpeg(ffmpeg, origAudioFull, newAudioFull, rate, opt.ChangePitch, out ffErr)) { error = "变速音频失败：" + ffErr; return -1; }
                }
            }

            // 第二遍：生成新谱面文本
            List<string> outLines = new List<string>(lines.Length + 4);
            section = "";
            bool versionSet = false, odSet = false, hpSet = false, audioSet = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string t = line.Trim();
                bool isHeader = t.Length > 0 && t[0] == '[' && t[t.Length - 1] == ']';
                if (isHeader)
                {
                    string cur = t.Substring(1, t.Length - 2);
                    if (cur == "General" && rateChanged && !audioSet && audioRel.Length > 0)
                    {
                        outLines.Add("AudioFilename: " + newAudioRel);
                        audioSet = true;
                    }
                    section = cur;
                    outLines.Add(line);
                    continue;
                }
                string k, v;
                if (section == "General" && TryPair(t, out k, out v))
                {
                    if (SameKey(k, "AudioFilename") && rateChanged)
                    {
                        outLines.Add("AudioFilename: " + newAudioRel);
                        audioSet = true;
                        continue;
                    }
                    if (SameKey(k, "PreviewTime") && rateChanged)
                    {
                        int pv;
                        if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out pv) && pv > 0)
                        {
                            outLines.Add("PreviewTime: " + Math.Round((double)pv / rate, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture));
                            continue;
                        }
                    }
                }
                else if (section == "Metadata" && TryPair(t, out k, out v))
                {
                    if (SameKey(k, "Version")) { outLines.Add("Version:" + newVersion); versionSet = true; continue; }
                    if (SameKey(k, "BeatmapID")) { outLines.Add("BeatmapID:0"); continue; }
                    if (SameKey(k, "BeatmapSetID")) { outLines.Add("BeatmapSetID:-1"); continue; }
                }
                else if (section == "Difficulty" && opt.OverrideOdHp && TryPair(t, out k, out v))
                {
                    if (SameKey(k, "OverallDifficulty")) { outLines.Add("OverallDifficulty:" + Fmt(opt.Od, "0.##")); odSet = true; continue; }
                    if (SameKey(k, "HPDrainRate")) { outLines.Add("HPDrainRate:" + Fmt(opt.Hp, "0.##")); hpSet = true; continue; }
                }
                else if (section == "Events" && rateChanged)
                {
                    string nv = RescaleEventLine(line, rate);
                    if (nv != null) { outLines.Add(nv); continue; }
                }
                else if (section == "TimingPoints" && rateChanged && t.Length > 0 && t[0] != '/')
                {
                    string nv = RescaleTimingPoint(line, rate);
                    if (nv != null) { outLines.Add(nv); continue; }
                }
                else if (section == "HitObjects" && rateChanged && t.Length > 0)
                {
                    string nv = RescaleHitObject(line, rate);
                    if (nv != null) { outLines.Add(nv); continue; }
                }
                outLines.Add(line);
            }
            if (!versionSet) error = "原谱面缺少 [Metadata] Version（已写入其他修改后的文件）";
            if (bom && outLines.Count > 0) outLines[0] = "\uFEFF" + outLines[0];
            byte[] outBytes = Encoding.UTF8.GetBytes(string.Join(nl, outLines.ToArray()));
            // 上面 Insert 的 BOM 放在第 0 行时已经包含 U+FEFF，这里避免二次写入：
            File.WriteAllBytes(Scanner.LongPath(targetPath), outBytes);
            return 0;
        }

        public static SpeedOutcome ConvertSelected(List<BeatmapInfo> maps, SpeedOptions opt, BackgroundWorker worker)
        {
            SpeedOutcome o = new SpeedOutcome();
            if (opt == null) opt = new SpeedOptions();
            double rate = ClampRate(opt.Rate);
            o.Rate = rate;
            bool rateChanged = IsRateChanged(rate);
            string ffmpeg = rateChanged ? FindFfmpeg() : null;
            if (rateChanged && string.IsNullOrEmpty(ffmpeg))
            {
                o.Failed = maps != null ? maps.Count : 0;
                o.Errors.Add("未找到 ffmpeg：请安装 ffmpeg 并加入 PATH，或设置环境变量 FFMPEG_PATH 指向 ffmpeg.exe。");
                return o;
            }
            if (maps == null) return o;
            for (int i = 0; i < maps.Count; i++)
            {
                BeatmapInfo m = maps[i];
                try
                {
                    if (worker != null)
                        worker.ReportProgress(i * 100 / Math.Max(1, maps.Count), "正在生成倍速谱面 " + (i + 1) + " / " + maps.Count + "：" + (m != null ? (m.DisplayTitle ?? "") : ""));
                    if (m == null || string.IsNullOrEmpty(m.FullPath) || !File.Exists(Scanner.LongPath(m.FullPath)))
                    {
                        o.Failed++;
                        if (o.Errors.Count < 20) o.Errors.Add((m != null ? (m.FullPath ?? m.DisplayTitle) : "(null)") + " : 文件不存在");
                        continue;
                    }
                    string target, err;
                    int st = ConvertFile(m.FullPath, opt, ffmpeg, m.Bpm, out target, out err);
                    if (st == 0) { o.Converted++; o.CreatedFiles.Add(target); }
                    else if (st == 1) o.SkippedExisting++;
                    else if (st == 2) o.SkippedNoAudio++;
                    else if (st == 3) o.SkippedNoChange++;
                    else
                    {
                        o.Failed++;
                        if (o.Errors.Count < 20) o.Errors.Add(Path.GetFileName(m.FullPath) + " : " + (string.IsNullOrEmpty(err) ? "生成失败" : err));
                    }
                }
                catch (Exception ex)
                {
                    o.Failed++;
                    if (o.Errors.Count < 20) o.Errors.Add((m != null ? Path.GetFileName(m.FullPath) : "") + " : " + ex.Message);
                }
            }
            if (worker != null) worker.ReportProgress(100, "倍速处理完成");
            return o;
        }
    }

    internal sealed class SpeedDialog : Form
    {
        private readonly List<BeatmapInfo> maps;
        private readonly BeatmapInfo first;
        private NumericUpDown nudRate, nudNewBpm, nudOd, nudHp;
        private CheckBox chkOdHp, chkPitch;
        private Label lblTarget, lblBpmOld, lblSuffix, lblFile;
        private Button btnOk, btnCancel;
        private bool initDone, syncingBpm;
        public SpeedOptions Options;

        public SpeedDialog(List<BeatmapInfo> maps)
        {
            this.maps = maps ?? new List<BeatmapInfo>();
            first = this.maps.Count > 0 ? this.maps[0] : null;
            Text = "倍速谱面";
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(620, 494);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(245, 247, 250);

            Label lblMode = new Label();
            lblMode.Text = "倍速谱面（生成新的 .osu 与变速音频，原文件不会被修改）：";
            lblMode.AutoSize = true;
            lblMode.Location = new Point(18, 14);
            Controls.Add(lblMode);

            lblTarget = new Label();
            lblTarget.AutoSize = false;
            lblTarget.AutoEllipsis = true;
            lblTarget.Location = new Point(18, 40);
            lblTarget.Size = new Size(584, 20);
            lblTarget.ForeColor = Color.FromArgb(40, 46, 60);
            if (first != null) lblTarget.Text = "目标：" + (first.DisplayTitle ?? "") + " [" + (first.Version ?? "") + "]" + (this.maps.Count > 1 ? "（共 " + this.maps.Count + " 首）" : "");
            Controls.Add(lblTarget);

            GroupBox grpRate = new GroupBox();
            grpRate.Text = "倍速 Rate 与 BPM 设置";
            grpRate.Location = new Point(14, 68);
            grpRate.Size = new Size(592, 196);
            Controls.Add(grpRate);

            Label lblRate = new Label();
            lblRate.Text = "倍速 Rate：";
            lblRate.AutoSize = true;
            lblRate.Location = new Point(14, 32);
            grpRate.Controls.Add(lblRate);

            nudRate = new NumericUpDown();
            nudRate.DecimalPlaces = 2;
            nudRate.Minimum = 0.5M;
            nudRate.Maximum = 2.0M;
            nudRate.Increment = 0.01M;
            nudRate.Value = 1.00M;
            nudRate.Location = new Point(100, 28);
            nudRate.Size = new Size(76, 24);
            nudRate.ValueChanged += new EventHandler(RateChanged);
            grpRate.Controls.Add(nudRate);

            Label lblX = new Label();
            lblX.Text = "x";
            lblX.AutoSize = true;
            lblX.Location = new Point(184, 32);
            grpRate.Controls.Add(lblX);

            Label lblRange = new Label();
            lblRange.Text = "范围 0.50 – 2.00（0.01 步进）";
            lblRange.AutoSize = true;
            lblRange.ForeColor = Color.FromArgb(120, 126, 140);
            lblRange.Location = new Point(214, 32);
            grpRate.Controls.Add(lblRange);

            lblBpmOld = new Label();
            lblBpmOld.AutoSize = true;
            lblBpmOld.Location = new Point(14, 62);
            lblBpmOld.ForeColor = Color.FromArgb(30, 60, 110);
            grpRate.Controls.Add(lblBpmOld);

            Label lblBpmCap = new Label();
            lblBpmCap.Text = "BPM（新）：";
            lblBpmCap.AutoSize = true;
            lblBpmCap.Location = new Point(170, 62);
            lblBpmCap.ForeColor = Color.FromArgb(30, 60, 110);
            grpRate.Controls.Add(lblBpmCap);

            nudNewBpm = new NumericUpDown();
            nudNewBpm.DecimalPlaces = 2;
            nudNewBpm.Minimum = 1M;
            nudNewBpm.Maximum = 100000M;
            nudNewBpm.Increment = 1M;
            double ob0 = first != null ? first.Bpm : 0;
            nudNewBpm.Value = (decimal)(ob0 > 0 ? Math.Round(ob0, 2) : 150.0);
            nudNewBpm.Location = new Point(268, 58);
            nudNewBpm.Size = new Size(90, 24);
            nudNewBpm.ValueChanged += new EventHandler(BpmChanged);
            nudNewBpm.Leave += new EventHandler(BpmLeave);
            grpRate.Controls.Add(nudNewBpm);
            if (first == null || ob0 <= 0) nudNewBpm.Enabled = false;

            Label lblBpmHint = new Label();
            lblBpmHint.Text = "可填写目标 BPM（自动换算倍速）";
            lblBpmHint.AutoSize = true;
            lblBpmHint.ForeColor = Color.FromArgb(120, 126, 140);
            lblBpmHint.Location = new Point(366, 62);
            grpRate.Controls.Add(lblBpmHint);

            Label lblS = new Label();
            lblS.Text = "新难度名：";
            lblS.AutoSize = true;
            lblS.Location = new Point(14, 94);
            grpRate.Controls.Add(lblS);

            lblSuffix = new Label();
            lblSuffix.AutoSize = false;
            lblSuffix.AutoEllipsis = true;
            lblSuffix.Location = new Point(96, 92);
            lblSuffix.Size = new Size(482, 20);
            lblSuffix.ForeColor = Color.FromArgb(30, 60, 110);
            grpRate.Controls.Add(lblSuffix);

            Label lblF = new Label();
            lblF.Text = "新文件名：";
            lblF.AutoSize = true;
            lblF.Location = new Point(14, 120);
            grpRate.Controls.Add(lblF);

            lblFile = new Label();
            lblFile.AutoSize = false;
            lblFile.AutoEllipsis = true;
            lblFile.Location = new Point(96, 118);
            lblFile.Size = new Size(482, 20);
            lblFile.ForeColor = Color.FromArgb(120, 126, 140);
            grpRate.Controls.Add(lblFile);

            Label lblAudioNote = new Label();
            lblAudioNote.AutoSize = false;
            lblAudioNote.Location = new Point(14, 170);
            lblAudioNote.Size = new Size(566, 20);
            lblAudioNote.ForeColor = Color.FromArgb(120, 126, 140);
            lblAudioNote.Text = "Rate ≠ 1.00 时用 ffmpeg 生成变速音频（_nc/_dc=升降调）；BPM 以首段红线为准。";
            grpRate.Controls.Add(lblAudioNote);

            chkPitch = new CheckBox();
            chkPitch.Text = "随倍速升降调（类似 osu! Nightcore：加速升调 / 降速降调）";
            chkPitch.AutoSize = true;
            chkPitch.Location = new Point(14, 140);
            chkPitch.CheckedChanged += new EventHandler(PitchChanged);
            grpRate.Controls.Add(chkPitch);

            GroupBox grpOd = new GroupBox();
            grpOd.Text = "OD / HP 设置（可选）";
            grpOd.Location = new Point(14, 274);
            grpOd.Size = new Size(592, 100);
            Controls.Add(grpOd);

            chkOdHp = new CheckBox();
            chkOdHp.Text = "修改转化后谱面的 OD / HP";
            chkOdHp.AutoSize = true;
            chkOdHp.Location = new Point(14, 28);
            chkOdHp.CheckedChanged += new EventHandler(OdHpChanged);
            grpOd.Controls.Add(chkOdHp);

            Label lblOd = new Label();
            lblOd.Text = "OD：";
            lblOd.AutoSize = true;
            lblOd.Location = new Point(14, 62);
            grpOd.Controls.Add(lblOd);

            nudOd = new NumericUpDown();
            nudOd.DecimalPlaces = 1;
            nudOd.Minimum = 0;
            nudOd.Maximum = 10;
            nudOd.Increment = 0.5M;
            nudOd.Value = first != null ? (decimal)Math.Max(0.0, Math.Min(10.0, Math.Round(first.OD, 1))) : 8.0M;
            nudOd.Location = new Point(56, 58);
            nudOd.Size = new Size(64, 24);
            nudOd.ValueChanged += new EventHandler(RateChanged);
            grpOd.Controls.Add(nudOd);

            Label lblHp = new Label();
            lblHp.Text = "HP：";
            lblHp.AutoSize = true;
            lblHp.Location = new Point(150, 62);
            grpOd.Controls.Add(lblHp);

            nudHp = new NumericUpDown();
            nudHp.DecimalPlaces = 1;
            nudHp.Minimum = 0;
            nudHp.Maximum = 10;
            nudHp.Increment = 0.5M;
            nudHp.Value = first != null ? (decimal)Math.Max(0.0, Math.Min(10.0, Math.Round(first.HP, 1))) : 7.0M;
            nudHp.Location = new Point(192, 58);
            nudHp.Size = new Size(64, 24);
            nudHp.ValueChanged += new EventHandler(RateChanged);
            grpOd.Controls.Add(nudHp);

            Label lblOdHint = new Label();
            lblOdHint.Text = "不勾选则沿用原谱面的 OD / HP";
            lblOdHint.AutoSize = true;
            lblOdHint.ForeColor = Color.FromArgb(120, 126, 140);
            lblOdHint.Location = new Point(280, 62);
            grpOd.Controls.Add(lblOdHint);

            Label lblNote = new Label();
            lblNote.AutoSize = false;
            lblNote.Location = new Point(14, 382);
            lblNote.Size = new Size(592, 60);
            lblNote.ForeColor = Color.FromArgb(120, 126, 140);
            lblNote.Text = "生成后新 .osu 会出现在原谱面同一文件夹，并自动加入本软件列表、自动分析；\n是否符合当前筛选条件，生成后会立即按条件显示或隐藏。\n变速音频使用 ffmpeg（PATH 中的 ffmpeg 或环境变量 FFMPEG_PATH）。";
            Controls.Add(lblNote);

            btnOk = new Button();
            btnOk.Text = "确定";
            btnOk.Location = new Point(430, 446);
            btnOk.Size = new Size(80, 30);
            btnOk.Click += new EventHandler(OkClick);
            Controls.Add(btnOk);

            btnCancel = new Button();
            btnCancel.Text = "取消";
            btnCancel.Location = new Point(518, 446);
            btnCancel.Size = new Size(80, 30);
            btnCancel.DialogResult = DialogResult.Cancel;
            Controls.Add(btnCancel);
            AcceptButton = btnOk;
            CancelButton = btnCancel;

            float s = 1f;
            using (Graphics g = CreateGraphics()) s = g.DpiX / 96f;
            if (s > 1.02f)
            {
                SuspendLayout();
                ClientSize = new Size((int)Math.Round(ClientSize.Width * s), (int)Math.Round(ClientSize.Height * s));
                ScaleTree(this, s);
                ResumeLayout(true);
            }
            initDone = true;
            OdHpChanged(null, EventArgs.Empty);
            RateChanged(null, EventArgs.Empty);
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

        private SpeedOptions CurrentOptions()
        {
            SpeedOptions o = new SpeedOptions();
            o.Rate = (double)nudRate.Value;
            o.ChangePitch = chkPitch.Checked;
            o.OverrideOdHp = chkOdHp.Checked;
            o.Od = (double)nudOd.Value;
            o.Hp = (double)nudHp.Value;
            return o;
        }

        private void OdHpChanged(object sender, EventArgs e)
        {
            if (!initDone) return;
            nudOd.Enabled = chkOdHp.Checked;
            nudHp.Enabled = chkOdHp.Checked;
            UpdatePreview();
        }

        private void PitchChanged(object sender, EventArgs e)
        {
            if (!initDone) return;
            UpdatePreview();
        }

        private void RateChanged(object sender, EventArgs e)
        {
            if (!initDone || syncingBpm) return;
            SyncBpmFieldFromRate();
            UpdatePreview();
        }

        private void BpmChanged(object sender, EventArgs e)
        {
            if (!initDone || syncingBpm) return;
            double ob = first != null ? first.Bpm : 0;
            if (ob <= 0) { UpdatePreview(); return; }
            double target = (double)nudNewBpm.Value;
            double r = Math.Round(target / ob, 2, MidpointRounding.AwayFromZero);
            if (r < 0.5) r = 0.5;
            else if (r > 2.0) r = 2.0;
            syncingBpm = true;
            try
            {
                if ((double)nudRate.Value != r) nudRate.Value = (decimal)r;
            }
            finally { syncingBpm = false; }
            UpdatePreview();
        }

        private void BpmLeave(object sender, EventArgs e)
        {
            if (!initDone || syncingBpm) return;
            double ob = first != null ? first.Bpm : 0;
            if (ob <= 0) { UpdatePreview(); return; }
            SyncBpmFieldFromRate(true);
            UpdatePreview();
        }

        private void SyncBpmFieldFromRate(bool force = false)
        {
            double ob = first != null ? first.Bpm : 0;
            if (ob <= 0) { nudNewBpm.Enabled = false; return; }
            double nb = ob * (double)nudRate.Value;
            decimal v = (decimal)Math.Round(nb, 2, MidpointRounding.AwayFromZero);
            if (v < nudNewBpm.Minimum) v = nudNewBpm.Minimum;
            if (v > nudNewBpm.Maximum) v = nudNewBpm.Maximum;
            syncingBpm = true;
            try
            {
                if (force || nudNewBpm.Value != v) nudNewBpm.Value = v;
            }
            finally { syncingBpm = false; }
        }

        private void UpdatePreview()
        {
            double r = (double)nudRate.Value;
            double bpm = first != null ? first.Bpm : 0;
            lblBpmOld.Text = "BPM（原）：" + (bpm > 0 ? bpm.ToString("0.##", CultureInfo.InvariantCulture) : "?");
            chkPitch.Enabled = SpeedConverter.IsRateChanged(r);
            SpeedOptions o = CurrentOptions();
            string suffix = SpeedConverter.BuildSuffix(r, bpm, o);
            lblSuffix.Text = first != null ? ((first.Version ?? "") + suffix) : suffix;
            lblFile.Text = first != null ? (Path.GetFileNameWithoutExtension(first.FullPath ?? "") + suffix + ".osu") : "";
            btnOk.Enabled = SpeedConverter.IsRateChanged(r) || chkOdHp.Checked;
        }

        private void OkClick(object sender, EventArgs e)
        {
            double r = (double)nudRate.Value;
            if (!SpeedConverter.IsRateChanged(r) && !chkOdHp.Checked)
            {
                MessageBox.Show("倍速为 1.00 且未勾选 OD / HP 修改，无需生成新谱面。", "倍速谱面", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Options = CurrentOptions();
            DialogResult = DialogResult.OK;
            Close();
        }

        public static SpeedOptions Choose(IWin32Window owner, List<BeatmapInfo> maps)
        {
            using (SpeedDialog dlg = new SpeedDialog(maps))
            {
                if (dlg.ShowDialog(owner) == DialogResult.OK) return dlg.Options;
                return null;
            }
        }
    }
}
