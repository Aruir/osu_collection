using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// 一键启动（--launch）：依次打开 tosu、本软件（托盘）和 osu!，已经在运行的跳过。
// 顺便把 tosu-plugin\ 装进 tosu 的 static 目录，这样更新本软件后插件也会一起更新。
// tosu 的位置记在 tosu_dir.txt：运行时自动记住，找不到时让用户选一次。不修改 tosu 的程序和设置。
namespace OsuFilterSync
{
    internal static class Launcher
    {
        private const string PluginName = "osu_filter_sync by FuRoRan";
        private static string BaseDir { get { return AnalyzerService.BaseDir; } }
        private static string TosuDirFile { get { return Path.Combine(BaseDir, "tosu_dir.txt"); } }

        private static void Tell(string text) { MessageBox.Show(text, "osu_filter_sync", MessageBoxButtons.OK, MessageBoxIcon.Information); }

        private static string ReadLine(string file)
        {
            try { return File.Exists(file) ? File.ReadAllText(file, Encoding.UTF8).Trim() : ""; }
            catch { return ""; }
        }

        private static bool IsTosuDir(string dir) { return !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "tosu.exe")); }

        /// <summary>记住正在运行的 tosu 在哪，供一键启动使用。</summary>
        public static void RememberTosu()
        {
            try
            {
                int pid = AutoStart.TosuPid();
                if (pid == 0) return;
                using (Process p = Process.GetProcessById(pid))
                {
                    string dir = Path.GetDirectoryName(p.MainModule.FileName) ?? "";
                    if (IsTosuDir(dir) && !string.Equals(dir, ReadLine(TosuDirFile), StringComparison.OrdinalIgnoreCase))
                        File.WriteAllText(TosuDirFile, dir, new UTF8Encoding(false));
                }
            }
            catch { } // tosu 以管理员身份运行时读不到路径，不影响其它功能
        }

        /// <summary>找 tosu：记住的位置 → osu! 目录下 tosu 开头的文件夹 → 让用户选。返回空串 = 没有。</summary>
        private static string FindTosu(string osuDir, bool ask)
        {
            RememberTosu();
            string dir = ReadLine(TosuDirFile);
            if (IsTosuDir(dir)) return dir;
            try
            {
                if (osuDir.Length > 0)
                    foreach (string d in Directory.GetDirectories(osuDir, "tosu*"))
                        if (IsTosuDir(d)) return d;
            }
            catch { }
            if (!ask) return "";
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "请选择 tosu 所在的文件夹（里面有 tosu.exe）。只需选择一次。";
                dlg.ShowNewFolderButton = false;
                if (dlg.ShowDialog() != DialogResult.OK) return "";
                if (!IsTosuDir(dlg.SelectedPath)) { Tell("这个文件夹里没有 tosu.exe。"); return ""; }
                File.WriteAllText(TosuDirFile, dlg.SelectedPath, new UTF8Encoding(false));
                return dlg.SelectedPath;
            }
        }

        private static string TosuSetting(string tosuDir, string key, string fallback)
        {
            try
            {
                foreach (string line in File.ReadAllLines(Path.Combine(tosuDir, "tosu.env")))
                    if (line.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)) return line.Substring(key.Length + 1).Trim();
            }
            catch { }
            return fallback;
        }

        /// <summary>安装或更新插件。返回 1 = 第一次安装，0 = 已更新或本来就是最新，-1 = 失败。</summary>
        private static int InstallPlugin(string tosuDir)
        {
            string src = Path.Combine(BaseDir, "tosu-plugin", PluginName);
            if (!Directory.Exists(src)) return -1;
            try
            {
                string root = TosuSetting(tosuDir, "STATIC_FOLDER_PATH", "./static").Trim('"');
                string dst = Path.Combine(Path.GetFullPath(Path.Combine(tosuDir, root)), PluginName);
                bool fresh = !Directory.Exists(dst);
                Directory.CreateDirectory(dst);
                foreach (string f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
                return fresh ? 1 : 0;
            }
            catch (Exception ex) { ErrLog.Write("install plugin: " + ex.Message); return -1; }
        }

        // tosu 4.6.0 起才是现在这种覆盖层；更早的版本目录里是 x86 / x64 下的 tosu_overlay.dll。
        // 覆盖层在第一次启用时才下载，目录不存在时无法判断，当作新版处理
        private static bool IsOldTosu(string tosuDir)
        {
            string dir = Path.Combine(tosuDir, "game-overlay");
            try
            {
                return Directory.Exists(dir) && !File.Exists(Path.Combine(dir, "tosu-ingame-overlay.exe")) &&
                    Directory.GetFiles(dir, "tosu_overlay.dll", SearchOption.AllDirectories).Length > 0;
            }
            catch { return false; }
        }

        private static string OverlayHelp(string tosuDir)
        {
            if (IsOldTosu(tosuDir))
                return "插件已复制，但你的 tosu 版本太旧，游戏内面板用不了。\n\n请到 https://tosu.app 下载新版（需要 4.8.0 或更新），" +
                    "或把 tosu.env 里的 ENABLE_AUTOUPDATE 设为 true 后重启 tosu。";
            string s = "tosu 插件已安装。第一次使用还要在游戏里添加一次：\n\n" +
                "1. 进入 osu!，按 " + TosuSetting(tosuDir, "INGAME_OVERLAY_KEYBIND", "Control + Shift + Space") + "（tosu 的覆盖层热键）进入编辑模式；\n" +
                "2. 在空白处点右键，选择「osu_filter_sync 搜索面板」，拖到画面左侧；\n" +
                "3. 再按一次热键退出编辑。之后点画面上的「搜索谱面」就能用了。";
            if (!string.Equals(TosuSetting(tosuDir, "ENABLE_INGAME_OVERLAY", "false"), "true", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(TosuSetting(tosuDir, "ENABLE_GOSU_OVERLAY", "false"), "true", StringComparison.OrdinalIgnoreCase)) // 4.16 及更早的旧名字
                s += "\n\n注意：你的 tosu 还没有开启游戏内覆盖层。请在 tosu 控制台（http://127.0.0.1:24050）的设置里打开 Ingame overlay，再重启 tosu。";
            if (TosuSetting(tosuDir, "SERVER_PORT", "24050") != "24050")
                s += "\n\n注意：你改过 tosu 的 SERVER_PORT。tosu 的游戏内覆盖层只支持默认端口 24050，请改回来，否则所有插件都不会显示。";
            return s;
        }

        /// <summary>托盘菜单：安装 / 更新插件。</summary>
        public static void InstallPluginInteractive(string osuDir)
        {
            string tosu = FindTosu(osuDir, true);
            if (tosu.Length == 0) return;
            int r = InstallPlugin(tosu);
            if (r < 0) Tell("插件安装失败，详情见 error.log。\n也可以手动把 tosu-plugin 里的文件夹复制到 tosu 的 static 文件夹。");
            else if (r == 1) Tell(OverlayHelp(tosu));
            else Tell("插件已是最新。如果 tosu 正在运行，请重启 tosu 生效。");
        }

        /// <summary>--launch。返回 false = 缺少必要条件，已提示用户。</summary>
        public static bool Run()
        {
            string osu = ReadLine(Path.Combine(BaseDir, "osu_dir.txt"));
            if (osu.Length == 0 || !File.Exists(Path.Combine(osu, "osu!.exe")))
            {
                Tell("还不知道 osu! 在哪里。\n请先双击打开 osu_filter_sync.exe，点「浏览…」选择 osu! 目录，之后再用一键启动。");
                return false;
            }
            string tosu = FindTosu(osu, true);
            if (tosu.Length > 0)
            {
                if (InstallPlugin(tosu) == 1) Tell(OverlayHelp(tosu));
                if (AutoStart.TosuPid() == 0)
                {
                    Start(Path.Combine(tosu, "tosu.exe"), ProcessWindowStyle.Minimized);
                    Thread.Sleep(3000); // tosu 可能会打开浏览器控制台，等它先弹出来，免得抢走 osu! 的全屏焦点
                }
            }
            if (Collector.FindOsuProcessId() == 0) Start(Path.Combine(osu, "osu!.exe"), ProcessWindowStyle.Normal);
            return true;
        }

        private static void Start(string exe, ProcessWindowStyle style)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe);
                psi.WorkingDirectory = Path.GetDirectoryName(exe);
                psi.UseShellExecute = true;
                psi.WindowStyle = style;
                using (Process p = Process.Start(psi)) { }
            }
            catch (Exception ex) { Tell("无法启动 " + Path.GetFileName(exe) + "：" + ex.Message); }
        }

        public static void CreateShortcut()
        {
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "osu 一键启动.lnk");
                Type t = Type.GetTypeFromProgID("WScript.Shell", true);
                object shell = Activator.CreateInstance(t);
                object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                Set(lnk, "TargetPath", Application.ExecutablePath);
                Set(lnk, "Arguments", "--launch");
                Set(lnk, "WorkingDirectory", BaseDir);
                Set(lnk, "Description", "启动 osu!、tosu 和 osu_filter_sync");
                lnk.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
                Tell("已在桌面创建「osu 一键启动」。\n以后双击它，就会一起打开 osu!、tosu 和本软件。");
            }
            catch (Exception ex) { Tell("创建快捷方式失败：" + ex.Message); }
        }

        private static void Set(object o, string name, object value)
        {
            o.GetType().InvokeMember(name, BindingFlags.SetProperty, null, o, new object[] { value });
        }
    }
}
