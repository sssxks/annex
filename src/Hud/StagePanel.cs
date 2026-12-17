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
    // Full-bleed stage painting the pre-blurred backdrop + vignette, Ready/Setup CTA,
    // animated Auto-Attach spinner, and forwarding 8px edge resize hit-tests.
    sealed class StagePanel : Panel
    {
        readonly Control scaleTarget;
        readonly Func<Point, int> hitResizeGrip;

        public bool IsBooting, SetupRequired, ShowResolution;
        public string StageTitle = "";
        public string StageSubtitle = "";
        public string ActionLabel = "";
        readonly Stopwatch bootClock = new Stopwatch();
        enum Target { None, Resolution, Action }
        Target hover, pressed;
        bool wasBooting, resolutionMenuOpen;
        Rectangle resolutionBounds;
        public Rectangle ResolutionBoundsScreen => RectangleToScreen(resolutionBounds);
        public event EventHandler ResolutionClicked;
        public bool ResolutionMenuOpen
        {
            get => resolutionMenuOpen;
            set { if (resolutionMenuOpen != value) { resolutionMenuOpen = value; Invalidate(); } }
        }
        Bitmap backdropBitmap;
        HudCanvas stageSurface;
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
            Invalidate();
        }

        Target HitTest(Point pt)
        {
            if (IsBooting) return Target.None;
            if (ShowResolution && resolutionBounds.Contains(pt)) return Target.Resolution;
            return !string.IsNullOrEmpty(ActionLabel) && actionBounds.Contains(pt) ? Target.Action : Target.None;
        }

        HudTextCall DrawResolution(Graphics g, float s, float y, float height, float maxWidth)
        {
            const float icon = 14f, pad = 12f, gap = 5f;
            float width = Math.Min(maxWidth, HudText.Measure(StageSubtitle, HudFontStyle.Mono, 12f).Width + pad * 2 + icon + gap);
            float x = (Width / s - width) / 2f;
            var bounds = new RectangleF(x * s, y * s, width * s, height * s);
            resolutionBounds = Rectangle.Round(bounds);
            bool active = ResolutionMenuOpen || pressed == Target.Resolution;
            int alpha = active ? 46 : hover == Target.Resolution ? 34 : 18;
            using (var path = Theme.Rounded(bounds, bounds.Height / 2f))
            using (var fill = new SolidBrush(Theme.HighContrast ? SystemColors.Window : Color.FromArgb(alpha, Color.White)))
            using (var line = new Pen(active || Theme.HighContrast ? Theme.Accent : Color.FromArgb(alpha + 12, Color.White), Math.Max(1f, s))) {
                g.FillPath(fill, path);
                g.DrawPath(line, path);
            }
            float arrowX = x + width - pad - icon + 2f;
            HudIcons.Draw(g, HudGlyph.ChevronDown, new RectangleF(arrowX * s, (y + (height - icon) / 2f) * s, icon * s, icon * s), Theme.Text, false);
            return new HudTextCall {
                Text = StageSubtitle, Style = HudFontStyle.Mono, CssPx = 12f, Color = Theme.Text,
                LogicalRect = new RectangleF(x + pad, y, width - pad * 2 - icon - gap, height),
                HAlign = StringAlignment.Center, VAlign = StringAlignment.Center, Ellipsis = true
            };
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 0 || Height <= 0) return;
            float s = Theme.Scale(scaleTarget ?? (Control)this);
            if (stageSurface == null || stageSurface.Width != Width || stageSurface.Height != Height) {
                stageSurface?.Dispose();
                stageSurface = new HudCanvas(Width, Height);
            }

            var textCalls = new List<HudTextCall>(5);
            void AddText(string text, HudFontStyle style, float px, Color color, RectangleF rect, StringAlignment hAlign = StringAlignment.Center, StringAlignment vAlign = StringAlignment.Near, bool ellipsis = false, bool wrap = false) =>
                textCalls.Add(new HudTextCall { Text = text, Style = style, CssPx = px, Color = color, LogicalRect = rect, HAlign = hAlign, VAlign = vAlign, Ellipsis = ellipsis, Wrap = wrap });

            using (var g = Graphics.FromImage(stageSurface.Bitmap)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.FromArgb(11, 14, 20));

                if (backdropBitmap != null) {
                    float cover = Math.Max((float)Width / backdropBitmap.Width, (float)Height / backdropBitmap.Height);
                    float dw = backdropBitmap.Width * cover, dh = backdropBitmap.Height * cover;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(backdropBitmap, new RectangleF((Width - dw) / 2f, (Height - dh) / 2f, dw, dh));
                    using (var baseTint = new SolidBrush(Color.FromArgb(145, 9, 15, 28))) g.FillRectangle(baseTint, 0, 0, Width, Height);

                    float vx = Width * 1.45f, vy = Height * 1.45f;
                    using (var vp = new GraphicsPath()) {
                        vp.AddEllipse(new RectangleF((Width - vx) / 2f, (Height - vy) / 2f, vx, vy));
                        using (var pgb = new PathGradientBrush(vp) { CenterColor = Color.FromArgb(24, 11, 14, 20), SurroundColors = new[] { Color.FromArgb(228, 7, 9, 13) } })
                            g.FillRectangle(pgb, 0, 0, Width, Height);
                    }
                } else {
                    float gw = Math.Min(Width * 0.80f, 520f * s), gh = Math.Min(Height * 0.72f, 300f * s);
                    var glowRect = new RectangleF((Width - gw) / 2f, (Height - gh) / 2f - 10f * s, gw, gh);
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

                float lw = Width / s, lh = Height / s, cy = lh / 2f - 10f;
                if (IsBooting) {
                    if (!wasBooting) { wasBooting = true; bootClock.Restart(); }
                    double elapsed = bootClock.Elapsed.TotalSeconds, wave = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * (elapsed / 1.65 + 0.16));
                    float sweep = (float)(28.0 + (265.0 - 28.0) * wave);
                    float startAngle = (float)((-90.0 + 14.0 + elapsed * 270.0 - sweep * 0.5) % 360.0);
                    float spinSz = 28f * s;
                    var spinRect = new RectangleF((Width - spinSz) / 2f, (cy - 30f) * s, spinSz, spinSz);
                    using (var trackPen = new Pen(Color.FromArgb(56, Theme.Accent), 2.5f * s)) g.DrawEllipse(trackPen, spinRect);
                    using (var arcPen = new Pen(Theme.Accent, 2.5f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawArc(arcPen, spinRect, startAngle, sweep);

                    float ty = cy + 11f;
                    AddText(StageTitle, HudFontStyle.Display, 16f, Theme.Text, new RectangleF(24f, ty, lw - 48f, 25f), ellipsis: true);
                    if (!string.IsNullOrEmpty(StageSubtitle))
                        AddText(StageSubtitle, HudFontStyle.Mono, 12f, Theme.Muted, new RectangleF(24f, ty + 25f, lw - 48f, 20f), ellipsis: true);
                    actionBounds = RectangleF.Empty;
                } else {
                    if (wasBooting) { wasBooting = false; bootClock.Stop(); }
                    bool hasBtn = !string.IsNullOrEmpty(ActionLabel), hasSubtitle = !string.IsNullOrEmpty(StageSubtitle);
                    bool compact = lh < 280f;
                    float logoSize = compact ? 36f : 52f, logoGap = compact ? 4f : 8f;
                    float titleH = string.IsNullOrEmpty(StageTitle) ? 0f : 24f;
                    float buttonGap = compact ? 12f : 18f;
                    const float bh = 36f, radius = 10f;
                    float maxSubW = Math.Max(80f, Math.Min(lw - 72f, 460f)), subH = 0f;
                    if (hasSubtitle) {
                        if (ShowResolution) subH = 28f;
                        else {
                            float lineH = Math.Max(17.5f, HudText.Measure("Ag", HudFontStyle.Ui, 12.5f).Height + 0.5f);
                            subH = Math.Min(lineH * 3f + 4f, Math.Max(20f, HudText.MeasureWrappedHeight(StageSubtitle, HudFontStyle.Ui, 12.5f, maxSubW)));
                        }
                    }
                    float blockH = logoSize + logoGap + titleH + (hasSubtitle ? 4f + subH : 0f) + (hasBtn ? buttonGap + bh : 0f);
                    float y = Math.Max(12f, (lh - blockH) / 2f + (compact && ShowResolution ? 12f : 0f));
                    LogoMark.Draw(g, Rectangle.Round(new RectangleF((Width - logoSize * s) / 2f, y * s, logoSize * s, logoSize * s)));
                    y += logoSize + logoGap;

                    if (titleH > 0) AddText(StageTitle, HudFontStyle.Display, 18f, Theme.HighContrast ? Theme.Text : Color.White,
                        new RectangleF(24f, y, lw - 48f, titleH), vAlign: StringAlignment.Center, ellipsis: true);
                    y += titleH;
                    if (hasSubtitle) {
                        y += 4f;
                        if (ShowResolution) textCalls.Add(DrawResolution(g, s, y, subH, maxSubW));
                        else AddText(StageSubtitle, HudFontStyle.Ui, 12.5f, Theme.Text, new RectangleF((lw - maxSubW) / 2f, y, maxSubW, subH),
                            vAlign: StringAlignment.Center, wrap: true);
                        y += subH;
                    }

                    if (hasBtn) {
                        y += buttonGap;
                        bool downAction = pressed == Target.Action, hoverAction = hover == Target.Action;
                        const float iconSz = 16f, gap = 8f;
                        float textW = HudText.Measure(ActionLabel, HudFontStyle.Semibold, 14f).Width;
                        float contentW = textW + gap + iconSz;
                        float bw = Math.Max(120f, contentW + 40f), bx = (lw - bw) / 2f;
                        actionBounds = new RectangleF(bx * s, y * s, bw * s, bh * s);
                        GraphicsState saved = g.Save();
                        try {
                            g.ScaleTransform(s, s);
                            HudShadow.DrawLayeredRounded(g, new RectangleF(bx, y, bw, bh), radius,
                                downAction ? 1f : 3f, downAction ? 4f : 9f, hoverAction ? 80 : 60);
                        } finally { g.Restore(saved); }

                        Color top = hoverAction ? Theme.AccentHeld : Theme.AccentHover;
                        Color bottom = hoverAction ? Theme.AccentHover : Theme.Accent;
                        using (var path = Theme.Rounded(actionBounds, radius * s))
                        using (Brush fill = downAction || Theme.HighContrast
                            ? (Brush)new SolidBrush(downAction ? Theme.AccentHeld : Theme.Accent)
                            : new LinearGradientBrush(actionBounds, top, bottom, LinearGradientMode.Vertical))
                            g.FillPath(fill, path);

                        float startX = (lw - contentW) / 2f;
                        AddText(ActionLabel, HudFontStyle.Semibold, 14f, Theme.OnAccent, new RectangleF(startX, y, textW + 4f, bh), StringAlignment.Near, StringAlignment.Center);
                        float iconX = startX + textW + gap;
                        HudIcons.Draw(g, SetupRequired ? HudGlyph.Pulse : HudGlyph.ArrowRight,
                            new RectangleF(iconX * s, (y + (bh - iconSz) / 2f) * s, iconSz * s, iconSz * s), Theme.OnAccent, false);
                    } else actionBounds = RectangleF.Empty;
                }
            }

            if (textCalls.Count > 0) HudText.DrawBatch(stageSurface, textCalls, s, 0f, 0f);
            e.Graphics.DrawImageUnscaled(stageSurface.Bitmap, 0, 0);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { backdropBitmap?.Dispose(); backdropBitmap = null; stageSurface?.Dispose(); stageSurface = null; }
            base.Dispose(disposing);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Target hit = HitTest(e.Location);
            if (hit == hover) return;
            hover = hit;
            Cursor = hit == Target.None ? Cursors.Default : Cursors.Hand;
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
            else StageActionClicked?.Invoke(this, EventArgs.Empty);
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
