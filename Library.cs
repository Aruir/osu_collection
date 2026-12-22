using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// 自动谱面库：记住 osu! 目录、启动后自动扫描、监视 Songs 自动加入新谱面、后台分析没分析过的谱面。
// osu! 开着时照常工作；打图时全部暂停（正在跑的分析会立即停下，之后从缓存继续）。
// overlay.ini 里 auto=0 可关闭。
namespace OsuFilterSync
{
    internal sealed partial class MainForm
    {
        private const int LibChunk = 1000; // 每批分析的谱面数。批次大才不用反复冷启动；需要让位时会直接停掉，已完成的结果保留

        private System.Windows.Forms.Timer libTimer;
        private FileSystemWatcher libWatcher;
        private readonly object libLock = new object();
        private readonly Dictionary<string, int> libDirty = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 路径 → 已重试次数
        private readonly HashSet<string> libFailed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);               // 分析失败过的 MD5，本次运行不再自动重试
        private DateTime libLastEvent = DateTime.MinValue;
        private bool libResync;
        private volatile bool libForeground;
        // 有新谱面等着加入列表（已安静 2 秒）：让正在跑的大批分析先停一下
        private bool libDirtyReady { get { lock (libLock) return (libDirty.Count > 0 || libResync) && (DateTime.UtcNow - libLastEvent).TotalSeconds >= 2; } }
        private Thread libThread;              // 正在解析新文件或分析的后台线程
        private bool libCallingScan;           // 自动库触发的扫描：不跑手动分析的整套流程，交给 LibAnalyze 后台按空闲/打图暂停调度
        private volatile bool libWorking, libPlaying, libClosing, libAnalyzing, libSlow;
        private DateTime libRefreshed = DateTime.MinValue;
        private string libText = "";
        private string libSeenDir = "", libScannedDir = "";
        private DateTime libSeenAt = DateTime.MinValue, libPauseUntil = DateTime.MinValue, libNextDetect = DateTime.MinValue;

        private string LibDirFile { get { return Path.Combine(AnalyzerService.BaseDir, "osu_dir.txt"); } }

        private void StartLibrary()
        {
            if (!ovConfig.Auto) return;
            if ((txtPath.Text ?? "").Trim().Length == 0)
            {
                try { if (File.Exists(LibDirFile)) txtPath.Text = File.ReadAllText(LibDirFile, Encoding.UTF8).Trim(); }
                catch (Exception ex) { ErrLog.Write("osu_dir: " + ex.Message); }
            }
            libTimer = new System.Windows.Forms.Timer();
            libTimer.Interval = 500;
            libTimer.Tick += delegate
            {
                try { LibTick(); }
                catch (Exception ex) { ErrLog.Write("library: " + ex); }
            };
            libTimer.Start();
        }

        private void StopLibrary()
        {
            libClosing = true;
            if (libTimer != null) libTimer.Stop();
            if (libWatcher != null) { libWatcher.Dispose(); libWatcher = null; }
            Thread t = libThread;
            if (t != null) t.Join(1500); // 等后台分析结束它启动的 node 进程
        }

        /// <summary>正在运行的 osu! 所在目录；没有则返回空串。</summary>
        private static string LibDetectOsuDir()
        {
            try
            {
                int pid = Collector.FindOsuProcessId();
                if (pid == 0) return "";
                using (Process p = Process.GetProcessById(pid))
                {
                    string dir = Path.GetDirectoryName(p.MainModule.FileName) ?? "";
                    return Directory.Exists(Path.Combine(dir, "Songs")) ? dir : "";
                }
            }
            catch (Exception ex) { ErrLog.Write("detect osu dir: " + ex.Message); return ""; }
        }

        private void LibTick()
        {
            libForeground = OverlayHooks.ForegroundIsOsu();
            bool blind = libForeground && !GameStateKnown(); // 没有注入 hook：不知道是否在打图，按正在打图处理
            libPlaying = blind || IsGamePlaying();
            if (busy) return;
            if (libPlaying) { if (libWorking || LibPending() > 0) libText = blind ? "osu! 在前台但没有注入，后台分析已暂停" : "打图中，后台分析已暂停"; return; }
            if (libWorking)
            {
                // 分析进行中：每 4 秒把已完成的结果刷新到列表
                if (libAnalyzing && (DateTime.UtcNow - libRefreshed).TotalSeconds >= 4 && !LibCombosOpen())
                {
                    libText = "后台分析中，还剩 " + LibPending() + " 个难度";
                    LibRefresh();
                }
                return;
            }

            string dir = (txtPath.Text ?? "").Trim();
            if (dir.Length == 0 && DateTime.UtcNow > libNextDetect)
            {
                libNextDetect = DateTime.UtcNow.AddSeconds(5);
                dir = LibDetectOsuDir();
                if (dir.Length > 0) txtPath.Text = dir;
            }
            if (dir != libSeenDir) { libSeenDir = dir; libSeenAt = DateTime.UtcNow; return; }
            if (allItems == null)
            {
                // 目录稳定 1.5 秒（没有正在手动输入）后自动扫描一次
                if (dir.Length == 0 || dir == libScannedDir || (DateTime.UtcNow - libSeenAt).TotalSeconds < 1.5) return;
                if (!Directory.Exists(Path.Combine(dir, "Songs"))) return;
                LibScan(dir);
                return;
            }
            LibWatch(dir);
            if (LibCombosOpen()) return; // 正在用下拉框，先别刷新它
            if (LibFlush()) return;
            LibAnalyze();
        }

        private void LibScan(string dir)
        {
            libScannedDir = dir;
            LibWatch(dir); // 先监视再扫描，扫描期间下载的谱面也不会漏
            libCallingScan = true;
            try { btnScan_Click(this, EventArgs.Empty); }
            finally { libCallingScan = false; }
        }

        private bool LibCombosOpen()
        {
            return cboRcMinVal.DroppedDown || cboRcMaxVal.DroppedDown || cboDlnMinVal.DroppedDown || cboDlnMaxVal.DroppedDown;
        }

        // ---------------------------- 监视 Songs ----------------------------
        private void LibWatch(string dir)
        {
            string songs = Path.Combine(dir, "Songs");
            if (libWatcher != null && string.Equals(libWatcher.Path, songs, StringComparison.OrdinalIgnoreCase)) return;
            if (libWatcher != null) { libWatcher.Dispose(); libWatcher = null; }
            lock (libLock) { libDirty.Clear(); libResync = false; }
            try
            {
                FileSystemWatcher w = new FileSystemWatcher(songs);
                w.IncludeSubdirectories = true;
                w.InternalBufferSize = 65536;
                w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite;
                w.Created += delegate(object s, FileSystemEventArgs e) { LibMark(e.FullPath); };
                w.Changed += delegate(object s, FileSystemEventArgs e) { if (LibIsOsu(e.FullPath)) LibMark(e.FullPath); };
                w.Deleted += delegate(object s, FileSystemEventArgs e) { LibMark(e.FullPath); };
                w.Renamed += delegate(object s, RenamedEventArgs e) { LibMark(e.OldFullPath); LibMark(e.FullPath); };
                w.Error += delegate { lock (libLock) { libResync = true; libLastEvent = DateTime.UtcNow; } }; // 事件太多溢出：改为整体对比
                w.EnableRaisingEvents = true;
                libWatcher = w;
                File.WriteAllText(LibDirFile, dir, new UTF8Encoding(false));
            }
            catch (Exception ex) { ErrLog.Write("watch songs: " + ex.Message); }
        }

        private static bool LibIsOsu(string path) { return path.EndsWith(".osu", StringComparison.OrdinalIgnoreCase); }

        private static readonly HashSet<string> LibIgnore = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".ogg", ".wav", ".flac", ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".osb", ".osz", ".osk", ".avi", ".mp4", ".flv", ".wmv", ".mkv", ".ini", ".db", ".txt", ".tmp"
        };

        // 只关心 .osu 和文件夹（整个文件夹移动 / 删到回收站时只有文件夹事件）。文件夹名里常带点（如 "feat. xxx"），
        // 而且删掉后已无法判断是不是文件夹，所以只按扩展名排除常见的素材文件
        private void LibMark(string path)
        {
            if (LibIgnore.Contains(Path.GetExtension(path) ?? "")) return;
            lock (libLock) { libDirty[path] = 0; libLastEvent = DateTime.UtcNow; }
        }

        /// <summary>有文件变化且已安静 2 秒时，在后台解析并合并。返回是否开始了处理。</summary>
        private bool LibFlush()
        {
            Dictionary<string, int> batch;
            bool resync;
            lock (libLock)
            {
                if ((libDirty.Count == 0 && !libResync) || (DateTime.UtcNow - libLastEvent).TotalSeconds < 2) return false;
                batch = new Dictionary<string, int>(libDirty, StringComparer.OrdinalIgnoreCase);
                libDirty.Clear();
                resync = libResync;
                libResync = false;
            }
            HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (resync) for (int i = 0; i < allItems.Count; i++) known.Add(allItems[i].FullPath);
            string songs = libWatcher != null ? libWatcher.Path : "";
            LibRun(delegate
            {
                List<string> gone = new List<string>();
                List<BeatmapInfo> found = new List<BeatmapInfo>();
                if (resync && songs.Length > 0)
                {
                    foreach (string f in Directory.EnumerateFiles(songs, "*.osu", SearchOption.AllDirectories))
                        if (!known.Remove(f)) batch[f] = 0;
                    foreach (string f in known) batch[f] = 0; // 剩下的是已经不存在的
                }
                Dictionary<string, int> files = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, int> kv in batch)
                {
                    if (!LibIsOsu(kv.Key) && Directory.Exists(kv.Key))
                    {
                        try { foreach (string f in Directory.EnumerateFiles(kv.Key, "*.osu", SearchOption.AllDirectories)) files[f] = kv.Value; }
                        catch (IOException) { LibRetry(kv.Key, kv.Value); }
                    }
                    else if (File.Exists(Scanner.LongPath(kv.Key))) files[kv.Key] = kv.Value;
                    else gone.Add(kv.Key);
                }
                foreach (KeyValuePair<string, int> kv in files)
                {
                    if (!LibIsOsu(kv.Key)) continue;
                    try
                    {
                        BeatmapInfo b = Scanner.ParseOsu(kv.Key);
                        if (b != null && b.Mode == 3 && b.Total > 0) found.Add(b);
                        else gone.Add(kv.Key);
                    }
                    catch (IOException) { LibRetry(kv.Key, kv.Value); } // osu! 还在写这个文件，稍后再试
                    catch (Exception ex) { ErrLog.Write("parse " + kv.Key + ": " + ex.Message); }
                }
                LibPost(delegate { LibMerge(found, gone); });
            });
            return true;
        }

        private void LibRetry(string path, int tries)
        {
            if (tries >= 5) { ErrLog.Write("无法读取谱面：" + path); return; }
            lock (libLock) { if (!libDirty.ContainsKey(path)) libDirty[path] = tries + 1; libLastEvent = DateTime.UtcNow; }
        }

        private void LibMerge(List<BeatmapInfo> found, List<string> gone)
        {
            if (allItems == null) return;
            if (busy) // 期间开始了手动扫描 / 分析：放回去，等它结束
            {
                lock (libLock)
                {
                    for (int i = 0; i < found.Count; i++) libDirty[found[i].FullPath] = 0;
                    for (int i = 0; i < gone.Count; i++) libDirty[gone[i]] = 0;
                }
                return;
            }
            Dictionary<string, BeatmapInfo> byPath = new Dictionary<string, BeatmapInfo>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < found.Count; i++) byPath[found[i].FullPath] = found[i];
            HashSet<string> goneSet = new HashSet<string>(gone, StringComparer.OrdinalIgnoreCase);
            List<string> goneDirs = new List<string>();
            for (int i = 0; i < gone.Count; i++) if (!LibIsOsu(gone[i])) goneDirs.Add(gone[i].TrimEnd('\\') + "\\");

            List<BeatmapInfo> next = new List<BeatmapInfo>(allItems.Count + found.Count);
            HashSet<string> md5s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int removed = 0, added = 0;
            for (int i = 0; i < allItems.Count; i++)
            {
                BeatmapInfo b = allItems[i], n;
                string path = b.FullPath ?? "";
                bool drop = goneSet.Contains(path) || (byPath.TryGetValue(path, out n) && !string.Equals(n.Md5, b.Md5, StringComparison.OrdinalIgnoreCase));
                for (int k = 0; !drop && k < goneDirs.Count; k++) drop = path.StartsWith(goneDirs[k], StringComparison.OrdinalIgnoreCase);
                if (drop) { removed++; continue; }
                next.Add(b);
                md5s.Add(b.Md5);
            }
            foreach (BeatmapInfo b in byPath.Values)
            {
                if (!md5s.Add(b.Md5)) continue; // 同一张图已经在列表里
                AnalyzerService.ApplyCache(b);
                next.Add(b);
                added++;
            }
            if (added == 0 && removed == 0) return;
            next.Sort(delegate(BeatmapInfo a, BeatmapInfo b)
            {
                int c = string.Compare(a.DisplayTitle, b.DisplayTitle, StringComparison.CurrentCultureIgnoreCase);
                if (c == 0) c = string.Compare(a.Version, b.Version, StringComparison.CurrentCultureIgnoreCase);
                return c != 0 ? c : string.Compare(a.Md5, b.Md5, StringComparison.Ordinal);
            });
            allItems = next;
            if (lastResult != null) { lastResult.FilesTotal += added - removed; lastResult.Parsed += added - removed; }
            LibRefresh();
            lblProgress.Text = "谱面库已更新：新增 " + added + " 个难度，移除 " + removed + " 个";
            if (added > 0) OvSay("发现 " + added + " 个新难度，已加入列表");
        }

        // ---------------------------- 后台分析 ----------------------------
        private static bool LibNeedsAnalysis(BeatmapInfo b) { return !(b.Analyzed && b.DominantKnown); }

        private int LibPending()
        {
            int n = 0;
            if (allItems != null)
                for (int i = 0; i < allItems.Count; i++)
                    if (LibNeedsAnalysis(allItems[i]) && !libFailed.Contains(allItems[i].Md5)) n++;
            return n;
        }

        private void LibAnalyze()
        {
            int pending = LibPending();
            if (pending == 0) { libText = ""; return; }
            string why;
            if (DateTime.UtcNow < libPauseUntil) return;
            if (!AnalyzerService.Available(out why)) { libText = pending + " 个难度未分析：" + why; libPauseUntil = DateTime.UtcNow.AddMinutes(1); return; }
            List<BeatmapInfo> batch = new List<BeatmapInfo>();
            for (int i = 0; i < allItems.Count && batch.Count < LibChunk; i++)
                if (LibNeedsAnalysis(allItems[i]) && !libFailed.Contains(allItems[i].Md5)) batch.Add(allItems[i]);
            libText = "后台分析中，还剩 " + pending + " 个难度";
            // osu! 在前台（选歌）时用一半核心，保证画面流畅；切出去或没开 osu! 时几乎用满
            libSlow = libForeground;
            int cores = Environment.ProcessorCount;
            int threads = Math.Max(1, Math.Min(16, libSlow ? cores / 2 : cores - 1));
            libAnalyzing = true;
            libRefreshed = DateTime.UtcNow;
            LibRun(delegate
            {
                string error = null;
                bool cancelled = false;
                try { AnalyzerService.Analyze(batch, null, delegate { return libPlaying || libClosing || busy || libDirtyReady || libSlow != libForeground; }, threads); }
                catch (OperationCanceledException) { cancelled = true; }
                catch (Exception ex) { error = ex.Message; ErrLog.Write("auto analyze: " + ex.Message); }
                libAnalyzing = false;
                LibPost(delegate
                {
                    if (error != null) { libText = "后台分析出错，1 分钟后重试：" + error; libPauseUntil = DateTime.UtcNow.AddMinutes(1); }
                    else if (!cancelled)
                        for (int i = 0; i < batch.Count; i++) if (LibNeedsAnalysis(batch[i])) libFailed.Add(batch[i].Md5);
                    if (!busy) LibRefresh();
                });
            });
        }

        private void LibRefresh()
        {
            libRefreshed = DateTime.UtcNow;
            PopulateDifficultyValues();
            ApplyFilters();
        }

        // ---------------------------- 线程 ----------------------------
        private void LibRun(MethodInvoker work)
        {
            libWorking = true;
            libThread = new Thread(delegate()
            {
                try { work(); }
                catch (Exception ex) { ErrLog.Write("library thread: " + ex); }
                finally { libWorking = false; }
            });
            libThread.IsBackground = true;
            libThread.Priority = ThreadPriority.BelowNormal;
            libThread.Name = "Library";
            libThread.Start();
        }

        // 界面线程处理完才算这一轮结束，避免下一轮拿到旧状态
        private void LibPost(MethodInvoker action)
        {
            if (libClosing || IsDisposed || !IsHandleCreated) return;
            IAsyncResult r = BeginInvoke(new MethodInvoker(delegate
            {
                try { action(); }
                catch (Exception ex) { ErrLog.Write("library ui: " + ex); }
            }));
            while (!r.AsyncWaitHandle.WaitOne(100)) if (libClosing) return;
        }
    }
}
