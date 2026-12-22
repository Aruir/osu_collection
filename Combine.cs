using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace OsuFilterSync
{
    internal static class AudioTool
    {
        public static string FindFfmpeg()
        {
            return SpeedConverter.FindFfmpeg();
        }

        public static string Quote(string s)
        {
            return "\"" + (s ?? "").Replace("\"", "\\\"") + "\"";
        }

        public static string Fmt(double v, string fmt)
        {
            return v.ToString(fmt, CultureInfo.InvariantCulture);
        }

        /// <summary>用 ffmpeg 把音频解码成 1000Hz 单声道 s16le，按字节数估算时长（毫秒）。失败返回 -1。</summary>
        public static int DurationMs(string ffmpeg, string path, out string error)
        {
            error = "";
            string args = "-v error -i " + Quote(path) + " -vn -f s16le -ac 1 -ar 1000 -";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = ffmpeg;
                psi.Arguments = args;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardErrorEncoding = new UTF8Encoding(false);
                using (Process p = Process.Start(psi))
                {
                    if (p == null) { error = "无法启动 ffmpeg"; return -1; }
                    System.Threading.Tasks.Task<string> errTask = p.StandardError.ReadToEndAsync();
                    System.IO.MemoryStream outMs = new System.IO.MemoryStream();
                    System.Threading.Tasks.Task outTask = p.StandardOutput.BaseStream.CopyToAsync(outMs);
                    if (!p.WaitForExit(180000))
                    {
                        try { p.Kill(); } catch { }
                        error = "读取音频时长超时";
                        return -1;
                    }
                    try { outTask.Wait(5000); } catch { }
                    long bytes = outMs.Length;
                    if (p.ExitCode != 0)
                    {
                        string e2 = "";
                        try { e2 = errTask.Result ?? ""; } catch { }
                        e2 = e2.Trim();
                        if (e2.Length > 260) e2 = e2.Substring(0, 260);
                        error = "ffmpeg 退出码 " + p.ExitCode + (e2.Length > 0 ? "：" + e2 : "");
                        return -1;
                    }
                    if (bytes <= 0) { error = "音频为空或无法解码"; return -1; }
                    return (int)Math.Round(bytes / 2.0);
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return -1;
            }
        }

        /// <summary>运行 ffmpeg 参数串；失败时 error 带 stderr 摘要。</summary>
        public static bool RunArgs(string ffmpeg, string args, int timeoutMs, out string error)
        {
            error = "";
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
                    System.Threading.Tasks.Task<string> errTask = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        error = "ffmpeg 处理超时";
                        return false;
                    }
                    string err = "";
                    try { err = errTask.Result ?? ""; } catch { }
                    if (p.ExitCode != 0)
                    {
                        err = err.Trim();
                        if (err.Length > 300) err = err.Substring(0, 300);
                        error = "ffmpeg 退出码 " + p.ExitCode + (err.Length > 0 ? "：" + err : "");
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static bool MakeSilence(string ffmpeg, string dst, int durationMs, out string error)
        {
            double sec = Math.Max(0.05, durationMs / 1000.0);
            string args = "-y -hide_banner -loglevel error -f lavfi -i anullsrc=r=44100:cl=stereo -t " +
                          Fmt(sec, "0.###") + " -c:a libmp3lame -q:a 2 " + Quote(dst);
            return RunArgs(ffmpeg, args, 180000, out error);
        }
    }

    internal static class CombineUtil
    {
        public static string OneLine(string s)
        {
            return (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        }

        public static string SafeName(string s, string fallback)
        {
            if (s == null) return fallback;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch < 32 || ch == '\\' || ch == '/' || ch == ':' || ch == '*' || ch == '?' || ch == '"' || ch == '<' || ch == '>' || ch == '|')
                    sb.Append('_');
                else
                    sb.Append(ch);
            }
            string r = sb.ToString().Trim().TrimEnd('.');
            if (r.Length == 0) return fallback;
            if (r.Length > 80) r = r.Substring(0, 80).Trim();
            return r;
        }

        public static string UniqueFolder(string songsDir, string baseName)
        {
            string safe = SafeName(baseName, "pack");
            string dir = Path.Combine(songsDir, safe);
            int n = 2;
            while (Directory.Exists(Scanner.LongPath(dir)))
            {
                dir = Path.Combine(songsDir, safe + " (" + n.ToString(CultureInfo.InvariantCulture) + ")");
                n++;
            }
            return dir;
        }

        public static string[] ReadLines(string path, out bool bom)
        {
            byte[] raw = File.ReadAllBytes(Scanner.LongPath(path));
            bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            int off = bom ? 3 : 0;
            string text = Encoding.UTF8.GetString(raw, off, raw.Length - off);
            return Regex.Split(text, "\r\n|\n|\r");
        }

        public static string KeyVal(string line)
        {
            int c = line.IndexOf(':');
            return c < 0 ? "" : line.Substring(c + 1).Trim();
        }

        public static string GetSectionValue(string[] lines, string section, string key)
        {
            string sec = "";
            for (int i = 0; i < lines.Length; i++)
            {
                string t = lines[i].Trim();
                if (t.Length >= 2 && t[0] == '[' && t[t.Length - 1] == ']')
                {
                    sec = t.Substring(1, t.Length - 2);
                    continue;
                }
                if (sec == section && t.Length > 0 &&
                    t.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase))
                    return KeyVal(t);
            }
            return "";
        }

        public static bool IsMetaKey(string trimmed, string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                if (trimmed.StartsWith(keys[i] + ":", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public static List<string> SplitCsv(string line)
        {
            List<string> parts = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool q = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"') { q = !q; continue; }
                if (c == ',' && !q)
                {
                    parts.Add(cur.ToString());
                    cur.Length = 0;
                }
                else cur.Append(c);
            }
            parts.Add(cur.ToString());
            return parts;
        }

        public static string FindBackground(string[] lines)
        {
            string sec = "";
            for (int i = 0; i < lines.Length; i++)
            {
                string t = lines[i].Trim();
                if (t.Length >= 2 && t[0] == '[' && t[t.Length - 1] == ']')
                {
                    sec = t.Substring(1, t.Length - 2);
                    continue;
                }
                if (sec != "Events" || t.Length == 0 || t.StartsWith("//")) continue;
                List<string> f = SplitCsv(t);
                if (f.Count >= 3 && f[0].Trim() == "0" && f[1].Trim() == "0")
                {
                    string name = (f[2] ?? "").Trim().Trim('"');
                    if (name.Length > 0) return name;
                }
            }
            return null;
        }

        public static void CopyFile(string src, string dst)
        {
            using (FileStream fs = new FileStream(Scanner.LongPath(src), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (FileStream fd = new FileStream(Scanner.LongPath(dst), FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buf = new byte[81920];
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0) fd.Write(buf, 0, n);
            }
        }

        public static string DefaultPackVersion(BeatmapInfo bi)
        {
            if (bi == null) return "new";
            string cr = OneLine(bi.Creator);
            string ti = OneLine(string.IsNullOrEmpty(bi.Title) ? (bi.DisplayTitle ?? "") : bi.Title);
            string ve = OneLine(bi.Version);
            string s = cr + "_" + ti + "_" + ve;
            s = s.Trim('_');
            return s.Length > 0 ? s : "new";
        }
    }

    internal sealed class PackEntry
    {
        public BeatmapInfo Map;
        public string NewVersion;
    }

    internal sealed class PackOptions
    {
        public string PackName = "";
        public string Creator = "";
        public string Artist = "Various Artists";
        public string Tags = "";
        public List<PackEntry> Entries = new List<PackEntry>();
    }

    internal sealed class PackOutcome
    {
        public string Folder = "";
        public int Converted;
        public int Skipped;
        public int DeleteDurationMs;
        public List<string> CreatedFiles = new List<string>();
        public List<string> Errors = new List<string>();
    }

    internal static class PackBuilder
    {
        private static string DeleteOsuTemplate(string packName, string creator, string artist, string tags, long noteTime)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("osu file format v14");
            sb.AppendLine();
            sb.AppendLine("[General]");
            sb.AppendLine("AudioFilename: delete.mp3");
            sb.AppendLine("AudioLeadIn: 0");
            sb.AppendLine("PreviewTime: -1");
            sb.AppendLine("Countdown: 0");
            sb.AppendLine("SampleSet: Normal");
            sb.AppendLine("StackLeniency: 0.7");
            sb.AppendLine("Mode: 3");
            sb.AppendLine("LetterboxInBreaks: 0");
            sb.AppendLine("SpecialStyle: 0");
            sb.AppendLine("WidescreenStoryboard: 0");
            sb.AppendLine();
            sb.AppendLine("[Editor]");
            sb.AppendLine("DistanceSpacing: 1");
            sb.AppendLine("BeatDivisor: 4");
            sb.AppendLine("GridSize: 4");
            sb.AppendLine("TimelineZoom: 1");
            sb.AppendLine();
            sb.AppendLine("[Metadata]");
            sb.AppendLine("Title: " + packName);
            sb.AppendLine("TitleUnicode: " + packName);
            sb.AppendLine("Artist: " + artist);
            sb.AppendLine("ArtistUnicode: " + artist);
            sb.AppendLine("Creator: " + creator);
            sb.AppendLine("Version: delete");
            sb.AppendLine("Source:");
            sb.AppendLine("Tags: " + tags);
            sb.AppendLine("BeatmapID:0");
            sb.AppendLine("BeatmapSetID:-1");
            sb.AppendLine();
            sb.AppendLine("[Difficulty]");
            sb.AppendLine("HPDrainRate:8");
            sb.AppendLine("CircleSize:4");
            sb.AppendLine("OverallDifficulty:8");
            sb.AppendLine("ApproachRate:5");
            sb.AppendLine("SliderMultiplier:1.4");
            sb.AppendLine("SliderTickRate:1");
            sb.AppendLine();
            sb.AppendLine("[Events]");
            sb.AppendLine("//Background and Video events");
            sb.AppendLine();
            sb.AppendLine("[TimingPoints]");
            sb.AppendLine("0,500,4,1,0,100,1,0");
            sb.AppendLine();
            sb.AppendLine("[HitObjects]");
            sb.AppendLine("64,192," + noteTime.ToString(CultureInfo.InvariantCulture) + ",1,0,0:0:0:0:");
            return sb.ToString();
        }

        public static PackOutcome BuildPack(string osuDir, PackOptions opt, BackgroundWorker worker)
        {
            PackOutcome o = new PackOutcome();
            if (opt == null) { o.Errors.Add("选项为空"); return o; }
            string songsDir = Path.Combine(osuDir ?? "", "Songs");
            string ff = AudioTool.FindFfmpeg();
            if (ff == null)
            {
                o.Errors.Add("未找到 ffmpeg。生成 delete.mp3 需要 ffmpeg，请安装 ffmpeg 或设置环境变量 FFMPEG_PATH。");
                return o;
            }
            if (!Directory.Exists(Scanner.LongPath(songsDir)))
            {
                o.Errors.Add("找不到 Songs 目录：" + songsDir);
                return o;
            }
            List<PackEntry> entries = opt.Entries ?? new List<PackEntry>();
            if (entries.Count == 0) { o.Errors.Add("没有可打包的谱面"); return o; }
            string packName = CombineUtil.OneLine(opt.PackName);
            if (packName.Length == 0) packName = "pack";
            string creator = CombineUtil.OneLine(opt.Creator);
            if (creator.Length == 0) creator = "1";
            string artist = CombineUtil.OneLine(opt.Artist);
            if (artist.Length == 0) artist = "Various Artists";
            string tags = CombineUtil.OneLine(opt.Tags);

            string folder = CombineUtil.UniqueFolder(songsDir, packName);
            try { Directory.CreateDirectory(Scanner.LongPath(folder)); }
            catch (Exception ex) { o.Errors.Add("创建曲包文件夹失败：" + ex.Message); return o; }

            string[] metaKeys = new string[] { "Title", "TitleUnicode", "Artist", "ArtistUnicode", "Creator", "Version", "Tags", "BeatmapID", "BeatmapSetID" };
            int written = 0;
            List<int> durations = new List<int>();
            long lastReport = Stopwatch.GetTimestamp();
            for (int i = 0; i < entries.Count; i++)
            {
                PackEntry e = entries[i];
                try
                {
                    if (e == null || e.Map == null) throw new Exception("条目为空");
                    BeatmapInfo bi = e.Map;
                    if (string.IsNullOrEmpty(bi.FullPath) || !File.Exists(Scanner.LongPath(bi.FullPath)))
                        throw new Exception("找不到原始 .osu 文件");
                    bool bom;
                    string[] lines = CombineUtil.ReadLines(bi.FullPath, out bom);
                    string modeStr = CombineUtil.GetSectionValue(lines, "General", "Mode");
                    int modeInt;
                    if (!int.TryParse(modeStr, out modeInt) || modeInt != 3) throw new Exception("不是 osu!mania 谱面");
                    string audioRel = CombineUtil.GetSectionValue(lines, "General", "AudioFilename");
                    audioRel = (audioRel ?? "").Trim().Trim('"');
                    if (audioRel.Length == 0) throw new Exception("缺少 AudioFilename");
                    string dir = Path.GetDirectoryName(bi.FullPath) ?? "";
                    string audioPath = Path.IsPathRooted(audioRel) ? audioRel : Path.Combine(dir, audioRel);
                    if (!File.Exists(Scanner.LongPath(audioPath))) throw new Exception("找不到音频文件：" + audioRel);
                    string derr;
                    int dur = AudioTool.DurationMs(ff, audioPath, out derr);
                    if (dur <= 0) throw new Exception("读取音频时长失败" + (derr.Length > 0 ? "：" + derr : ""));

                    string audioExt = Path.GetExtension(audioRel).ToLowerInvariant();
                    if (audioExt.Length == 0) audioExt = ".mp3";
                    int n = written + 1;
                    string nStr = n.ToString(CultureInfo.InvariantCulture);
                    string newAudioName = nStr + audioExt;
                    CombineUtil.CopyFile(audioPath, Path.Combine(folder, newAudioName));

                    string bgName = null;
                    string bgRel = CombineUtil.FindBackground(lines);
                    if (!string.IsNullOrEmpty(bgRel))
                    {
                        string bgPath2 = Path.IsPathRooted(bgRel) ? bgRel : Path.Combine(dir, bgRel);
                        string bgExt = Path.GetExtension(bgRel).ToLowerInvariant();
                        if ((bgExt == ".jpg" || bgExt == ".jpeg" || bgExt == ".png" || bgExt == ".bmp" || bgExt == ".gif") &&
                            File.Exists(Scanner.LongPath(bgPath2)))
                        {
                            bgName = nStr + bgExt;
                            CombineUtil.CopyFile(bgPath2, Path.Combine(folder, bgName));
                        }
                    }

                    string ver = CombineUtil.OneLine(e.NewVersion);
                    if (ver.Length == 0) ver = CombineUtil.DefaultPackVersion(bi);

                    StringBuilder sb = new StringBuilder();
                    string sec = "";
                    bool audioWritten = false, metaWritten = false;
                    for (int li = 0; li < lines.Length; li++)
                    {
                        string raw = lines[li];
                        string t = raw.Trim();
                        if (t.Length >= 2 && t[0] == '[' && t[t.Length - 1] == ']')
                        {
                            sec = t.Substring(1, t.Length - 2);
                            sb.AppendLine(t);
                            if (sec == "General" && !audioWritten)
                            {
                                sb.AppendLine("AudioFilename: " + newAudioName);
                                audioWritten = true;
                            }
                            else if (sec == "Metadata" && !metaWritten)
                            {
                                sb.AppendLine("Title: " + packName);
                                sb.AppendLine("TitleUnicode: " + packName);
                                sb.AppendLine("Artist: " + artist);
                                sb.AppendLine("ArtistUnicode: " + artist);
                                sb.AppendLine("Creator: " + creator);
                                sb.AppendLine("Version: " + ver);
                                sb.AppendLine("Tags: " + tags);
                                sb.AppendLine("BeatmapID: 0");
                                sb.AppendLine("BeatmapSetID: -1");
                                metaWritten = true;
                            }
                            else if (sec == "Events")
                            {
                                if (bgName != null) sb.AppendLine("0,0,\"" + bgName + "\",0,0");
                            }
                            continue;
                        }
                        if (sec == "General" && t.StartsWith("AudioFilename:", StringComparison.OrdinalIgnoreCase)) continue;
                        if (sec == "Metadata" && CombineUtil.IsMetaKey(t, metaKeys)) continue;
                        if (sec == "Events") continue;
                        sb.AppendLine(raw);
                    }
                    string outOsu = Path.Combine(folder, nStr + ".osu");
                    File.WriteAllBytes(Scanner.LongPath(outOsu), new UTF8Encoding(false).GetBytes(sb.ToString()));
                    o.CreatedFiles.Add(outOsu);
                    durations.Add(dur);
                    written++;
                }
                catch (Exception ex)
                {
                    o.Skipped++;
                    if (o.Errors.Count < 20)
                        o.Errors.Add((e != null && e.Map != null ? (e.Map.DisplayTitle ?? "?") : "?") + " : " + ex.Message);
                }
                if (worker != null)
                {
                    long now = Stopwatch.GetTimestamp();
                    if (i == entries.Count - 1 || now - lastReport > Stopwatch.Frequency / 5)
                    {
                        lastReport = now;
                        int pct = entries.Count > 0 ? (int)((i + 1) * 100L / entries.Count) : 100;
                        if (pct > 100) pct = 100;
                        worker.ReportProgress(pct, "正在打包 " + (i + 1) + " / " + entries.Count + "：" + (e != null && e.Map != null ? (e.Map.DisplayTitle ?? "") : ""));
                    }
                }
            }

            if (written == 0)
            {
                try { Directory.Delete(Scanner.LongPath(folder), true); } catch { }
                if (o.Errors.Count == 0) o.Errors.Add("没有成功打包任何谱面");
                return o;
            }

            int maxDur = 0;
            for (int i = 0; i < durations.Count; i++) if (durations[i] > maxDur) maxDur = durations[i];
            int deleteMs = maxDur + 5000;
            if (deleteMs < 10000) deleteMs = 10000;
            string delMp3 = Path.Combine(folder, "delete.mp3");
            string err;
            if (!AudioTool.MakeSilence(ff, delMp3, deleteMs, out err))
            {
                o.Errors.Add("生成 delete.mp3 失败：" + err);
                o.Skipped += written;
                return o;
            }
            long noteTime = Math.Max(0, deleteMs - 500);
            string delOsu = Path.Combine(folder, "delete.osu");
            File.WriteAllBytes(Scanner.LongPath(delOsu), new UTF8Encoding(false).GetBytes(DeleteOsuTemplate(packName, creator, artist, tags, noteTime)));
            o.CreatedFiles.Add(delOsu);
            o.DeleteDurationMs = deleteMs;
            o.Converted = written;
            o.Folder = folder;
            return o;
        }
    }

    internal sealed class DanOptions
    {
        public string Title = "Dan";
        public string Version = "Dan";
        public string Creator = "";
        public string Artist = "Various Artists";
        public string Tags = "";
        public double RestSeconds = 5.0;
        public string RestAudioPath = "";
        public double FadeInSec = 0;
        public int FadeInPct = 0;
        public double FadeOutSec = 0;
        public int FadeOutPct = 0;
        public bool UnifyBpm = false;
        public double UnifiedBpm = 0;
        public string MultiBpmMode = "strict";
        public List<BeatmapInfo> Maps = new List<BeatmapInfo>();
        public List<string> StartTimes = new List<string>();
        public List<string> EndTimes = new List<string>();
    }

    /// <summary>osu! 编辑器时间戳（mm:ss:fff）解析与格式化。</summary>
    internal static class DanTime
    {
        public static bool TryParse(string text, out long ms)
        {
            ms = 0;
            if (text == null) return false;
            string t = text.Trim().Replace('：', ':');
            if (t.Length == 0) return false;
            string[] p = t.Split(':');
            if (p.Length != 2 && p.Length != 3) return false;
            long m, s = 0, f = 0;
            if (!long.TryParse(p[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out m)) return false;
            if (p.Length == 3)
            {
                if (!long.TryParse(p[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out s)) return false;
                string fs = p[2].Trim();
                if (fs.Length == 0 || fs.Length > 3) return false;
                if (!long.TryParse(fs, NumberStyles.Integer, CultureInfo.InvariantCulture, out f)) return false;
                if (fs.Length == 1) f *= 100;
                else if (fs.Length == 2) f *= 10;
            }
            else
            {
                if (!long.TryParse(p[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out s)) return false;
            }
            if (m < 0 || s < 0 || s > 59) return false;
            ms = (m * 60 + s) * 1000 + f;
            return true;
        }

        public static string Format(long ms)
        {
            if (ms < 0) ms = 0;
            long m = ms / 60000;
            long s = (ms / 1000) % 60;
            long f = ms % 1000;
            return m.ToString("00", CultureInfo.InvariantCulture) + ":" +
                   s.ToString("00", CultureInfo.InvariantCulture) + ":" +
                   f.ToString("000", CultureInfo.InvariantCulture);
        }
    }

    internal sealed class DanOutcome
    {
        public string Folder = "";
        public string CreatedFile = "";
        public int Merged;
        public int Skipped;
        public double BaseBpm;
        public double TotalMs;
        public double FadeInSec;
        public int FadeInPct;
        public double FadeOutSec;
        public int FadeOutPct;
        public bool Unified;
        public double UnifiedBpm;
        public string MultiBpmMode = "";
        public List<string> CreatedFiles = new List<string>();
        public List<string> Errors = new List<string>();
    }

    internal static class DanBuilder
    {
        private sealed class Src
        {
            public BeatmapInfo Map;
            public string AudioPath = "";
            public int DurationMs;
            public List<string[]> Reds = new List<string[]>();
            public List<string> Hits = new List<string>();
            public double Hp = 8, Cs = 4, Od = 8, Ar = 5;
            public long ClipStartMs;
            public long ClipEndMs = -1;
        }

        private sealed class TLine
        {
            public long Time;
            public int Red;
            public string Text = "";
        }

        private static Src LoadSource(BeatmapInfo bi, string ff, out string error)
        {
            error = "";
            if (bi == null) { error = "条目为空"; return null; }
            if (string.IsNullOrEmpty(bi.FullPath) || !File.Exists(Scanner.LongPath(bi.FullPath)))
            {
                error = "找不到 .osu 文件";
                return null;
            }
            bool bom;
            string[] lines = CombineUtil.ReadLines(bi.FullPath, out bom);
            string sec = "";
            string audioRel = "";
            int mode = -1;
            double hp = 8, cs = 4, od = 8, ar = 5;
            List<string[]> reds = new List<string[]>();
            List<string> hco = new List<string>();
            for (int li = 0; li < lines.Length; li++)
            {
                string raw = lines[li];
                string t = raw.Trim();
                if (t.Length >= 2 && t[0] == '[' && t[t.Length - 1] == ']')
                {
                    sec = t.Substring(1, t.Length - 2);
                    continue;
                }
                if (sec == "General")
                {
                    if (t.StartsWith("Mode:", StringComparison.OrdinalIgnoreCase)) int.TryParse(CombineUtil.KeyVal(t), out mode);
                    else if (t.StartsWith("AudioFilename:", StringComparison.OrdinalIgnoreCase)) audioRel = CombineUtil.KeyVal(t);
                }
                else if (sec == "Difficulty" && t.Length > 0)
                {
                    int c = t.IndexOf(':');
                    if (c <= 0) continue;
                    string k = t.Substring(0, c).Trim();
                    double d;
                    if (!double.TryParse(t.Substring(c + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) continue;
                    if (k == "HPDrainRate") hp = d;
                    else if (k == "CircleSize") cs = d;
                    else if (k == "OverallDifficulty") od = d;
                    else if (k == "ApproachRate") ar = d;
                }
                else if (sec == "TimingPoints" && t.Length > 0 && t[0] != '/')
                {
                    string[] f = t.Split(',');
                    if (f.Length < 2) continue;
                    double tm, bl;
                    if (!double.TryParse(f[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tm)) continue;
                    if (!double.TryParse(f[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out bl)) continue;
                    int unin = 1;
                    if (f.Length >= 7) int.TryParse(f[6].Trim(), out unin);
                    if (unin != 0 && bl > 0)
                    {
                        string[] nf = new string[8];
                        nf[0] = f[0].Trim();
                        nf[1] = f[1].Trim();
                        nf[2] = f.Length > 2 ? f[2].Trim() : "4";
                        nf[3] = f.Length > 3 ? f[3].Trim() : "1";
                        nf[4] = f.Length > 4 ? f[4].Trim() : "0";
                        nf[5] = f.Length > 5 ? f[5].Trim() : "100";
                        nf[6] = "1";
                        nf[7] = f.Length > 7 ? f[7].Trim() : "0";
                        reds.Add(nf);
                    }
                }
                else if (sec == "HitObjects" && t.Length > 0 && t[0] != '/')
                {
                    hco.Add(raw);
                }
            }
            if (mode != 3) { error = "不是 osu!mania 谱面"; return null; }
            audioRel = (audioRel ?? "").Trim().Trim('"');
            if (audioRel.Length == 0) { error = "缺少 AudioFilename"; return null; }
            string dir = Path.GetDirectoryName(bi.FullPath) ?? "";
            string audioPath = Path.IsPathRooted(audioRel) ? audioRel : Path.Combine(dir, audioRel);
            if (!File.Exists(Scanner.LongPath(audioPath))) { error = "找不到音频文件：" + audioRel; return null; }
            string derr;
            int dur = AudioTool.DurationMs(ff, audioPath, out derr);
            if (dur <= 0) { error = "读取音频时长失败" + (derr.Length > 0 ? "：" + derr : ""); return null; }
            reds.Sort(delegate(string[] a, string[] b)
            {
                double ta, tb;
                double.TryParse(a[0], NumberStyles.Float, CultureInfo.InvariantCulture, out ta);
                double.TryParse(b[0], NumberStyles.Float, CultureInfo.InvariantCulture, out tb);
                return ta.CompareTo(tb);
            });
            if (reds.Count == 0)
                reds.Add(new string[] { "0", "500", "4", "1", "0", "100", "1", "0" });
            Src s = new Src();
            s.Map = bi;
            s.AudioPath = audioPath;
            s.DurationMs = dur;
            s.Reds = reds;
            s.Hits = hco;
            s.Hp = hp; s.Cs = cs; s.Od = od; s.Ar = ar;
            return s;
        }

        // 按起止时间裁剪源谱面：重写红线/Note 时间轴，并生成裁剪后的音频 wav。
        private static bool ApplyClip(string ff, string tmpDir, Src s, int index, out string error)
        {
            error = "";
            long st = s.ClipStartMs;
            long en = s.ClipEndMs;
            if (en <= st) { error = "起止时间无效"; return false; }
            string wav = Path.Combine(tmpDir, "clip" + index.ToString(CultureInfo.InvariantCulture) + ".wav");
            string args = "-y -hide_banner -loglevel error -ss " + AudioTool.Fmt(st / 1000.0, "0.###") +
                          " -t " + AudioTool.Fmt((en - st) / 1000.0, "0.###") +
                          " -i " + AudioTool.Quote(s.AudioPath) +
                          " -vn -ac 2 -ar 44100 -c:a pcm_s16le " + AudioTool.Quote(wav);
            string ferr;
            if (!AudioTool.RunArgs(ff, args, 600000, out ferr))
            {
                error = "裁剪音频失败" + (ferr.Length > 0 ? "：" + ferr : "");
                return false;
            }
            int ms = AudioTool.DurationMs(ff, wav, out ferr);
            if (ms <= 0)
            {
                error = "读取裁剪音频时长失败" + (ferr.Length > 0 ? "：" + ferr : "");
                return false;
            }
            ClipContents(s, st, en);
            s.AudioPath = wav;
            s.DurationMs = ms;
            return true;
        }

        private static void ClipContents(Src s, long st, long en)
        {
            List<string[]> nr = new List<string[]>();
            string[] pre = null;
            for (int i = 0; i < s.Reds.Count; i++)
            {
                double tm;
                if (!double.TryParse(s.Reds[i][0], NumberStyles.Float, CultureInfo.InvariantCulture, out tm)) continue;
                if (tm <= st) pre = s.Reds[i];
                else if (tm < en)
                {
                    string[] c = (string[])s.Reds[i].Clone();
                    c[0] = AudioTool.Fmt(tm - st, "0.###");
                    nr.Add(c);
                }
            }
            if (pre != null)
            {
                string[] c = (string[])pre.Clone();
                c[0] = "0";
                nr.Insert(0, c);
            }
            if (nr.Count == 0)
                nr.Add(new string[] { "0", "500", "4", "1", "0", "100", "1", "0" });
            s.Reds = nr;

            List<string> nh = new List<string>();
            for (int k = 0; k < s.Hits.Count; k++)
            {
                string[] f = s.Hits[k].Split(',');
                if (f.Length < 5) continue;
                double tmd;
                int type;
                if (!double.TryParse(f[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tmd)) continue;
                if (!int.TryParse(f[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out type)) continue;
                long nt = (long)Math.Round(tmd, MidpointRounding.AwayFromZero);
                bool longObj = (type & 128) != 0 || (type & 8) != 0;
                if (longObj && f.Length >= 6)
                {
                    int ci = f[5].IndexOf(':');
                    string endStr = ci >= 0 ? f[5].Substring(0, ci) : f[5];
                    double endMs;
                    if (double.TryParse(endStr.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out endMs))
                    {
                        long ne = (long)Math.Round(endMs, MidpointRounding.AwayFromZero);
                        long a = Math.Max(nt, st);
                        long b = Math.Min(ne, en);
                        if (nt >= en || ne <= st || b <= a) continue;
                        f[2] = (a - st).ToString(CultureInfo.InvariantCulture);
                        f[5] = (b - st).ToString(CultureInfo.InvariantCulture) + (ci >= 0 ? f[5].Substring(ci) : "");
                        nh.Add(string.Join(",", f));
                        continue;
                    }
                }
                if (nt < st || nt >= en) continue;
                f[2] = (nt - st).ToString(CultureInfo.InvariantCulture);
                nh.Add(string.Join(",", f));
            }
            s.Hits = nh;
        }

        private static string BuildOsu(DanOptions opt, List<Src> srcs, List<TLine> tls, List<string> hits, double totalMs)
        {
            string title = CombineUtil.OneLine(opt.Title); if (title.Length == 0) title = "Dan";
            string version = CombineUtil.OneLine(opt.Version); if (version.Length == 0) version = "Dan";
            string creator = CombineUtil.OneLine(opt.Creator); if (creator.Length == 0) creator = "1";
            string artist = CombineUtil.OneLine(opt.Artist); if (artist.Length == 0) artist = "Various Artists";
            string tags = CombineUtil.OneLine(opt.Tags);
            Src first = srcs[0];
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("osu file format v14");
            sb.AppendLine();
            sb.AppendLine("[General]");
            sb.AppendLine("AudioFilename: audio.mp3");
            sb.AppendLine("AudioLeadIn: 0");
            sb.AppendLine("PreviewTime: -1");
            sb.AppendLine("Countdown: 0");
            sb.AppendLine("SampleSet: Normal");
            sb.AppendLine("StackLeniency: 0.7");
            sb.AppendLine("Mode: 3");
            sb.AppendLine("LetterboxInBreaks: 0");
            sb.AppendLine("SpecialStyle: 0");
            sb.AppendLine("WidescreenStoryboard: 0");
            sb.AppendLine();
            sb.AppendLine("[Editor]");
            sb.AppendLine("DistanceSpacing: 1");
            sb.AppendLine("BeatDivisor: 4");
            sb.AppendLine("GridSize: 4");
            sb.AppendLine("TimelineZoom: 1");
            sb.AppendLine();
            sb.AppendLine("[Metadata]");
            sb.AppendLine("Title:" + title);
            sb.AppendLine("TitleUnicode:" + title);
            sb.AppendLine("Artist:" + artist);
            sb.AppendLine("ArtistUnicode:" + artist);
            sb.AppendLine("Creator:" + creator);
            sb.AppendLine("Version:" + version);
            sb.AppendLine("Source:");
            sb.AppendLine("Tags:" + tags);
            sb.AppendLine("BeatmapID:0");
            sb.AppendLine("BeatmapSetID:-1");
            sb.AppendLine();
            sb.AppendLine("[Difficulty]");
            sb.AppendLine("HPDrainRate:" + AudioTool.Fmt(first.Hp, "0.##"));
            sb.AppendLine("CircleSize:" + AudioTool.Fmt(first.Cs, "0.##"));
            sb.AppendLine("OverallDifficulty:" + AudioTool.Fmt(first.Od, "0.##"));
            sb.AppendLine("ApproachRate:" + AudioTool.Fmt(first.Ar, "0.##"));
            sb.AppendLine("SliderMultiplier:1.4");
            sb.AppendLine("SliderTickRate:1");
            sb.AppendLine();
            sb.AppendLine("[Events]");
            sb.AppendLine("//Background and Video events");
            sb.AppendLine();
            sb.AppendLine("[TimingPoints]");
            for (int i = 0; i < tls.Count; i++) sb.AppendLine(tls[i].Text);
            sb.AppendLine();
            sb.AppendLine("[HitObjects]");
            for (int i = 0; i < hits.Count; i++) sb.AppendLine(hits[i]);
            return sb.ToString();
        }

        public static DanOutcome Build(string osuDir, DanOptions opt, BackgroundWorker worker)
        {
            DanOutcome o = new DanOutcome();
            if (opt == null) { o.Errors.Add("选项为空"); return o; }
            string songsDir = Path.Combine(osuDir ?? "", "Songs");
            if (!Directory.Exists(Scanner.LongPath(songsDir)))
            {
                o.Errors.Add("找不到 Songs 目录：" + songsDir);
                return o;
            }
            string ff = AudioTool.FindFfmpeg();
            if (ff == null)
            {
                o.Errors.Add("未找到 ffmpeg。合成段位需要 ffmpeg 拼接音频，请安装 ffmpeg 或设置环境变量 FFMPEG_PATH。");
                return o;
            }
            string title = CombineUtil.OneLine(opt.Title); if (title.Length == 0) title = "Dan";
            string version = CombineUtil.OneLine(opt.Version); if (version.Length == 0) version = "Dan";
            string creator = CombineUtil.OneLine(opt.Creator); if (creator.Length == 0) creator = "1";
            string tags = CombineUtil.OneLine(opt.Tags);
            double restSec = opt.RestSeconds;
            if (restSec < 0) restSec = 0;
            string restPath = (opt.RestAudioPath ?? "").Trim();
            int restMs = -1;
            string err;
            if (restPath.Length > 0)
            {
                if (!File.Exists(Scanner.LongPath(restPath)))
                {
                    o.Errors.Add("自定义休息音频不存在：" + restPath);
                    return o;
                }
                restMs = AudioTool.DurationMs(ff, restPath, out err);
                if (restMs <= 0)
                {
                    o.Errors.Add("无法读取自定义休息音频时长" + (err.Length > 0 ? "：" + err : ""));
                    return o;
                }
            }
            if (restMs < 0) restMs = (int)Math.Round(restSec * 1000.0);

            List<BeatmapInfo> maps = opt.Maps ?? new List<BeatmapInfo>();
            List<Src> srcs = new List<Src>();
            long lastReport = Stopwatch.GetTimestamp();
            for (int i = 0; i < maps.Count; i++)
            {
                try
                {
                    string lerr;
                    Src s = LoadSource(maps[i], ff, out lerr);
                    if (s == null)
                    {
                        o.Skipped++;
                        if (o.Errors.Count < 20)
                            o.Errors.Add((maps[i] != null ? (maps[i].DisplayTitle ?? "?") : "?") + " : " + lerr);
                    }
                    else
                    {
                        long cs = 0, ce = -1;
                        string st = (opt.StartTimes != null && i < opt.StartTimes.Count) ? (opt.StartTimes[i] ?? "").Trim() : "";
                        string en = (opt.EndTimes != null && i < opt.EndTimes.Count) ? (opt.EndTimes[i] ?? "").Trim() : "";
                        string terr = "";
                        if (st.Length > 0 && !DanTime.TryParse(st, out cs)) terr = "起始时间格式无效（例 00:11:635）";
                        else if (en.Length > 0 && !DanTime.TryParse(en, out ce)) terr = "结束时间格式无效（例 03:32:951）";
                        else
                        {
                            if (ce < 0) ce = s.DurationMs;
                            if (cs < 0 || ce > s.DurationMs || cs >= ce)
                                terr = "起止时间无效（起始 " + DanTime.Format(Math.Max(0, cs)) + "，结束 " + DanTime.Format(Math.Max(0, ce)) +
                                       "，音频时长 " + DanTime.Format(s.DurationMs) + "；需满足 0 ≤ 起始 < 结束 ≤ 音频时长）";
                        }
                        if (terr.Length > 0)
                        {
                            o.Skipped++;
                            if (o.Errors.Count < 20)
                                o.Errors.Add((maps[i] != null ? (maps[i].DisplayTitle ?? "?") : "?") + " : " + terr);
                        }
                        else
                        {
                            s.ClipStartMs = cs;
                            s.ClipEndMs = ce;
                            srcs.Add(s);
                        }
                    }
                }
                catch (Exception ex)
                {
                    o.Skipped++;
                    if (o.Errors.Count < 20)
                        o.Errors.Add((maps[i] != null ? (maps[i].DisplayTitle ?? "?") : "?") + " : " + ex.Message);
                }
                Report(worker, ref lastReport, i, maps.Count, "正在读取谱面 " + (i + 1) + " / " + maps.Count + "：" + (maps[i] != null ? (maps[i].DisplayTitle ?? "") : ""));
            }
            if (srcs.Count < 2)
            {
                o.Errors.Add("至少需要 2 个可合并的谱面（有效 [" + srcs.Count + "] 个）。");
                return o;
            }
            int keys = (int)Math.Round(srcs[0].Cs, MidpointRounding.AwayFromZero);
            for (int i = 1; i < srcs.Count; i++)
            {
                if ((int)Math.Round(srcs[i].Cs, MidpointRounding.AwayFromZero) != keys)
                {
                    o.Errors.Add("所选谱面的键数不一致（CircleSize/Keys 不同），无法合成到同一个难度。");
                    return o;
                }
            }
            bool unify = opt.UnifyBpm;
            bool anyClip = false;
            for (int i = 0; i < srcs.Count; i++)
            {
                if (srcs[i].ClipEndMs >= 0 && (srcs[i].ClipStartMs > 0 || srcs[i].ClipEndMs < srcs[i].DurationMs)) anyClip = true;
            }
            string tmpDir = null;
            if (unify || anyClip)
            {
                string[] roots = new string[] { AppDomain.CurrentDomain.BaseDirectory, Path.GetTempPath(), Environment.CurrentDirectory };
                for (int k = 0; k < roots.Length; k++)
                {
                    try
                    {
                        string d = Path.Combine(roots[k], "tmp_dan_" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(d);
                        tmpDir = d;
                        break;
                    }
                    catch { }
                }
                if (tmpDir == null) { o.Errors.Add("创建临时目录失败：没有可写目录。"); return o; }
            }
            if (anyClip)
            {
                List<Src> kept = new List<Src>();
                for (int i = 0; i < srcs.Count; i++)
                {
                    Src s = srcs[i];
                    if (s.ClipEndMs < 0 || (s.ClipStartMs <= 0 && s.ClipEndMs >= s.DurationMs)) { kept.Add(s); continue; }
                    Report(worker, ref lastReport, i, srcs.Count, "正在裁剪谱面 " + (i + 1) + " / " + srcs.Count + "：" + (s.Map != null ? (s.Map.DisplayTitle ?? "") : ""));
                    string cerr;
                    if (!ApplyClip(ff, tmpDir, s, i, out cerr))
                    {
                        o.Skipped++;
                        if (o.Errors.Count < 20)
                            o.Errors.Add((s.Map != null ? (s.Map.DisplayTitle ?? "?") : "?") + " : " + cerr);
                        continue;
                    }
                    kept.Add(s);
                }
                srcs = kept;
                if (srcs.Count < 2)
                {
                    o.Errors.Add("至少需要 2 个可合并的谱面（有效 [" + srcs.Count + "] 个）。");
                    return o;
                }
            }
            string mode = (opt.MultiBpmMode ?? "strict").Trim().ToLowerInvariant();
            if (mode != "strict" && mode != "proportional" && mode != "relabel") mode = "strict";
            double unified = opt.UnifiedBpm;
            double baseBpm = 0;
            if (unify)
            {
                if (unified <= 0)
                {
                    for (int i = 0; i < srcs.Count; i++)
                    {
                        double fb = FirstBpmOfReds(srcs[i].Reds);
                        if (fb > unified) unified = fb;
                    }
                }
                if (unified <= 0) unified = 120.0;
                if (unified < 20) unified = 20;
                if (unified > 600) unified = 600;
                baseBpm = unified;
                o.Unified = true;
                o.UnifiedBpm = unified;
                o.MultiBpmMode = mode;
            }
            else
            {
                mode = "none";
                for (int i = 0; i < srcs.Count; i++)
                {
                    for (int j = 0; j < srcs[i].Reds.Count; j++)
                    {
                        double bpm;
                        if (TryRedBpm(srcs[i].Reds[j], out bpm) && bpm > baseBpm) baseBpm = bpm;
                    }
                }
                if (baseBpm <= 0) baseBpm = 120.0;
                o.MultiBpmMode = "none";
            }
            o.BaseBpm = baseBpm;

            try
            {
                List<DanPlan> plans = new List<DanPlan>();
                for (int i = 0; i < srcs.Count; i++)
                {
                    Src s = srcs[i];
                    Report(worker, ref lastReport, i, srcs.Count, "正在处理谱面 " + (i + 1) + " / " + srcs.Count + "：" + (s.Map != null ? (s.Map.DisplayTitle ?? "") : ""));
                    DanPlan p = new DanPlan();
                    p.Src = s;
                    p.FirstBpm = FirstBpmOfReds(s.Reds);
                    p.UseUnified = unify;
                    p.Unified = unify ? baseBpm : 0;
                    if (!unify)
                    {
                        p.Rate0 = 1.0;
                        p.AudioForConcat = s.AudioPath;
                        p.AudioMs = s.DurationMs;
                        p.SStart.Add(0); p.SRate.Add(1.0); p.SBase.Add(0);
                        plans.Add(p);
                        continue;
                    }
                    string wavPath = Path.Combine(tmpDir, "seg" + i.ToString(CultureInfo.InvariantCulture) + ".wav");
                    bool processed = false;
                    string procErr = "";
                    if (mode == "strict")
                    {
                        List<double> starts = new List<double>();
                        List<double> bpms = new List<double>();
                        starts.Add(0); bpms.Add(p.FirstBpm);
                        for (int j = 1; j < s.Reds.Count; j++)
                        {
                            double tm, bpm;
                            if (!double.TryParse(s.Reds[j][0], NumberStyles.Float, CultureInfo.InvariantCulture, out tm)) continue;
                            if (!TryRedBpm(s.Reds[j], out bpm)) continue;
                            if (tm <= 0 || tm >= s.DurationMs) continue;
                            if (Math.Abs(bpm - bpms[bpms.Count - 1]) < 1e-9) continue;
                            starts.Add(tm); bpms.Add(bpm);
                        }
                        List<double> rates = new List<double>();
                        double cum = 0;
                        for (int k = 0; k < starts.Count; k++)
                        {
                            double end = (k + 1 < starts.Count ? starts[k + 1] : s.DurationMs);
                            double rate = baseBpm / bpms[k];
                            if (rate < 0.05) rate = 0.05;
                            if (rate > 20.0) rate = 20.0;
                            rates.Add(rate);
                            p.SStart.Add(starts[k]); p.SRate.Add(rate); p.SBase.Add(cum);
                            cum += (end - starts[k]) / rate;
                        }
                        if (starts.Count == 1 && Math.Abs(rates[0] - 1.0) < 1e-6)
                        {
                            processed = true;
                            p.Rate0 = 1.0;
                            p.RelabelBpm = true;
                            p.AudioForConcat = s.AudioPath;
                            p.AudioMs = s.DurationMs;
                        }
                        else
                        {
                            string rerr;
                            if (RenderSegmentWav(ff, s.AudioPath, starts, rates, s.DurationMs, wavPath, out rerr))
                            {
                                int ms = AudioTool.DurationMs(ff, wavPath, out rerr);
                                if (ms > 0)
                                {
                                    processed = true;
                                    p.AudioForConcat = wavPath;
                                    p.AudioMs = ms;
                                    p.RelabelBpm = true;
                                }
                                else procErr = "分段音频时长读取失败：" + rerr;
                            }
                            else procErr = rerr;
                        }
                    }
                    if (!processed && mode != "strict")
                    {
                        double rate = baseBpm / p.FirstBpm;
                        if (rate < 0.05) rate = 0.05;
                        if (rate > 20.0) rate = 20.0;
                        p.Rate0 = rate;
                        p.RelabelBpm = (mode == "relabel");
                        p.SStart.Add(0); p.SRate.Add(rate); p.SBase.Add(0);
                        if (Math.Abs(rate - 1.0) < 1e-6)
                        {
                            processed = true;
                            p.AudioForConcat = s.AudioPath;
                            p.AudioMs = s.DurationMs;
                        }
                        else
                        {
                            string rerr;
                            if (RenderSegmentWav(ff, s.AudioPath, new List<double> { 0 }, new List<double> { rate }, s.DurationMs, wavPath, out rerr))
                            {
                                int ms = AudioTool.DurationMs(ff, wavPath, out rerr);
                                if (ms > 0)
                                {
                                    processed = true;
                                    p.AudioForConcat = wavPath;
                                    p.AudioMs = ms;
                                }
                                else procErr = "变速音频时长读取失败：" + rerr;
                            }
                            else procErr = rerr;
                        }
                    }
                    if (!processed && mode == "strict")
                    {
                        if (o.Errors.Count < 20)
                            o.Errors.Add("提示：" + (s.Map != null ? (s.Map.DisplayTitle ?? "?") : "?") + " 分段变速失败，已回退为第一段 BPM 等比缩放" + (procErr.Length > 0 ? "：" + procErr : ""));
                        double rate = baseBpm / p.FirstBpm;
                        if (rate < 0.05) rate = 0.05;
                        if (rate > 20.0) rate = 20.0;
                        p.SStart.Clear(); p.SRate.Clear(); p.SBase.Clear();
                        p.SStart.Add(0); p.SRate.Add(rate); p.SBase.Add(0);
                        p.Rate0 = rate;
                        p.RelabelBpm = false;
                        string rerr;
                        if (Math.Abs(rate - 1.0) < 1e-6)
                        {
                            processed = true;
                            p.AudioForConcat = s.AudioPath;
                            p.AudioMs = s.DurationMs;
                        }
                        else if (RenderSegmentWav(ff, s.AudioPath, new List<double> { 0 }, new List<double> { rate }, s.DurationMs, wavPath, out rerr))
                        {
                            int ms = AudioTool.DurationMs(ff, wavPath, out rerr);
                            if (ms > 0)
                            {
                                processed = true;
                                p.AudioForConcat = wavPath;
                                p.AudioMs = ms;
                            }
                            else procErr = "变速音频时长读取失败：" + rerr;
                        }
                        else procErr = rerr;
                    }
                    if (!processed)
                    {
                        o.Skipped++;
                        if (o.Errors.Count < 20)
                            o.Errors.Add((s.Map != null ? (s.Map.DisplayTitle ?? "?") : "?") + " : 谱面音频变速失败" + (procErr.Length > 0 ? "：" + procErr : ""));
                        continue;
                    }
                    plans.Add(p);
                }
                if (plans.Count < 2)
                {
                    o.Errors.Add("至少需要 2 个可合并的谱面（有效 [" + plans.Count + "] 个）。");
                    return o;
                }

                // 偏移：按变速后实际音频时长计算（每段之间插入 restMs）
                List<long> offs = new List<long>();
                long total = 0;
                for (int i = 0; i < plans.Count; i++)
                {
                    offs.Add(total);
                    total += plans[i].AudioMs;
                    if (i < plans.Count - 1) total += restMs;
                }
                o.TotalMs = total;

                // TimingPoints：红线按偏移 + 变速映射平移；自动补绿线（SV 保证流速一致）
                List<TLine> tls = new List<TLine>();
                for (int i = 0; i < plans.Count; i++)
                {
                    DanPlan p = plans[i];
                    Src s = p.Src;
                    for (int j = 0; j < s.Reds.Count; j++)
                    {
                        string[] red = s.Reds[j];
                        double tm, bl;
                        if (!double.TryParse(red[0], NumberStyles.Float, CultureInfo.InvariantCulture, out tm)) continue;
                        if (!double.TryParse(red[1], NumberStyles.Float, CultureInfo.InvariantCulture, out bl) || bl <= 0) continue;
                        double origBpm = 60000.0 / bl;
                        double newBpm;
                        if (!p.UseUnified) newBpm = origBpm;
                        else if (p.RelabelBpm) newBpm = p.Unified;
                        else newBpm = origBpm * p.Rate0;
                        if (newBpm <= 0) newBpm = 120;
                        double sv;
                        if (p.UseUnified) sv = p.Unified / newBpm; else sv = baseBpm / newBpm;
                        if (sv <= 0) sv = 1;
                        double newBl = p.UseUnified ? 60000.0 / newBpm : bl;
                        if (newBl <= 0) newBl = 60000.0 / newBpm;
                        double gbl = -100.0 / sv;
                        long nt = (long)Math.Round(offs[i] + p.ScaleTime(tm), MidpointRounding.AwayFromZero);
                        string redText = nt.ToString(CultureInfo.InvariantCulture) + "," + AudioTool.Fmt(newBl, "0.##########") + "," + red[2] + "," + red[3] + "," + red[4] + "," + red[5] + ",1," + red[7];
                        string greenText = nt.ToString(CultureInfo.InvariantCulture) + "," + AudioTool.Fmt(gbl, "0.##########") + "," + red[2] + "," + red[3] + "," + red[4] + "," + red[5] + ",0," + red[7];
                        TLine tr = new TLine(); tr.Time = nt; tr.Red = 1; tr.Text = redText; tls.Add(tr);
                        TLine tg = new TLine(); tg.Time = nt; tg.Red = 0; tg.Text = greenText; tls.Add(tg);
                    }
                }
                tls.Sort(delegate(TLine a, TLine b)
                {
                    int c = a.Time.CompareTo(b.Time);
                    if (c != 0) return c;
                    return b.Red.CompareTo(a.Red);
                });

                List<string> hits = new List<string>();
                for (int i = 0; i < plans.Count; i++)
                {
                    DanPlan p = plans[i];
                    Src s = p.Src;
                    for (int k = 0; k < s.Hits.Count; k++)
                    {
                        string[] f = s.Hits[k].Split(',');
                        if (f.Length < 5) continue;
                        double tm;
                        int type;
                        if (!double.TryParse(f[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out tm)) continue;
                        if (!int.TryParse(f[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out type)) continue;
                        long nt = (long)Math.Round(offs[i] + p.ScaleTime(tm), MidpointRounding.AwayFromZero);
                        f[2] = nt.ToString(CultureInfo.InvariantCulture);
                        if (((type & 128) != 0 || (type & 8) != 0) && f.Length >= 6)
                        {
                            string rest = f[5];
                            int ci = rest.IndexOf(':');
                            string endStr = ci >= 0 ? rest.Substring(0, ci) : rest;
                            double endMs;
                            if (double.TryParse(endStr.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out endMs))
                            {
                                long nend = (long)Math.Round(offs[i] + p.ScaleTime(endMs), MidpointRounding.AwayFromZero);
                                f[5] = nend.ToString(CultureInfo.InvariantCulture) + (ci >= 0 ? rest.Substring(ci) : "");
                            }
                        }
                        hits.Add(string.Join(",", f));
                    }
                }

                string folder = CombineUtil.UniqueFolder(songsDir, title);
                try { Directory.CreateDirectory(Scanner.LongPath(folder)); }
                catch (Exception ex) { o.Errors.Add("创建文件夹失败：" + ex.Message); return o; }

                // 拼接音频：先对每个谱面音频（不含休息音频）应用渐入/渐出，再与休息段拼接成整段
                try
                {
                    StringBuilder inputs = new StringBuilder();
                    int idx = 0;
                    List<bool> mapAudio = new List<bool>();
                    List<double> inputDur = new List<double>();
                    for (int i = 0; i < plans.Count; i++)
                    {
                        inputs.Append(" -i ").Append(AudioTool.Quote(plans[i].AudioForConcat));
                        idx++;
                        mapAudio.Add(true);
                        inputDur.Add(Math.Max(0.001, plans[i].AudioMs / 1000.0));
                        if (i < plans.Count - 1)
                        {
                            if (restPath.Length > 0) inputs.Append(" -i ").Append(AudioTool.Quote(restPath));
                            else inputs.Append(" -f lavfi -t ").Append(AudioTool.Fmt(restMs / 1000.0, "0.###")).Append(" -i anullsrc=r=44100:cl=stereo");
                            idx++;
                            mapAudio.Add(false);
                            inputDur.Add(Math.Max(0.001, restMs / 1000.0));
                        }
                    }
                    double fadeInD = opt.FadeInSec;
                    if (fadeInD < 0) fadeInD = 0;
                    if (fadeInD < 0.001) fadeInD = 0;
                    double fadeOutD = opt.FadeOutSec;
                    if (fadeOutD < 0) fadeOutD = 0;
                    if (fadeOutD < 0.001) fadeOutD = 0;
                    int fadeInP = opt.FadeInPct;
                    if (fadeInP < 0) fadeInP = 0; if (fadeInP > 100) fadeInP = 100;
                    int fadeOutP = opt.FadeOutPct;
                    if (fadeOutP < 0) fadeOutP = 0; if (fadeOutP > 100) fadeOutP = 100;
                    o.FadeInSec = fadeInD; o.FadeInPct = fadeInP;
                    o.FadeOutSec = fadeOutD; o.FadeOutPct = fadeOutP;

                    StringBuilder filt = new StringBuilder();
                    for (int k = 0; k < idx; k++)
                    {
                        filt.Append("[").Append(k).Append(":a]aresample=44100,aformat=sample_fmts=fltp:sample_rates=44100:channel_layouts=stereo[s").Append(k).Append("];");
                    }
                    string[] tapLabels = new string[idx];
                    for (int k = 0; k < idx; k++) tapLabels[k] = "s" + k.ToString(CultureInfo.InvariantCulture);
                    if (fadeInD > 0 || fadeOutD > 0)
                    {
                        for (int k = 0; k < idx; k++)
                        {
                            if (!mapAudio[k]) continue;
                            double d = inputDur[k];
                            double fi = fadeInD > d ? d : fadeInD;
                            double fo = fadeOutD > d ? d : fadeOutD;
                            if (fi < 0.001) fi = 0;
                            if (fo < 0.001) fo = 0;
                            if (fi + fo > d) fo = Math.Max(0, d - fi);
                            if (fo < 0.001) fo = 0;
                            string expr = BuildFadeExpr(d, fi, fo, fadeInP, fadeOutP);
                            if (expr == null) continue;
                            filt.Append("[s").Append(k.ToString(CultureInfo.InvariantCulture)).Append("]volume=volume='").Append(expr).Append("':eval=frame[f").Append(k.ToString(CultureInfo.InvariantCulture)).Append("];");
                            tapLabels[k] = "f" + k.ToString(CultureInfo.InvariantCulture);
                        }
                    }
                    for (int k = 0; k < idx; k++) filt.Append("[").Append(tapLabels[k]).Append("]");
                    filt.Append("concat=n=").Append(idx).Append(":v=0:a=1[outa]");

                    string audioDst = Path.Combine(folder, "audio.mp3");
                    string args = "-y -hide_banner -loglevel error" + inputs.ToString() +
                                  " -filter_complex " + AudioTool.Quote(filt.ToString()) +
                                  " -map " + AudioTool.Quote("[outa]") +
                                  " -c:a libmp3lame -q:a 2 -ar 44100 -ac 2 " + AudioTool.Quote(audioDst);
                    if (!AudioTool.RunArgs(ff, args, 900000, out err))
                    {
                        try { Directory.Delete(Scanner.LongPath(folder), true); } catch { }
                        o.Errors.Add("ffmpeg 拼接音频失败：" + err);
                        return o;
                    }
                }
                catch (Exception ex)
                {
                    try { Directory.Delete(Scanner.LongPath(folder), true); } catch { }
                    o.Errors.Add("拼接音频失败：" + ex.Message);
                    return o;
                }

                List<Src> srcsForOsu = new List<Src>();
                srcsForOsu.Add(plans[0].Src);
                string text = BuildOsu(opt, srcsForOsu, tls, hits, total);
                string osuName = CombineUtil.SafeName(title, "dan") + " [" + CombineUtil.SafeName(version, "Dan") + "].osu";
                string osuPath = Path.Combine(folder, osuName);
                try
                {
                    File.WriteAllBytes(Scanner.LongPath(osuPath), new UTF8Encoding(false).GetBytes(text));
                }
                catch (Exception ex)
                {
                    try { Directory.Delete(Scanner.LongPath(folder), true); } catch { }
                    o.Errors.Add("写入 .osu 失败：" + ex.Message);
                    return o;
                }
                o.Folder = folder;
                o.CreatedFile = osuPath;
                o.CreatedFiles.Add(osuPath);
                o.Merged = plans.Count;
                return o;
            }
            finally
            {
                if (tmpDir != null)
                {
                    try { Directory.Delete(Scanner.LongPath(tmpDir), true); } catch { }
                }
            }
        }

        // 单段音频的渐入/渐出音量表达式（ffmpeg volume 滤镜，t 为段内秒数）
        private static string BuildFadeExpr(double dur, double fadeInD, double fadeOutD, int fadeInP, int fadeOutP)
        {
            if (dur <= 0) return null;
            if (fadeInD < 0) fadeInD = 0;
            if (fadeOutD < 0) fadeOutD = 0;
            if (fadeInD > dur) fadeInD = dur;
            if (fadeOutD > dur) fadeOutD = dur;
            if (fadeInD < 0.001) fadeInD = 0;
            if (fadeOutD < 0.001) fadeOutD = 0;
            if (fadeInD + fadeOutD > dur) fadeOutD = Math.Max(0, dur - fadeInD);
            if (fadeInP < 0) fadeInP = 0; if (fadeInP > 100) fadeInP = 100;
            if (fadeOutP < 0) fadeOutP = 0; if (fadeOutP > 100) fadeOutP = 100;
            string inExpr = "", outExpr = "", sIn = "", sOut = "", sT = "";
            if (fadeInD > 0)
            {
                sIn = AudioTool.Fmt(fadeInD, "0.######");
                sT = AudioTool.Fmt(dur, "0.######");
                string inF = AudioTool.Fmt(fadeInP / 100.0, "0.######");
                inExpr = "(" + inF + "+(1-" + inF + ")*t/" + sIn + ")";
            }
            if (fadeOutD > 0)
            {
                sOut = AudioTool.Fmt(fadeOutD, "0.######");
                sT = AudioTool.Fmt(dur, "0.######");
                string outF = AudioTool.Fmt(fadeOutP / 100.0, "0.######");
                outExpr = "(" + outF + "+(1-" + outF + ")*(" + sT + "-t)/" + sOut + ")";
            }
            if (fadeInD > 0 && fadeOutD > 0)
                return "if(lt(t," + sIn + ")," + inExpr + ",if(gt(t," + AudioTool.Fmt(dur - fadeOutD, "0.######") + ")," + outExpr + ",1))";
            if (fadeInD > 0)
                return "if(lt(t," + sIn + ")," + inExpr + ",1)";
            if (fadeOutD > 0)
                return "if(gt(t," + AudioTool.Fmt(dur - fadeOutD, "0.######") + ")," + outExpr + ",1)";
            return null;
        }

        private static bool TryRedBpm(string[] red, out double bpm)
        {
            bpm = 0;
            double bl;
            if (red == null || red.Length < 2) return false;
            if (!double.TryParse(red[1], NumberStyles.Float, CultureInfo.InvariantCulture, out bl) || bl <= 0) return false;
            bpm = 60000.0 / bl;
            return true;
        }

        private static double FirstBpmOfReds(List<string[]> reds)
        {
            if (reds != null)
            {
                for (int i = 0; i < reds.Count; i++)
                {
                    double bpm;
                    if (TryRedBpm(reds[i], out bpm)) return bpm;
                }
            }
            return 120.0;
        }

        public static double FirstBpmOf(BeatmapInfo bi)
        {
            try
            {
                if (bi == null || string.IsNullOrEmpty(bi.FullPath) || !File.Exists(Scanner.LongPath(bi.FullPath))) return 0;
                bool bom;
                string[] lines = CombineUtil.ReadLines(bi.FullPath, out bom);
                string sec = "";
                for (int i = 0; i < lines.Length; i++)
                {
                    string t = lines[i].Trim();
                    if (t.Length >= 2 && t[0] == '[' && t[t.Length - 1] == ']')
                    {
                        sec = t.Substring(1, t.Length - 2);
                        continue;
                    }
                    if (sec != "TimingPoints" || t.Length == 0 || t[0] == '/') continue;
                    string[] f = t.Split(',');
                    if (f.Length < 2) continue;
                    double bl;
                    int unin = 1;
                    if (!double.TryParse(f[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out bl) || bl <= 0) continue;
                    if (f.Length >= 7) int.TryParse(f[6].Trim(), out unin);
                    if (unin != 0) return 60000.0 / bl;
                }
            }
            catch { }
            return 0;
        }

        public static double MaxFirstBpm(List<BeatmapInfo> maps)
        {
            double mx = 0;
            if (maps != null)
            {
                for (int i = 0; i < maps.Count; i++)
                {
                    double b = FirstBpmOf(maps[i]);
                    if (b > mx) mx = b;
                }
            }
            return mx;
        }

        private static string AtempoChain(double rate)
        {
            if (rate <= 0 || double.IsNaN(rate) || double.IsInfinity(rate)) rate = 1.0;
            StringBuilder sb = new StringBuilder();
            double r = rate;
            int guard = 0;
            while (r > 2.0 && guard++ < 10) { if (sb.Length > 0) sb.Append(','); sb.Append("atempo=2.0"); r /= 2.0; }
            while (r < 0.5 && guard++ < 10) { if (sb.Length > 0) sb.Append(','); sb.Append("atempo=0.5"); r /= 0.5; }
            if (Math.Abs(r - 1.0) > 1e-6)
            {
                if (sb.Length > 0) sb.Append(',');
                sb.Append("atempo=").Append(AudioTool.Fmt(r, "0.######"));
            }
            return sb.Length == 0 ? "anull" : sb.ToString();
        }

        private static bool RenderSegmentWav(string ff, string input, List<double> starts, List<double> rates, double durMs, string outWav, out string error)
        {
            error = "";
            try
            {
                int n = starts.Count;
                StringBuilder f = new StringBuilder();
                if (n <= 1)
                {
                    double r0 = rates.Count > 0 ? rates[0] : 1.0;
                    f.Append("[0:a]aresample=44100,aformat=sample_fmts=fltp:sample_rates=44100:channel_layouts=stereo,").Append(AtempoChain(r0)).Append("[out]");
                }
                else
                {
                    f.Append("[0:a]aresample=44100,aformat=sample_fmts=fltp:sample_rates=44100:channel_layouts=stereo,asplit=").Append(n);
                    for (int k = 0; k < n; k++) f.Append("[s").Append(k).Append("]");
                    f.Append(";");
                    for (int k = 0; k < n; k++)
                    {
                        double s0 = starts[k] / 1000.0;
                        double s1 = (k + 1 < n ? starts[k + 1] : durMs) / 1000.0;
                        if (s1 < s0) s1 = s0;
                        f.Append("[s").Append(k).Append("]atrim=start=").Append(AudioTool.Fmt(s0, "0.######"))
                         .Append(":end=").Append(AudioTool.Fmt(s1, "0.######"))
                         .Append(",asetpts=PTS-STARTPTS,").Append(AtempoChain(k < rates.Count ? rates[k] : 1.0)).Append("[a").Append(k).Append("];");
                    }
                    for (int k = 0; k < n; k++) f.Append("[a").Append(k).Append("]");
                    f.Append("concat=n=").Append(n).Append(":v=0:a=1[out]");
                }
                string args = "-y -hide_banner -loglevel error -i " + AudioTool.Quote(input) +
                              " -filter_complex " + AudioTool.Quote(f.ToString()) +
                              " -map [out] -ar 44100 -ac 2 -c:a pcm_s16le " + AudioTool.Quote(outWav);
                return AudioTool.RunArgs(ff, args, 900000, out error);
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        private sealed class DanPlan
        {
            public Src Src;
            public string AudioForConcat = "";
            public int AudioMs;
            public bool UseUnified;
            public bool RelabelBpm;
            public double FirstBpm;
            public double Rate0 = 1.0;
            public double Unified;
            public List<double> SStart = new List<double>();
            public List<double> SRate = new List<double>();
            public List<double> SBase = new List<double>();

            public double ScaleTime(double t)
            {
                if (SStart.Count == 0) return t;
                int k = 0;
                for (int i = 1; i < SStart.Count; i++)
                {
                    if (t >= SStart[i]) k = i; else break;
                }
                return SBase[k] + (t - SStart[k]) / SRate[k];
            }
        }

        private static void Report(BackgroundWorker worker, ref long lastReport, int i, int n, string msg)
        {
            if (worker == null) return;
            long now = Stopwatch.GetTimestamp();
            if (i == n - 1 || now - lastReport > Stopwatch.Frequency / 5)
            {
                lastReport = now;
                int pct = n > 0 ? (int)((i + 1) * 100L / n) : 100;
                if (pct > 100) pct = 100;
                worker.ReportProgress(pct, msg);
            }
        }
    }

    // =====================================================================
    // 曲包打包对话框
    // =====================================================================
    internal sealed class PackDialog : Form
    {
        private TextBox txtPackName, txtCreator, txtArtist, txtTags;
        private Panel listPanel;
        private readonly List<BeatmapInfo> maps;
        private readonly List<TextBox> verBoxes = new List<TextBox>();
        public PackOptions Options;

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

        public PackDialog(List<BeatmapInfo> mapsIn)
        {
            maps = mapsIn ?? new List<BeatmapInfo>();
            Text = "曲包打包";
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(700, 716);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(245, 247, 250);

            Label head = new Label();
            head.Text = "曲包打包（把所选谱面打成一个曲包，生成新文件夹；原谱面不变）";
            head.AutoSize = true;
            head.Location = new Point(18, 14);
            Controls.Add(head);

            Label lblPackName = new Label();
            lblPackName.Text = "曲包名：";
            lblPackName.AutoSize = true;
            lblPackName.Location = new Point(18, 48);
            Controls.Add(lblPackName);

            txtPackName = new TextBox();
            txtPackName.Name = "txtPackName";
            txtPackName.Location = new Point(86, 44);
            txtPackName.Size = new Size(300, 23);
            Controls.Add(txtPackName);

            Label lblCreator = new Label();
            lblCreator.Text = "谱师/用户名：";
            lblCreator.AutoSize = true;
            lblCreator.Location = new Point(404, 48);
            Controls.Add(lblCreator);

            txtCreator = new TextBox();
            txtCreator.Name = "txtCreator";
            txtCreator.Location = new Point(494, 44);
            txtCreator.Size = new Size(188, 23);
            Controls.Add(txtCreator);

            Label lblArtist = new Label();
            lblArtist.Text = "艺人(Artist)：";
            lblArtist.AutoSize = true;
            lblArtist.Location = new Point(18, 80);
            Controls.Add(lblArtist);

            txtArtist = new TextBox();
            txtArtist.Name = "txtArtist";
            txtArtist.Text = "Various Artists";
            txtArtist.Location = new Point(96, 76);
            txtArtist.Size = new Size(300, 23);
            Controls.Add(txtArtist);

            Label lblTags = new Label();
            lblTags.Text = "标签(Tags)：";
            lblTags.AutoSize = true;
            lblTags.Location = new Point(416, 80);
            Controls.Add(lblTags);

            txtTags = new TextBox();
            txtTags.Name = "txtTags";
            txtTags.Location = new Point(494, 76);
            txtTags.Size = new Size(188, 23);
            Controls.Add(txtTags);

            Label info = new Label();
            info.Text = "曲包内所有谱面：Creator=上方用户名（留空=1）、BeatmapID=0、BeatmapSetID=-1；默认难度名 = 谱师_歌名_原难度名（可逐个修改）。";
            info.AutoSize = true;
            info.ForeColor = Color.FromArgb(120, 126, 140);
            info.Location = new Point(18, 106);
            Controls.Add(info);

            Label lblList = new Label();
            lblList.Text = "谱面与新难度名对应（左侧为原谱面 [原难度名]，右侧为可编辑的新难度名）：";
            lblList.AutoSize = true;
            lblList.Location = new Point(18, 134);
            Controls.Add(lblList);

            listPanel = new Panel();
            listPanel.Name = "packList";
            listPanel.Location = new Point(18, 158);
            listPanel.Size = new Size(664, 372);
            listPanel.AutoScroll = true;
            listPanel.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(listPanel);

            for (int i = 0; i < maps.Count; i++)
            {
                BeatmapInfo bi = maps[i];
                Panel row = new Panel();
                row.Name = "packRow" + i;
                row.Location = new Point(0, i * 30);
                row.Size = new Size(630, 28);

                Label orig = new Label();
                orig.AutoSize = false;
                orig.AutoEllipsis = true;
                orig.Location = new Point(2, 5);
                orig.Size = new Size(296, 20);
                orig.Text = (bi.DisplayTitle ?? "") + " [" + (bi.Version ?? "") + "] →";
                row.Controls.Add(orig);

                TextBox tb = new TextBox();
                tb.Name = "txtVer" + i;
                tb.Location = new Point(304, 2);
                tb.Size = new Size(318, 23);
                tb.Text = CombineUtil.DefaultPackVersion(bi);
                row.Controls.Add(tb);
                verBoxes.Add(tb);
                listPanel.Controls.Add(row);
            }

            Label foot = new Label();
            foot.Text = "另生成 delete.mp3（时长 = 所有歌曲中最长 + 5 秒）与 delete.osu（难度名 delete，音频末尾放一个 note），上传谱包时把它当作空白音频难度选择。\r\n新文件夹生成在 osu! 目录\\Songs\\<曲包名>（重名自动加 (2)…）。";
            foot.AutoSize = false;
            foot.Location = new Point(18, 540);
            foot.Size = new Size(664, 44);
            foot.ForeColor = Color.FromArgb(100, 106, 120);
            Controls.Add(foot);

            Button btnOk = new Button();
            btnOk.Name = "btnPackOk";
            btnOk.Text = "确定";
            btnOk.Location = new Point(514, 668);
            btnOk.Size = new Size(84, 30);
            btnOk.Click += new EventHandler(btnOk_Click);
            Controls.Add(btnOk);

            Button btnCancel = new Button();
            btnCancel.Text = "取消";
            btnCancel.Location = new Point(606, 668);
            btnCancel.Size = new Size(76, 30);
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
            UiTheme.Apply(this);
        }

        private void btnOk_Click(object sender, EventArgs e)
        {
            string packName = CombineUtil.OneLine(txtPackName.Text);
            if (packName.Length == 0)
            {
                MessageBox.Show("请填写曲包名。", "曲包打包", MessageBoxButtons.OK, MessageBoxIcon.Information);
                txtPackName.Focus();
                return;
            }
            PackOptions opt = new PackOptions();
            opt.PackName = packName;
            opt.Creator = CombineUtil.OneLine(txtCreator.Text);
            opt.Artist = CombineUtil.OneLine(txtArtist.Text);
            opt.Tags = CombineUtil.OneLine(txtTags.Text);
            HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < maps.Count; i++)
            {
                string v = CombineUtil.OneLine(i < verBoxes.Count ? verBoxes[i].Text : "");
                if (v.Length == 0) v = CombineUtil.DefaultPackVersion(maps[i]);
                string b = v;
                int k = 2;
                while (!used.Add(v)) { v = b + " (" + k.ToString(CultureInfo.InvariantCulture) + ")"; k++; }
                PackEntry en = new PackEntry();
                en.Map = maps[i];
                en.NewVersion = v;
                opt.Entries.Add(en);
            }
            Options = opt;
            DialogResult = DialogResult.OK;
        }

        public static PackOptions Choose(IWin32Window owner, List<BeatmapInfo> maps)
        {
            using (PackDialog d = new PackDialog(maps))
            {
                if (d.ShowDialog(owner) != DialogResult.OK) return null;
                return d.Options;
            }
        }
    }

    // =====================================================================
    // 段位合成对话框
    // =====================================================================
    internal sealed class DanDialog : Form
    {
        private TextBox txtDanTitle, txtDanVer, txtDanCreator, txtDanTags, txtRestAudio;
        private NumericUpDown nudRestSec;
        private CheckBox chkFadeIn, chkFadeOut;
        private NumericUpDown nudFadeInSec, nudFadeInPct, nudFadeOutSec, nudFadeOutPct;
        private CheckBox chkUnifyBpm;
        private NumericUpDown nudUnifiedBpm;
        private ComboBox cboMultiBpm;
        private Button btnRestBrowse, btnRestClear, btnUp, btnDown;
        private ListView lvOrder;
        private readonly List<BeatmapInfo> maps;
        private readonly List<BeatmapInfo> order = new List<BeatmapInfo>();
        private TextBox txtClipStart, txtClipEnd;
        private Label lblClipHint;
        private readonly List<string> clipStart = new List<string>();
        private readonly List<string> clipEnd = new List<string>();
        private bool loadingClip;
        private string restPath = "";
        public DanOptions Options;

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

        public DanDialog(List<BeatmapInfo> mapsIn)
        {
            maps = mapsIn ?? new List<BeatmapInfo>();
            for (int i = 0; i < maps.Count; i++) order.Add(maps[i]);
            for (int i = 0; i < maps.Count; i++) { clipStart.Add(""); clipEnd.Add(""); }
            Text = "合成段位";
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(720, 776);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(245, 247, 250);

            Label head = new Label();
            head.Text = "合成段位（按下面顺序拼接所选谱面，生成新音频与新 .osu；原谱面不变）";
            head.AutoSize = true;
            head.Location = new Point(18, 14);
            Controls.Add(head);

            Label lblTitle = new Label();
            lblTitle.Text = "曲名：";
            lblTitle.AutoSize = true;
            lblTitle.Location = new Point(18, 50);
            Controls.Add(lblTitle);

            txtDanTitle = new TextBox();
            txtDanTitle.Name = "txtDanTitle";
            txtDanTitle.Text = "Dan";
            txtDanTitle.Location = new Point(70, 46);
            txtDanTitle.Size = new Size(268, 23);
            Controls.Add(txtDanTitle);

            Label lblVer = new Label();
            lblVer.Text = "难度名：";
            lblVer.AutoSize = true;
            lblVer.Location = new Point(352, 50);
            Controls.Add(lblVer);

            txtDanVer = new TextBox();
            txtDanVer.Name = "txtDanVer";
            txtDanVer.Text = "Dan";
            txtDanVer.Location = new Point(418, 46);
            txtDanVer.Size = new Size(284, 23);
            Controls.Add(txtDanVer);

            Label lblCreator = new Label();
            lblCreator.Text = "谱师：";
            lblCreator.AutoSize = true;
            lblCreator.Location = new Point(18, 82);
            Controls.Add(lblCreator);

            txtDanCreator = new TextBox();
            txtDanCreator.Name = "txtDanCreator";
            txtDanCreator.Location = new Point(70, 78);
            txtDanCreator.Size = new Size(150, 23);
            Controls.Add(txtDanCreator);

            Label lblTags = new Label();
            lblTags.Text = "标签(Tags)：";
            lblTags.AutoSize = true;
            lblTags.Location = new Point(238, 82);
            Controls.Add(lblTags);

            txtDanTags = new TextBox();
            txtDanTags.Name = "txtDanTags";
            txtDanTags.Location = new Point(318, 78);
            txtDanTags.Size = new Size(384, 23);
            Controls.Add(txtDanTags);

            Label lblRest = new Label();
            lblRest.Text = "休息段时长(秒)：";
            lblRest.AutoSize = true;
            lblRest.Location = new Point(18, 116);
            Controls.Add(lblRest);

            nudRestSec = new NumericUpDown();
            nudRestSec.Name = "nudRestSec";
            nudRestSec.DecimalPlaces = 1;
            nudRestSec.Minimum = 0;
            nudRestSec.Maximum = 600;
            nudRestSec.Increment = 0.5M;
            nudRestSec.Value = 5.0M;
            nudRestSec.Location = new Point(130, 112);
            nudRestSec.Size = new Size(64, 23);
            Controls.Add(nudRestSec);

            Label lblRestAudio = new Label();
            lblRestAudio.Text = "休息音频：";
            lblRestAudio.AutoSize = true;
            lblRestAudio.Location = new Point(368, 116);
            Controls.Add(lblRestAudio);

            txtRestAudio = new TextBox();
            txtRestAudio.Name = "txtRestAudio";
            txtRestAudio.ReadOnly = true;
            txtRestAudio.Location = new Point(446, 112);
            txtRestAudio.Size = new Size(150, 23);
            Controls.Add(txtRestAudio);

            btnRestBrowse = new Button();
            btnRestBrowse.Name = "btnRestBrowse";
            btnRestBrowse.Text = "…";
            btnRestBrowse.Location = new Point(602, 110);
            btnRestBrowse.Size = new Size(40, 26);
            btnRestBrowse.Click += btnRestBrowse_Click;
            Controls.Add(btnRestBrowse);

            btnRestClear = new Button();
            btnRestClear.Name = "btnRestClear";
            btnRestClear.Text = "清除";
            btnRestClear.Location = new Point(646, 110);
            btnRestClear.Size = new Size(52, 26);
            btnRestClear.Click += btnRestClear_Click;
            Controls.Add(btnRestClear);

            Label lblRestHint = new Label();
            lblRestHint.Text = "默认每段之间插入 5 秒；设置自定义休息音频后，休息段长度以该音频实际时长为准。";
            lblRestHint.AutoSize = true;
            lblRestHint.ForeColor = Color.FromArgb(120, 126, 140);
            lblRestHint.Location = new Point(18, 144);
            Controls.Add(lblRestHint);

            double defBpm = DanBuilder.MaxFirstBpm(maps);
            if (defBpm <= 0) defBpm = 120;
            if (defBpm > 600) defBpm = 600;

            chkUnifyBpm = new CheckBox();
            chkUnifyBpm.Name = "chkUnifyBpm";
            chkUnifyBpm.Text = "统一 BPM 并变速各谱面（可选）";
            chkUnifyBpm.AutoSize = true;
            chkUnifyBpm.Checked = false;
            chkUnifyBpm.Location = new Point(18, 170);
            Controls.Add(chkUnifyBpm);

            Label lblUnified = new Label();
            lblUnified.Text = "统一 BPM：";
            lblUnified.AutoSize = true;
            lblUnified.Location = new Point(246, 174);
            Controls.Add(lblUnified);

            nudUnifiedBpm = new NumericUpDown();
            nudUnifiedBpm.Name = "nudUnifiedBpm";
            nudUnifiedBpm.DecimalPlaces = 2;
            nudUnifiedBpm.Minimum = 30;
            nudUnifiedBpm.Maximum = 600;
            nudUnifiedBpm.Increment = 1;
            nudUnifiedBpm.Value = (decimal)Math.Round(defBpm, 2);
            nudUnifiedBpm.Location = new Point(318, 170);
            nudUnifiedBpm.Size = new Size(74, 23);
            Controls.Add(nudUnifiedBpm);

            Label lblUnifiedHint = new Label();
            lblUnifiedHint.Text = "默认=所选谱面第一段最高 BPM（可改）";
            lblUnifiedHint.AutoSize = true;
            lblUnifiedHint.ForeColor = Color.FromArgb(120, 126, 140);
            lblUnifiedHint.Location = new Point(402, 174);
            Controls.Add(lblUnifiedHint);

            Label lblMulti = new Label();
            lblMulti.Text = "多段 BPM 处理：";
            lblMulti.AutoSize = true;
            lblMulti.Location = new Point(18, 202);
            Controls.Add(lblMulti);

            cboMultiBpm = new ComboBox();
            cboMultiBpm.Name = "cboMultiBpm";
            cboMultiBpm.DropDownStyle = ComboBoxStyle.DropDownList;
            cboMultiBpm.Items.Add("严格统一（每段分别变速）");
            cboMultiBpm.Items.Add("等比缩放（按第一段 BPM）");
            cboMultiBpm.Items.Add("只改标注（后续段写统一 BPM）");
            cboMultiBpm.SelectedIndex = 0;
            cboMultiBpm.Location = new Point(126, 198);
            cboMultiBpm.Size = new Size(250, 23);
            Controls.Add(cboMultiBpm);

            Label lblMultiHint = new Label();
            lblMultiHint.Text = "严格统一=各段音频分别拉伸/缩短，音乐与物件同步";
            lblMultiHint.AutoSize = true;
            lblMultiHint.ForeColor = Color.FromArgb(120, 126, 140);
            lblMultiHint.Location = new Point(386, 202);
            Controls.Add(lblMultiHint);

            chkUnifyBpm.CheckedChanged += delegate { SyncUnifyEnabled(); };
            SyncUnifyEnabled();

            Label lblFade = new Label();
            lblFade.Text = "渐入 / 渐出（先作用于除休息音频外的每个谱面音频，再拼接；音量 % 0=静音，100=不衰减）：";
            lblFade.AutoSize = true;
            lblFade.ForeColor = Color.FromArgb(120, 126, 140);
            lblFade.Location = new Point(18, 232);
            Controls.Add(lblFade);

            chkFadeIn = new CheckBox();
            chkFadeIn.Name = "chkFadeIn";
            chkFadeIn.Text = "渐入";
            chkFadeIn.AutoSize = true;
            chkFadeIn.Location = new Point(18, 257);
            Controls.Add(chkFadeIn);

            Label lblFiDur = new Label();
            lblFiDur.Text = "时长(秒)";
            lblFiDur.AutoSize = true;
            lblFiDur.Location = new Point(80, 261);
            Controls.Add(lblFiDur);

            nudFadeInSec = new NumericUpDown();
            nudFadeInSec.Name = "nudFadeInSec";
            nudFadeInSec.DecimalPlaces = 1;
            nudFadeInSec.Minimum = 0;
            nudFadeInSec.Maximum = 600;
            nudFadeInSec.Increment = 0.5M;
            nudFadeInSec.Value = 2.0M;
            nudFadeInSec.Location = new Point(140, 256);
            nudFadeInSec.Size = new Size(60, 23);
            Controls.Add(nudFadeInSec);

            Label lblFiPct = new Label();
            lblFiPct.Text = "起始音量(%)";
            lblFiPct.AutoSize = true;
            lblFiPct.Location = new Point(208, 261);
            Controls.Add(lblFiPct);

            nudFadeInPct = new NumericUpDown();
            nudFadeInPct.Name = "nudFadeInPct";
            nudFadeInPct.DecimalPlaces = 0;
            nudFadeInPct.Minimum = 0;
            nudFadeInPct.Maximum = 100;
            nudFadeInPct.Increment = 5;
            nudFadeInPct.Value = 0;
            nudFadeInPct.Location = new Point(290, 256);
            nudFadeInPct.Size = new Size(56, 23);
            Controls.Add(nudFadeInPct);

            Label lblFiHint = new Label();
            lblFiHint.Text = "0=从静音渐入，100=无渐入";
            lblFiHint.AutoSize = true;
            lblFiHint.ForeColor = Color.FromArgb(120, 126, 140);
            lblFiHint.Location = new Point(356, 261);
            Controls.Add(lblFiHint);

            chkFadeOut = new CheckBox();
            chkFadeOut.Name = "chkFadeOut";
            chkFadeOut.Text = "渐出";
            chkFadeOut.AutoSize = true;
            chkFadeOut.Location = new Point(18, 291);
            Controls.Add(chkFadeOut);

            Label lblFoDur = new Label();
            lblFoDur.Text = "时长(秒)";
            lblFoDur.AutoSize = true;
            lblFoDur.Location = new Point(80, 295);
            Controls.Add(lblFoDur);

            nudFadeOutSec = new NumericUpDown();
            nudFadeOutSec.Name = "nudFadeOutSec";
            nudFadeOutSec.DecimalPlaces = 1;
            nudFadeOutSec.Minimum = 0;
            nudFadeOutSec.Maximum = 600;
            nudFadeOutSec.Increment = 0.5M;
            nudFadeOutSec.Value = 2.0M;
            nudFadeOutSec.Location = new Point(140, 290);
            nudFadeOutSec.Size = new Size(60, 23);
            Controls.Add(nudFadeOutSec);

            Label lblFoPct = new Label();
            lblFoPct.Text = "结束音量(%)";
            lblFoPct.AutoSize = true;
            lblFoPct.Location = new Point(208, 295);
            Controls.Add(lblFoPct);

            nudFadeOutPct = new NumericUpDown();
            nudFadeOutPct.Name = "nudFadeOutPct";
            nudFadeOutPct.DecimalPlaces = 0;
            nudFadeOutPct.Minimum = 0;
            nudFadeOutPct.Maximum = 100;
            nudFadeOutPct.Increment = 5;
            nudFadeOutPct.Value = 0;
            nudFadeOutPct.Location = new Point(290, 290);
            nudFadeOutPct.Size = new Size(56, 23);
            Controls.Add(nudFadeOutPct);

            Label lblFoHint = new Label();
            lblFoHint.Text = "0=渐出到静音，100=无渐出";
            lblFoHint.AutoSize = true;
            lblFoHint.ForeColor = Color.FromArgb(120, 126, 140);
            lblFoHint.Location = new Point(356, 295);
            Controls.Add(lblFoHint);

            chkFadeIn.CheckedChanged += delegate { SyncFadeEnabled(); };
            chkFadeOut.CheckedChanged += delegate { SyncFadeEnabled(); };
            SyncFadeEnabled();

            Label lblOrder = new Label();
            lblOrder.Text = "顺序与所选谱面（2 个以上；用上移/下移调整拼接顺序）：";
            lblOrder.AutoSize = true;
            lblOrder.Location = new Point(18, 326);
            Controls.Add(lblOrder);

            lvOrder = new ListView();
            lvOrder.Name = "lvOrder";
            lvOrder.Location = new Point(18, 350);
            lvOrder.Size = new Size(684, 216);
            lvOrder.View = View.Details;
            lvOrder.FullRowSelect = true;
            lvOrder.HideSelection = false;
            lvOrder.MultiSelect = false;
            lvOrder.Columns.Add("#", 34);
            lvOrder.Columns.Add("谱面", 250);
            lvOrder.Columns.Add("难度", 196);
            lvOrder.Columns.Add("起始", 96);
            lvOrder.Columns.Add("结束", 96);
            lvOrder.SelectedIndexChanged += new EventHandler(lvOrder_SelectedIndexChanged);
            Controls.Add(lvOrder);
            new ListViewCellTip(lvOrder, null);

            Label lblClip = new Label();
            lblClip.Text = "裁剪起止时间（选中上方一行后填写）：";
            lblClip.AutoSize = true;
            lblClip.Location = new Point(18, 575);
            Controls.Add(lblClip);

            Label lblClipA = new Label();
            lblClipA.Text = "起：";
            lblClipA.AutoSize = true;
            lblClipA.Location = new Point(238, 575);
            Controls.Add(lblClipA);

            txtClipStart = new TextBox();
            txtClipStart.Name = "txtClipStart";
            txtClipStart.Location = new Point(264, 572);
            txtClipStart.Size = new Size(96, 23);
            txtClipStart.TextChanged += new EventHandler(ClipTextChanged);
            Controls.Add(txtClipStart);

            Label lblClipB = new Label();
            lblClipB.Text = "止：";
            lblClipB.AutoSize = true;
            lblClipB.Location = new Point(368, 575);
            Controls.Add(lblClipB);

            txtClipEnd = new TextBox();
            txtClipEnd.Name = "txtClipEnd";
            txtClipEnd.Location = new Point(394, 572);
            txtClipEnd.Size = new Size(96, 23);
            txtClipEnd.TextChanged += new EventHandler(ClipTextChanged);
            Controls.Add(txtClipEnd);

            lblClipHint = new Label();
            lblClipHint.Text = "格式 mm:ss:fff（如 00:11:635）；留空=不裁剪，超出部分音频与 note 会被截掉。";
            lblClipHint.AutoSize = true;
            lblClipHint.ForeColor = Color.FromArgb(120, 126, 140);
            lblClipHint.Location = new Point(18, 600);
            Controls.Add(lblClipHint);

            btnUp = new Button();
            btnUp.Name = "btnOrderUp";
            btnUp.Text = "上移";
            btnUp.Location = new Point(18, 624);
            btnUp.Size = new Size(70, 26);
            btnUp.Click += btnUp_Click;
            Controls.Add(btnUp);

            btnDown = new Button();
            btnDown.Name = "btnOrderDown";
            btnDown.Text = "下移";
            btnDown.Location = new Point(94, 624);
            btnDown.Size = new Size(70, 26);
            btnDown.Click += btnDown_Click;
            Controls.Add(btnDown);

            Label lblOrderHint = new Label();
            lblOrderHint.Text = "第一行先播放，休息段插在相邻两首之间。";
            lblOrderHint.AutoSize = true;
            lblOrderHint.ForeColor = Color.FromArgb(120, 126, 140);
            lblOrderHint.Location = new Point(176, 629);
            Controls.Add(lblOrderHint);

            Label lblInfo = new Label();
            lblInfo.Text = "合成：默认保持各谱面原速拼接，并在每条红线下补绿线 SV（所选谱面最高 BPM ÷ 该段 BPM）保证流速一致；勾选「统一 BPM 并变速各谱面」才变速（可选扩展）。渐入/渐出先分别作用于每个谱面音频（休息段不受影响）再拼接。\r\nBeatmapID=0、BeatmapSetID=-1，可直接上传；合成音频由各谱面音频 + 休息段依次拼接（ffmpeg）。";
            lblInfo.AutoSize = false;
            lblInfo.Location = new Point(18, 656);
            lblInfo.Size = new Size(684, 58);
            lblInfo.ForeColor = Color.FromArgb(100, 106, 120);
            Controls.Add(lblInfo);

            Button btnOk = new Button();
            btnOk.Name = "btnDanOk";
            btnOk.Text = "确定";
            btnOk.Location = new Point(530, 724);
            btnOk.Size = new Size(84, 30);
            btnOk.Click += btnOk_Click;
            Controls.Add(btnOk);

            Button btnCancel = new Button();
            btnCancel.Text = "取消";
            btnCancel.Location = new Point(624, 724);
            btnCancel.Size = new Size(84, 30);
            btnCancel.DialogResult = DialogResult.Cancel;
            Controls.Add(btnCancel);

            AcceptButton = btnOk;
            CancelButton = btnCancel;

            RefreshOrder();
            if (lvOrder.Items.Count > 0)
            {
                lvOrder.Items[0].Selected = true;
                lvOrder.Items[0].Focused = true;
            }

            float s = 1f;
            using (Graphics g = CreateGraphics()) s = g.DpiX / 96f;
            if (s > 1.02f)
            {
                SuspendLayout();
                ClientSize = new Size((int)Math.Round(ClientSize.Width * s), (int)Math.Round(ClientSize.Height * s));
                ScaleTree(this, s);
                for (int i = 0; i < lvOrder.Columns.Count; i++)
                    lvOrder.Columns[i].Width = (int)Math.Round(lvOrder.Columns[i].Width * s);
                ResumeLayout(true);
            }
            UiTheme.Apply(this);
        }

        private void RefreshOrder()
        {
            lvOrder.BeginUpdate();
            lvOrder.Items.Clear();
            for (int i = 0; i < order.Count; i++)
            {
                ListViewItem it = new ListViewItem((i + 1).ToString(CultureInfo.InvariantCulture));
                it.SubItems.Add(order[i].DisplayTitle ?? "");
                it.SubItems.Add(order[i].Version ?? "");
                it.SubItems.Add(i < clipStart.Count ? (clipStart[i] ?? "") : "");
                it.SubItems.Add(i < clipEnd.Count ? (clipEnd[i] ?? "") : "");
                lvOrder.Items.Add(it);
            }
            lvOrder.EndUpdate();
        }

        private void MoveSelected(int delta)
        {
            if (lvOrder.SelectedIndices.Count == 0) return;
            int i = lvOrder.SelectedIndices[0];
            int j = i + delta;
            if (j < 0 || j >= order.Count) return;
            BeatmapInfo tmp = order[i];
            order[i] = order[j];
            order[j] = tmp;
            string ts = i < clipStart.Count ? clipStart[i] : "";
            if (i < clipStart.Count && j < clipStart.Count) { clipStart[i] = clipStart[j]; clipStart[j] = ts; }
            string te = i < clipEnd.Count ? clipEnd[i] : "";
            if (i < clipEnd.Count && j < clipEnd.Count) { clipEnd[i] = clipEnd[j]; clipEnd[j] = te; }
            RefreshOrder();
            lvOrder.Items[j].Selected = true;
            lvOrder.Items[j].Focused = true;
        }

        private void btnUp_Click(object sender, EventArgs e) { MoveSelected(-1); }
        private void btnDown_Click(object sender, EventArgs e) { MoveSelected(1); }

        private void lvOrder_SelectedIndexChanged(object sender, EventArgs e)
        {
            loadingClip = true;
            if (lvOrder.SelectedIndices.Count > 0)
            {
                int i = lvOrder.SelectedIndices[0];
                txtClipStart.Text = i < clipStart.Count ? (clipStart[i] ?? "") : "";
                txtClipEnd.Text = i < clipEnd.Count ? (clipEnd[i] ?? "") : "";
                txtClipStart.Enabled = true;
                txtClipEnd.Enabled = true;
            }
            else
            {
                txtClipStart.Enabled = false;
                txtClipEnd.Enabled = false;
            }
            loadingClip = false;
        }

        private void ClipTextChanged(object sender, EventArgs e)
        {
            if (loadingClip) return;
            if (lvOrder.SelectedIndices.Count == 0) return;
            int i = lvOrder.SelectedIndices[0];
            if (i < 0 || i >= clipStart.Count || i >= clipEnd.Count) return;
            if (sender == txtClipStart) clipStart[i] = txtClipStart.Text.Trim();
            else if (sender == txtClipEnd) clipEnd[i] = txtClipEnd.Text.Trim();
            if (i < lvOrder.Items.Count)
            {
                ListViewItem it = lvOrder.Items[i];
                if (it.SubItems.Count > 3) it.SubItems[3].Text = clipStart[i];
                if (it.SubItems.Count > 4) it.SubItems[4].Text = clipEnd[i];
            }
        }

        private void btnRestBrowse_Click(object sender, EventArgs e)
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "选择休息段音频";
                d.Filter = "音频文件|*.mp3;*.ogg;*.wav;*.flac;*.m4a|所有文件|*.*";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                restPath = d.FileName;
                txtRestAudio.Text = restPath;
                nudRestSec.Enabled = false;
            }
        }

        private void btnRestClear_Click(object sender, EventArgs e)
        {
            restPath = "";
            txtRestAudio.Text = "";
            nudRestSec.Enabled = true;
        }

        private void SyncUnifyEnabled()
        {
            bool on = chkUnifyBpm != null && chkUnifyBpm.Checked;
            if (nudUnifiedBpm != null) nudUnifiedBpm.Enabled = on;
            if (cboMultiBpm != null) cboMultiBpm.Enabled = on;
        }

        private void SyncFadeEnabled()
        {
            bool fi = chkFadeIn != null && chkFadeIn.Checked;
            bool fo = chkFadeOut != null && chkFadeOut.Checked;
            if (nudFadeInSec != null) nudFadeInSec.Enabled = fi;
            if (nudFadeInPct != null) nudFadeInPct.Enabled = fi;
            if (nudFadeOutSec != null) nudFadeOutSec.Enabled = fo;
            if (nudFadeOutPct != null) nudFadeOutPct.Enabled = fo;
        }

        private void btnOk_Click(object sender, EventArgs e)
        {
            string title = CombineUtil.OneLine(txtDanTitle.Text);
            if (title.Length == 0)
            {
                MessageBox.Show("请填写曲名。", "合成段位", MessageBoxButtons.OK, MessageBoxIcon.Information);
                txtDanTitle.Focus();
                return;
            }
            string version = CombineUtil.OneLine(txtDanVer.Text);
            if (version.Length == 0) version = "Dan";
            for (int i = 0; i < order.Count; i++)
            {
                string a = i < clipStart.Count ? (clipStart[i] ?? "") : "";
                string b = i < clipEnd.Count ? (clipEnd[i] ?? "") : "";
                long sa = 0, sb = 0;
                string err = null;
                if (a.Length > 0 && !DanTime.TryParse(a, out sa)) err = "起始时间格式无效（应为 mm:ss:fff，例 00:11:635）";
                else if (b.Length > 0 && !DanTime.TryParse(b, out sb)) err = "结束时间格式无效（应为 mm:ss:fff，例 03:32:951）";
                else if (a.Length > 0 && b.Length > 0 && sa >= sb) err = "起始时间必须小于结束时间";
                if (err == null) continue;
                MessageBox.Show("第 " + (i + 1) + " 行（" + (order[i].Version ?? "") + "）：" + err + "\n时间戳请按 osu! 编辑器左下角格式填写（mm:ss:fff）。", "合成段位", MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (i < lvOrder.Items.Count)
                {
                    lvOrder.Items[i].Selected = true;
                    lvOrder.Items[i].Focused = true;
                    lvOrder.EnsureVisible(i);
                }
                txtClipStart.Focus();
                if (a.Length > 0 && !DanTime.TryParse(a, out sa)) txtClipStart.SelectAll();
                else txtClipEnd.SelectAll();
                return;
            }
            DanOptions opt = new DanOptions();
            opt.Title = title;
            opt.Version = version;
            opt.Creator = CombineUtil.OneLine(txtDanCreator.Text);
            opt.Tags = CombineUtil.OneLine(txtDanTags.Text);
            opt.RestSeconds = (double)nudRestSec.Value;
            opt.RestAudioPath = restPath ?? "";
            opt.FadeInSec = chkFadeIn.Checked ? (double)nudFadeInSec.Value : 0.0;
            opt.FadeInPct = (int)nudFadeInPct.Value;
            opt.FadeOutSec = chkFadeOut.Checked ? (double)nudFadeOutSec.Value : 0.0;
            opt.FadeOutPct = (int)nudFadeOutPct.Value;
            opt.UnifyBpm = chkUnifyBpm.Checked;
            opt.UnifiedBpm = (double)nudUnifiedBpm.Value;
            int multi = cboMultiBpm.SelectedIndex;
            opt.MultiBpmMode = multi == 1 ? "proportional" : (multi == 2 ? "relabel" : "strict");
            opt.Maps = new List<BeatmapInfo>(order);
            for (int i = 0; i < order.Count; i++)
            {
                opt.StartTimes.Add(i < clipStart.Count ? (clipStart[i] ?? "") : "");
                opt.EndTimes.Add(i < clipEnd.Count ? (clipEnd[i] ?? "") : "");
            }
            Options = opt;
            DialogResult = DialogResult.OK;
        }

        public static DanOptions Choose(IWin32Window owner, List<BeatmapInfo> maps)
        {
            using (DanDialog d = new DanDialog(maps))
            {
                if (d.ShowDialog(owner) != DialogResult.OK) return null;
                return d.Options;
            }
        }
    }
}
