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

        public bool IsBooting, SetupRequired;
        public float? OverrideScale;
        public string StageTitle = "Annex desktop";
        public string StageSubtitle = "1920 × 1080  ·  Local desktop";
        public string ActionLabel = "";
        readonly Stopwatch bootClock = new Stopwatch();
        bool wasBooting, hoverAction, downAction;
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

        public bool HitsAction(Point clientPt) => !string.IsNullOrEmpty(ActionLabel) && !IsBooting && actionBounds.Contains(clientPt);
        protected override void OnPaintBackground(PaintEventArgs e) { }

        static bool TrySplitMetadata(string subtitle, out string left, out string right)
        {
            left = right = null;
            if (string.IsNullOrEmpty(subtitle)) return false;
            foreach (string sep in new[] { "  \u00B7  ", " \u00B7 " }) {
                int idx = subtitle.IndexOf(sep, StringComparison.Ordinal);
                if (idx >= 0) {
                    left = subtitle.Substring(0, idx).Trim();
                    right = subtitle.Substring(idx + sep.Length).Trim();
                    return left.Length > 0 && right.Length > 0;
                }
            }
            return false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 0 || Height <= 0) return;
            float s = OverrideScale ?? Theme.Scale(scaleTarget ?? (Control)this);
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
                    using (var baseTint = new SolidBrush(Color.FromArgb(110, 9, 12, 18))) g.FillRectangle(baseTint, 0, 0, Width, Height);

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
                    bool isMetadata = TrySplitMetadata(StageSubtitle, out string metaLeft, out string metaRight);
                    const float tileSz = 44f, titleH = 24f, metaPillH = 22f;
                    float maxSubW = Math.Max(80f, Math.Min(lw - 72f, 460f)), subH = 0f;
                    if (hasSubtitle) {
                        if (isMetadata) subH = metaPillH;
                        else {
                            float lineH = Math.Max(17.5f, HudText.Measure("Ag", HudFontStyle.Ui, 12.5f).Height + 0.5f);
                            subH = Math.Min(lineH * 3f + 4f, Math.Max(20f, HudText.MeasureWrappedHeight(StageSubtitle, HudFontStyle.Ui, 12.5f, maxSubW)));
                        }
                    }
                    float blockH = tileSz + 14f + titleH + (hasSubtitle ? 5f + subH : 0f) + (hasBtn ? 52f : 0f);
                    float y = Math.Max(18f, cy - blockH / 2f);

                    var tileRectPx = new RectangleF((Width - tileSz * s) / 2f, y * s, tileSz * s, tileSz * s);
                    using (var tp = Theme.Rounded(tileRectPx, 12f * s)) {
                        using (var tf = new SolidBrush(HudPalette.AccentSoft)) g.FillPath(tf, tp);
                        HudChrome.DrawGlassBorder(g, tp, tileRectPx, Math.Max(1f, s));
                    }
                    LogoMark.Draw(g, Rectangle.Round(RectangleF.Inflate(tileRectPx, -9f * s, -9f * s)));
                    y += tileSz + 14f;

                    AddText(StageTitle, HudFontStyle.Display, 18f, Theme.Text, new RectangleF(32f, y, lw - 64f, titleH), ellipsis: true);
                    y += titleH;
                    if (hasSubtitle) {
                        y += 5f;
                        if (isMetadata) {
                            const float metaGap = 8f;
                            float pillW = HudText.Measure(metaLeft, HudFontStyle.Mono, 11.5f).Width + 18f;
                            float labelW = Math.Min(HudText.Measure(metaRight, HudFontStyle.Ui, 12.5f).Width + 2f, Math.Max(32f, Math.Max(80f, lw - 64f) - pillW - metaGap));
                            float startX = (lw - (pillW + metaGap + labelW)) / 2f;
                            var pillRectPx = new RectangleF(startX * s, y * s, pillW * s, metaPillH * s);
                            using (var pp = Theme.Rounded(pillRectPx, (metaPillH * s) / 2f)) {
                                using (var pf = new SolidBrush(Theme.HighContrast ? SystemColors.Window : Color.FromArgb(16, 255, 255, 255))) g.FillPath(pf, pp);
                                using (var ppen = new Pen(Theme.HighContrast ? SystemColors.WindowText : Color.FromArgb(22, 255, 255, 255), Math.Max(1f, s))) g.DrawPath(ppen, pp);
                            }
                            AddText(metaLeft, HudFontStyle.Mono, 11.5f, Theme.Text, new RectangleF(startX, y, pillW, metaPillH), StringAlignment.Center, StringAlignment.Center);
                            AddText(metaRight, HudFontStyle.Ui, 12.5f, Theme.Muted, new RectangleF(startX + pillW + metaGap, y, labelW, metaPillH), StringAlignment.Near, StringAlignment.Center, ellipsis: true);
                        } else {
                            AddText(StageSubtitle, HudFontStyle.Ui, 12.5f, Theme.Muted, new RectangleF((lw - maxSubW) / 2f, y, maxSubW, subH), wrap: true);
                        }
                        y += subH;
                    }

                    if (hasBtn) {
                        y += 16f;
                        float iconSz = SetupRequired ? 14f : 12f, textW = HudText.Measure(ActionLabel, HudFontStyle.Semibold, 13f).Width;
                        const float bh = 36f;
                        float bw = Math.Max(148f, 36f + iconSz + 7f + textW), bx = (lw - bw) / 2f;
                        actionBounds = new RectangleF(bx * s, y * s, bw * s, bh * s);
                        float drawY = y + (downAction ? 0.5f : hoverAction ? -0.5f : 0f);
                        var drawBoundsPx = new RectangleF(bx * s, drawY * s, bw * s, bh * s);

                        GraphicsState saved = g.Save();
                        try {
                            g.ScaleTransform(s, s);
                            HudShadow.DrawLayeredRounded(g, new RectangleF(bx, drawY, bw, bh), bh / 2f,
                                downAction ? 2.5f : hoverAction ? 6.5f : 5f,
                                downAction ? 8f : hoverAction ? 15f : 13f,
                                downAction ? 76 : hoverAction ? 112 : 96);
                        } finally { g.Restore(saved); }

                        using (var bpath = Theme.Rounded(drawBoundsPx, (bh * s) / 2f))
                        using (var fill = new SolidBrush(downAction ? Theme.AccentHeld : hoverAction ? Theme.AccentHover : Theme.Accent))
                            g.FillPath(fill, bpath);
                        float startX = bx + (bw - (iconSz + 7f + textW)) / 2f;
                        HudIcons.Draw(g, SetupRequired ? HudGlyph.ShieldCheck : HudGlyph.Play, new RectangleF(startX * s, (drawY + (bh - iconSz) / 2f) * s, iconSz * s, iconSz * s), Theme.OnAccent, false);
                        AddText(ActionLabel, HudFontStyle.Semibold, 13f, Theme.OnAccent, new RectangleF(startX + iconSz + 7f, drawY, textW + 4f, bh), StringAlignment.Near, StringAlignment.Center);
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
            bool hit = HitsAction(e.Location);
            if (hit != hoverAction) { hoverAction = hit; Cursor = hit ? Cursors.Hand : Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hoverAction || downAction) { hoverAction = downAction = false; Invalidate(); } }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left && HitsAction(e.Location)) { downAction = true; Invalidate(); return; } base.OnMouseDown(e); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (downAction) {
                bool fire = e.Button == MouseButtons.Left && HitsAction(e.Location);
                downAction = false; Invalidate();
                if (fire) StageActionClicked?.Invoke(this, EventArgs.Empty);
                return;
            }
            base.OnMouseUp(e);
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
