using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace OsuFilterSync
{
    /// <summary>深色紫黑主题（参考 osu!trainer 风格）：统一配色 + 自绘圆角按钮/复选框/选项卡/列表/进度条。</summary>
    internal static class UiTheme
    {
        public static readonly Color Bg = Color.FromArgb(23, 21, 35);
        public static readonly Color BgPanel = Color.FromArgb(34, 30, 52);
        public static readonly Color BgInput = Color.FromArgb(27, 24, 43);
        public static readonly Color Border = Color.FromArgb(64, 56, 98);
        public static readonly Color Text = Color.FromArgb(240, 238, 252);
        public static readonly Color Muted = Color.FromArgb(156, 148, 190);
        public static readonly Color Accent = Color.FromArgb(124, 92, 255);
        public static readonly Color Accent2 = Color.FromArgb(166, 116, 255);
        public static readonly Color Magenta = Color.FromArgb(255, 79, 163);
        public static readonly Color Magenta2 = Color.FromArgb(214, 52, 132);
        public static readonly Color Cyan = Color.FromArgb(52, 214, 198);
        public static readonly Color Danger = Color.FromArgb(255, 107, 138);
        public static readonly Color Success = Color.FromArgb(79, 224, 143);
        public static readonly Color RowBg = Color.FromArgb(28, 25, 44);
        public static readonly Color RowAlt = Color.FromArgb(24, 21, 39);
        public static readonly Color RowSel = Color.FromArgb(54, 45, 96);
        public static readonly Color BtnSecondary = Color.FromArgb(44, 39, 66);
        public static readonly Color BtnSecondary2 = Color.FromArgb(35, 31, 54);
        public static readonly Color BtnDisabled = Color.FromArgb(43, 39, 62);
        public static readonly Color BtnDisabledText = Color.FromArgb(120, 112, 152);

        private enum BtnKind { Primary, Magenta, Secondary }

        private static readonly Dictionary<Control, BtnKind> BtnKinds = new Dictionary<Control, BtnKind>();
        private static readonly HashSet<Control> Painted = new HashSet<Control>();
        private static readonly Dictionary<Control, bool> Hover = new Dictionary<Control, bool>();
        private static readonly Dictionary<Control, bool> Down = new Dictionary<Control, bool>();
        private static readonly HashSet<ListView> LvHooked = new HashSet<ListView>();
        private static readonly Dictionary<ListView, Panel> HeaderFills = new Dictionary<ListView, Panel>();

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

        private delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);
        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc proc, UIntPtr id, IntPtr data);
        [DllImport("comctl32.dll")]
        private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")]
        private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr hbr);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(int color);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);
        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }
        private static SubclassProc HeaderSubclassProcRef;
        private static readonly HashSet<IntPtr> HeaderHooked = new HashSet<IntPtr>();

        private static IntPtr HeaderSubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
        {
            if (msg == 0x0014) // WM_ERASEBKGND
            {
                try
                {
                    RECT rc;
                    if (GetClientRect(hwnd, out rc))
                    {
                        IntPtr br = CreateSolidBrush(0x0042242A); // (42,36,66) BGR
                        FillRect(wParam, ref rc, br);
                        DeleteObject(br);
                    }
                }
                catch { }
                return (IntPtr)1;
            }
            return DefSubclassProc(hwnd, msg, wParam, lParam);
        }

        private static void SubclassListHeader(ListView lv)
        {
            try
            {
                if (!lv.IsHandleCreated) return;
                IntPtr hdr = SendMessage(lv.Handle, 0x101F, IntPtr.Zero, IntPtr.Zero);
                if (hdr == IntPtr.Zero) return;
                if (!HeaderHooked.Add(hdr)) return;
                if (HeaderSubclassProcRef == null) HeaderSubclassProcRef = HeaderSubclassProc;
                SetWindowSubclass(hdr, HeaderSubclassProcRef, (UIntPtr)1, IntPtr.Zero);
            }
            catch { }
        }

        public static void EnableDoubleBuffer(Control c)
        {
            try
            {
                PropertyInfo pi = typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic);
                if (pi != null) pi.SetValue(c, true, null);
            }
            catch { }
        }

        /// <summary>应用深色主题。main=true 时额外绘制顶部渐变细线并启用双缓冲。</summary>
        public static void Apply(Form form, bool main = false)
        {
            if (form == null) return;
            form.BackColor = Bg;
            form.ForeColor = Text;
            form.HandleCreated += delegate { SetDarkTitle(form); };
            if (form.IsHandleCreated) SetDarkTitle(form);
            if (main)
            {
                EnableDoubleBuffer(form);
                form.Paint += delegate(object s, PaintEventArgs pe)
                {
                    int w = Math.Max(2, form.ClientSize.Width);
                    Rectangle r = new Rectangle(0, 0, w, 3);
                    using (LinearGradientBrush br = new LinearGradientBrush(new Rectangle(0, 0, w, 3), Accent, Magenta, 0f))
                        pe.Graphics.FillRectangle(br, r);
                };
            }
            StyleTree(form);
        }

        private static void SetDarkTitle(Form f)
        {
            try
            {
                if (!f.IsHandleCreated) return;
                int v = 1;
                DwmSetWindowAttribute(f.Handle, 20, ref v, 4);
            }
            catch { }
        }

        private static void StyleTree(Control parent)
        {
            Control[] kids = new Control[parent.Controls.Count];
            parent.Controls.CopyTo(kids, 0);
            foreach (Control c in kids)
            {
                if (c is GroupBox) { ThemeGroupBox((GroupBox)c); StyleTree(c); }
                else if (c is ListView) { ThemeListView((ListView)c); }
                else if (c is Button && !(c is CheckBox) && !(c is RadioButton)) { ThemeButton((Button)c); }
                else if (c is CheckBox) { ThemeCheckBox((CheckBox)c); }
                else if (c is RadioButton) { ThemeRadio((RadioButton)c); }
                else if (c is Label) { ThemeLabel((Label)c); }
                else if (c is TextBox) { ThemeTextBox((TextBox)c); }
                else if (c is ComboBox) { ThemeCombo((ComboBox)c); }
                else if (c is NumericUpDown) { ThemeNud((NumericUpDown)c); StyleTree(c); }
                else if (c is Panel) { c.BackColor = BgPanel; StyleTree(c); }
                else { StyleTree(c); }
            }
        }

        // ---------------- Labels / inputs ----------------

        private static bool IsGrayish(Color c)
        {
            return Math.Abs(c.R - c.G) < 22 && Math.Abs(c.G - c.B) < 32 && c.R < 180;
        }

        private static void ThemeLabel(Label l)
        {
            l.BackColor = Color.Transparent;
            string n = l.Name ?? "";
            if (n == "lblWarn") { l.ForeColor = Danger; return; }
            if (n == "lblProgress" || n == "lblZoom" || n == "lblSelected" || n == "lblDrag")
            { l.ForeColor = Muted; return; }
            if (n == "lblCur") { l.ForeColor = Cyan; return; }
            if (n == "lblProgress" || n == "lblOsuStatus" || n == "lblSummary") { l.ForeColor = Text; return; }
            if (n == "lblBpm" || n == "lblGapNow" || n == "lblSuffixPreview"
                || n == "lblBpmOld" || n == "lblBpmCap" || n == "lblSuffix" || n == "lblFile")
            { l.ForeColor = Cyan; return; }
            if (n == "lblTarget" || n == "lblNote") { l.ForeColor = Text; return; }
            Color cur = l.ForeColor;
            if (IsGrayish(cur)) l.ForeColor = Muted;
            else if (cur != Color.Transparent) l.ForeColor = Text;
        }

        private static void ThemeTextBox(TextBox t)
        {
            t.BorderStyle = BorderStyle.FixedSingle;
            t.BackColor = BgInput;
            t.ForeColor = Text;
        }

        private static void ThemeNud(NumericUpDown n)
        {
            n.BackColor = BgInput;
            n.ForeColor = Text;
            n.BorderStyle = BorderStyle.FixedSingle;
        }

        private static void ThemeCombo(ComboBox c)
        {
            c.BackColor = BgInput;
            c.ForeColor = Text;
            c.FlatStyle = FlatStyle.Flat;
            if (c.DropDownStyle == ComboBoxStyle.DropDownList)
            {
                c.DrawMode = DrawMode.OwnerDrawFixed;
                c.DrawItem += ComboDrawItem;
                c.ItemHeight = Math.Max(c.ItemHeight, c.Font.Height + 2);
            }
        }

        private static void ComboDrawItem(object sender, DrawItemEventArgs e)
        {
            ComboBox cb = (ComboBox)sender;
            Graphics g = e.Graphics;
            bool sel = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            using (SolidBrush br = new SolidBrush(e.Index >= 0 && sel ? Accent : BgInput))
                g.FillRectangle(br, e.Bounds);
            if (e.Index >= 0 && cb.Items[e.Index] != null)
            {
                Rectangle tr = new Rectangle(e.Bounds.Left + 4, e.Bounds.Top, Math.Max(1, e.Bounds.Width - 6), e.Bounds.Height);
                TextRenderer.DrawText(g, cb.GetItemText(cb.Items[e.Index]), cb.Font, tr, Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        // ---------------- Buttons ----------------

        private static void ThemeButton(Button b)
        {
            string name = b.Name ?? "";
            string text = b.Text ?? "";
            BtnKind kind = BtnKind.Secondary;
            if (name == "btnScan" || name == "btnAnalyze" || name == "btnSync" || name == "btnConvert"
                || name == "btnConvertCur" || name == "btnSpeedCur" || name == "btnKeyOk" || text == "确定")
                kind = BtnKind.Primary;
            if (name == "btnInject" || name == "btnSimple" || text == "退出简化")
                kind = BtnKind.Magenta;
            BtnKinds[b] = kind;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.UseVisualStyleBackColor = false;
            b.BackColor = BgPanel;
            b.ForeColor = Text;
            if (Painted.Contains(b)) return;
            Painted.Add(b);
            b.Paint += delegate(object s, PaintEventArgs pe)
            {
                Button btn = (Button)s;
                Graphics g = pe.Graphics;
                g.Clear(btn.Parent != null ? btn.Parent.BackColor : Bg);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Rectangle rect = new Rectangle(0, 0, btn.Width - 1, btn.Height - 1);
                if (rect.Width < 4 || rect.Height < 4) return;
                int rad = Math.Max(3, Math.Min(9, rect.Height / 4));
                bool hov = Hover.ContainsKey(btn) && Hover[btn];
                bool down = Down.ContainsKey(btn) && Down[btn];
                using (GraphicsPath path = RoundRect(rect, rad))
                {
                    if (!btn.Enabled)
                    {
                        using (SolidBrush br = new SolidBrush(BtnDisabled)) g.FillPath(br, path);
                    }
                    else
                    {
                        Color c1, c2;
                        BtnKind k;
                        if (!BtnKinds.TryGetValue(btn, out k)) k = BtnKind.Secondary;
                        if (k == BtnKind.Primary)
                        {
                            c1 = hov ? Color.FromArgb(146, 114, 255) : Accent;
                            c2 = hov ? Color.FromArgb(122, 92, 236) : Accent2;
                        }
                        else if (k == BtnKind.Magenta)
                        {
                            c1 = hov ? Color.FromArgb(255, 104, 180) : Magenta;
                            c2 = hov ? Color.FromArgb(235, 72, 152) : Magenta2;
                        }
                        else
                        {
                            c1 = hov ? Color.FromArgb(62, 55, 96) : BtnSecondary;
                            c2 = hov ? Color.FromArgb(50, 44, 78) : BtnSecondary2;
                        }
                        if (down)
                        {
                            c1 = Color.FromArgb(Math.Max(0, c1.R - 18), Math.Max(0, c1.G - 18), Math.Max(0, c1.B - 18));
                            c2 = c1;
                        }
                        using (LinearGradientBrush br = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(2, btn.Width), Math.Max(2, btn.Height)), c1, c2, 90f))
                            g.FillPath(br, path);
                        using (Pen pen = new Pen(Color.FromArgb(70, 255, 255, 255), 1f)) g.DrawPath(pen, path);
                    }
                    Color tc = btn.Enabled ? Color.White : BtnDisabledText;
                    Rectangle tr = new Rectangle(3, 0, Math.Max(1, btn.Width - 6), btn.Height);
                    TextRenderer.DrawText(g, btn.Text, btn.Font, tr, tc,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
            };
            b.MouseEnter += delegate { Hover[b] = true; b.Invalidate(); };
            b.MouseLeave += delegate { Hover[b] = false; Down[b] = false; b.Invalidate(); };
            b.MouseDown += delegate { Down[b] = true; b.Invalidate(); };
            b.MouseUp += delegate { Down[b] = false; b.Invalidate(); };
            b.EnabledChanged += delegate { b.Invalidate(); };
        }

        // ---------------- CheckBox / RadioButton ----------------

        private static int GlyphPx(Graphics g)
        {
            int gw = (int)Math.Round(13.0 * (g.DpiY / 96.0));
            return Math.Max(12, gw);
        }

        private static void PaintCheck(Control c, Graphics g)
        {
            bool radio = c is RadioButton;
            CheckBox chk = c as CheckBox;
            RadioButton rb = c as RadioButton;
            bool isChecked = chk != null ? chk.Checked : (rb != null && rb.Checked);
            g.Clear(c.Parent != null ? c.Parent.BackColor : BgPanel);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int gw = GlyphPx(g);
            int gap = (int)Math.Round(gw * 3.0 / 13.0);
            Size need = TextRenderer.MeasureText(g, c.Text, c.Font, new Size(10000, 1000),
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            int over = gw + gap + need.Width - c.Width;
            if (over > 0 && gap > 2) { int cut = Math.Min(over, gap - 2); gap -= cut; over -= cut; }
            if (over > 0 && gw > 10) { int cut = Math.Min(over, gw - 10); gw -= cut; over -= cut; }
            if (over > 0 && gw > 7) { int cut = Math.Min(over, gw - 7); gw -= cut; over -= cut; }
            int tx = gw + gap;
            if (tx + need.Width > c.Width + 2) tx = Math.Max(1, c.Width - need.Width);
            if (tx < gw + 1) gw = Math.Max(6, tx - 1);
            if (tx < gw) tx = gw;
            int y = Math.Max(0, (c.Height - gw) / 2);
            Rectangle br = new Rectangle(0, y, gw, gw);
            bool hov = Hover.ContainsKey(c) && Hover[c];
            if (radio)
            {
                using (GraphicsPath p = new GraphicsPath())
                {
                    p.AddEllipse(br);
                    if (isChecked)
                    {
                        using (SolidBrush fb = new SolidBrush(c.Enabled ? Accent : BtnDisabled)) g.FillPath(fb, p);
                        using (SolidBrush dot = new SolidBrush(Color.White))
                        {
                            int d = Math.Max(4, (int)Math.Round(gw * 0.42));
                            g.FillEllipse(dot, br.X + (gw - d) / 2, br.Y + (gw - d) / 2, d, d);
                        }
                    }
                    else
                    {
                        using (SolidBrush fb = new SolidBrush(BgInput)) g.FillPath(fb, p);
                        using (Pen pen = new Pen(hov && c.Enabled ? Accent : Border, Math.Max(1f, gw * 0.09f))) g.DrawPath(pen, p);
                    }
                }
            }
            else
            {
                using (GraphicsPath p = RoundRect(br, Math.Max(2, gw / 4)))
                {
                    if (isChecked)
                    {
                        using (LinearGradientBrush lb = new LinearGradientBrush(br, c.Enabled ? Accent : BtnDisabled,
                            c.Enabled ? Accent2 : Color.FromArgb(60, 54, 86), 90f)) g.FillPath(lb, p);
                    }
                    else
                    {
                        using (SolidBrush fb = new SolidBrush(BgInput)) g.FillPath(fb, p);
                        using (Pen pen = new Pen(hov && c.Enabled ? Accent : Border, Math.Max(1f, gw * 0.09f))) g.DrawPath(pen, p);
                    }
                    if (isChecked)
                    {
                        using (Pen pen = new Pen(Color.White, Math.Max(1.6f, gw * 0.135f)))
                        {
                            pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                            Point[] pts = new Point[]
                            {
                                new Point(br.Left + (int)Math.Round(gw * 0.22), br.Top + (int)Math.Round(gw * 0.52)),
                                new Point(br.Left + (int)Math.Round(gw * 0.42), br.Top + (int)Math.Round(gw * 0.72)),
                                new Point(br.Left + (int)Math.Round(gw * 0.78), br.Top + (int)Math.Round(gw * 0.28))
                            };
                            g.DrawLines(pen, pts);
                        }
                    }
                }
            }
            Rectangle tr = new Rectangle(tx, 0, Math.Max(1, c.Width - tx + 4), c.Height);
            Color tc = c.Enabled ? Text : BtnDisabledText;
            TextRenderer.DrawText(g, c.Text, c.Font, tr, tc,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        private static void ThemeCheckCommon(Control c)
        {
            c.BackColor = Color.Transparent;
            c.ForeColor = Text;
            if (Painted.Contains(c)) return;
            Painted.Add(c);
            c.Paint += delegate(object s, PaintEventArgs pe) { PaintCheck((Control)s, pe.Graphics); };
            c.MouseEnter += delegate { Hover[c] = true; c.Invalidate(); };
            c.MouseLeave += delegate { Hover[c] = false; c.Invalidate(); };
            c.EnabledChanged += delegate { c.Invalidate(); };
        }

        private static void ThemeCheckBox(CheckBox c)
        {
            if (c.AutoSize)
            {
                // 保留原生自动宽度；自绘时文字起点与原生一致（glyph+gap）
            }
            ThemeCheckCommon(c);
            c.CheckedChanged += delegate { c.Invalidate(); };
        }

        private static void ThemeRadio(RadioButton c)
        {
            ThemeCheckCommon(c);
            c.CheckedChanged += delegate { c.Invalidate(); };
        }

        // ---------------- GroupBox ----------------

        private static void ThemeGroupBox(GroupBox gb)
        {
            gb.BackColor = BgPanel;
            gb.ForeColor = Cyan;
            if (Painted.Contains(gb)) return;
            Painted.Add(gb);
            gb.Paint += delegate(object s, PaintEventArgs pe)
            {
                GroupBox g = (GroupBox)s;
                Graphics gr = pe.Graphics;
                gr.Clear(BgPanel);
                gr.SmoothingMode = SmoothingMode.AntiAlias;
                int top = Math.Max(10, g.Font.Height / 2);
                Rectangle r = new Rectangle(1, top, Math.Max(4, g.Width - 3), Math.Max(4, g.Height - top - 2));
                using (GraphicsPath p = RoundRect(r, 8))
                {
                    using (SolidBrush br = new SolidBrush(BgPanel)) gr.FillPath(br, p);
                    using (Pen pen = new Pen(Border, 1f)) gr.DrawPath(pen, p);
                }
                Size ts = TextRenderer.MeasureText(gr, g.Text, g.Font);
                Rectangle cap = new Rectangle(10, 0, ts.Width + 10, top + 2);
                using (SolidBrush br = new SolidBrush(BgPanel)) gr.FillRectangle(br, cap);
                TextRenderer.DrawText(gr, g.Text, g.Font, new Point(15, 0), Cyan, TextFormatFlags.NoPrefix);
            };
        }

        // ---------------- ListView (OwnerDraw) ----------------

        private static void ThemeListView(ListView lv)
        {
            lv.BackColor = RowBg;
            lv.ForeColor = Text;
            lv.BorderStyle = BorderStyle.FixedSingle;
            lv.GridLines = false;
            EnableDoubleBuffer(lv);
            if (!LvHooked.Add(lv)) return;
            lv.OwnerDraw = true;
            lv.HandleCreated += delegate { ApplyListViewColors(lv); SubclassListHeader(lv); };
            if (lv.IsHandleCreated) { ApplyListViewColors(lv); SubclassListHeader(lv); }
            lv.DrawColumnHeader += delegate(object s, DrawListViewColumnHeaderEventArgs e)
            {
                ListView l = (ListView)s;
                Graphics g = e.Graphics;
                using (SolidBrush br = new SolidBrush(Color.FromArgb(42, 36, 66))) g.FillRectangle(br, e.Bounds);
                using (Pen pen = new Pen(Border, 1f))
                    g.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                if (e.Bounds.Width > 8)
                {
                    Rectangle tr = new Rectangle(e.Bounds.Left + 6, e.Bounds.Top, e.Bounds.Width - 8, e.Bounds.Height);
                    Font f = e.Font ?? l.Font;
                    TextRenderer.DrawText(g, e.Header != null ? e.Header.Text : "", f, tr, Color.FromArgb(206, 198, 238),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                }
                // 最右列之后剩余的表头空白区域用同色 Panel 覆盖（原生 header 会留白）
                int total = 0;
                for (int i = 0; i < l.Columns.Count; i++) total += l.Columns[i].Width;
                if (e.Bounds.Right >= total - 2)
                {
                    Panel fill;
                    if (!HeaderFills.TryGetValue(l, out fill))
                    {
                        fill = new Panel();
                        fill.BackColor = Color.FromArgb(42, 36, 66);
                        fill.Paint += delegate(object s2, PaintEventArgs pe2)
                        {
                            using (Pen pen = new Pen(Border, 1f))
                                pe2.Graphics.DrawLine(pen, 0, pe2.Graphics.VisibleClipBounds.Bottom - 1, pe2.Graphics.VisibleClipBounds.Width, pe2.Graphics.VisibleClipBounds.Bottom - 1);
                        };
                        l.Controls.Add(fill);
                        HeaderFills[l] = fill;
                    }
                    int fw = l.ClientSize.Width - total - 2;
                    if (fw > 1)
                    {
                        fill.Bounds = new Rectangle(total, e.Bounds.Top, fw, e.Bounds.Height);
                        fill.Visible = true;
                        fill.BringToFront();
                    }
                    else fill.Visible = false;
                }
            };
            lv.DrawItem += delegate(object s, DrawListViewItemEventArgs e)
            {
                e.DrawDefault = false;
                ListView l = (ListView)s;
                Color bg = e.Item.Selected ? RowSel : (e.ItemIndex % 2 == 0 ? RowBg : RowAlt);
                using (SolidBrush br = new SolidBrush(bg)) e.Graphics.FillRectangle(br, e.Bounds);
            };
            lv.DrawSubItem += delegate(object s, DrawListViewSubItemEventArgs e)
            {
                e.DrawDefault = false;
                ListView l = (ListView)s;
                if (e.Bounds.Width <= 0) return;
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Color fg = e.Item.Selected ? Color.White : Text;
                Rectangle r = e.Bounds;
                int textLeft = r.Left + 5;
                if (e.ColumnIndex == 0 && l.CheckBoxes)
                {
                    int gw = GlyphPx(g);
                    int y = r.Top + (r.Height - gw) / 2;
                    if (y < r.Top) y = r.Top;
                    int x = r.Left + Math.Max(4, gw / 4);
                    Rectangle br = new Rectangle(x, y, gw, gw);
                    bool chk = e.Item.Checked || e.Item.StateImageIndex == 1;
                    using (GraphicsPath p = RoundRect(br, Math.Max(2, gw / 4)))
                    {
                        if (chk)
                        {
                            using (LinearGradientBrush lb = new LinearGradientBrush(br, Accent, Accent2, 90f)) g.FillPath(lb, p);
                            using (Pen pen = new Pen(Color.White, Math.Max(1.6f, gw * 0.135f)))
                            {
                                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                                Point[] pts = new Point[]
                                {
                                    new Point(br.Left + (int)Math.Round(gw * 0.22), br.Top + (int)Math.Round(gw * 0.52)),
                                    new Point(br.Left + (int)Math.Round(gw * 0.42), br.Top + (int)Math.Round(gw * 0.72)),
                                    new Point(br.Left + (int)Math.Round(gw * 0.78), br.Top + (int)Math.Round(gw * 0.28))
                                };
                                g.DrawLines(pen, pts);
                            }
                        }
                        else
                        {
                            using (SolidBrush fb = new SolidBrush(BgInput)) g.FillPath(fb, p);
                            using (Pen pen = new Pen(Border, Math.Max(1f, gw * 0.09f))) g.DrawPath(pen, p);
                        }
                    }
                    textLeft = x + gw + Math.Max(4, gw / 4);
                }
                Rectangle tr = new Rectangle(textLeft, r.Top, Math.Max(1, r.Right - textLeft - 3), r.Height);
                TextRenderer.DrawText(g, e.SubItem != null ? (e.SubItem.Text ?? "") : "", l.Font, tr, fg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            };
        }

        // ---------------- ProgressBar ----------------

        private static void ApplyListViewColors(ListView lv)
        {
            try
            {
                if (!lv.IsHandleCreated) return;
                int col = (RowBg.R) | (RowBg.G << 8) | (RowBg.B << 16);
                SendMessage(lv.Handle, 0x1001, IntPtr.Zero, (IntPtr)col); // LVM_SETBKCOLOR
                lv.Invalidate();
            }
            catch { }
        }

        internal sealed class ThemeProgressBar : Control
        {
            private int val;
            private int max = 100;
            private int min = 0;

            public ThemeProgressBar()
            {
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            }

            public int Minimum { get { return min; } set { min = value; Invalidate(); } }
            public int Maximum { get { return max; } set { max = value; Invalidate(); } }
            public int Value
            {
                get { return val; }
                set
                {
                    if (value < min) value = min;
                    if (value > max) value = max;
                    if (val != value) { val = value; Invalidate(); }
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Parent != null ? Parent.BackColor : Bg);
                Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
                if (r.Width < 4 || r.Height < 4) return;
                int rad = Math.Max(2, r.Height / 2);
                using (GraphicsPath outer = RoundRect(r, rad))
                {
                    using (SolidBrush br = new SolidBrush(BgInput)) g.FillPath(br, outer);
                    double frac = max > min ? (double)(val - min) / (max - min) : 0;
                    if (frac > 1) frac = 1;
                    int w = (int)Math.Round(Width * frac);
                    if (w > 2)
                    {
                        Rectangle fr = new Rectangle(0, 0, w, Height - 1);
                        using (GraphicsPath inner = RoundRect(new Rectangle(0, 0, Math.Max(Math.Min(Width - 1, w), Height - 1), Height - 1), rad))
                        {
                            GraphicsState st = g.Save();
                            g.SetClip(outer);
                            using (LinearGradientBrush gb = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(2, Width), Math.Max(2, Height)), Accent, Magenta, 0f))
                                g.FillRectangle(gb, fr);
                            g.Restore(st);
                        }
                    }
                    using (Pen pen = new Pen(Border, 1f)) g.DrawPath(pen, outer);
                }
            }
        }

        // ---------------- helpers ----------------

        internal static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            int d = Math.Max(1, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            if (d <= 2) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
