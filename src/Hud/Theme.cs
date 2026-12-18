using System;
using System.Drawing;
using System.Drawing.Drawing2D;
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

        static Color Pick(Color dark, Color system) => HighContrast ? system : dark;
        public static int Px(int px, float scale) => (int)Math.Round(px * scale);

        public static int Dpi(Control control)
        {
            if (control != null && control.IsHandleCreated) {
                try { uint d = Win32.GetDpiForWindow(control.Handle); if (d >= 96) return (int)d; }
                catch (Exception ex) when (ex is EntryPointNotFoundException || ex is DllNotFoundException) { }
            }
            try { uint sys = Win32.GetDpiForSystem(); if (sys >= 96) return (int)sys; }
            catch (Exception ex) when (ex is EntryPointNotFoundException || ex is DllNotFoundException) { }
            IntPtr dc = Win32.GetDC(IntPtr.Zero);
            if (dc != IntPtr.Zero) {
                try { int logX = Win32.GetDeviceCaps(dc, 88); if (logX >= 96) return logX; }
                finally { Win32.ReleaseDC(IntPtr.Zero, dc); }
            }
            return control != null && control.DeviceDpi >= 96 ? control.DeviceDpi : 96;
        }

        public static float Scale(Control control) => Dpi(control) / 96f;

        public static Icon AppIcon;

        public const int DialogInset = 18;
        public const int ActionHeight = 32;
        public static Font DialogBody(float scale) => new Font("Segoe UI", 12.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        public static Font DialogTitle(float scale) => new Font("Segoe UI Semibold", 15f * scale, FontStyle.Regular, GraphicsUnit.Pixel);

        public static void StyleDialog(Form form, string caption, bool resizable = false)
        {
            form.Text = caption;
            form.AutoScaleMode = AutoScaleMode.None;
            form.StartPosition = FormStartPosition.CenterParent;
            form.BackColor = HudPalette.Dialog;
            form.ForeColor = Text;
            if (!resizable) {
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.MaximizeBox = form.MinimizeBox = form.ShowInTaskbar = false;
            }
            DarkChrome(form);
        }

        public static Form CreateDialog(string title, Font bodyFont, params IDisposable[] owned)
        {
            var form = new Form { Font = bodyFont };
            StyleDialog(form, title);
            form.Disposed += delegate {
                bodyFont.Dispose();
                if (owned != null) foreach (IDisposable item in owned) item?.Dispose();
            };
            return form;
        }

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
                    int caption = form.BackColor.R | form.BackColor.G << 8 | form.BackColor.B << 16; Win32.DwmSetWindowAttribute(form.Handle, 35, ref caption, 4);
                    Win32.SetCornerPreference(form.Handle, true);
                    if (!revealed) { int cloak = 1; Win32.DwmSetWindowAttribute(form.Handle, 13, ref cloak, 4); }
                } catch { }
            };
            form.Shown += delegate {
                PaintNow(form);
                if (form.IsDisposed || !form.IsHandleCreated) return;
                form.BeginInvoke(new Action(delegate {
                    if (form.IsDisposed || !form.IsHandleCreated) return;
                    PaintNow(form);
                    try { Win32.DwmFlush(); } catch { }
                    try { int cloak = 0; Win32.DwmSetWindowAttribute(form.Handle, 13, ref cloak, 4); } catch { }
                    revealed = true;
                    if (!form.IsDisposed) afterUncloak?.Invoke();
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

        public static void DarkScrollbars(Control control)
        {
            if (HighContrast) return;
            EventHandler apply = delegate { try { Win32.SetWindowTheme(control.Handle, "DarkMode_Explorer", null); } catch { } };
            if (control.IsHandleCreated) apply(control, EventArgs.Empty); else control.HandleCreated += apply;
        }

        public static GraphicsPath Rounded(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90); path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static ToolStripRenderer MenuRenderer() => HighContrast ? (ToolStripRenderer)new ToolStripSystemRenderer() : new DarkMenuRenderer();

        sealed class DarkMenuColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => HudPalette.Dialog;
        }

        sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
        {
            public DarkMenuRenderer() : base(new DarkMenuColors()) { RoundedEdges = false; }
            protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
            protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) { }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if (!e.Item.Selected || !e.Item.Enabled) return;
                float s = Scale(e.ToolStrip);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var box = new RectangleF(4*s, s, e.Item.Width - 8*s, e.Item.Height - 2*s);
                using (var path = Rounded(box, 7*s))
                using (var brush = new SolidBrush(e.Item.Tag is HudGlyph.Power ? HudPalette.DangerSoft : SurfaceHover))
                    e.Graphics.FillPath(brush, path);
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                var item = (ToolStripMenuItem)e.Item;
                var glyph = (HudGlyph)item.Tag;
                float s = Scale(e.ToolStrip);
                Color ink = !item.Enabled ? Faint : glyph == HudGlyph.Power ? Bad : Text;
                e.TextColor = ink;
                Rectangle label = e.TextRectangle;
                // WinForms can keep a 96-DPI image gutter on a scaled display.
                label.X = Math.Max(label.X, Px(34, s));
                label.Y = (item.Height - label.Height) / 2;
                e.TextRectangle = label;
                base.OnRenderItemText(e);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var box = new RectangleF(e.TextRectangle.Left - 25*s, (item.Height - 16*s)/2, 16*s, 16*s);
                if (glyph == HudGlyph.Check) {
                    using (var path = Rounded(box, 4*s))
                    using (var pen = new Pen(item.Enabled ? Muted : Faint, s))
                    using (var fill = new SolidBrush(Accent)) {
                        if (item.Checked) e.Graphics.FillPath(fill, path);
                        else e.Graphics.DrawPath(pen, path);
                    }
                    if (item.Checked) HudIcons.Draw(e.Graphics, glyph, box, OnAccent, true);
                } else HudIcons.Draw(e.Graphics, glyph, box, ink == Text ? Muted : ink, false);
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                int inset = Px(12, Scale(e.ToolStrip)), y = e.Item.Height / 2;
                using (var pen = new Pen(HudPalette.Hairline))
                    e.Graphics.DrawLine(pen, inset, y, e.Item.Width - inset, y);
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) {
                using (var pen = new Pen(Border)) e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            }
        }
    }

    enum ButtonKind { Primary, Secondary, Danger, Ghost, Selected }

    // Rounded, owner-drawn button. Falls back to the standard button in high-contrast mode.
    sealed class AnnexButton : Button
    {
        ButtonKind kind;
        public HudGlyph Glyph { get; set; }
        bool hover, down;
        Font cachedPrimaryFont, cachedBaseFont;

        public ButtonKind Kind { get => kind; set { if (kind != value) { kind = value; Invalidate(); } } }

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
            float scale = Theme.Scale(this), penWidth = Math.Max(1f, scale), inset = penWidth * 0.5f;
            var rect = new RectangleF(inset, inset, Width - inset * 2f - 0.5f, Height - inset * 2f - 0.5f);
            Color fillCol = Color.Transparent, border, text;
            if (kind == ButtonKind.Selected) {
                fillCol = HudPalette.AccentSoft;
                border = Focused && ShowFocusCues ? Theme.Accent : Color.Transparent;
                text = Theme.Accent;
            } else if (kind == ButtonKind.Ghost) {
                if (Enabled && (hover || down)) fillCol = down ? HudPalette.IconActive : HudPalette.IconHover;
                border = Enabled && Focused && ShowFocusCues ? Theme.Accent : Color.Transparent;
                text = !Enabled ? Theme.Faint : (hover || down) ? Theme.Text : Theme.Muted;
            } else if (!Enabled) {
                fillCol = Color.FromArgb(24, 27, 36); border = Color.FromArgb(34, 38, 50); text = Theme.Faint;
            } else if (kind == ButtonKind.Primary) {
                fillCol = down ? Theme.AccentHeld : hover ? Theme.AccentHover : Theme.Accent;
                border = Focused && ShowFocusCues ? Theme.Text : Color.Transparent; text = Theme.OnAccent;
            } else if (kind == ButtonKind.Danger) {
                fillCol = Color.FromArgb(down ? 84 : hover ? 62 : 38, 243, 139, 168);
                border = Focused && ShowFocusCues ? Theme.Bad : Color.FromArgb(105, 243, 139, 168); text = Theme.Bad;
            } else {
                fillCol = down ? Theme.Border : hover ? Theme.SurfaceHover : Theme.Surface;
                border = Focused && ShowFocusCues ? Theme.Accent : HudPalette.Hairline; text = Theme.Text;
            }
            using (var path = Theme.Rounded(rect, rect.Height / 2f)) {
                if (fillCol != Color.Transparent) using (var fill = new SolidBrush(fillCol)) g.FillPath(fill, path);
                if (border != Color.Transparent) using (var pen = new Pen(border, penWidth)) g.DrawPath(pen, path);
            }
            var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
            if (!UseMnemonic) flags |= TextFormatFlags.NoPrefix;
            else if (!ShowKeyboardCues) flags |= TextFormatFlags.HidePrefix;
            var font = Enabled && kind is ButtonKind.Primary or ButtonKind.Selected ? GetPrimaryFont(Font) : Font;
            if (Glyph != HudGlyph.None) {
                int icon = Theme.Px(14, scale), gap = Theme.Px(6, scale);
                int label = TextRenderer.MeasureText(g, Text, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
                float left = Math.Max(4 * scale, (Width - label - icon - gap) / 2f);
                HudIcons.Draw(g, Glyph, new RectangleF(left, (Height - icon) / 2f, icon, icon), text, false);
                rect.X = left + icon + gap;
                rect.Width = Width - rect.X;
                flags = (flags & ~TextFormatFlags.HorizontalCenter) | TextFormatFlags.NoPadding;
            }
            TextRenderer.DrawText(g, Text, font, Rectangle.Round(rect), text, flags);
        }

        Font GetPrimaryFont(Font baseFont)
        {
            if (cachedPrimaryFont != null && ReferenceEquals(cachedBaseFont, baseFont)) return cachedPrimaryFont;
            cachedPrimaryFont?.Dispose();
            cachedBaseFont = baseFont;
            if (string.Equals(baseFont.Name, "Segoe UI", StringComparison.OrdinalIgnoreCase)) {
                var semi = new Font("Segoe UI Semibold", baseFont.Size, FontStyle.Regular, baseFont.Unit);
                if (semi.Name.IndexOf("Semibold", StringComparison.OrdinalIgnoreCase) >= 0) return cachedPrimaryFont = semi;
                semi.Dispose();
            }
            return cachedPrimaryFont = new Font(baseFont, FontStyle.Bold);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { cachedPrimaryFont?.Dispose(); cachedPrimaryFont = null; }
            base.Dispose(disposing);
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

        protected override void OnPaint(PaintEventArgs e) { base.OnPaint(e); Draw(e.Graphics, ClientRectangle); }

        public static void Draw(Graphics g, Rectangle bounds)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float size = Math.Min(bounds.Width, bounds.Height), u = size / 64f;
            float ox = bounds.X + (bounds.Width - size) / 2, oy = bounds.Y + (bounds.Height - size) / 2;
            RectangleF R(float x, float y, float w, float h) => new RectangleF(ox + x * u, oy + y * u, w * u, h * u);
            bool small = size <= 32;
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

    // Text field on a rounded dark surface (TextBox borders can't be recolored).
    sealed class FieldBox : Panel
    {
        public readonly TextBox Box;
        bool panelHover, boxHover;

        readonly HudGlyph glyph;

        public FieldBox(TextBox box, HudGlyph glyph = HudGlyph.None)
        {
            Box = box;
            this.glyph = Theme.HighContrast ? HudGlyph.None : glyph;
            float s = Theme.Scale(this);
            Padding = new Padding(Theme.Px(this.glyph == HudGlyph.None ? 10 : 32, s), Theme.Px(6, s), Theme.Px(10, s), Theme.Px(6, s));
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

        void SyncHeight() { Height = Box.PreferredHeight + Padding.Vertical; PerformLayout(); }
        protected override void OnMouseEnter(EventArgs e) { panelHover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { panelHover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (Box.Enabled && !Box.Focused) Box.Focus(); }
        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); SyncHeight(); }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            int lift = Box.UseSystemPasswordChar || Box.PasswordChar != '\0' ? Math.Max(1, Theme.Px(1, Theme.Scale(this))) : 0;
            int boxH = Box.PreferredHeight;
            Box.SetBounds(Padding.Left, Math.Max(0, (Height - boxH) / 2 - lift), Math.Max(10, Width - Padding.Horizontal), boxH);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Theme.HighContrast) { base.OnPaint(e); return; }
            if (Width <= 2 || Height <= 2) return;
            e.Graphics.Clear(Parent != null ? Parent.BackColor : Theme.Background);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float scale = Theme.Scale(this), penWidth = Math.Max(1f, scale), inset = penWidth * 0.5f;
            var rect = new RectangleF(inset, inset, Width - inset * 2f - 0.5f, Height - inset * 2f - 0.5f);
            Color border = Box.Focused ? Theme.Accent : (Box.Enabled && (panelHover || boxHover)) ? Color.FromArgb(66, 74, 96) : Theme.Border;
            using (var path = Theme.Rounded(rect, 8f * scale)) {
                using (var fill = new SolidBrush(Theme.Surface)) e.Graphics.FillPath(fill, path);
                using (var pen = new Pen(border, penWidth)) e.Graphics.DrawPath(pen, path);
            }
            if (glyph != HudGlyph.None) HudIcons.Draw(e.Graphics, glyph,
                new RectangleF(10 * scale, Height / 2f - 7 * scale, 14 * scale, 14 * scale), Theme.Muted, false);
        }
    }
}
