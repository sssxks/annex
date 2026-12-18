using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;
using Annex.Platform;

namespace Annex.Hud
{
    enum StageAction { None, Start, Resume, Starting, Resuming, Troubleshoot }

    // Full-bleed stage painting the pre-blurred backdrop + vignette, Ready/Setup CTA,
    // animated startup spinner, and forwarding 8px edge resize hit-tests.
    sealed class StagePanel : Panel
    {
        readonly Control scaleTarget;
        readonly Func<Point, int> hitResizeGrip;

        public bool IsBooting, ShowResolution;
        public string StageTitle = "";
        public const string SetupSubtitle = "Enable Windows child sessions.";
        public string StageSubtitle = "";
        public StageAction Action;
        readonly Stopwatch clock = Stopwatch.StartNew();
        long lastFrame, hoverSince;
        bool wasStarting;
        float? guidanceActionY;
        bool CancelReady => CanCancel && cancel >= .5f && wasStarting;
        float setup, busy, resume, cancel, press, highlight;
        public bool IsStarting => Action is StageAction.Starting or StageAction.Resuming;
        public bool CanCancel;
        Rectangle ToClient(Rectangle bounds)
        {
            if (!bounds.IsEmpty && foreground != null) bounds.Offset(ControlsOrigin);
            return bounds;
        }
        public Rectangle ActionBounds => ToClient(Rectangle.Round(actionBounds));

        static bool Approach(ref float value, bool active, float step)
        {
            float next = active ? Math.Min(1f, value + step) : Math.Max(0f, value - step);
            if (next == value) return false;
            value = next;
            return true;
        }

        public bool TickMotion()
        {
            long now = clock.ElapsedMilliseconds;
            float dt = lastFrame == 0 || !HudMotion.Enabled ? 500 : Math.Min(64, now - lastFrame);
            lastFrame = now;
            if (wasStarting != IsStarting) {
                wasStarting = IsStarting;
                cancel = 0;
                pressed = Target.None;
                hoverSince = now;
            }
            bool active = hover == Target.Action;
            bool changed = Approach(ref setup, Action == StageAction.Troubleshoot, dt / 420f);
            changed |= Approach(ref busy, IsStarting, dt / 200f);
            changed |= Approach(ref resume, Action == StageAction.Resume, dt / 190f);
            changed |= Approach(ref cancel, IsStarting && CanCancel && active && now - hoverSince > 480, dt / 150f);
            changed |= Approach(ref highlight, active, dt / 140f);
            changed |= Approach(ref press, pressed == Target.Action, dt / 90f);
            if (active) Cursor = !IsBooting || CancelReady ? Cursors.Hand : Cursors.Default;
            if (!changed && (!IsBooting || !HudMotion.Enabled || spinnerBox.IsEmpty)) return false;
            if (!changed && !spinnerBox.IsEmpty) {
                var dirty = Rectangle.Ceiling(RectangleF.Inflate(spinnerBox, spinnerStroke + 2, spinnerStroke + 2));
                dirty.Offset(ControlsOrigin);
                Invalidate(dirty);
            } else Invalidate(foreground == null ? ClientRectangle : new Rectangle(ControlsOrigin, foreground.Size));
            return true;
        }

        static float Smooth(float t) => t * t * (3f - 2f * t);
        static Color Fade(Color color, float opacity) => Color.FromArgb((int)(color.A * Math.Max(0, Math.Min(1, opacity))), color);

        enum Target { None, Resolution, Action }
        Target hover, pressed;
        bool resolutionMenuOpen;
        Rectangle resolutionBounds;
        public Rectangle ResolutionBoundsScreen => RectangleToScreen(ToClient(resolutionBounds));
        public event EventHandler ResolutionClicked;
        public bool ResolutionMenuOpen
        {
            get => resolutionMenuOpen;
            set { if (resolutionMenuOpen != value) { resolutionMenuOpen = value; Invalidate(); } }
        }
        Bitmap backdropBitmap;
        HudCanvas background;
        Bitmap actionShadow;
        float shadowScale;
        float? resizeUnit;
        public void BeginResize() => resizeUnit = LayoutUnit(Theme.Scale(scaleTarget ?? this));
        public void EndResize() { resizeUnit = null; Invalidate(); }
        float LayoutUnit(float s) => Math.Min(Math.Min(Width / s, Height / s * 16 / 9), 1184);
        (int Aspect, int GlowWidth, int GlowHeight) backdropKey;
        (Size Size, float Scale, float Unit, string Title, string Subtitle, StageAction Action,
            bool Booting, bool Resolution, bool Menu, Target Hover, Target Pressed,
            float SetupAmount, float Busy, float Resume, float Cancel, float Press, float Highlight) controlsKey;
        RectangleF spinnerBox;
        Color spinnerInk;
        float spinnerStroke;
        HudCanvas foreground;
        internal Bitmap BackgroundFrame => background?.Bitmap;
        internal Bitmap ControlsFrame => foreground?.Bitmap;
        internal Point ControlsOrigin => new Point((Width - foreground.Width) / 2, (Height - foreground.Height) / 2);
        RectangleF actionBounds;
        public event EventHandler StageActionClicked;

        public StagePanel(Control scaleTarget, Func<Point, int> hitResizeGrip)
        {
            this.scaleTarget = scaleTarget;
            this.hitResizeGrip = hitResizeGrip;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void LoadBackdrop(byte[] data)
        {
            Bitmap next = null;
            if (data != null && data.Length > 0) {
                try { using (var ms = new MemoryStream(data, false)) using (var decoded = new Bitmap(ms)) next = new Bitmap(decoded); }
                catch { next = null; }
            }
            backdropBitmap?.Dispose();
            backdropBitmap = next;
            background?.Dispose(); background = null;
            Invalidate();
        }

        Target HitTest(Point pt)
        {
            if (IsBooting && !CanCancel) return Target.None;
            if (!IsBooting && ShowResolution && ToClient(resolutionBounds).Contains(pt)) return Target.Resolution;
            return Action != StageAction.None && ActionBounds.Contains(pt) ? Target.Action : Target.None;
        }

        HudTextCall DrawResolution(Graphics g, float s, float centerX, float y, float opacity)
        {
            const float icon = 14f, pad = 10f, gap = 4f, height = 32f;
            float width = Math.Min(Math.Min(centerX - 8, 248), Math.Max(96f, HudText.Measure(StageSubtitle, HudFontStyle.Mono, 12f).Width + pad * 2 + icon + gap));
            float x = centerX - width;
            var bounds = new RectangleF(x * s, y * s, width * s, height * s);
            resolutionBounds = Rectangle.Round(bounds);
            bool active = !IsBooting && (ResolutionMenuOpen || pressed == Target.Resolution);
            int alpha = active ? 46 : !IsBooting && hover == Target.Resolution ? 34 : 18;
            opacity *= 1 - busy * .22f;
            using (var path = Theme.Rounded(bounds, bounds.Height / 2f))
            using (var fill = new SolidBrush(Fade(Theme.HighContrast ? SystemColors.Window : Color.FromArgb(alpha, Color.White), opacity)))
            using (var line = new Pen(Fade(active || Theme.HighContrast ? Theme.Accent : Color.FromArgb(alpha + 12, Color.White), opacity), Math.Max(1f, s))) {
                g.FillPath(fill, path);
                g.DrawPath(line, path);
            }
            float arrowX = x + width - pad - icon + 2f;
            HudIcons.Draw(g, HudGlyph.ChevronDown, new RectangleF(arrowX * s, (y + (height - icon) / 2f) * s, icon * s, icon * s), Fade(Theme.Text, opacity * (1 - busy)), false);
            return new HudTextCall {
                Text = StageSubtitle, Style = HudFontStyle.Mono, CssPx = 12f, Color = Fade(Theme.Text, opacity),
                LogicalRect = new RectangleF(x + pad, y, width - pad * 2 - (icon + gap) * (1 - busy), height),
                HAlign = StringAlignment.Center, VAlign = StringAlignment.Center, Ellipsis = true
            };
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        void EnsureBackground(float s)
        {
            // The source is already blurred at 96x54. Keep the tint and vignette at
            // a fixed sampling density, independent of the physical output size.
            const int width = 384;
            int height = Math.Max(1, Math.Min(768, (int)Math.Round(width * (double)Height / Width)));
            float ratio = (float)width / Width;
            int glowWidth = backdropBitmap == null ? (int)Math.Round(Math.Min(width * .8f, 520 * s * ratio)) : 0;
            int glowHeight = backdropBitmap == null ? (int)Math.Round(Math.Min(height * .72f, 300 * s * ratio)) : 0;
            var key = (height, glowWidth, glowHeight);
            if (background != null && backdropKey == key) return;
            backdropKey = key;
            background?.Dispose();
            background = new HudCanvas(width, height);
            using (var g = Graphics.FromImage(background.Bitmap)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.FromArgb(11, 14, 20));

                if (backdropBitmap != null) {
                    float cover = Math.Max((float)width / backdropBitmap.Width, (float)height / backdropBitmap.Height);
                    float dw = backdropBitmap.Width * cover, dh = backdropBitmap.Height * cover;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(backdropBitmap, new RectangleF((width - dw) / 2f, (height - dh) / 2f, dw, dh));
                    using (var baseTint = new SolidBrush(Color.FromArgb(145, 9, 15, 28))) g.FillRectangle(baseTint, 0, 0, width, height);

                    float vx = width * 1.45f, vy = height * 1.45f;
                    using (var vp = new GraphicsPath()) {
                        vp.AddEllipse(new RectangleF((width - vx) / 2f, (height - vy) / 2f, vx, vy));
                        using (var pgb = new PathGradientBrush(vp) { CenterColor = Color.FromArgb(24, 11, 14, 20), SurroundColors = new[] { Color.FromArgb(228, 7, 9, 13) } })
                            g.FillRectangle(pgb, 0, 0, width, height);
                    }
                } else {
                    float gw = glowWidth, gh = glowHeight;
                    var glowRect = new RectangleF((width - gw) / 2f, (height - gh) / 2f - 10f * s * ratio, gw, gh);
                    if (glowRect.Width > 10 && glowRect.Height > 10) {
                        using (var gp = new GraphicsPath()) {
                            gp.AddEllipse(glowRect);
                            using (var pgb = new PathGradientBrush(gp) {
                                CenterPoint = new PointF(glowRect.X + glowRect.Width / 2f, glowRect.Y + glowRect.Height / 2f),
                                InterpolationColors = new ColorBlend(4) {
                                    Positions = new[] { 0f, 0.35f, 0.68f, 1f },
                                    Colors = new[] { Color.FromArgb(0, Theme.Accent), Color.FromArgb(2, Theme.Accent), Color.FromArgb(10, Theme.Accent), Color.FromArgb(28, Theme.Accent) }
                                }
                            }) g.FillPath(pgb, gp);
                        }
                    }
                }

            }
        }

        void DrawAction(Graphics g, List<HudTextCall> text, float s, float cx, float cy, float width, float setupAmount)
        {
            float size = 1 - .035f * Smooth(press);
            float w = width * size, h = 40f * size;
            float x = cx - w / 2f, y = cy - h / 2f;
            actionBounds = new RectangleF(x * s, y * s, w * s, h * s);
            GraphicsState saved = g.Save();
            var bounds = new RectangleF(x, y, w, h);
            if (width == 126 && press == 0) {
                const int pad = 18;
                if (actionShadow == null || shadowScale != s) {
                    actionShadow?.Dispose();
                    actionShadow = new Bitmap(Theme.Px(126 + 2 * pad, s), Theme.Px(40 + 2 * pad, s), System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    using (var layer = Graphics.FromImage(actionShadow)) {
                        layer.ScaleTransform(s, s);
                        HudShadow.DrawLayeredRounded(layer, new RectangleF(pad, pad, 126, 40), 20, 3, 9, 68);
                    }
                    shadowScale = s;
                }
                g.DrawImageUnscaled(actionShadow, (int)Math.Round((x - pad) * s), (int)Math.Round((y - pad) * s));
            }
            g.ScaleTransform(s, s);
            if (width != 126 || press != 0) HudShadow.DrawLayeredRounded(g, bounds, h / 2f, 3f, 9f, 68);
            using (var path = Theme.Rounded(bounds, h / 2f)) {
                Color top = Color.FromArgb(177, 212, 255);
                using (Brush fill = Theme.HighContrast ? (Brush)new SolidBrush(Theme.Accent)
                    : new LinearGradientBrush(bounds, top, Theme.Accent, LinearGradientMode.Vertical))
                    g.FillPath(fill, path);
                if (!Theme.HighContrast) {
                    using (var light = new SolidBrush(Color.FromArgb((int)(40 * highlight), Color.White))) g.FillPath(light, path);
                    using (var shade = new SolidBrush(Color.FromArgb((int)(18 * press), Color.Black))) g.FillPath(shade, path);
                    using (var rim = new Pen(Color.FromArgb(115, Color.White), .75f)) g.DrawLine(rim, x + h / 2, y + .4f, x + w - h / 2, y + .4f);
                }
            }
            void Content(string label, HudGlyph glyph, float opacity, bool spinner = false)
            {
                if (opacity <= 0) return;
                float px = spinner ? 14 : 15, icon = 16 * size;
                float tw = HudText.Measure(label, HudFontStyle.Semibold, px).Width;
                float left = cx - (tw + icon + 9) / 2 - 1;
                var box = new RectangleF(left, cy - icon / 2, icon, icon);
                Color ink = Fade(Theme.OnAccent, opacity);
                if (spinner) {
                    spinnerBox = RectangleF.Inflate(box, -1, -1);
                    spinnerBox = new RectangleF(spinnerBox.X * s, spinnerBox.Y * s, spinnerBox.Width * s, spinnerBox.Height * s);
                    spinnerInk = ink;
                    spinnerStroke = 2 * s;
                }
                else HudIcons.Draw(g, glyph, box, ink, false);
                text.Add(new HudTextCall { Text = label, Style = HudFontStyle.Semibold, CssPx = px, Color = ink,
                    Scale = size, RotateCenterLogical = new PointF(cx, cy),
                    LogicalRect = new RectangleF(box.Right + 9, y, tw + 4, h), VAlign = StringAlignment.Center });
            }
            float normal = (1 - busy) * Math.Max(0, 1 - setupAmount * 3);
            Content("Start", HudGlyph.Play, normal * (1 - resume));
            Content("Resume", HudGlyph.Refresh, normal * resume);
            Content("Troubleshoot", HudGlyph.Wrench, Math.Max(0, setupAmount * 2 - 1));
            Content(Action == StageAction.Resuming ? "Resuming" : "Starting", HudGlyph.None, busy * (1 - cancel), true);
            Content("Cancel", HudGlyph.Close, busy * cancel);
            g.Restore(saved);
        }

        void DrawSpinner(Graphics g, RectangleF box, Color ink, float stroke)
        {
            using (var track = new Pen(Fade(ink, .22f), stroke)) g.DrawEllipse(track, box);
            using (var arc = new Pen(ink, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawArc(arc, box, HudMotion.Enabled ? clock.ElapsedMilliseconds % 800 * .45f : -90, 95);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 0 || Height <= 0) return;
            float s = Theme.Scale(scaleTarget ?? this);
            if (lastFrame == 0) TickMotion();
            EnsureBackground(s);
            if (!e.Graphics.VisibleClipBounds.Contains(ClientRectangle) || !background.StretchOpaque(e.Graphics, ClientSize)) {
                var state = e.Graphics.Save();
                e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
                e.Graphics.DrawImage(background.Bitmap, ClientRectangle, 0, 0, background.Width, background.Height, GraphicsUnit.Pixel);
                e.Graphics.Restore(state);
            }
            EnsureControls(s);
            e.Graphics.DrawImageUnscaled(foreground.Bitmap, ControlsOrigin);
            PaintSpinner(e.Graphics);
        }

        void PaintSpinner(Graphics g)
        {
            if (spinnerBox.IsEmpty) return;
            var state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TranslateTransform(ControlsOrigin.X, ControlsOrigin.Y);
            DrawSpinner(g, spinnerBox, spinnerInk, spinnerStroke);
            g.Restore(state);
        }

        internal Bitmap SnapshotControls()
        {
            var result = new Bitmap(ControlsFrame);
            using (var g = Graphics.FromImage(result)) {
                g.TranslateTransform(-ControlsOrigin.X, -ControlsOrigin.Y);
                PaintSpinner(g);
            }
            return result;
        }

        void EnsureControls(float s)
        {
            float lw = Width / s;
            float unit = resizeUnit ?? LayoutUnit(s);
            int fw = Math.Min(Width, Theme.Px(560, s)), fh = Math.Min(Height, Theme.Px(360, s));
            if (foreground == null || foreground.Width != fw || foreground.Height != fh) {
                foreground?.Dispose();
                foreground = new HudCanvas(fw, fh);
            }
            // Work in canvas coordinates so moving the group needs no rerasterization.
            var key = (foreground.Size, s, unit, StageTitle, StageSubtitle, Action,
                IsBooting, ShowResolution, ResolutionMenuOpen, hover, pressed,
                setup, busy, resume, cancel, press, highlight);
            if (controlsKey == key) return;
            controlsKey = key;
            spinnerBox = RectangleF.Empty;
            float cx = fw / (2 * s), cy = fh / (2 * s);
            var text = new List<HudTextCall>(5);
            void Label(string value, float y, float height, float px, Color ink, bool title = false)
            {
                float width = Math.Min(lw - 32, 480);
                text.Add(new HudTextCall { Text = value, Style = title ? HudFontStyle.Display : HudFontStyle.Ui, CssPx = px, Color = ink,
                    LogicalRect = new RectangleF(cx - width / 2, y, width, height), HAlign = StringAlignment.Center,
                    VAlign = StringAlignment.Center, Wrap = !title, Ellipsis = true });
            }
            using (var g = Graphics.FromImage(foreground.Bitmap)) {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                actionBounds = RectangleF.Empty;
                resolutionBounds = Rectangle.Empty;
                if (!IsStarting) guidanceActionY = null;
                if (IsBooting && !IsStarting) {
                    spinnerBox = new RectangleF((cx - 14) * s, (cy - 34) * s, 28 * s, 28 * s);
                    spinnerInk = Theme.Accent;
                    spinnerStroke = 2.5f * s;
                    Label(StageTitle, cy + 4, 26, 16, Theme.Text, true);
                } else if (Action != StageAction.None) {
                    float t = Smooth(setup), gap = 28 + .015f * unit;
                    bool guidance = Action != StageAction.Troubleshoot && !ShowResolution && !IsStarting;
                    if (guidance) {
                        float height = Math.Min(68, Math.Max(20, HudText.MeasureWrappedHeight(StageSubtitle, HudFontStyle.Ui, 13, Math.Min(lw - 32, 480))));
                        Label(StageTitle, cy - height / 2 - 37, 28, 17, Theme.Text, true);
                        Label(StageSubtitle, cy - height / 2 - 6, height, 13, Theme.Text);
                        guidanceActionY = height / 2 + 28;
                        DrawAction(g, text, s, cx, cy + guidanceActionY.Value, 126, 0);
                    } else if (IsStarting && guidanceActionY.HasValue) {
                        // Preserve the retry target under the pointer through Cancel.
                        DrawAction(g, text, s, cx, cy + guidanceActionY.Value, 126, 0);
                    } else {
                        float mark = (35 + unit * .034f) * (1 - .24f * t);
                        float markY = cy - gap - (27 + .015f * unit) * t;
                        LogoMark.Draw(g, Rectangle.Round(new RectangleF((cx - mark / 2) * s, (markY - mark / 2) * s, mark * s, mark * s)));
                        if (t < .22f && ShowResolution) text.Add(DrawResolution(g, s, cx - 24, cy + gap - 16, 1 - t / .22f));
                        if (t > .5f) {
                            Color ink = Fade(Theme.Text, 2 * t - 1);
                            Label("Desktop setup", cy - 25, 26, (float)Math.Round(14 + .0055f * unit), ink, true);
                            Label(SetupSubtitle, cy + 3, 21, (float)Math.Round(11 + .0023f * unit), ink);
                        }
                        DrawAction(g, text, s, cx + 57 * (1 - t), cy + gap + 22 * t, 126 + 38 * t, t);
                    }
                }
            }
            if (text.Count > 0) HudText.DrawBatch(foreground, text, s, 0, 0);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { actionShadow?.Dispose(); backdropBitmap?.Dispose(); backdropBitmap = null; background?.Dispose(); foreground?.Dispose(); }
            base.Dispose(disposing);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Target hit = HitTest(e.Location);
            if (hit == hover) return;
            hover = hit; hoverSince = clock.ElapsedMilliseconds;
            Cursor = hit == Target.None || (IsBooting && !CancelReady) ? Cursors.Default : Cursors.Hand;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover == Target.None && pressed == Target.None) return;
            hover = pressed = Target.None;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) {
                pressed = HitTest(e.Location);
                if (pressed == Target.Action && IsBooting && !CancelReady) {
                    pressed = Target.None;
                    if (hover != Target.Action) { hover = Target.Action; hoverSince = clock.ElapsedMilliseconds; }
                    return;
                }
                if (pressed != Target.None) { Invalidate(); return; }
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            Target target = pressed;
            if (target == Target.None) { base.OnMouseUp(e); return; }
            pressed = Target.None;
            Invalidate();
            if (e.Button != MouseButtons.Left || target != HitTest(e.Location)) return;
            if (target == Target.Resolution) ResolutionClicked?.Invoke(this, EventArgs.Empty);
            else if (!IsBooting || CancelReady) StageActionClicked?.Invoke(this, EventArgs.Empty);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0084 && hitResizeGrip != null && hitResizeGrip(Win32.PointFromLParam(m.LParam)) != 0) {
                m.Result = new IntPtr(-1);
                return;
            }
            base.WndProc(ref m);
        }
    }
}
