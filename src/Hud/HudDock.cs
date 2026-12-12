using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Annex.Hud
{
    // Soft feathered #89b4fa outward glow radiating strictly outside the window's 8px Win11 rounded corners,
    // paired with DWM's native 1px accent border so zero pixels overlap the child desktop.
    sealed class TakeoverFrameForm : HudForm
    {
        bool glowSuspended;
        public bool RoundedCorners = true;
        protected override bool ClickThrough { get { return true; } }
        protected override Padding ShadowPad { get { return new Padding(14); } }

        public bool GlowSuspended
        {
            get { return glowSuspended; }
            set {
                if (glowSuspended == value) return;
                glowSuspended = value;
                if (glowSuspended) HideOverlay();
            }
        }

        public new void ShowOverlay(Rectangle contentScreenRect, byte alpha)
        {
            if (glowSuspended) { HideOverlay(); return; }
            base.ShowOverlay(contentScreenRect, alpha);
        }

        public new void ShowOverlay(Rectangle contentScreenRect, byte alpha, float scale)
        {
            if (glowSuspended) { HideOverlay(); return; }
            base.ShowOverlay(contentScreenRect, alpha, scale);
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            if (glowSuspended) return;
            float radius = RoundedCorners ? 8f : 0f;
            var winRect = new RectangleF(0f, 0f, size.Width, size.Height);
            GraphicsState saved = g.Save();
            try {
                using (var inner = Theme.Rounded(winRect, radius)) {
                    g.SetClip(inner, CombineMode.Exclude);
                    const int steps = 14;
                    for (int i = steps; i >= 1; i--) {
                        float t = i / (float)steps;
                        float inv = 1f - t;
                        float spread = 12f * t;
                        int alpha = Math.Max(1, (int)Math.Round(42f * inv * inv + 1.5f));
                        RectangleF gr = RectangleF.Inflate(winRect, spread, spread);
                        using (var gp = Theme.Rounded(gr, radius + spread * 0.72f))
                        using (var fill = new SolidBrush(Color.FromArgb(alpha, Theme.Accent)))
                            g.FillPath(fill, gp);
                    }
                }
            } finally {
                g.Restore(saved);
            }
        }
    }

    // Only the shadow changes elevation. The RDP surface stays pixel aligned.
    sealed class LiftShadowForm : HudForm
    {
        protected override bool ClickThrough => true;
        protected override Padding ShadowPad => new Padding(112, 80, 112, 144);

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            // A 76px penumbra needs very little resolution. Blur a small mask once,
            // then cut out the guest at native resolution for a sharp inner edge.
            const float scale = 0.25f;
            Padding pad = ShadowPad;
            int w = (int)Math.Ceiling((size.Width + pad.Horizontal) * scale);
            int h = (int)Math.Ceiling((size.Height + pad.Vertical) * scale);
            using (var mask = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb)) {
                using (var layer = Graphics.FromImage(mask)) {
                    layer.ScaleTransform(scale, scale);
                    layer.TranslateTransform(pad.Left, pad.Top);
                    var box = new RectangleF(6, 6, size.Width - 12, size.Height - 12);
                    HudShadow.DrawRounded(layer, box, 8, 32, 76, 214);
                }
                using (var window = Theme.Rounded(new RectangleF(0, 0, size.Width, size.Height), 8))
                    g.SetClip(window, CombineMode.Exclude);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(mask, new RectangleF(-pad.Left, -pad.Top, w / scale, h / scale));
            }
        }
    }

    // Top-right 28x28 circular controls: [ Pin ] [ Minus (Hide to tray) ] when connected/booting,
    // plus [ Close ] only when disconnected (0 ms exit with no active child session).
    sealed class CornerHudForm : HudForm
    {
        readonly HudTip tip;
        readonly AnnexButton pinProxy, trayProxy, closeProxy;
        readonly RectangleF[] circles = new RectangleF[3];
        int hoverIndex = -1, downIndex = -1;
        bool pinned, showClose = true;

        protected override Padding ShadowPad { get { return new Padding(18, 14, 18, 22); } }

        public CornerHudForm(HudTip sharedTip, Control proxyParent, EventHandler onPin, EventHandler onTray, EventHandler onClose)
        {
            tip = sharedTip;
            pinProxy = MakeProxy("Pin on top", onPin);
            trayProxy = MakeProxy("Minimize to tray", onTray);
            closeProxy = MakeProxy("Close", onClose);
            (proxyParent ?? this).Controls.AddRange(new Control[] { pinProxy, trayProxy, closeProxy });
        }

        public bool Pinned
        {
            get { return pinned; }
            set { if (pinned == value) return; pinned = value; pinProxy.AccessibleName = value ? "Unpin from top" : "Pin on top"; RepaintLayered(); }
        }

        public bool ShowClose
        {
            get { return showClose; }
            set { if (showClose == value) return; showClose = value; hoverIndex = downIndex = -1; RepaintLayered(); }
        }

        public Size DesiredSize(float scale)
        {
            int count = showClose ? 3 : 2;
            float lw = 28f * count + 5f * (count - 1) + 2f;
            return new Size((int)Math.Ceiling(lw * scale), (int)Math.Ceiling(30f * scale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            const float d = 28f, gap = 5f;
            int count = showClose ? 3 : 2;
            HudGlyph[] glyphs = { HudGlyph.Pin, HudGlyph.Minus, HudGlyph.Close };
            circles[2] = RectangleF.Empty;
            for (int i = 0; i < count; i++)
                circles[i] = new RectangleF(1f + i * (d + gap), 1f, d, d);
            // Render all circular shadows in one masked pass so no button's shadow bleeds over a neighbor
            // or behind the translucent glass fills.
            HudShadow.DrawLayeredEllipses(g, circles, count, 4f, 11f, 96);
            Color restBg = Theme.HighContrast ? HudPalette.CornerGlass : Color.FromArgb(204, 15, 18, 26);
            for (int i = 0; i < count; i++) {
                RectangleF rect = circles[i];
                bool hov = hoverIndex == i, dn = downIndex == i;
                bool isClose = i == 2, isPin = i == 0 && pinned;
                Color bg = isClose && hov ? HudPalette.CloseHover
                    : isPin ? Color.FromArgb(228, 30, 40, 60)
                    : dn ? Color.FromArgb(240, 44, 50, 68)
                    : hov ? Color.FromArgb(236, HudPalette.Hover)
                    : restBg;
                Color ink = isClose && hov ? HudPalette.AppBg
                    : isPin ? Theme.Accent
                    : Theme.Text;

                using (var circlePath = new GraphicsPath()) {
                    circlePath.AddEllipse(rect);
                    using (var fill = new SolidBrush(bg)) g.FillPath(fill, circlePath);
                    if (isClose && hov) {
                        using (var pen = new Pen(Theme.Bad, 1f)) g.DrawPath(pen, circlePath);
                    } else if (isPin) {
                        using (var pen = new Pen(Color.FromArgb(140, Theme.Accent), 1f)) g.DrawPath(pen, circlePath);
                    } else {
                        HudChrome.DrawGlassBorder(g, circlePath, rect, 1f);
                    }
                }
                float pad = i == 0 ? 7.5f : 7f;
                HudIcons.Draw(g, glyphs[i], RectangleF.Inflate(rect, -pad, -pad), ink, isPin);
            }
        }

        int HitIndex(PointF pt)
        {
            int count = showClose ? 3 : 2;
            for (int i = 0; i < count; i++) {
                RectangleF r = circles[i];
                float dx = pt.X - (r.X + r.Width / 2f), dy = pt.Y - (r.Y + r.Height / 2f), rad = r.Width / 2f;
                if (dx * dx + dy * dy <= rad * rad) return i;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitIndex(PointToLogical(e.Location));
            if (idx != hoverIndex) {
                hoverIndex = idx;
                Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
                RepaintLayered();
                if (idx < 0) tip.HideTip();
                else {
                    RectangleF r = circles[idx];
                    bool rightEdge = idx == (showClose ? 2 : 1);
                    Point anchor = LogicalToScreen(new PointF(rightEdge ? r.Right : r.X + r.Width / 2f, r.Bottom));
                    string label = idx == 0 ? (pinned ? "Unpin from top" : "Pin on top") : idx == 1 ? "Minimize to tray" : "Close Annex";
                    tip.ShowFor(anchor, label, null, true, rightEdge, OverlayScale);
                }
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverIndex >= 0 || downIndex >= 0) { hoverIndex = downIndex = -1; RepaintLayered(); }
            tip.HideTip();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { downIndex = HitIndex(PointToLogical(e.Location)); tip.HideTip(); RepaintLayered(); }
        }

        protected override void OnOverlayHidden()
        {
            if (hoverIndex >= 0 || downIndex >= 0) {
                hoverIndex = downIndex = -1;
                Cursor = Cursors.Default;
                InvalidateSurface();
            }
            tip.HideTip();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int hit = HitIndex(PointToLogical(e.Location));
            int fire = (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex) ? hit : -1;
            downIndex = -1;
            RepaintLayered();
            if (fire == 0) pinProxy.PerformClick();
            else if (fire == 1) trayProxy.PerformClick();
            else if (fire == 2) closeProxy.PerformClick();
        }
    }

    struct TakeoverNudge
    {
        public static readonly TakeoverNudge None = new TakeoverNudge { Scale = 1f };

        public float AngleDeg;
        public float OffsetY;
        public float Scale;

        public bool IsActive
        {
            get {
                return Math.Abs(AngleDeg) > 0.01f
                    || Math.Abs(OffsetY) > 0.01f
                    || Math.Abs(Scale - 1f) > 0.001f;
            }
        }

        public bool NearlyEquals(TakeoverNudge other)
        {
            return Math.Abs(AngleDeg - other.AngleDeg) < 0.01f
                && Math.Abs(OffsetY - other.OffsetY) < 0.01f
                && Math.Abs(Scale - other.Scale) < 0.001f;
        }
    }

    // Wiggle kinematics (50% 85% pivot, damped rotation + initial upward hop & scale pop,
    // cubic-bezier(0.36, 0.07, 0.19, 0.97) easing) with playfully escalating amplitude on consecutive hits.
    static class WiggleKinematics
    {
        public const int DurationMs = 560;
        public const int ComboWindowMs = 1800;
        const float BaseAmplitudeDeg = 9f;
        const float StepAmplitudeDeg = 3.5f;
        const float MaxAmplitudeDeg = 26f;
        const float BaseLiftY = -1.5f;
        const float BaseScaleBoost = 0.03f;
        const float Damping = 0.55f;
        const int HalfSteps = 6; // 3 full cycles

        public static float AmplitudeForHit(int hitCount)
        {
            int streak = Math.Max(1, hitCount);
            return Math.Min(MaxAmplitudeDeg, BaseAmplitudeDeg + (streak - 1) * StepAmplitudeDeg);
        }

        public static TakeoverNudge Evaluate(float elapsedMs, int hitCount)
        {
            if (elapsedMs <= 0f || elapsedMs >= DurationMs) return TakeoverNudge.None;

            float t = elapsedMs / DurationMs;
            float p = HudMotion.CubicBezier(t, 0.36f, 0.07f, 0.19f, 0.97f);
            int streak = Math.Max(1, hitCount);
            float amplitude = AmplitudeForHit(streak);
            float ratio = amplitude / BaseAmplitudeDeg;
            float liftY = BaseLiftY * (1f + (ratio - 1f) * 0.65f);
            float popScale = 1f + BaseScaleBoost * (1f + (ratio - 1f) * 0.75f);
            float startDir = (streak % 2 == 1) ? -1f : 1f;

            float scaled = p * HalfSteps;
            int idx = Math.Min(HalfSteps - 1, Math.Max(0, (int)Math.Floor(scaled)));
            float local = scaled - idx;

            float rotA, yA, sA, rotB, yB, sB;
            Keyframe(idx, amplitude, liftY, popScale, startDir, out rotA, out yA, out sA);
            Keyframe(idx + 1, amplitude, liftY, popScale, startDir, out rotB, out yB, out sB);

            return new TakeoverNudge {
                AngleDeg = rotA + (rotB - rotA) * local,
                OffsetY = yA + (yB - yA) * local,
                Scale = sA + (sB - sA) * local
            };
        }

        static void Keyframe(int i, float amplitude, float liftY, float popScale, float startDir,
            out float rot, out float y, out float scale)
        {
            if (i <= 0 || i >= HalfSteps) {
                rot = 0f; y = 0f; scale = 1f;
                return;
            }
            float tDecay = (i - 1) / (float)(HalfSteps - 1);
            float decay = (float)(Math.Exp(-Damping * 2.8 * tDecay) * (1.0 - 0.14 * tDecay));
            float dir = (i % 2 == 1) ? startDir : -startDir;
            rot = dir * amplitude * decay;
            y = i <= 2 ? liftY : 0f;
            scale = i <= 2 ? popScale : 1f;
        }

    }

    static class HudMotion
    {
        public static float EaseOut(float t) => CubicBezier(t, 0.16f, 1f, 0.3f, 1f);

        public static float CubicBezier(float t, float x1, float y1, float x2, float y2)
        {
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            float u = t;
            for (int iter = 0; iter < 8; iter++) {
                float inv = 1f - u;
                float x = 3f * inv * inv * u * x1 + 3f * inv * u * u * x2 + u * u * u;
                float dx = 3f * inv * inv * x1 + 6f * inv * u * (x2 - x1) + 3f * u * u * (1f - x2);
                if (Math.Abs(dx) < 1e-6f) break;
                u = Math.Max(0f, Math.Min(1f, u - (x - t) / dx));
            }
            float invU = 1f - u;
            return 3f * invU * invU * u * y1 + 3f * invU * u * u * y2 + u * u * u;
        }
    }

    // Compact Floating Top Pill Dock shared by windowed and fullscreen modes, supporting 3 modes:
    // - Connected:    [ Takeover / Release ] [ App+ ] [ Cast (+dot) ] [ Ellipsis ] [ Fullscreen ]
    // - Disconnected: [ Cast (+dot) ] [ Ellipsis ] [ Fullscreen ] (single CTA lives on the Stage)
    // - Booting:      [ Cancel ] [ Setup & repair ]
    sealed class PillDockForm : HudForm
    {
        sealed class Slot
        {
            public AnnexButton Proxy;
            public HudGlyph Glyph;
            public string Label = "";
            public string Tip = "";
            public string Shortcut = "";
            public bool IsPrimary;
            public bool IsArmed;
            public bool IsActive;
            public bool ShowGreenDot;
            public bool Visible = true;
            public RectangleF Bounds;
        }

        readonly HudTip tip;
        readonly Slot primarySlot, appSlot, hostSlot, sessionSlot, fullscreenSlot;
        readonly Slot[] slots;
        RectangleF bootCancelBounds, bootSetupBounds;
        bool isConnected, isBooting, canBootSetup = true;
        int hoverIndex = -1, downIndex = -1; // normal mode: slot index 0..4; boot mode: 0=Cancel, 1=Setup
        const float GripWidth = 28f;
        enum MoveGesture { Idle, Pressed, Grip, Dragging }
        MoveGesture gesture;
        bool splitRelease, hoverGrip;
        Point cursorOrigin, windowOrigin;
        float dragScale, nudgeRemaining, gripOffset, moveProgress;

        public bool MovingWindow => gesture == MoveGesture.Grip || gesture == MoveGesture.Dragging;

        float primaryWidth = 106, startWidth, targetWidth = 106;
        float gripAmount, startGrip, armedAmount, startArmed;
        const float ResizeDuration = 180f;
        readonly System.Diagnostics.Stopwatch resizeClock = new System.Diagnostics.Stopwatch();
        public bool ResizingPill => resizeClock.IsRunning;

        void BeginResize(bool animate)
        {
            float width = splitRelease ? 124f : primarySlot.IsArmed ? 94f : 106f;
            if (width == targetWidth) return;
            startWidth = primaryWidth;
            startGrip = gripAmount;
            startArmed = armedAmount;
            targetWidth = width;
            resizeClock.Restart();
            if (!animate) FinishResize();
        }

        public void FinishResize()
        {
            primaryWidth = targetWidth;
            gripAmount = splitRelease ? 1 : 0;
            armedAmount = primarySlot.IsArmed ? 1 : 0;
            resizeClock.Reset();
            InvalidateSurface();
        }

        public bool TickMotion(float dt)
        {
            bool resizing = ResizingPill;
            if (resizing) {
                float elapsed = resizeClock.ElapsedMilliseconds;
                if (elapsed >= ResizeDuration) FinishResize();
                else {
                    // Let the first few native frames carry the width change evenly.
                    float t = HudMotion.CubicBezier(elapsed / ResizeDuration, 0.32f, 0.1f, 0.22f, 1f);
                    primaryWidth = startWidth + (targetWidth - startWidth) * t;
                    gripAmount = startGrip + ((splitRelease ? 1 : 0) - startGrip) * t;
                    armedAmount = startArmed + ((primarySlot.IsArmed ? 1 : 0) - startArmed) * t;
                }
            }
            float target = MovingWindow ? 1f : 0f;
            if (!resizing && nudgeRemaining <= 0 && moveProgress == target) return false;
            moveProgress = MovingWindow ? Math.Min(1f, moveProgress + dt / 120f) : Math.Max(0f, moveProgress - dt / 120f);
            nudgeRemaining = Math.Max(0, nudgeRemaining - dt);
            float phase = 1f - nudgeRemaining / 340f;
            gripOffset = (float)(-5 * Math.Sin(phase * Math.PI * 3) * (1 - phase));
            // SyncHud commits both the new bounds and the new pixels in one update.
            InvalidateSurface();
            return true;
        }

        TakeoverNudge nudge = TakeoverNudge.None;

        protected override Padding ShadowPad { get { return new Padding(28, 24, 28, 36); } }

        public event EventHandler CancelClicked, SetupClicked;
        public bool HasVisiblePrimary { get { return isConnected && !isBooting; } }
        public bool InBootMode { get { return isBooting; } }

        public void SetTakeoverNudge(TakeoverNudge value)
        {
            if (nudge.NearlyEquals(value)) return;
            nudge = value;
            RepaintLayered();
        }

        public PillDockForm(HudTip sharedTip, Control proxyParent, EventHandler onPrimary, EventHandler onOpenApp,
            EventHandler onHost, EventHandler onSession, EventHandler onFullscreen)
        {
            tip = sharedTip;
            primarySlot = new Slot { Proxy = MakeProxy("Start desktop", onPrimary), Glyph = HudGlyph.Pointer, Label = "Takeover", IsPrimary = true };
            appSlot = new Slot { Proxy = MakeProxy("Open app", onOpenApp), Glyph = HudGlyph.AppWindowPlus, Tip = "Open app" };
            hostSlot = new Slot { Proxy = MakeProxy("Streaming host", onHost), Glyph = HudGlyph.Cast, Tip = "Streaming host" };
            sessionSlot = new Slot { Proxy = MakeProxy("Session", onSession), Glyph = HudGlyph.Ellipsis, Tip = "Session" };
            fullscreenSlot = new Slot { Proxy = MakeProxy("Fullscreen", onFullscreen), Glyph = HudGlyph.Maximize, Tip = "Fullscreen", Shortcut = "F11" };
            slots = new[] { primarySlot, appSlot, hostSlot, sessionSlot, fullscreenSlot };
            Control host = proxyParent ?? this;
            foreach (Slot s in slots) host.Controls.Add(s.Proxy);
        }

        public void Configure(bool connected, bool setupReady, bool booting, bool busy, bool ending, ViewerInputMode inputMode,
            bool hostRunning, bool appsPopoverOpen, bool hostPopoverOpen, bool sessionPopoverOpen, bool isFullscreen)
        {
            bool animate = Visible && isConnected && connected && !isBooting;
            bool nextBooting = !connected && booting;
            bool split = connected && setupReady && !isFullscreen && inputMode == ViewerInputMode.Takeover;
            if (nextBooting != isBooting || split != splitRelease || isConnected != connected) {
                splitRelease = split;
                gesture = MoveGesture.Idle;
                hoverGrip = false;
                moveProgress = nudgeRemaining = gripOffset = 0;
                if (Capture) Capture = false;
                hoverIndex = downIndex = -1;
                Cursor = Cursors.Default;
                tip.HideTip();
            }
            isConnected = connected;
            isBooting = nextBooting;
            canBootSetup = !ending;

            if (!setupReady) {
                primarySlot.Label = "Setup";
                primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Setup / repair";
                primarySlot.Glyph = HudGlyph.ShieldCheck;
                primarySlot.IsArmed = false;
                primarySlot.Proxy.Enabled = !ending;
                primarySlot.Tip = "Run one-time setup";
                primarySlot.Shortcut = "";
            } else if (!connected) {
                primarySlot.Label = "Attach";
                primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Start desktop";
                primarySlot.Glyph = HudGlyph.Play;
                primarySlot.IsArmed = false;
                primarySlot.Proxy.Enabled = !ending;
                primarySlot.Tip = "Attach Annex desktop";
                primarySlot.Shortcut = "";
            } else if (inputMode == ViewerInputMode.ViewOnly) {
                primarySlot.Label = "Takeover";
                primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Takeover";
                primarySlot.Glyph = HudGlyph.Pointer;
                primarySlot.IsArmed = false;
                primarySlot.Proxy.Enabled = !ending;
                primarySlot.Tip = "Control Annex desktop";
                primarySlot.Shortcut = "";
            } else {
                primarySlot.Label = "Release";
                primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Release";
                primarySlot.Glyph = HudGlyph.LockOpen;
                primarySlot.IsArmed = true;
                primarySlot.Proxy.Enabled = true;
                primarySlot.Tip = "Release input";
                primarySlot.Shortcut = "Hold both Shift keys";
            }

            BeginResize(animate);
            // Disconnected dock omits duplicate Attach & disabled App+ (single CTA lives on the Stage).
            primarySlot.Visible = connected && !isBooting;
            appSlot.Visible = connected && !isBooting;
            appSlot.IsActive = appsPopoverOpen;
            appSlot.Proxy.Enabled = connected && !busy && !ending;

            hostSlot.Visible = !isBooting;
            hostSlot.ShowGreenDot = hostRunning;
            hostSlot.IsActive = hostPopoverOpen;
            hostSlot.Proxy.Enabled = !ending;

            sessionSlot.Visible = !isBooting;
            sessionSlot.IsActive = sessionPopoverOpen;
            sessionSlot.Proxy.Enabled = true;

            fullscreenSlot.Visible = !isBooting;
            fullscreenSlot.Glyph = isFullscreen ? HudGlyph.Minimize : HudGlyph.Maximize;
            fullscreenSlot.Proxy.Text = fullscreenSlot.Proxy.AccessibleName = isFullscreen ? "Exit fullscreen" : "Fullscreen";
            fullscreenSlot.Tip = isFullscreen ? "Exit fullscreen" : "Fullscreen";
            RepaintLayered();
        }

        SizeF LayoutLogical()
        {
            const float h = 44f, btnH = 30f, top = (h - btnH) / 2f, gap = 5f;
            float x = 7f;
            if (isBooting) {
                for (int i = 0; i < slots.Length; i++) slots[i].Bounds = RectangleF.Empty;
                float cw = HudText.Measure("Cancel", HudFontStyle.Semibold, 12.5f).Width + 24f;
                bootCancelBounds = new RectangleF(x, top, cw, btnH);
                x += cw + gap;
                bootSetupBounds = new RectangleF(x, top, btnH, btnH);
                x += btnH;
                return new SizeF(x + 7f, h);
            }
            bootCancelBounds = bootSetupBounds = RectangleF.Empty;
            bool any = false;
            for (int i = 0; i < slots.Length; i++) {
                Slot s = slots[i];
                if (!s.Visible) { s.Bounds = RectangleF.Empty; continue; }
                if (any) x += gap;
                if (s.IsPrimary) {
                    s.Bounds = new RectangleF(x, top, primaryWidth, btnH);
                    x += primaryWidth;
                } else {
                    s.Bounds = new RectangleF(x, top, btnH, btnH);
                    x += btnH;
                }
                any = true;
            }
            return new SizeF(x + 7f, h);
        }

        public Size DesiredSize(float scale)
        {
            SizeF logical = LayoutLogical();
            int width = ResizingPill ? (int)Math.Round(logical.Width * scale) : (int)Math.Ceiling(logical.Width * scale);
            return new Size(width, (int)Math.Round(logical.Height * scale));
        }

        // The shadow only depends on dock geometry. Keep the two blur passes off the drag path.
        Bitmap dockShadow;
        SizeF shadowSize;
        float shadowScale;

        void DrawDockShadow(Graphics g, RectangleF outer)
        {
            using (var transform = g.Transform) {
                float scale = transform.Elements[0];
                // The middle is straight. Crop it as the two rounded ends move apart.
                int width = (int)Math.Round((outer.Width + 1) * scale);
                if (HasVisiblePrimary) outer.Width = 277f;
                int crop = (int)Math.Ceiling((outer.Width + 1) * scale) - width;
                if (dockShadow == null || shadowSize != outer.Size || shadowScale != scale) {
                    dockShadow?.Dispose();
                    shadowSize = outer.Size;
                    shadowScale = scale;
                    var pad = ShadowPad;
                    dockShadow = new Bitmap((int)Math.Ceiling((outer.Width + 1 + pad.Horizontal) * scale),
                        (int)Math.Ceiling((outer.Height + 1 + pad.Vertical) * scale), System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                    using (var layer = Graphics.FromImage(dockShadow)) {
                        layer.Transform = transform;
                        HudShadow.DrawLayeredRounded(layer, outer, outer.Height / 2f, 8f, 18f, 140);
                    }
                }
                g.ResetTransform();
                if (crop <= 0) g.DrawImageUnscaled(dockShadow, 0, 0);
                else {
                    int mid = (dockShadow.Width - crop) / 2;
                    var state = g.Save();
                    g.SetClip(new Rectangle(0, 0, mid, dockShadow.Height));
                    g.DrawImageUnscaled(dockShadow, 0, 0);
                    g.SetClip(new Rectangle(mid, 0, dockShadow.Width - mid, dockShadow.Height));
                    g.DrawImageUnscaled(dockShadow, -crop, 0);
                    g.Restore(state);
                }
                g.Transform = transform;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) dockShadow?.Dispose();
            base.Dispose(disposing);
        }

        static Color BlendOverOpaque(Color baseRgb, Color overlay)
        {
            int a = overlay.A;
            int inv = 255 - a;
            int r = (overlay.R * a + baseRgb.R * inv + 127) / 255;
            int g = (overlay.G * a + baseRgb.G * inv + 127) / 255;
            int b = (overlay.B * a + baseRgb.B * inv + 127) / 255;
            return Color.FromArgb(255, r, g, b);
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            LayoutLogical();
            var outer = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
            DrawDockShadow(g, outer);
            using (var path = Theme.Rounded(outer, outer.Height / 2f)) {
                using (var fill = new SolidBrush(HudPalette.HudGlass)) g.FillPath(fill, path);
                if (MovingWindow) {
                    using (var rim = new Pen(Color.FromArgb(166, Theme.Accent), 1.5f)) g.DrawPath(rim, path);
                } else HudChrome.DrawGlassBorder(g, path, outer);
            }

            if (isBooting) {
                bool cancelHov = hoverIndex == 0, cancelDn = downIndex == 0;
                using (var cpath = Theme.Rounded(bootCancelBounds, bootCancelBounds.Height / 2f)) {
                    Color cbg = cancelDn ? HudPalette.IconActive : cancelHov ? HudPalette.IconHover : Color.FromArgb(18, 255, 255, 255);
                    using (var fill = new SolidBrush(cbg)) g.FillPath(fill, cpath);
                    using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, cpath);
                }
                DrawText("Cancel", HudFontStyle.Semibold, 12.5f, Theme.Text, bootCancelBounds, StringAlignment.Center);

                bool setupHov = canBootSetup && hoverIndex == 1, setupDn = canBootSetup && downIndex == 1;
                if (setupHov || setupDn) {
                    using (var fill = new SolidBrush(setupDn ? HudPalette.IconActive : HudPalette.IconHover))
                        g.FillEllipse(fill, bootSetupBounds);
                }
                HudIcons.Draw(g, HudGlyph.ShieldCheck, RectangleF.Inflate(bootSetupBounds, -7.5f, -7.5f), canBootSetup ? Theme.Text : Theme.Faint, false);
                return;
            }

            // Quantize opacity to bound the number of cached DirectWrite brushes.
            float fade = 1f - (1f - moveProgress) * (1f - moveProgress);
            int coordAlpha = 17 * (int)Math.Round(fade * 15);
            int extraAlpha = 255 - (int)Math.Round(fade * 194);
            for (int i = 0; i < slots.Length; i++) {
                Slot s = slots[i];
                if (!s.Visible) continue;
                RectangleF r = s.Bounds;
                bool enabled = s.Proxy.Enabled;
                bool hov = enabled && hoverIndex == i;
                bool dn = enabled && downIndex == i;

                if (s.IsPrimary) {
                    if (splitRelease) r.X += gripOffset;
                    bool nudging = !s.IsArmed && nudge.IsActive;
                    // Wiggle transform-origin: 50% 85% (rocks from its lower base while hopping & scaling).
                    PointF pivot = new PointF(r.X + r.Width * 0.5f, r.Y + r.Height * 0.85f);
                    GraphicsState saved = null;
                    if (nudging) {
                        saved = g.Save();
                        g.TranslateTransform(pivot.X, pivot.Y + nudge.OffsetY);
                        g.RotateTransform(nudge.AngleDeg);
                        g.ScaleTransform(nudge.Scale, nudge.Scale);
                        g.TranslateTransform(-pivot.X, -pivot.Y);
                    }
                    using (var ppath = Theme.Rounded(r, r.Height / 2f)) {
                        Color idle = hov || dn ? HudPalette.PureWhite : HudPalette.OffWhite;
                        Color armed = hov || dn ? Theme.AccentHover : Theme.Accent;
                        Color bg = !enabled ? HudPalette.Elevated : armedAmount == 0 ? idle
                            : BlendOverOpaque(idle, Color.FromArgb((int)(255 * armedAmount), armed));
                        if (MovingWindow) {
                            bg = Theme.AccentHeld;
                            using (var ring = new Pen(Color.FromArgb(72, Theme.Accent), 5f)) g.DrawPath(ring, ppath);
                        }
                        using (var fill = new SolidBrush(bg)) g.FillPath(fill, ppath);
                    }
                    Color ink = enabled ? HudPalette.AppBg : Theme.Faint;
                    if (gripAmount > 0) {
                        float shift = (gripAmount - 1) * 8;
                        using (var dot = new SolidBrush(Color.FromArgb((int)(255 * gripAmount), ink))) {
                            for (int col = 0; col < 2; col++)
                                for (int row = 0; row < 3; row++)
                                    g.FillEllipse(dot, r.X + shift + 12f + col * 5f, r.Y + 9f + row * 5f, 2.5f, 2.5f);
                        }
                        using (var tick = new Pen(Color.FromArgb((int)(56 * gripAmount), ink)))
                            g.DrawLine(tick, r.X + GripWidth + shift, r.Y + 9f, r.X + GripWidth + shift, r.Bottom - 9f);
                        r.X += GripWidth * gripAmount;
                        r.Width -= GripWidth * gripAmount;
                        if (coordAlpha > 0) {
                            Point pos = Owner.Location;
                            string value = FormattableString.Invariant($"{pos.X}, {pos.Y}");
                            var coords = r;
                            coords.Y += 3f * (1 - fade);
                            DrawText(value, HudFontStyle.Mono, Math.Min(11.5f, 140f / value.Length),
                                Color.FromArgb(coordAlpha, ink), coords, StringAlignment.Center);
                            if (coordAlpha == 255) continue;
                            r.Y -= 3f * fade;
                            ink = Color.FromArgb(255 - coordAlpha, ink);
                        }
                    }
                    var ib = new RectangleF(r.X + (r.Width - (s.IsArmed ? 66f : 80f)) / 2f, r.Y + (r.Height - 14f) / 2f, 14f, 14f);
                    HudIcons.Draw(g, s.Glyph, ib, ink, false);
                    if (saved != null) g.Restore(saved);
                    var tb = new RectangleF(ib.Right + 7f, r.Y, r.Right - ib.Right - 7f, r.Height);
                    DrawText(s.Label, HudFontStyle.Semibold, 12.5f, ink, tb, StringAlignment.Near, false, StringAlignment.Center,
                        false, nudging ? nudge.AngleDeg : 0f, pivot, nudging ? nudge.OffsetY : 0f, nudging ? nudge.Scale : 1f);
                } else {
                    Color surface = s.IsActive ? HudPalette.AccentSoft : dn ? HudPalette.IconActive : HudPalette.IconHover;
                    if (!MovingWindow && (s.IsActive || hov || dn)) {
                        using (var fill = new SolidBrush(surface))
                            g.FillEllipse(fill, r);
                    }
                    Color ink = !enabled ? Theme.Faint : s.IsActive ? HudPalette.SelectedIcon : Theme.Text;
                    ink = Color.FromArgb(extraAlpha, ink);
                    var ib = RectangleF.Inflate(r, -6.5f, -6.5f);
                    HudIcons.Draw(g, s.Glyph, ib, ink, s.IsActive);

                    if (s.ShowGreenDot) {
                        var dotRect = new RectangleF(r.Right - 10.5f, r.Y + 4.5f, 6f, 6f);
                        // Match the actual button surface behind the knockout ring so it blends seamlessly in every state.
                        Color koColor = Theme.HighContrast ? SystemColors.Window
                            : !MovingWindow && (s.IsActive || dn || hov) ? BlendOverOpaque(HudPalette.HudGlass, surface)
                            : Color.FromArgb(255, HudPalette.HudGlass.R, HudPalette.HudGlass.G, HudPalette.HudGlass.B);
                        using (var ko = new SolidBrush(koColor))
                            g.FillEllipse(ko, RectangleF.Inflate(dotRect, 1.5f, 1.5f));
                        using (var df = new SolidBrush(Color.FromArgb(extraAlpha, Theme.Good)))
                            g.FillEllipse(df, dotRect);
                    }
                }
            }
        }

        int HitSlot(PointF pt)
        {
            if (isBooting) {
                if (bootCancelBounds.Contains(pt)) return 0;
                if (bootSetupBounds.Contains(pt)) return 1;
                return -1;
            }
            for (int i = 0; i < slots.Length; i++)
                if (slots[i].Visible && slots[i].Bounds.Contains(pt)) return i;
            return -1;
        }

        bool IsGrip(int index, PointF pt) =>
            splitRelease && index == 0 && pt.X < primarySlot.Bounds.Left + GripWidth;

        void TrackMove()
        {
            Point cur = Cursor.Position;
            int dx = cur.X - cursorOrigin.X, dy = cur.Y - cursorOrigin.Y;
            float threshold = (gesture == MoveGesture.Grip ? 2f : 5f) * dragScale;
            if (gesture != MoveGesture.Dragging && (double)dx * dx + (double)dy * dy <= threshold * threshold) return;
            gesture = MoveGesture.Dragging;
            Cursor = Cursors.SizeAll;
            // The owner's Move handler commits the coordinates and dock position together.
            Point target = new Point(windowOrigin.X + dx, windowOrigin.Y + dy);
            // Keep the handle reachable at desktop edges, including displays left of the primary.
            int gripCenter = (Owner.Width - ContentBounds.Width) / 2 + (int)(21 * dragScale);
            int margin = (int)(GripWidth / 2 * dragScale);
            Rectangle area = Screen.FromPoint(new Point(target.X + gripCenter, cur.Y)).WorkingArea;
            target.X = Math.Max(area.Left + margin - gripCenter, Math.Min(area.Right - margin - gripCenter, target.X));
            target.Y = Math.Max(area.Top, Math.Min(area.Bottom - ContentBounds.Height - (int)(12 * dragScale), target.Y));
            if (Owner.Location == target) return;
            InvalidateSurface();
            Owner.Location = target;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (gesture != MoveGesture.Idle) {
                TrackMove();
                return;
            }
            PointF pt = PointToLogical(e.Location);
            int idx = HitSlot(pt);
            bool grip = IsGrip(idx, pt);
            if (idx != hoverIndex || grip != hoverGrip) {
                hoverGrip = grip;
                hoverIndex = idx;
                if (isBooting) {
                    bool active = idx == 0 || (idx == 1 && canBootSetup);
                    Cursor = active ? Cursors.Hand : Cursors.Default;
                    RepaintLayered();
                    if (idx == 0) tip.ShowFor(LogicalToScreen(new PointF(bootCancelBounds.X + bootCancelBounds.Width / 2f, 44f)), "Cancel attach", "Esc", true, false, OverlayScale);
                    else if (idx == 1 && canBootSetup) tip.ShowFor(LogicalToScreen(new PointF(bootSetupBounds.X + bootSetupBounds.Width / 2f, 44f)), "Setup and repair", null, true, false, OverlayScale);
                    else tip.HideTip();
                    return;
                }
                Cursor = grip ? Cursors.SizeAll : idx >= 0 && slots[idx].Proxy.Enabled ? Cursors.Hand : Cursors.Default;
                RepaintLayered();
                if (idx < 0 || !slots[idx].Proxy.Enabled || string.IsNullOrEmpty(slots[idx].Tip)) tip.HideTip();
                else {
                    RectangleF r = slots[idx].Bounds;
                    Point anchor = LogicalToScreen(new PointF(r.X + r.Width / 2f, 44f));
                    if (idx == 0 && splitRelease) {
                        anchor = LogicalToScreen(new PointF(r.X + (grip ? 14f : 76f), 44f));
                        tip.ShowFor(anchor, grip ? "Move window" : "Release input", grip ? "Drag" : "Hold both Shift keys", true, false, OverlayScale);
                    } else tip.ShowFor(anchor, slots[idx].Tip, slots[idx].Shortcut, true, false, OverlayScale);
                }
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (gesture != MoveGesture.Idle) return;
            if (hoverIndex >= 0 || downIndex >= 0) { hoverIndex = downIndex = -1; RepaintLayered(); }
            tip.HideTip();
        }

        protected override void OnOverlayHidden()
        {
            gesture = MoveGesture.Idle;
            hoverGrip = false;
            if (hoverIndex >= 0 || downIndex >= 0) {
                hoverIndex = downIndex = -1;
                Cursor = Cursors.Default;
                InvalidateSurface();
            }
            tip.HideTip();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) {
                PointF pt = PointToLogical(e.Location);
                int idx = HitSlot(pt);
                if (splitRelease && idx == 0) {
                    nudgeRemaining = gripOffset = 0;
                    gesture = IsGrip(idx, pt) ? MoveGesture.Grip : MoveGesture.Pressed;
                    cursorOrigin = Cursor.Position;
                    windowOrigin = Owner.Location;
                    dragScale = OverlayScale;
                    Capture = true;
                }
                downIndex = isBooting
                    ? ((idx == 0 || (idx == 1 && canBootSetup)) ? idx : -1)
                    : (idx >= 0 && slots[idx].Proxy.Enabled ? idx : -1);
                tip.HideTip();
                RepaintLayered();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (gesture != MoveGesture.Idle) {
                TrackMove();
                if (gesture == MoveGesture.Grip) nudgeRemaining = 340f;
                if (MovingWindow || IsGrip(0, PointToLogical(e.Location))) downIndex = -1;
                gesture = MoveGesture.Idle;
            }
            int hit = HitSlot(PointToLogical(e.Location));
            bool valid = downIndex >= 0 && hit == downIndex &&
                (isBooting ? hit == 0 || canBootSetup : slots[hit].Proxy.Enabled);
            int fire = valid ? hit : -1;
            downIndex = -1;
            RepaintLayered();
            if (fire < 0) return;
            if (isBooting) {
                if (fire == 0 && CancelClicked != null) CancelClicked(this, EventArgs.Empty);
                else if (fire == 1 && SetupClicked != null) SetupClicked(this, EventArgs.Empty);
            } else {
                slots[fire].Proxy.PerformClick();
            }
        }
    }

    enum ToastKind { Confirmation, Warning, Error }

    sealed class NoticeToastForm : HudForm
    {
        string message = "";
        ToastKind kind;
        protected override bool ClickThrough { get { return true; } }
        protected override Padding ShadowPad { get { return new Padding(22, 16, 22, 28); } }

        public void Configure(string text, ToastKind kind)
        {
            message = text ?? "";
            this.kind = kind;
            RepaintLayered();
        }

        public Size DesiredSize(float scale)
        {
            float tw = Math.Min(360f, HudText.Measure(message, HudFontStyle.Ui, 12f).Width);
            float lw = 14f + 7f + 8f + tw + 14f;
            return new Size((int)Math.Ceiling(lw * scale), (int)Math.Round(32 * scale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            var pill = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
            HudShadow.DrawLayeredRounded(g, pill, pill.Height / 2f, 6f, 14f, 132);
            Color accent = kind == ToastKind.Error ? Theme.Bad : kind == ToastKind.Warning ? Theme.Warn : Theme.Accent;
            using (var path = Theme.Rounded(pill, pill.Height / 2f)) {
                using (var fill = new SolidBrush(Color.FromArgb(236, 15, 18, 25))) g.FillPath(fill, path);
                using (var pen = new Pen(Color.FromArgb(kind == ToastKind.Confirmation ? 90 : 130, accent), 1f)) g.DrawPath(pen, path);
            }
            using (var dot = new SolidBrush(accent))
                g.FillEllipse(dot, 13f, (size.Height - 6f) / 2f, 6f, 6f);
            DrawText(message, HudFontStyle.Ui, 12f, Theme.Text, new RectangleF(26f, 0f, size.Width - 38f, size.Height), StringAlignment.Near, true);
        }
    }
}
