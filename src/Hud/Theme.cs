using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Annex.Platform;

namespace Annex.Hud
{
    // Dark "console" look shared by the launcher windows (Selene blue/violet palette).
    // High-contrast mode keeps the system colors and standard controls.
    static class Theme
    {
        public static readonly bool HighContrast = SystemInformation.HighContrast;
        public static readonly Color Background = Pick(Color.FromArgb(13, 15, 20), SystemColors.Window);
        public static readonly Color Rail = Pick(Color.FromArgb(17, 20, 27), SystemColors.Window);
        public static readonly Color Card = Pick(Color.FromArgb(21, 24, 32), SystemColors.Window);
        public static readonly Color Surface = Pick(Color.FromArgb(27, 31, 42), SystemColors.Window);
        public static readonly Color SurfaceHover = Pick(Color.FromArgb(37, 42, 57), SystemColors.Window);
        public static readonly Color Border = Pick(Color.FromArgb(38, 43, 56), SystemColors.WindowText);
        public static readonly Color Text = Pick(Color.FromArgb(205, 214, 244), SystemColors.WindowText);
        public static readonly Color Muted = Pick(Color.FromArgb(157, 166, 193), SystemColors.WindowText);
        public static readonly Color Faint = Pick(Color.FromArgb(112, 121, 148), SystemColors.GrayText);
        public static readonly Color Accent = Pick(Color.FromArgb(137, 180, 250), SystemColors.Highlight);
        public static readonly Color AccentHover = Pick(Color.FromArgb(158, 196, 255), SystemColors.Highlight);
        public static readonly Color AccentHeld = Pick(Color.FromArgb(168, 203, 255), SystemColors.Highlight);
        public static readonly Color Accent2 = Pick(Color.FromArgb(125, 130, 217), SystemColors.Highlight);
        public static readonly Color OnAccent = Pick(Color.FromArgb(13, 15, 20), SystemColors.HighlightText);
        public static readonly Color Good = Pick(Color.FromArgb(166, 227, 161), SystemColors.WindowText);
        public static readonly Color Bad = Pick(Color.FromArgb(243, 139, 168), SystemColors.WindowText);
        public static readonly Color Warn = Pick(Color.FromArgb(249, 226, 175), SystemColors.WindowText);

        static Color Pick(Color dark, Color system) { return HighContrast ? system : dark; }

        // Control.DeviceDpi stays 96 under .NET Framework 4.0 quirks mode (direct csc.exe builds without a 4.7+ config).
        // Query Win32 directly so 125%/150%/200% and Per-Monitor V2 displays always get their true DPI.
        public static int Dpi(Control control)
        {
            if (control != null && control.IsHandleCreated) {
                try {
                    uint d = Win32.GetDpiForWindow(control.Handle);
                    if (d >= 96) return (int)d;
                } catch (EntryPointNotFoundException) { }
                  catch (DllNotFoundException) { }
            }
            try {
                uint sys = Win32.GetDpiForSystem();
                if (sys >= 96) return (int)sys;
            } catch (EntryPointNotFoundException) { }
              catch (DllNotFoundException) { }
            IntPtr dc = Win32.GetDC(IntPtr.Zero);
            if (dc != IntPtr.Zero) {
                try {
                    int logX = Win32.GetDeviceCaps(dc, 88);
                    if (logX >= 96) return logX;
                } finally { Win32.ReleaseDC(IntPtr.Zero, dc); }
            }
            return control != null && control.DeviceDpi >= 96 ? control.DeviceDpi : 96;
        }

        public static float Scale(Control control) { return Dpi(control) / 96f; }

        // Dark title bar (Windows 10 2004+/11) and caption color matching the window (Windows 11).
        // The window stays cloaked until every control has painted once, so it never shows a grey or
        // white frame while the dark theme is still drawing.
        public static Icon AppIcon;

        public static void DarkChrome(Form form, Action afterUncloak = null)
        {
            if (AppIcon != null) form.Icon = AppIcon;
            if (HighContrast) {
                if (afterUncloak != null) form.Shown += delegate { if (!form.IsDisposed) afterUncloak(); };
                return;
            }
            bool revealed = false;
            form.HandleCreated += delegate {
                try {
                    int on = 1; Win32.DwmSetWindowAttribute(form.Handle, 20, ref on, 4);
                    int caption = Background.R | Background.G << 8 | Background.B << 16; Win32.DwmSetWindowAttribute(form.Handle, 35, ref caption, 4);
                    Win32.SetCornerPreference(form.Handle, true);
                    if (!revealed) {
                        int cloak = 1; Win32.DwmSetWindowAttribute(form.Handle, 13, ref cloak, 4);
                    }
                } catch (Exception) { }
            };
            form.Shown += delegate {
                PaintNow(form);
                if (form.IsDisposed || !form.IsHandleCreated) return;
                form.BeginInvoke(new Action(delegate {
                    if (form.IsDisposed || !form.IsHandleCreated) return;
                    PaintNow(form);
                    try { Win32.DwmFlush(); } catch (Exception) { }
                    try { int cloak = 0; Win32.DwmSetWindowAttribute(form.Handle, 13, ref cloak, 4); } catch (Exception) { }
                    revealed = true;
                    if (afterUncloak != null && !form.IsDisposed) afterUncloak();
                }));
            };
        }

        static void PaintNow(Control control)
        {
            if (!control.Visible) return;
            control.Invalidate();
            control.Update();
            foreach (Control child in control.Controls) PaintNow(child);
        }

        // Dark scrollbars for scrollable panels, text boxes and lists.
        public static void DarkScrollbars(Control control)
        {
            if (HighContrast) return;
            EventHandler apply = delegate { try { Win32.SetWindowTheme(control.Handle, "DarkMode_Explorer", null); } catch (Exception) { } };
            if (control.IsHandleCreated) apply(control, EventArgs.Empty); else control.HandleCreated += apply;
        }

        // Inner left/right padding for borderless text boxes.
        public static void TextMargins(TextBox box, int pixels)
        {
            EventHandler apply = delegate { int px = pixels * Theme.Dpi(box) / 96; Win32.SendMessage(box.Handle, 0xD3, (IntPtr)3, (IntPtr)(px | px << 16)); };
            if (box.IsHandleCreated) apply(box, EventArgs.Empty); else box.HandleCreated += apply;
        }

        // Native dark combobox (Windows 10 1903+), including its drop-down list.
        public static void DarkCombo(ComboBox combo)
        {
            if (HighContrast) return;
            EventHandler apply = delegate { try { Win32.SetWindowTheme(combo.Handle, "DarkMode_CFD", null); } catch (Exception) { } };
            if (combo.IsHandleCreated) apply(combo, EventArgs.Empty); else combo.HandleCreated += apply;
        }

        public static GraphicsPath Rounded(RectangleF r, float radius)
        {
            var path = new GraphicsPath(); float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90); path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure(); return path;
        }

        public static ToolStripRenderer MenuRenderer() { return HighContrast ? (ToolStripRenderer)new ToolStripSystemRenderer() : new DarkMenuRenderer(); }

        sealed class DarkMenuColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground { get { return Surface; } }
            public override Color ImageMarginGradientBegin { get { return Surface; } }
            public override Color ImageMarginGradientMiddle { get { return Surface; } }
            public override Color ImageMarginGradientEnd { get { return Surface; } }
            public override Color MenuBorder { get { return Border; } }
            public override Color MenuItemBorder { get { return SurfaceHover; } }
            public override Color MenuItemSelected { get { return SurfaceHover; } }
            public override Color ButtonSelectedHighlight { get { return SurfaceHover; } }
            public override Color ButtonSelectedGradientBegin { get { return SurfaceHover; } }
            public override Color ButtonSelectedGradientEnd { get { return SurfaceHover; } }
            public override Color ButtonSelectedBorder { get { return Border; } }
            public override Color ButtonPressedGradientBegin { get { return Border; } }
            public override Color ButtonPressedGradientEnd { get { return Border; } }
            public override Color SeparatorDark { get { return Border; } }
            public override Color SeparatorLight { get { return Border; } }
            public override Color StatusStripGradientBegin { get { return Rail; } }
            public override Color StatusStripGradientEnd { get { return Rail; } }
        }

        sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
        {
            public DarkMenuRenderer() : base(new DarkMenuColors()) { RoundedEdges = false; }
            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) { e.TextColor = e.Item.Enabled ? Text : Faint; base.OnRenderItemText(e); }
            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                if (e.ToolStrip is StatusStrip) using (var pen = new Pen(Border)) e.Graphics.DrawLine(pen, 0, 0, e.ToolStrip.Width, 0);
                else using (var pen = new Pen(Border)) e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            }
        }
    }

    enum ButtonKind { Primary, Secondary, Danger, Ghost }

    // Rounded, owner-drawn button. Falls back to the standard button in high-contrast mode.
    sealed class AnnexButton : Button
    {
        ButtonKind kind;
        bool hover, down;
        public ButtonKind Kind { get { return kind; } set { if (kind == value) return; kind = value; Invalidate(); } }

        public AnnexButton()
        {
            if (Theme.HighContrast) { FlatStyle = FlatStyle.Standard; return; }
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0; BackColor = Color.Transparent; Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Theme.HighContrast) { base.OnPaint(e); return; }
            if (Width <= 2 || Height <= 2) return;
            var g = e.Graphics;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Background);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = Theme.Scale(this);
            float penWidth = Math.Max(1f, scale);
            float inset = penWidth * 0.5f;
            var rect = new RectangleF(inset, inset, Width - inset * 2f - 0.5f, Height - inset * 2f - 0.5f);
            float radius = kind == ButtonKind.Ghost ? rect.Height / 2f : 8f * scale;
            Color text, border;
            using (var path = Theme.Rounded(rect, radius)) {
                if (kind == ButtonKind.Ghost) {
                    if (Enabled && (hover || down)) {
                        using (var fill = new SolidBrush(Color.FromArgb(down ? 42 : 26, 255, 255, 255)))
                            g.FillPath(fill, path);
                    }
                    border = Enabled && Focused && ShowFocusCues ? Theme.Accent : Color.Transparent;
                    text = !Enabled ? Theme.Faint : (hover || down) ? Theme.Text : Theme.Muted;
                } else if (!Enabled) {
                    using (var fill = new SolidBrush(Color.FromArgb(24, 27, 36))) g.FillPath(fill, path);
                    border = Color.FromArgb(34, 38, 50); text = Theme.Faint;
                } else if (kind == ButtonKind.Primary) {
                    Color fillCol = down ? Theme.AccentHeld : hover ? Theme.AccentHover : Theme.Accent;
                    using (var fill = new SolidBrush(fillCol)) g.FillPath(fill, path);
                    border = Focused && ShowFocusCues ? Theme.Text : Color.Transparent;
                    text = Theme.OnAccent;
                } else if (kind == ButtonKind.Danger) {
                    Color fillCol = down ? Color.FromArgb(84, 243, 139, 168)
                        : hover ? Color.FromArgb(62, 243, 139, 168)
                        : Color.FromArgb(38, 243, 139, 168);
                    using (var fill = new SolidBrush(fillCol)) g.FillPath(fill, path);
                    border = Focused && ShowFocusCues ? Theme.Bad : Color.FromArgb(105, 243, 139, 168);
                    text = Theme.Bad;
                } else {
                    using (var fill = new SolidBrush(down ? Theme.Border : hover ? Theme.SurfaceHover : Theme.Surface)) g.FillPath(fill, path);
                    border = Focused && ShowFocusCues ? Theme.Accent : Color.FromArgb(36, 255, 255, 255);
                    text = Theme.Text;
                }
                if (border != Color.Transparent) using (var pen = new Pen(border, penWidth)) g.DrawPath(pen, path);
            }
            var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
            if (!UseMnemonic) flags |= TextFormatFlags.NoPrefix;
            else if (!ShowKeyboardCues) flags |= TextFormatFlags.HidePrefix;
            using (var font = kind == ButtonKind.Primary && Enabled ? PrimaryFont(Font) : null)
                TextRenderer.DrawText(g, Text, font ?? Font, Rectangle.Round(rect), text, flags);
        }

        static Font PrimaryFont(Font baseFont)
        {
            if (string.Equals(baseFont.Name, "Segoe UI", StringComparison.OrdinalIgnoreCase)) {
                var semi = new Font("Segoe UI Semibold", baseFont.Size, FontStyle.Regular, baseFont.Unit);
                if (semi.Name.IndexOf("Semibold", StringComparison.OrdinalIgnoreCase) >= 0) return semi;
                semi.Dispose();
            }
            return new Font(baseFont, FontStyle.Bold);
        }
    }

    // The Annex mark (picture-in-picture), drawn as vectors so it stays sharp at any DPI.
    sealed class LogoMark : Control
    {
        public LogoMark()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent; TabStop = false; AccessibleRole = AccessibleRole.Graphic; AccessibleName = "Annex logo";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Draw(e.Graphics, ClientRectangle);
        }

        public static void Draw(Graphics g, Rectangle bounds)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float size = Math.Min(bounds.Width, bounds.Height), u = size / 64f;
            float ox = bounds.X + (bounds.Width - size) / 2, oy = bounds.Y + (bounds.Height - size) / 2;
            Func<float, float, float, float, RectangleF> R = (x, y, w, h) => new RectangleF(ox + x * u, oy + y * u, w * u, h * u);
            bool small = size <= 32; // same mark, slightly thicker strokes so the lines stay visible
            Color frame = Theme.HighContrast ? SystemColors.WindowText : Theme.Accent;
            using (var pen = new Pen(frame, (small ? 5 : 4) * u))
            using (var path = Theme.Rounded(R(4, 10, 56, 44), 8 * u)) g.DrawPath(pen, path);
            using (var line = new SolidBrush(Color.FromArgb(small ? 190 : 140, frame))) {
                using (var p = Theme.Rounded(small ? R(10, 16, 15, 4) : R(10, 16, 14, 3), (small ? 2 : 1.5f) * u)) g.FillPath(line, p);
                using (var p = Theme.Rounded(small ? R(10, 23, 10, 4) : R(10, 22, 9, 3), (small ? 2 : 1.5f) * u)) g.FillPath(line, p);
            }
            RectangleF inner = R(30, 30, 24, 18);
            using (var path = Theme.Rounded(inner, 4 * u))
            using (Brush fill = Theme.HighContrast ? (Brush)new SolidBrush(SystemColors.Highlight) : new LinearGradientBrush(inner, Theme.Accent, Theme.Accent2, LinearGradientMode.ForwardDiagonal))
                g.FillPath(fill, path);
        }
    }

    // Status title with a colored dot in front.
    sealed class StatusLabel : Label
    {
        Color dot = Theme.Faint;
        public Color DotColor { get { return dot; } set { if (dot == value) return; dot = value; Invalidate(); } }
        public StatusLabel() { UseMnemonic = false; AutoSize = true; }
        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); Padding = new Padding(Font.Height * 3 / 4, 0, 0, 0); }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            float d = Font.Height * 0.36f, y = (Font.Height - d) / 2f + 1;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var halo = new SolidBrush(Color.FromArgb(50, dot))) e.Graphics.FillEllipse(halo, 1 - d * 0.35f, y - d * 0.35f, d * 1.7f, d * 1.7f);
            using (var brush = new SolidBrush(dot)) e.Graphics.FillEllipse(brush, 1 + d * 0.0f, y, d, d);
        }
    }

    // Text field on a rounded dark surface (TextBox borders can't be recolored).
    sealed class FieldBox : Panel
    {
        public readonly TextBox Box;
        bool panelHover, boxHover;

        public FieldBox(TextBox box)
        {
            Box = box;
            float s = Theme.Scale(this);
            Padding = new Padding((int)Math.Round(10 * s), (int)Math.Round(6 * s), (int)Math.Round(10 * s), (int)Math.Round(6 * s));
            Margin = box.Margin;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Background;
            box.BorderStyle = Theme.HighContrast ? BorderStyle.FixedSingle : BorderStyle.None; box.Dock = DockStyle.None; box.Margin = Padding.Empty;
            box.BackColor = Theme.Surface; box.ForeColor = Theme.Text;
            Controls.Add(box);
            box.GotFocus += delegate { Invalidate(); };
            box.LostFocus += delegate { Invalidate(); };
            box.MouseEnter += delegate { boxHover = true; Invalidate(); };
            box.MouseLeave += delegate { boxHover = false; Invalidate(); };
            box.EnabledChanged += delegate { Invalidate(); };
            box.FontChanged += delegate { SyncHeight(); };
            SyncHeight();
        }

        void SyncHeight()
        {
            Height = Box.PreferredHeight + Padding.Vertical;
            PerformLayout();
        }

        protected override void OnMouseEnter(EventArgs e) { panelHover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { panelHover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (Box.Enabled && !Box.Focused) Box.Focus();
        }
        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); SyncHeight(); }
        // Centre the text box vertically; password dots sit on the baseline, so lift them a pixel.
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int lift = Box.UseSystemPasswordChar || Box.PasswordChar != '\0' ? Math.Max(1, (int)Math.Round(Theme.Scale(this))) : 0;
            int boxH = Box.PreferredHeight;
            Box.SetBounds(Padding.Left, Math.Max(0, (Height - boxH) / 2 - lift), Math.Max(10, Width - Padding.Horizontal), boxH);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Theme.HighContrast) { base.OnPaint(e); return; }
            if (Width <= 2 || Height <= 2) return;
            e.Graphics.Clear(Parent != null ? Parent.BackColor : Theme.Background);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = Theme.Scale(this);
            float penWidth = Math.Max(1f, scale);
            float inset = penWidth * 0.5f;
            var rect = new RectangleF(inset, inset, Width - inset * 2f - 0.5f, Height - inset * 2f - 0.5f);
            Color border = Box.Focused ? Theme.Accent
                : (Box.Enabled && (panelHover || boxHover)) ? Color.FromArgb(66, 74, 96)
                : Theme.Border;
            using (var path = Theme.Rounded(rect, 8f * scale)) {
                using (var fill = new SolidBrush(Theme.Surface)) e.Graphics.FillPath(fill, path);
                using (var pen = new Pen(border, penWidth)) e.Graphics.DrawPath(pen, path);
            }
        }
    }
}
