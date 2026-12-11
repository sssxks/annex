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
    // Full-bleed 16:9 stage that paints the pre-blurred backdrop + vignette, single-CTA Ready/Setup view,
    // animated Auto-Attach spinner, and forwards 8px edge resize hit-tests.
    sealed class StagePanel : Panel
    {
        readonly Control scaleTarget;
        readonly Func<Point, int> hitResizeGrip;

        public bool IsBooting;
        public bool SetupRequired;
        public float? OverrideScale;
        public string StageTitle = "Annex desktop";
        public string StageSubtitle = "1920 × 1080  ·  Local desktop";
        public string ActionLabel = "";
        public float SpinnerAngle;
        readonly Stopwatch bootClock = new Stopwatch();
        bool wasBooting;
        Bitmap backdropBitmap;
        HudCanvas stageSurface;
        RectangleF actionBounds;
        bool hoverAction, downAction;
        public event EventHandler StageActionClicked;

        public StagePanel(Control scaleTarget, Func<Point, int> hitResizeGrip)
        {
            this.scaleTarget = scaleTarget;
            this.hitResizeGrip = hitResizeGrip;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public void LoadBackdrop(string path)
        {
            Bitmap next = null;
            if (!string.IsNullOrEmpty(path) && File.Exists(path)) {
                try {
                    byte[] data = File.ReadAllBytes(path);
                    using (var ms = new MemoryStream(data))
                    using (var decoded = new Bitmap(ms)) {
                        next = new Bitmap(decoded);
                    }
                } catch { next = null; }
            }
            Bitmap prev = backdropBitmap;
            backdropBitmap = next;
            if (prev != null) prev.Dispose();
            Invalidate();
        }

        public bool HitsAction(Point clientPt)
        {
            return !string.IsNullOrEmpty(ActionLabel) && !IsBooting && actionBounds.Contains(clientPt);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // OnPaint fills the entire surface via stageSurface; skipping the default erase pass prevents flicker.
        }

        static bool TrySplitMetadata(string subtitle, out string left, out string right)
        {
            left = null;
            right = null;
            if (string.IsNullOrEmpty(subtitle)) return false;
            string[] seps = { "  ·  ", " · ", "  \u00B7  ", " \u00B7 " };
            for (int i = 0; i < seps.Length; i++) {
                int idx = subtitle.IndexOf(seps[i], StringComparison.Ordinal);
                if (idx >= 0) {
                    left = subtitle.Substring(0, idx).Trim();
                    right = subtitle.Substring(idx + seps[i].Length).Trim();
                    return left.Length > 0 && right.Length > 0;
                }
            }
            return false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 0 || Height <= 0) return;
            float s = OverrideScale.HasValue ? OverrideScale.Value : Theme.Scale(scaleTarget ?? (Control)this);
            if (stageSurface == null || stageSurface.Width != Width || stageSurface.Height != Height) {
                if (stageSurface != null) stageSurface.Dispose();
                stageSurface = new HudCanvas(Width, Height);
            }

            var textCalls = new List<HudTextCall>(5);
            using (var g = Graphics.FromImage(stageSurface.Bitmap)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.FromArgb(11, 14, 20));

                if (backdropBitmap != null) {
                    // Cover-fit pre-blurred cached desktop image + dark radial vignette for privacy and contrast.
                    float scaleX = (float)Width / backdropBitmap.Width;
                    float scaleY = (float)Height / backdropBitmap.Height;
                    float cover = Math.Max(scaleX, scaleY);
                    float dw = backdropBitmap.Width * cover;
                    float dh = backdropBitmap.Height * cover;
                    var dest = new RectangleF((Width - dw) / 2f, (Height - dh) / 2f, dw, dh);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(backdropBitmap, dest);

                    using (var baseTint = new SolidBrush(Color.FromArgb(110, 9, 12, 18)))
                        g.FillRectangle(baseTint, 0, 0, Width, Height);

                    float vx = Width * 1.45f, vy = Height * 1.45f;
                    var vigRect = new RectangleF((Width - vx) / 2f, (Height - vy) / 2f, vx, vy);
                    using (var vp = new GraphicsPath()) {
                        vp.AddEllipse(vigRect);
                        using (var pgb = new PathGradientBrush(vp)) {
                            pgb.CenterColor = Color.FromArgb(24, 11, 14, 20);
                            pgb.SurroundColors = new[] { Color.FromArgb(228, 7, 9, 13) };
                            g.FillRectangle(pgb, 0, 0, Width, Height);
                        }
                    }
                } else {
                    // First-launch fallback: deep obsidian with smooth cubic-falloff radial accent glow.
                    float gw = Math.Min(Width * 0.80f, 520f * s), gh = Math.Min(Height * 0.72f, 300f * s);
                    var glowRect = new RectangleF((Width - gw) / 2f, (Height - gh) / 2f - 10f * s, gw, gh);
                    if (glowRect.Width > 10 && glowRect.Height > 10) {
                        using (var gp = new GraphicsPath()) {
                            gp.AddEllipse(glowRect);
                            using (var pgb = new PathGradientBrush(gp)) {
                                pgb.CenterPoint = new PointF(glowRect.X + glowRect.Width / 2f, glowRect.Y + glowRect.Height / 2f);
                                var blend = new ColorBlend(4);
                                blend.Positions = new[] { 0f, 0.35f, 0.68f, 1f };
                                blend.Colors = new[] {
                                    Color.FromArgb(0, Theme.Accent),
                                    Color.FromArgb(2, Theme.Accent),
                                    Color.FromArgb(10, Theme.Accent),
                                    Color.FromArgb(28, Theme.Accent)
                                };
                                pgb.InterpolationColors = blend;
                                g.FillPath(pgb, gp);
                            }
                        }
                    }
                }

                float lw = Width / s, lh = Height / s;
                float cy = lh / 2f - 10f;
                if (IsBooting) {
                    if (!wasBooting) {
                        wasBooting = true;
                        bootClock.Reset();
                        bootClock.Start();
                    }
                    const double period = 1.65;
                    const double minSweep = 28.0;
                    const double maxSweep = 265.0;
                    double elapsed = bootClock.Elapsed.TotalSeconds;
                    double phase = 2.0 * Math.PI * (elapsed / period + 0.16);
                    double wave = 0.5 - 0.5 * Math.Cos(phase);
                    float sweep = (float)(minSweep + (maxSweep - minSweep) * wave);
                    double centerDeg = -90.0 + minSweep * 0.5 + elapsed * 270.0;
                    float startAngle = (float)((centerDeg - sweep * 0.5) % 360.0);

                    float spinSz = 28f * s;
                    var spinRect = new RectangleF((Width - spinSz) / 2f, (cy - 30f) * s, spinSz, spinSz);
                    using (var trackPen = new Pen(Color.FromArgb(56, Theme.Accent), 2.5f * s))
                        g.DrawEllipse(trackPen, spinRect);
                    using (var arcPen = new Pen(Theme.Accent, 2.5f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawArc(arcPen, spinRect, startAngle, sweep);

                    float ty = cy - 30f + 28f + 13f;
                    textCalls.Add(new HudTextCall {
                        Text = StageTitle, Style = HudFontStyle.Display, CssPx = 16f, Color = Theme.Text,
                        LogicalRect = new RectangleF(24f, ty, lw - 48f, 25f),
                        HAlign = StringAlignment.Center, VAlign = StringAlignment.Near, Ellipsis = true
                    });
                    if (!string.IsNullOrEmpty(StageSubtitle)) {
                        textCalls.Add(new HudTextCall {
                            Text = StageSubtitle, Style = HudFontStyle.Mono, CssPx = 12f, Color = Theme.Muted,
                            LogicalRect = new RectangleF(24f, ty + 25f, lw - 48f, 20f),
                            HAlign = StringAlignment.Center, VAlign = StringAlignment.Near, Ellipsis = true
                        });
                    }
                    actionBounds = RectangleF.Empty;
                } else {
                    if (wasBooting) {
                        wasBooting = false;
                        bootClock.Stop();
                    }
                    bool hasBtn = !string.IsNullOrEmpty(ActionLabel);
                    bool hasSubtitle = !string.IsNullOrEmpty(StageSubtitle);
                    string metaLeft = null, metaRight = null;
                    bool isMetadata = hasSubtitle && TrySplitMetadata(StageSubtitle, out metaLeft, out metaRight);

                    const float tileSz = 44f;
                    const float titleH = 24f;
                    const float metaPillH = 22f;
                    float maxSubW = Math.Max(80f, Math.Min(lw - 72f, 460f));
                    float subH = 0f;
                    if (hasSubtitle) {
                        if (isMetadata) {
                            subH = metaPillH;
                        } else {
                            float lineH = Math.Max(17.5f, HudText.Measure("Ag", HudFontStyle.Ui, 12.5f).Height + 0.5f);
                            float maxThreeLines = lineH * 3f + 4f;
                            float measured = HudText.MeasureWrappedHeight(StageSubtitle, HudFontStyle.Ui, 12.5f, maxSubW);
                            subH = Math.Min(maxThreeLines, Math.Max(20f, measured));
                        }
                    }
                    float subGap = hasSubtitle ? 5f : 0f;
                    float btnBlock = hasBtn ? (16f + 36f) : 0f;
                    float blockH = tileSz + 14f + titleH + subGap + subH + btnBlock;
                    float y = Math.Max(18f, cy - blockH / 2f);

                    // Frosted 44x44 Annex emblem tile matching p3-attach.html
                    var tileRectPx = new RectangleF((Width - tileSz * s) / 2f, y * s, tileSz * s, tileSz * s);
                    using (var tp = Theme.Rounded(tileRectPx, 12f * s)) {
                        using (var tf = new SolidBrush(Color.FromArgb(182, 22, 26, 36))) g.FillPath(tf, tp);
                        HudChrome.DrawGlassBorder(g, tp, tileRectPx, Math.Max(1f, s));
                    }
                    Rectangle logoBox = Rectangle.Round(RectangleF.Inflate(tileRectPx, -9f * s, -9f * s));
                    LogoMark.Draw(g, logoBox);
                    y += tileSz + 14f;

                    textCalls.Add(new HudTextCall {
                        Text = StageTitle, Style = HudFontStyle.Display, CssPx = 17f, Color = Theme.Text,
                        LogicalRect = new RectangleF(32f, y, lw - 64f, titleH),
                        HAlign = StringAlignment.Center, VAlign = StringAlignment.Near, Ellipsis = true
                    });
                    y += titleH;
                    if (hasSubtitle) {
                        y += subGap;
                        if (isMetadata) {
                            SizeF pillTextSz = HudText.Measure(metaLeft, HudFontStyle.Mono, 11.5f);
                            SizeF labelSz = HudText.Measure(metaRight, HudFontStyle.Ui, 12.5f);
                            const float metaGap = 8f;
                            float pillW = pillTextSz.Width + 18f;
                            float maxRowW = Math.Max(80f, lw - 64f);
                            float availLabelW = Math.Max(32f, maxRowW - pillW - metaGap);
                            float labelW = Math.Min(labelSz.Width + 2f, availLabelW);
                            float totalW = pillW + metaGap + labelW;
                            float startX = (lw - totalW) / 2f;

                            var pillRectPx = new RectangleF(startX * s, y * s, pillW * s, metaPillH * s);
                            using (var pp = Theme.Rounded(pillRectPx, (metaPillH * s) / 2f)) {
                                Color pillBg = Theme.HighContrast ? SystemColors.Window : Color.FromArgb(24, 255, 255, 255);
                                Color pillBorder = Theme.HighContrast ? SystemColors.WindowText : Color.FromArgb(32, 255, 255, 255);
                                using (var pf = new SolidBrush(pillBg)) g.FillPath(pf, pp);
                                using (var ppen = new Pen(pillBorder, Math.Max(1f, s))) g.DrawPath(ppen, pp);
                            }
                            textCalls.Add(new HudTextCall {
                                Text = metaLeft, Style = HudFontStyle.Mono, CssPx = 11.5f, Color = Theme.Text,
                                LogicalRect = new RectangleF(startX, y, pillW, metaPillH),
                                HAlign = StringAlignment.Center, VAlign = StringAlignment.Center
                            });
                            textCalls.Add(new HudTextCall {
                                Text = metaRight, Style = HudFontStyle.Ui, CssPx = 12.5f, Color = Theme.Muted,
                                LogicalRect = new RectangleF(startX + pillW + metaGap, y, labelW, metaPillH),
                                HAlign = StringAlignment.Near, VAlign = StringAlignment.Center, Ellipsis = true
                            });
                        } else {
                            textCalls.Add(new HudTextCall {
                                Text = StageSubtitle, Style = HudFontStyle.Ui, CssPx = 12.5f, Color = Theme.Muted,
                                LogicalRect = new RectangleF((lw - maxSubW) / 2f, y, maxSubW, subH),
                                HAlign = StringAlignment.Center, VAlign = StringAlignment.Near, Wrap = true
                            });
                        }
                        y += subH;
                    }

                    if (hasBtn) {
                        y += 16f;
                        float iconSz = SetupRequired ? 14f : 12f;
                        float textW = HudText.Measure(ActionLabel, HudFontStyle.Semibold, 13f).Width;
                        float bw = Math.Max(148f, 18f + iconSz + 7f + textW + 18f);
                        const float bh = 36f;
                        float bx = (lw - bw) / 2f;
                        actionBounds = new RectangleF(bx * s, y * s, bw * s, bh * s);

                        float shiftY = downAction ? 0.5f : hoverAction ? -0.5f : 0f;
                        float drawY = y + shiftY;
                        var pillLogical = new RectangleF(bx, drawY, bw, bh);
                        var drawBoundsPx = new RectangleF(bx * s, drawY * s, bw * s, bh * s);

                        float shadowY = downAction ? 2.5f : hoverAction ? 6.5f : 5f;
                        float shadowBlur = downAction ? 8f : hoverAction ? 15f : 13f;
                        int shadowAlpha = downAction ? 76 : hoverAction ? 112 : 96;
                        GraphicsState shadowSaved = g.Save();
                        try {
                            g.ScaleTransform(s, s);
                            HudShadow.DrawLayeredRounded(g, pillLogical, bh / 2f, shadowY, shadowBlur, shadowAlpha);
                        } finally {
                            g.Restore(shadowSaved);
                        }

                        using (var bpath = Theme.Rounded(drawBoundsPx, (bh * s) / 2f)) {
                            Color bg = downAction ? Color.FromArgb(212, 222, 244) : hoverAction ? HudPalette.PureWhite : HudPalette.OffWhite;
                            using (var fill = new SolidBrush(bg)) g.FillPath(fill, bpath);
                        }
                        float contentW = iconSz + 7f + textW;
                        float startX = bx + (bw - contentW) / 2f;
                        var ibPx = new RectangleF(startX * s, (drawY + (bh - iconSz) / 2f) * s, iconSz * s, iconSz * s);
                        HudIcons.Draw(g, SetupRequired ? HudGlyph.ShieldCheck : HudGlyph.Play, ibPx, HudPalette.AppBg, false);
                        textCalls.Add(new HudTextCall {
                            Text = ActionLabel, Style = HudFontStyle.Semibold, CssPx = 13f, Color = HudPalette.AppBg,
                            LogicalRect = new RectangleF(startX + iconSz + 7f, drawY, textW + 4f, bh),
                            HAlign = StringAlignment.Near, VAlign = StringAlignment.Center
                        });
                    } else {
                        actionBounds = RectangleF.Empty;
                    }
                }
            }

            if (textCalls.Count > 0)
                HudText.DrawBatch(stageSurface, textCalls, s, 0f, 0f);

            e.Graphics.DrawImageUnscaled(stageSurface.Bitmap, 0, 0);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                if (backdropBitmap != null) { backdropBitmap.Dispose(); backdropBitmap = null; }
                if (stageSurface != null) { stageSurface.Dispose(); stageSurface = null; }
            }
            base.Dispose(disposing);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool hit = HitsAction(e.Location);
            if (hit != hoverAction) {
                hoverAction = hit;
                Cursor = hit ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverAction || downAction) { hoverAction = downAction = false; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && HitsAction(e.Location)) {
                downAction = true;
                Invalidate();
                return;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (downAction) {
                bool fire = e.Button == MouseButtons.Left && HitsAction(e.Location);
                downAction = false;
                Invalidate();
                if (fire && StageActionClicked != null) StageActionClicked(this, EventArgs.Empty);
                return;
            }
            base.OnMouseUp(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0084 && hitResizeGrip != null) {
                if (hitResizeGrip(Win32.PointFromLParam(m.LParam)) != 0) {
                    m.Result = new IntPtr(-1);
                    return;
                }
            }
            base.WndProc(ref m);
        }
    }
}
