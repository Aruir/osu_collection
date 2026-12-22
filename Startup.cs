using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// 随 tosu 自动启动。tosu 的插件只是网页，不能启动程序，所以反过来由本程序等 tosu：
//   --watch  登录 Windows 时启动，没有界面，只等 tosu 出现；tosu 一开就以 --tray 启动主程序。
//   --tray   主程序在托盘里后台运行（不弹窗口），tosu 退出后自动退出。
//   --install-autostart / --uninstall-autostart  开关自动启动（托盘菜单里也能切换）。
// 自动启动只写当前用户的 Run 注册表项，不需要管理员权限，不修改 tosu。
namespace OsuFilterSync
{
    internal static class AutoStart
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string Name = "osu_filter_sync";
        private const string WatchMutex = "Local\\osu_filter_sync_watch";
        private const string StopEvent = "Local\\osu_filter_sync_watch_stop";
        public const string AppMutex = "Local\\osu_filter_sync_single_instance";

        private static string Command { get { return "\"" + Application.ExecutablePath + "\" --watch"; } }

        public static bool Enabled
        {
            get
            {
                try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(Name) != null; }
                catch { return false; }
            }
        }

        public static void Set(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(Name, Command);
                else k.DeleteValue(Name, false);
            }
            if (on) StartWatcher();
            else StopWatcher();
        }

        /// <summary>程序换了文件夹时，把自动启动指向新位置。</summary>
        public static void Refresh()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null || k.GetValue(Name) == null) return;
                    if (!string.Equals(k.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase))
                    {
                        k.SetValue(Name, Command);
                        StopWatcher(); // 旧位置的等待进程
                    }
                }
                StartWatcher();
            }
            catch (Exception ex) { ErrLog.Write("autostart: " + ex.Message); }
        }

        private static void StartWatcher()
        {
            ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, "--watch");
            psi.UseShellExecute = false;
            Process.Start(psi); // 已经有一个在等时，新的会自己退出
        }

        private static void StopWatcher()
        {
            try { using (EventWaitHandle e = EventWaitHandle.OpenExisting(StopEvent)) e.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
        }

        public static int TosuPid()
        {
            int id = 0;
            foreach (Process p in Process.GetProcessesByName("tosu"))
            {
                if (id == 0) id = p.Id;
                p.Dispose();
            }
            return id;
        }

        private static bool AppRunning()
        {
            try { using (Mutex.OpenExisting(AppMutex)) return true; }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch { return true; }
        }

        /// <summary>--watch：等 tosu 出现就启动主程序。每次 tosu 启动只拉起一次，用户手动退出后不会反复弹出来。</summary>
        public static void Watch()
        {
            bool stopCreated;
            using (EventWaitHandle stop = new EventWaitHandle(false, EventResetMode.AutoReset, StopEvent, out stopCreated))
            using (Mutex m = new Mutex(false, WatchMutex))
            {
                bool own;
                try { own = m.WaitOne(3000); } catch (AbandonedMutexException) { own = true; }
                if (!own) return;
                int handled = 0;
                do
                {
                    try
                    {
                        int pid = TosuPid();
                        if (pid != 0 && pid != handled)
                        {
                            handled = pid;
                            if (!AppRunning())
                            {
                                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, "--tray");
                                psi.UseShellExecute = false;
                                using (Process p = Process.Start(psi)) { }
                            }
                        }
                    }
                    catch (Exception ex) { ErrLog.Write("watch: " + ex.Message); }
                }
                while (!stop.WaitOne(2000));
                m.ReleaseMutex();
            }
        }
    }

    internal sealed partial class MainForm
    {
        private const string ShowEvent = "Local\\osu_filter_sync_show";
        private bool trayMode;      // 随 tosu 启动：不显示窗口，关窗口 = 收回托盘，tosu 退出就退出
        private bool trayStarted, trayExit;
        private int tosuGone;
        private NotifyIcon trayIcon;
        private EventWaitHandle showEvent;
        private RegisteredWaitHandle showWait;

        public MainForm(bool tray) : this()
        {
            trayMode = tray;
            InitTray();
        }

        /// <summary>让已经在运行的实例显示窗口（窗口可能藏在托盘里，找不到窗口句柄）。</summary>
        public static bool ShowRunning()
        {
            try { using (EventWaitHandle e = EventWaitHandle.OpenExisting(ShowEvent)) return e.Set(); }
            catch { return false; }
        }

        private void InitTray()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("打开窗口", null, delegate { ShowFromTray(); });
            menu.Items.Add("创建「osu 一键启动」桌面快捷方式", null, delegate { Launcher.CreateShortcut(); });
            menu.Items.Add("安装 / 更新 tosu 插件", null, delegate { Launcher.InstallPluginInteractive((txtPath.Text ?? "").Trim()); });
            ToolStripMenuItem auto = new ToolStripMenuItem("随 tosu 自动启动（开机启动项）");
            auto.Click += delegate
            {
                try { AutoStart.Set(!AutoStart.Enabled); }
                catch (Exception ex) { MessageBox.Show("设置失败：" + ex.Message, "随 tosu 自动启动", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            };
            menu.Items.Add(auto);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { trayExit = true; Close(); });
            menu.Opening += delegate { auto.Checked = AutoStart.Enabled; };

            trayIcon = new NotifyIcon();
            trayIcon.Icon = Icon ?? SystemIcons.Application;
            trayIcon.Text = "osu_filter_sync";
            trayIcon.ContextMenuStrip = menu;
            trayIcon.DoubleClick += delegate { ShowFromTray(); };
            trayIcon.Visible = true;

            bool created;
            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEvent, out created);
            showWait = ThreadPool.RegisterWaitForSingleObject(showEvent, delegate
            {
                try { if (IsHandleCreated) BeginInvoke(new MethodInvoker(ShowFromTray)); } catch (InvalidOperationException) { }
            }, null, Timeout.Infinite, false);

            System.Windows.Forms.Timer remember = new System.Windows.Forms.Timer();
            remember.Interval = 15000;
            remember.Tick += delegate { Launcher.RememberTosu(); };
            remember.Start();

            if (trayMode)
            {
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                t.Interval = 2000;
                t.Tick += delegate
                {
                    // 连续 3 次（约 6 秒）找不到 tosu 才退出：tosu 自动更新时会重启一下。窗口开着时不退出
                    tosuGone = AutoStart.TosuPid() == 0 ? tosuGone + 1 : 0;
                    if (tosuGone >= 3 && !Visible && !busy) { t.Stop(); trayExit = true; Close(); }
                };
                t.Start();
            }
        }

        private void ShowFromTray()
        {
            hiddenByGame = false;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        // 托盘启动：建好窗口句柄但不显示。Shown 事件不会触发，所以在这里启动面板和谱面库
        protected override void SetVisibleCore(bool value)
        {
            if (trayMode && !trayStarted)
            {
                trayStarted = true;
                if (!IsHandleCreated) CreateHandle();
                BeginInvoke(new MethodInvoker(StartOverlay));
                value = false;
            }
            base.SetVisibleCore(value);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (trayMode && !trayExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (trayIcon != null) { trayIcon.Visible = false; trayIcon.Dispose(); }
            if (showWait != null) showWait.Unregister(null);
            base.OnFormClosed(e);
        }
    }
}
