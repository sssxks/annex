using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;
using Annex.Platform;

namespace Annex.Hud
{
    // Animated dark layered tooltip matching [data-tip] in shared.css.
    sealed class HudTip : Form
    {
        const float ShadowPadL = 20f, ShadowPadT = 14f, ShadowPadR = 20f, ShadowPadB = 24f;
        const int HoverDelayMs = 120, FadeDurationMs = 130;

        readonly Timer fallback = new Timer { Interval = 50 };
        bool running, waiting, surfaceChanged;
        Point submittedLocation;
        byte submittedAlpha;
        readonly Stopwatch hoverClock = Stopwatch.StartNew();
        string tipText = "", shortcutText = "";
        Point anchorScreen, anchorTarget;
        Rectangle dockBounds;
        public int DockRightLimit { get; set; } = int.MaxValue;
        Spring horizontal;
        double lastFrameMs;
        float tipScale = 1f, progress, startProgress;
        bool placeBelow, alignRight, showing;
        double hoverSinceMs;

        struct Spring
        {
            public double Value;
            double velocity;

            public Spring(double value) { Value = value; velocity = 0; }

            // Exact critically damped solution. Keep velocity when the target changes.
            public bool Step(double target, double omega, double seconds)
            {
                double offset = Value - target;
                double c = velocity + omega * offset;
                double decay = Math.Exp(-omega * seconds);
                Value = target + (offset + c * seconds) * decay;
                velocity = (velocity - omega * c * seconds) * decay;
                if (Math.Abs(Value - target) > 0.1 || Math.Abs(velocity) > 3) return true;
                this = new Spring(target);
                return false;
            }
        }

        // The two most recently used entries can be on screen during a crossfade.
        readonly List<(string Text, string Shortcut, float Scale, HudCanvas Canvas)> labels =
            new List<(string, string, float, HudCanvas)>(12);
        HudCanvas cachedCanvas, label, outgoing, snapshot;
        Spring width, height;
        double contentSinceMs;
        bool labelDirty, morph;
        Size cachedContentSize, frameSize;
        float labelAge;

        public HudTip()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            fallback.Tick += delegate {
                if (running && hoverClock.Elapsed.TotalMilliseconds - lastFrameMs >= 32) TickFrame();
            };
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public void ShowFor(Point anchor, string text, string shortcut, bool below, bool rightAlign, float scale, Rectangle dock = default)
        {
            if (string.IsNullOrEmpty(text)) { HideTip(); return; }
            string sc = shortcut ?? "";
            float s = scale > 0.25f ? scale : Theme.Scale(this);
            if (showing && dock == dockBounds && tipText == text && shortcutText == sc && placeBelow == below && alignRight == rightAlign
                && Math.Abs(anchorTarget.X - anchor.X) <= 2 && Math.Abs(anchorTarget.Y - anchor.Y) <= 2 && Math.Abs(tipScale - s) < 0.01f)
                return;
            bool adjacent = progress > 0 && placeBelow == below && alignRight == rightAlign
                && Math.Abs(anchorScreen.Y - anchor.Y) < 8 * s && Math.Abs(anchorTarget.X - anchor.X) < 150 * s && Math.Abs(tipScale - s) < 0.005f;
            double now = hoverClock.Elapsed.TotalMilliseconds;
            bool delay = progress == 0;
            if (!adjacent) {
                horizontal = new Spring(anchor.X);
                progress = 0;
                if (Visible) Hide();
            }
            if (!adjacent || !running) lastFrameMs = now;
            if (!adjacent || tipText != text || shortcutText != sc) {
                labelDirty = true;
                morph = adjacent;
                contentSinceMs = now;
            }
            dockBounds = dock;
            anchorTarget = anchor; tipText = text; shortcutText = sc; tipScale = s; placeBelow = below; alignRight = rightAlign;
            startProgress = progress;
            hoverSinceMs = now + (delay ? HoverDelayMs : 0);
            showing = true;
            if (!IsHandleCreated) CreateHandle();
            StartFrames();
        }

        public void HideTip(bool grace = false)
        {
            if (!showing && (grace || hoverClock.Elapsed.TotalMilliseconds >= hoverSinceMs)) return;
            if (!running) lastFrameMs = hoverClock.Elapsed.TotalMilliseconds;
            showing = false; startProgress = progress; hoverSinceMs = hoverClock.Elapsed.TotalMilliseconds + (grace ? 50 : 0);
            if (progress == 0) StopFrames(); else StartFrames();
        }

        void StartFrames()
        {
            if (running) return;
            running = true;
            fallback.Start();
            RequestFrame();
        }

        void StopFrames()
        {
            running = false;
            fallback.Stop();
        }

        // Wait off the UI thread. Keep at most one callback pending, even during input bursts.
        void RequestFrame()
        {
            if (waiting || !running) return;
            waiting = true;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate {
                long start = Stopwatch.GetTimestamp();
                bool synced = false;
                try { synced = Win32.DwmFlush() == 0; }
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { }
                if (!synced) System.Threading.Thread.Sleep(15);
                else if (Stopwatch.GetTimestamp() - start < Stopwatch.Frequency / 1000) System.Threading.Thread.Sleep(2);
                try { BeginInvoke(new Action(FrameReady)); }
                catch (InvalidOperationException) { } // Window closed while waiting for DWM.
            });
        }

        void FrameReady()
        {
            waiting = false;
            if (!running) return;
            TickFrame();
            RequestFrame();
        }

        void TickFrame()
        {
            double now = hoverClock.Elapsed.TotalMilliseconds;
            double dt = (now - lastFrameMs) / 1000;
            lastFrameMs = now;
            double elapsed = now - hoverSinceMs;
            if (elapsed < 0 && showing) return;
            float t = (float)Math.Max(0, Math.Min(1, elapsed / (showing ? FadeDurationMs : 100)));
            float eased = HudMotion.EaseOut(t);
            progress = showing ? startProgress + (1 - startProgress) * eased : startProgress * (1 - eased);
            bool moving = horizontal.Step(anchorTarget.X, 38, dt);
            anchorScreen = new Point((int)Math.Round(horizontal.Value), anchorTarget.Y);
            bool firstFrame = labelDirty && !morph;
            if (progress > 0) moving |= UpdateSurface(now, dt);
            // Cold DirectWrite initialization can otherwise consume the entire fade.
            if (firstFrame && showing) hoverSinceMs += hoverClock.Elapsed.TotalMilliseconds - now;
            if (t >= 1f && (!moving || !showing)) StopFrames();
            if (progress > 0) CommitFrame(progress); else if (Visible) Hide();
        }

        HudCanvas GetLabel()
        {
            for (int i = 0; i < labels.Count; i++) {
                var item = labels[i];
                if (item.Text != tipText || item.Shortcut != shortcutText || item.Scale != tipScale) continue;
                labels.RemoveAt(i);
                labels.Add(item);
                return item.Canvas;
            }
            var canvas = RenderLabel(tipScale);
            if (labels.Count == labels.Capacity) {
                labels[0].Canvas.Dispose();
                labels.RemoveAt(0);
            }
            labels.Add((tipText, shortcutText, tipScale, canvas));
            return canvas;
        }

        HudCanvas RenderLabel(float scale)
        {
            SizeF tf = HudText.Measure(tipText, HudFontStyle.Ui, 11.5f);
            float textW = tf.Width, textH = tf.Height, keyW = 0f, keyH = 0f;
            if (shortcutText.Length > 0) {
                SizeF kf = HudText.Measure(shortcutText, HudFontStyle.Mono, 10.5f);
                keyW = kf.Width + 10f; keyH = Math.Max(17f, kf.Height + 3f);
            }
            float padX = 9f, padY = 5f, gap = shortcutText.Length > 0 ? 7f : 0f;
            float lw = padX * 2f + textW + gap + keyW, lh = Math.Max(textH, keyH) + padY * 2f;
            var dib = new HudCanvas((int)Math.Ceiling(lw * scale), (int)Math.Ceiling(lh * scale));
            try {
                var textCalls = new List<HudTextCall>(2);
                using (var g = Graphics.FromImage(dib.Bitmap)) {
                    g.Clear(Color.Transparent); g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.ScaleTransform(scale, scale);
                    textCalls.Add(new HudTextCall { Text = tipText, Style = HudFontStyle.Ui, CssPx = 11.5f, Color = Theme.Text, LogicalRect = new RectangleF(padX, 0f, textW + 2f, lh), HAlign = StringAlignment.Near, VAlign = StringAlignment.Center });
                    if (shortcutText.Length > 0) {
                        var badge = new RectangleF(padX + textW + gap, (lh - keyH) / 2f, keyW, keyH);
                        using (var bpath = Theme.Rounded(badge, 4f)) using (var bfill = new SolidBrush(Color.FromArgb(24, 255, 255, 255))) g.FillPath(bfill, bpath);
                        textCalls.Add(new HudTextCall { Text = shortcutText, Style = HudFontStyle.Mono, CssPx = 10.5f, Color = Theme.Text, LogicalRect = badge, HAlign = StringAlignment.Center, VAlign = StringAlignment.Center });
                    }
                }
                HudText.DrawBatch(dib, textCalls, scale, 0, 0);
            } catch { dib.Dispose(); throw; }

            return dib;
        }

        static void DrawLabel(Graphics g, HudCanvas source, Rectangle bounds, float opacity)
        {
            if (source == null || opacity <= 0) return;
            var dest = new Rectangle(bounds.X + (bounds.Width - source.Width) / 2,
                bounds.Y + (bounds.Height - source.Height) / 2, source.Width, source.Height);
            if (opacity >= 1) {
                g.DrawImageUnscaled(source.Bitmap, dest.Location);
                return;
            }
            using (var attrs = new ImageAttributes()) {
                attrs.SetColorMatrix(new ColorMatrix { Matrix33 = opacity });
                g.DrawImage(source.Bitmap, dest, 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attrs);
            }
        }

        bool UpdateSurface(double now, double dt)
        {
            bool changed = labelDirty;
            if (labelDirty) {
                HudCanvas next = GetLabel();
                HudCanvas blend = null;
                if (morph && outgoing != null) {
                    // Retarget from the visible blend, not a fully opaque intermediate label.
                    blend = new HudCanvas(cachedContentSize.Width, cachedContentSize.Height);
                    using (var g = Graphics.FromImage(blend.Bitmap))
                        DrawContent(g, new Rectangle(Point.Empty, cachedContentSize), labelAge);
                }
                snapshot?.Dispose();
                snapshot = blend;
                outgoing = morph ? blend ?? label : null;
                label = next;
                if (!morph) {
                    width = new Spring(label.Width);
                    height = new Spring(label.Height);
                }
                labelDirty = false;
            }
            bool resizing = width.Step(label.Width, 45, dt) | height.Step(label.Height, 45, dt);
            var size = new Size((int)Math.Round(width.Value), (int)Math.Round(height.Value));
            float age = (float)(now - contentSinceMs);
            if (changed || size != cachedContentSize || outgoing != null) {
                ComposeFrame(size, age);
                labelAge = age;
                if (age >= 100) {
                    snapshot?.Dispose();
                    snapshot = null;
                    outgoing = null;
                }
            }
            return resizing || outgoing != null;
        }

        void DrawContent(Graphics g, Rectangle bounds, float age)
        {
            int inset = Theme.Px(5, tipScale);
            g.SetClip(Rectangle.Inflate(bounds, -inset, -1));
            DrawLabel(g, outgoing, bounds, 1 - age / 50);
            // Offset the two fades so the glyphs barely overlap as the bubble stretches.
            DrawLabel(g, label, bounds, outgoing == null ? 1 : (age - 20) / 80);
        }

        void ComposeFrame(Size size, float age)
        {
            float scale = tipScale;
            int left = Theme.Px((int)ShadowPadL, scale), top = Theme.Px((int)ShadowPadT, scale);
            int w = size.Width + left + Theme.Px((int)ShadowPadR, scale);
            int h = size.Height + top + Theme.Px((int)ShadowPadB, scale);
            frameSize = new Size(w, h);
            if (cachedCanvas == null || cachedCanvas.Width < w || cachedCanvas.Height < h) {
                cachedCanvas?.Dispose();
                cachedCanvas = new HudCanvas(Math.Max(w, label.Width + w - size.Width), Math.Max(h, label.Height + h - size.Height));
            }
            using (var g = Graphics.FromImage(cachedCanvas.Bitmap)) {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TranslateTransform(left, top);
                g.ScaleTransform(scale, scale);
                var rect = new RectangleF(0.5f, 0.5f, size.Width / scale - 1f, size.Height / scale - 1f);
                HudShadow.DrawLayeredRounded(g, rect, 6f, 5f, 12f, 120);
                using (var path = Theme.Rounded(rect, 6f)) {
                    using (var fill = new SolidBrush(Color.FromArgb(245, HudPalette.Elevated))) g.FillPath(fill, path);
                    HudChrome.DrawGlassBorder(g, path, rect, 1f);
                }
                g.ResetTransform();
                DrawContent(g, new Rectangle(new Point(left, top), size), age);
            }
            cachedContentSize = size;
            surfaceChanged = true;
        }

        // Pick the roomier side independently of label width so adjacent tips stay on the same side.
        internal static Point? DockTipLocation(Rectangle dock, Rectangle area, int rightLimit, Size size, int gap)
        {
            int left = dock.Left - area.Left - 4;
            int right = Math.Min(area.Right, rightLimit) - dock.Right - 4;
            if (Math.Max(left, right) < gap + size.Width) return null;
            int x = right >= left ? dock.Right + gap : dock.Left - gap - size.Width;
            return new Point(x, dock.Top + (dock.Height - size.Height) / 2);
        }

        void CommitFrame(float eased)
        {
            float scale = tipScale > 0.25f ? tipScale : Theme.Scale(this);

            int cw = cachedContentSize.Width, ch = cachedContentSize.Height;
            int gapBelow = Theme.Px(8, scale), gapAbove = Theme.Px(9, scale);
            Screen scr = Screen.FromPoint(anchorScreen);
            Rectangle area = scr.WorkingArea.Contains(anchorScreen) ? scr.WorkingArea : scr.Bounds;
            int cx = Math.Max(area.Left + 4, Math.Min(area.Right - cw - 4, alignRight ? anchorScreen.X - cw : anchorScreen.X - cw / 2));

            bool effectiveBelow = placeBelow;
            int cy = effectiveBelow ? anchorScreen.Y + gapBelow : anchorScreen.Y - ch - gapAbove;
            if (!dockBounds.IsEmpty) {
                Point? besideDock = DockTipLocation(dockBounds, area, DockRightLimit, cachedContentSize, gapAbove);
                if (!besideDock.HasValue) { if (Visible) Hide(); return; }
                cx = besideDock.Value.X;
                cy = besideDock.Value.Y;
            } else if (effectiveBelow && cy + ch > area.Bottom - 4 && area.Bottom - ch - 4 <= anchorScreen.Y) {
                int flipped = anchorScreen.Y - ch - gapAbove;
                if (flipped >= area.Top + 4 || (anchorScreen.Y - area.Top) > (area.Bottom - anchorScreen.Y)) { effectiveBelow = false; cy = flipped; }
            } else if (!effectiveBelow && cy < area.Top + 4 && area.Top + 4 + ch >= anchorScreen.Y) {
                int flipped = anchorScreen.Y + gapBelow;
                if (flipped + ch <= area.Bottom - 4 || (area.Bottom - anchorScreen.Y) > (anchorScreen.Y - area.Top)) { effectiveBelow = true; cy = flipped; }
            }
            cy = Math.Max(area.Top + 4, Math.Min(area.Bottom - ch - 4, cy));

            int bx = cx - Theme.Px((int)ShadowPadL, scale);
            int slide = dockBounds.IsEmpty ? (int)Math.Round((effectiveBelow ? -4f : 4f) * (1f - eased) * scale) : 0;
            int by = cy + slide - Theme.Px((int)ShadowPadT, scale);
            byte masterAlpha = (byte)Math.Max(1, Math.Min(255, (int)Math.Round(eased * 250f)));
            var location = new Point(bx, by);
            if (surfaceChanged || submittedAlpha != masterAlpha || !Visible) {
                Win32.CommitLayeredHdc(Handle, location, cachedCanvas.Hdc, frameSize, masterAlpha);
                surfaceChanged = false;
                submittedAlpha = masterAlpha;
            } else if (location != submittedLocation) {
                Win32.MoveWindowNoRepaint(Handle, bx, by);
            }
            submittedLocation = location;
            if (!Visible) {
                Win32.ShowWindow(Handle, Win32.SW_SHOWNOACTIVATE);
                Win32.BringToFrontNoActivate(Handle);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                running = false;
                fallback.Dispose();
                snapshot?.Dispose();
                foreach (var item in labels) item.Canvas.Dispose();
                labels.Clear();
                cachedCanvas?.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // Base per-pixel alpha layered overlay window with cached DIB surface for zero-repaint moves.
    abstract class HudForm : Form
    {
        byte currentAlpha = 255;
        float currentScale = 1f, cachedScale;
        Rectangle contentBounds, outerBounds;
        HudCanvas cachedSurface;
        Size cachedPixelSize;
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

        protected float OverlayScale => currentScale > 0.25f ? currentScale : Theme.Scale(Owner ?? (Control)this);
        protected virtual Padding ShadowPad => new Padding(18, 10, 18, 22);
        protected virtual bool ClickThrough => false;
        protected override bool ShowWithoutActivation => true;
        public Rectangle ContentBounds => contentBounds;
        public Rectangle OuterBounds => outerBounds;

        protected PointF PointToLogical(Point clientPt) => new PointF(clientPt.X / OverlayScale - ShadowPad.Left, clientPt.Y / OverlayScale - ShadowPad.Top);

        protected Point LogicalToScreen(PointF logicalPt)
        {
            float s = OverlayScale; Padding pad = ShadowPad;
            int ox = (int)Math.Round((logicalPt.X + pad.Left) * s), oy = (int)Math.Round((logicalPt.Y + pad.Top) * s);
            return !outerBounds.IsEmpty ? new Point(outerBounds.X + ox, outerBounds.Y + oy) : PointToScreen(new Point(ox, oy));
        }

        protected override CreateParams CreateParams
        {
            get {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Win32.WS_EX_LAYERED | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
                if (ClickThrough) cp.ExStyle |= Win32.WS_EX_TRANSPARENT;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Win32.WM_MOUSEACTIVATE) { m.Result = new IntPtr(Win32.MA_NOACTIVATE); return; }
            if (m.Msg == 0x0084 && !ClickThrough && !contentBounds.IsEmpty && !contentBounds.Contains(Win32.PointFromLParam(m.LParam))) {
                m.Result = new IntPtr(-1);
                return;
            }
            base.WndProc(ref m);
        }

        public void RaiseOverlay()
        {
            if (!Visible) return;
            IntPtr top = Owner != null && Owner.TopMost ? Win32.HWND_TOPMOST : Win32.HWND_TOP;
            Win32.SetWindowPos(Handle, top, 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }

        public void ShowOverlay(Rectangle contentScreenRect, byte alpha, float scale)
        {
            float s = scale > 0.25f ? scale : Theme.Scale(Owner ?? (Control)this);
            if (contentScreenRect.Width <= 0 || contentScreenRect.Height <= 0 || alpha == 0) { HideOverlay(); return; }
            contentBounds = contentScreenRect;
            Padding pad = ShadowPad;
            int padL = Theme.Px(pad.Left, s), padT = Theme.Px(pad.Top, s), padR = Theme.Px(pad.Right, s), padB = Theme.Px(pad.Bottom, s);
            var outer = new Rectangle(contentScreenRect.X - padL, contentScreenRect.Y - padT, contentScreenRect.Width + padL + padR, contentScreenRect.Height + padT + padB);

            if (!IsHandleCreated) CreateHandle();
            bool wasVisible = Visible;
            bool cacheHit = !surfaceDirty && cachedSurface != null && cachedPixelSize == outer.Size && Math.Abs(cachedScale - s) < 0.005f;
            bool alphaChanged = alpha != currentAlpha, posChanged = !wasVisible || outerBounds.Location != outer.Location;
            currentAlpha = alpha; currentScale = s; outerBounds = outer;

            if (!wasVisible) {
                if (cacheHit) Win32.CommitLayeredHdc(Handle, outer.Location, cachedSurface.Hdc, cachedSurface.Size, currentAlpha);
                else RebuildAndCommit(outer, s);
                Win32.ShowWindow(Handle, Win32.SW_SHOWNOACTIVATE);
                if (Owner != null && Owner.TopMost) RaiseOverlay();
            } else if (!cacheHit) {
                RebuildAndCommit(outer, s);
            } else if (alphaChanged) {
                Win32.CommitLayeredHdc(Handle, outer.Location, cachedSurface.Hdc, cachedSurface.Size, currentAlpha);
            } else if (posChanged) {
                Win32.MoveWindowNoRepaint(Handle, outer.X, outer.Y);
            }
        }

        protected void InvalidateSurface() { surfaceDirty = true; }
        protected virtual void OnOverlayHidden() { }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) { OnOverlayHidden(); if (surfaceDirty) RepaintLayered(); }
        }

        protected static void DrawCard(Graphics g, SizeF size, float radius = 12f, float shadowY = 10f, float shadowBlur = 20f, int shadowAlpha = 158)
        {
            var card = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
            HudShadow.DrawLayeredRounded(g, card, radius, shadowY, shadowBlur, shadowAlpha);
            using (var path = Theme.Rounded(card, radius)) {
                using (var fill = new SolidBrush(HudPalette.PopoverGlass)) g.FillPath(fill, path);
                HudChrome.DrawGlassBorder(g, path, card, 1f);
            }
        }

        internal static AnnexButton MakeProxy(string name, EventHandler click)
        {
            var b = new AnnexButton { Text = name, AccessibleName = name, Size = new Size(1, 1), Location = new Point(-100, -100), TabStop = false };
            if (click != null) b.Click += click;
            return b;
        }

        public void HideOverlay()
        {
            if (!IsHandleCreated || !Visible) return;
            OnOverlayHidden();
            Hide();
        }

        public void RepaintLayered()
        {
            surfaceDirty = true;
            if (!IsHandleCreated || !Visible || outerBounds.Width <= 0 || outerBounds.Height <= 0) return;
            RebuildAndCommit(outerBounds, OverlayScale);
        }

        protected void DrawText(string text, HudFontStyle style, float cssPx, Color color, RectangleF rect,
            StringAlignment align = StringAlignment.Near, bool ellipsis = false, StringAlignment vAlign = StringAlignment.Center,
            bool wrap = false, float rotateDeg = 0f, PointF rotateCenter = default, float offsetY = 0f, float scale = 1f)
        {
            if (string.IsNullOrEmpty(text)) return;
            pendingText.Add(new HudTextCall {
                Text = text, Style = style, CssPx = cssPx, Color = color, LogicalRect = rect, HAlign = align, VAlign = vAlign,
                Ellipsis = ellipsis, Wrap = wrap, RotateDeg = rotateDeg, RotateCenterLogical = rotateCenter, OffsetYLogical = offsetY, Scale = scale
            });
        }

        void RenderIntoSurface(HudCanvas dib, float logicalW, float logicalH, float s, Padding pad)
        {
            pendingText.Clear();
            using (var g = Graphics.FromImage(dib.Bitmap)) {
                g.Clear(Color.Transparent); g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(s, s); g.TranslateTransform(pad.Left, pad.Top);
                PaintSurface(g, new SizeF(logicalW, logicalH));
            }
            if (pendingText.Count > 0) HudText.DrawBatch(dib, pendingText, s, pad.Left, pad.Top);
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
                cachedSurface?.Dispose(); cachedSurface = null;
                dib = new HudCanvas(outer.Width, outer.Height);
                created = true;
            }
            try { RenderIntoSurface(dib, logicalW, logicalH, s, pad); }
            catch { if (created) dib.Dispose(); throw; }
            cachedSurface = dib; cachedPixelSize = outer.Size; cachedScale = s; surfaceDirty = false;
            Win32.CommitLayeredHdc(Handle, outer.Location, cachedSurface.Hdc, cachedSurface.Size, currentAlpha);
        }

        protected abstract void PaintSurface(Graphics g, SizeF size);

        protected override void Dispose(bool disposing)
        {
            if (disposing) { cachedSurface?.Dispose(); cachedSurface = null; }
            base.Dispose(disposing);
        }
    }

    // Shared hover / press / click / keyboard-focus state machine for interactive HUD overlays.
    abstract class InteractiveHudForm : HudForm
    {
        protected int HoverIndex = -1, DownIndex = -1;
        protected virtual HudTip SharedTip => null;

        protected abstract int HitTest(PointF logicalPt);
        protected virtual void OnHoverChanged(int index) { }
        protected virtual void OnItemPressed(int index) { }
        protected abstract void OnItemActivated(int index);

        protected bool StepHover(int count, Func<int, bool> isEnabled, bool down)
        {
            if (count <= 0) return false;
            int step = down ? 1 : -1;
            int start = HoverIndex >= 0 && HoverIndex < count ? (HoverIndex + step + count) % count : (down ? 0 : count - 1);
            for (int k = 0; k < count; k++) {
                int cand = (start + k * step + count) % count;
                if (isEnabled(cand)) { HoverIndex = cand; DownIndex = -1; RepaintLayered(); return true; }
            }
            return false;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitTest(PointToLogical(e.Location));
            if (idx != HoverIndex) {
                HoverIndex = idx;
                Cursor = idx != -1 ? Cursors.Hand : Cursors.Default;
                RepaintLayered();
                OnHoverChanged(idx);
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (HoverIndex != -1 || DownIndex != -1) { HoverIndex = DownIndex = -1; RepaintLayered(); }
            SharedTip?.HideTip(grace: true);
            OnHoverChanged(-1);
        }

        protected override void OnOverlayHidden()
        {
            if (HoverIndex != -1 || DownIndex != -1) { HoverIndex = DownIndex = -1; Cursor = Cursors.Default; InvalidateSurface(); }
            SharedTip?.HideTip();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) {
                DownIndex = HitTest(PointToLogical(e.Location));
                SharedTip?.HideTip();
                OnItemPressed(DownIndex);
                RepaintLayered();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int hit = HitTest(PointToLogical(e.Location));
            int fire = (e.Button == MouseButtons.Left && DownIndex != -1 && hit == DownIndex) ? hit : -1;
            DownIndex = -1;
            if (fire == -1) { RepaintLayered(); return; }
            OnItemActivated(fire);
        }
    }
}
