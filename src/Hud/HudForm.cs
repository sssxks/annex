using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Annex.Platform;

namespace Annex.Hud
{
    // Animated dark layered tooltip matching [data-tip] in shared.css.
    sealed class HudTip : Form
    {
        readonly Timer anim = new Timer { Interval = 16 };
        string tipText = "", shortcutText = "";
        Point anchorScreen;
        float tipScale = 1f;
        bool placeBelow, alignRight;
        long hoverSince;
        float progress;
        bool showing;

        public HudTip()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            anim.Tick += OnTick;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public void ShowFor(Point anchor, string text, string shortcut, bool below, bool rightAlign, float scale)
        {
            if (string.IsNullOrEmpty(text)) { HideTip(); return; }
            float s = scale > 0.25f ? scale : Theme.Scale(this);
            if (showing && tipText == text && shortcutText == (shortcut ?? "") && Math.Abs(anchorScreen.X - anchor.X) <= 2 && Math.Abs(anchorScreen.Y - anchor.Y) <= 2 && Math.Abs(tipScale - s) < 0.01f) return;
            tipText = text;
            shortcutText = shortcut ?? "";
            anchorScreen = anchor;
            tipScale = s;
            placeBelow = below;
            alignRight = rightAlign;
            hoverSince = Environment.TickCount;
            progress = 0f;
            showing = true;
            if (!IsHandleCreated) CreateHandle();
            anim.Start();
        }

        public void HideTip()
        {
            showing = false;
            anim.Stop();
            if (IsHandleCreated && Visible) Hide();
        }

        void OnTick(object sender, EventArgs e)
        {
            if (!showing) { HideTip(); return; }
            long elapsed = unchecked((uint)(Environment.TickCount - (int)hoverSince));
            if (elapsed < 120) return;
            progress = Math.Min(1f, (elapsed - 120) / 120f);
            float eased = 1f - (1f - progress) * (1f - progress);
            Render(eased);
            if (progress >= 1f) anim.Stop();
        }

        void Render(float eased)
        {
            float scale = tipScale > 0.25f ? tipScale : Theme.Scale(this);
            SizeF tf = HudText.Measure(tipText, HudFontStyle.Ui, 11.5f);
            float textW = tf.Width, textH = tf.Height, keyW = 0f, keyH = 0f;
            if (shortcutText.Length > 0) {
                SizeF kf = HudText.Measure(shortcutText, HudFontStyle.Mono, 10.5f);
                keyW = kf.Width + 10f; keyH = Math.Max(17f, kf.Height + 3f);
            }
            float padX = 9f, padY = 5f, gap = shortcutText.Length > 0 ? 7f : 0f;
            float lw = padX * 2f + textW + gap + keyW;
            float lh = Math.Max(textH, keyH) + padY * 2f;
            const float spL = 20f, spT = 14f, spR = 20f, spB = 24f;
            int cw = (int)Math.Ceiling(lw * scale), ch = (int)Math.Ceiling(lh * scale);
            int bw = (int)Math.Ceiling((lw + spL + spR) * scale), bh = (int)Math.Ceiling((lh + spT + spB) * scale);
            int cx = alignRight ? anchorScreen.X - cw : anchorScreen.X - cw / 2;
            int cy = placeBelow ? anchorScreen.Y + (int)Math.Round(8 * scale) : anchorScreen.Y - ch - (int)Math.Round(9 * scale);
            Screen scr = Screen.FromPoint(anchorScreen);
            Rectangle area = scr.WorkingArea.Contains(anchorScreen) ? scr.WorkingArea : scr.Bounds;
            if (cx < area.Left + 4) cx = area.Left + 4;
            if (cx + cw > area.Right - 4) cx = area.Right - cw - 4;
            int bx = cx - (int)Math.Round(spL * scale), by = cy - (int)Math.Round(spT * scale);

            var textCalls = new List<HudTextCall>(2);
            using (var dib = new HudCanvas(bw, bh)) {
                using (var g = Graphics.FromImage(dib.Bitmap)) {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.ScaleTransform(scale, scale);
                    g.TranslateTransform(spL, spT);
                    var rect = new RectangleF(0.5f, 0.5f, lw - 1f, lh - 1f);
                    HudShadow.DrawRounded(g, rect, 6f, 5f, 12f, 120);
                    using (var path = Theme.Rounded(rect, 6f)) {
                        using (var fill = new SolidBrush(Color.FromArgb(245, HudPalette.Elevated))) g.FillPath(fill, path);
                        using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, path);
                    }
                    textCalls.Add(new HudTextCall {
                        Text = tipText, Style = HudFontStyle.Ui, CssPx = 11.5f, Color = Theme.Text,
                        LogicalRect = new RectangleF(padX, 0f, textW + 2f, lh),
                        HAlign = StringAlignment.Near, VAlign = StringAlignment.Center
                    });
                    if (shortcutText.Length > 0) {
                        var badge = new RectangleF(padX + textW + gap, (lh - keyH) / 2f, keyW, keyH);
                        using (var bpath = Theme.Rounded(badge, 4f))
                        using (var bfill = new SolidBrush(Color.FromArgb(24, 255, 255, 255)))
                            g.FillPath(bfill, bpath);
                        textCalls.Add(new HudTextCall {
                            Text = shortcutText, Style = HudFontStyle.Mono, CssPx = 10.5f, Color = Theme.Text,
                            LogicalRect = badge, HAlign = StringAlignment.Center, VAlign = StringAlignment.Center
                        });
                    }
                }
                HudText.DrawBatch(dib, textCalls, scale, spL, spT);
                Win32.CommitLayeredHdc(Handle, new Point(bx, by), dib.Hdc, dib.Size, (byte)Math.Max(1, Math.Min(255, (int)(eased * 250))));
                if (!Visible) Win32.ShowWindow(Handle, Win32.SW_SHOWNOACTIVATE);
                Win32.BringToFrontNoActivate(Handle);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) anim.Dispose();
            base.Dispose(disposing);
        }
    }

    // Base per-pixel alpha layered overlay window: paints in pure 1x CSS pixels via g.ScaleTransform,
    // adds soft feathered ARGB drop-shadow margins automatically, and caches the rendered surface so
    // dragging moves overlays via SetWindowPos with zero GDI+ repaints.
    abstract class HudForm : Form
    {
        byte currentAlpha = 255;
        float currentScale = 1f;
        Rectangle contentBounds;
        Rectangle outerBounds;
        HudCanvas cachedSurface;
        Size cachedPixelSize;
        float cachedScale;
        bool surfaceDirty = true;
        readonly List<HudTextCall> pendingText = new List<HudTextCall>();

        protected HudForm()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        }

        protected float OverlayScale { get { return currentScale > 0.25f ? currentScale : Theme.Scale(Owner ?? (Control)this); } }
        protected virtual Padding ShadowPad { get { return new Padding(18, 10, 18, 22); } }
        public Rectangle ContentBounds { get { return contentBounds; } }
        public Rectangle OuterBounds { get { return outerBounds; } }

        protected PointF PointToLogical(Point clientPt)
        {
            float s = OverlayScale;
            Padding pad = ShadowPad;
            return new PointF(clientPt.X / s - pad.Left, clientPt.Y / s - pad.Top);
        }

        protected Point LogicalToScreen(PointF logicalPt)
        {
            float s = OverlayScale;
            Padding pad = ShadowPad;
            int ox = (int)Math.Round((logicalPt.X + pad.Left) * s);
            int oy = (int)Math.Round((logicalPt.Y + pad.Top) * s);
            if (!outerBounds.IsEmpty) return new Point(outerBounds.X + ox, outerBounds.Y + oy);
            return PointToScreen(new Point(ox, oy));
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Win32.WS_EX_LAYERED | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
                if (ClickThrough) cp.ExStyle |= Win32.WS_EX_TRANSPARENT;
                return cp;
            }
        }

        protected virtual bool ClickThrough { get { return false; } }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Win32.WM_MOUSEACTIVATE) {
                m.Result = new IntPtr(Win32.MA_NOACTIVATE);
                return;
            }
            if (m.Msg == 0x0084 && !ClickThrough && !contentBounds.IsEmpty) { // WM_NCHITTEST
                if (!contentBounds.Contains(Win32.PointFromLParam(m.LParam))) {
                    m.Result = new IntPtr(-1); // HTTRANSPARENT: let shadow-margin clicks hit resize grips/underneath
                    return;
                }
            }
            base.WndProc(ref m);
        }

        public void ShowOverlay(Rectangle contentScreenRect, byte alpha)
        {
            ShowOverlay(contentScreenRect, alpha, Theme.Scale(Owner ?? (Control)this));
        }

        public void ShowOverlay(Rectangle contentScreenRect, byte alpha, float scale)
        {
            float s = scale > 0.25f ? scale : Theme.Scale(Owner ?? (Control)this);
            if (contentScreenRect.Width <= 0 || contentScreenRect.Height <= 0 || alpha == 0) {
                HideOverlay();
                return;
            }
            contentBounds = contentScreenRect;
            Padding pad = ShadowPad;
            int padL = (int)Math.Round(pad.Left * s), padT = (int)Math.Round(pad.Top * s);
            int padR = (int)Math.Round(pad.Right * s), padB = (int)Math.Round(pad.Bottom * s);
            var outer = new Rectangle(contentScreenRect.X - padL, contentScreenRect.Y - padT,
                contentScreenRect.Width + padL + padR, contentScreenRect.Height + padT + padB);

            if (!IsHandleCreated) CreateHandle();
            bool wasVisible = Visible;
            bool cacheHit = !surfaceDirty && cachedSurface != null && cachedPixelSize == outer.Size && Math.Abs(cachedScale - s) < 0.005f;
            bool alphaChanged = alpha != currentAlpha;
            bool posChanged = !wasVisible || outerBounds.Location != outer.Location;
            currentAlpha = alpha;
            currentScale = s;
            outerBounds = outer;

            if (!wasVisible) {
                if (cacheHit) Win32.CommitLayeredHdc(Handle, outer.Location, cachedSurface.Hdc, cachedSurface.Size, currentAlpha);
                else RebuildAndCommit(outer, s);
                Win32.ShowWindow(Handle, Win32.SW_SHOWNOACTIVATE);
                return;
            }
            if (cacheHit) {
                if (!alphaChanged) {
                    if (posChanged) Win32.MoveWindowNoRepaint(Handle, outer.X, outer.Y);
                } else {
                    Win32.CommitLayeredHdc(Handle, outer.Location, cachedSurface.Hdc, cachedSurface.Size, currentAlpha);
                }
                return;
            }

            RebuildAndCommit(outer, s);
        }

        protected void InvalidateSurface() { surfaceDirty = true; }
        protected virtual void OnOverlayHidden() { }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) {
                OnOverlayHidden();
                if (surfaceDirty) RepaintLayered();
            }
        }

        protected static void DrawCard(Graphics g, SizeF size, float radius = 12f, float shadowY = 10f, float shadowBlur = 20f, int shadowAlpha = 158)
        {
            var card = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
            HudShadow.DrawRounded(g, card, radius, shadowY, shadowBlur, shadowAlpha);
            using (var path = Theme.Rounded(card, radius)) {
                using (var fill = new SolidBrush(HudPalette.PopoverGlass)) g.FillPath(fill, path);
                using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, path);
            }
        }

        protected static AnnexButton MakeProxy(string name, EventHandler click)
        {
            var b = new AnnexButton { Text = name, AccessibleName = name, Size = new Size(1, 1), Location = new Point(-100, -100), TabStop = false };
            if (click != null) b.Click += click;
            return b;
        }

        public void HideOverlay()
        {
            bool wasVisible = IsHandleCreated && Visible;
            OnOverlayHidden();
            if (wasVisible) Hide();
        }

        public void RepaintLayered()
        {
            surfaceDirty = true;
            if (!IsHandleCreated || !Visible || outerBounds.Width <= 0 || outerBounds.Height <= 0) return;
            RebuildAndCommit(outerBounds, OverlayScale);
        }

        protected void DrawText(string text, HudFontStyle style, float cssPx, Color color, RectangleF rect,
            StringAlignment align = StringAlignment.Near, bool ellipsis = false, StringAlignment vAlign = StringAlignment.Center,
            bool wrap = false, float rotateDeg = 0f, PointF rotateCenter = default(PointF), float offsetY = 0f, float scale = 1f)
        {
            if (string.IsNullOrEmpty(text)) return;
            pendingText.Add(new HudTextCall {
                Text = text, Style = style, CssPx = cssPx, Color = color,
                LogicalRect = rect, HAlign = align, VAlign = vAlign, Ellipsis = ellipsis,
                Wrap = wrap, RotateDeg = rotateDeg, RotateCenterLogical = rotateCenter,
                OffsetYLogical = offsetY, Scale = scale
            });
        }

        void RenderIntoSurface(HudCanvas dib, float logicalW, float logicalH, float s, Padding pad)
        {
            pendingText.Clear();
            using (var g = Graphics.FromImage(dib.Bitmap)) {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(s, s);
                g.TranslateTransform(pad.Left, pad.Top);
                PaintSurface(g, new SizeF(logicalW, logicalH));
            }
            if (pendingText.Count > 0)
                HudText.DrawBatch(dib, pendingText, s, pad.Left, pad.Top);
        }

        void RebuildAndCommit(Rectangle outer, float s)
        {
            if (outer.Width <= 0 || outer.Height <= 0) return;
            Padding pad = ShadowPad;
            float logicalW = contentBounds.Width > 0 ? contentBounds.Width / s : Math.Max(1f, outer.Width / s - pad.Horizontal);
            float logicalH = contentBounds.Height > 0 ? contentBounds.Height / s : Math.Max(1f, outer.Height / s - pad.Vertical);
            HudCanvas dib = cachedSurface;
            bool created = false;
            if (dib == null || dib.Width != outer.Width || dib.Height != outer.Height) {
                if (cachedSurface != null) { cachedSurface.Dispose(); cachedSurface = null; }
                dib = new HudCanvas(outer.Width, outer.Height);
                created = true;
            }
            try {
                RenderIntoSurface(dib, logicalW, logicalH, s, pad);
            } catch {
                if (created) dib.Dispose();
                throw;
            }
            cachedSurface = dib;
            cachedPixelSize = outer.Size;
            cachedScale = s;
            surfaceDirty = false;
            Win32.CommitLayeredHdc(Handle, outer.Location, cachedSurface.Hdc, cachedSurface.Size, currentAlpha);
        }

        public void PaintComposite(Graphics target, Point contentOriginPx, Size contentSizePx, float scale)
        {
            if (contentSizePx.Width <= 0 || contentSizePx.Height <= 0) return;
            float s = scale > 0.25f ? scale : 1f;
            Padding pad = ShadowPad;
            int padL = (int)Math.Round(pad.Left * s), padT = (int)Math.Round(pad.Top * s);
            int padR = (int)Math.Round(pad.Right * s), padB = (int)Math.Round(pad.Bottom * s);
            using (var dib = new HudCanvas(contentSizePx.Width + padL + padR, contentSizePx.Height + padT + padB)) {
                RenderIntoSurface(dib, contentSizePx.Width / s, contentSizePx.Height / s, s, pad);
                target.DrawImageUnscaled(dib.Bitmap, contentOriginPx.X - padL, contentOriginPx.Y - padT);
            }
        }

        protected abstract void PaintSurface(Graphics g, SizeF size);

        protected override void Dispose(bool disposing)
        {
            if (disposing && cachedSurface != null) { cachedSurface.Dispose(); cachedSurface = null; }
            base.Dispose(disposing);
        }
    }
}
