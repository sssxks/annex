using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Annex.Hud
{
    // A window-sized effect can be prepared before its first visible frame. Only
    // immutable geometry and a private DIB cross the UI thread boundary.
    abstract class WindowEffect : HudForm
    {
        readonly Action<Graphics, SizeF, Padding> paint;
        (Size Size, float Scale) ready, rendering;
        (Size Size, float Scale)? failed;
        Task<HudCanvas> pending;

        protected WindowEffect(Action<Graphics, SizeF, Padding> paint) { this.paint = paint; }
        protected override bool ClickThrough => true;
        protected override void PaintSurface(Graphics g, SizeF size) => paint(g, size, ShadowPad);

        public bool Prepare(Size size, float scale)
        {
            var key = (size, scale);
            if (ready == key) return true;
            HideOverlay();
            if (pending == null && failed != key) {
                rendering = key;
                failed = null;
                var pad = ShadowPad;
                var draw = paint;
                pending = Task.Run(() => Render(size, scale, pad, draw));
            }
            return false;
        }

        // Called only from the launcher's frame callback. A WinForms synchronization
        // context need not be installed when a resize starts.
        public bool Publish(Size size, float scale)
        {
            if (pending == null || !pending.IsCompleted) return false;
            var task = pending;
            pending = null;
            if (task.Status != TaskStatus.RanToCompletion) {
                failed = rendering;
                Trace.WriteLine(task.Exception);
            } else if (rendering != (size, scale)) task.Result.Dispose();
            else {
                AdoptSurface(task.Result, scale);
                ready = rendering;
            }
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && pending != null) {
                _ = pending.ContinueWith(task => {
                    if (task.Status == TaskStatus.RanToCompletion) task.Result.Dispose();
                    else Trace.WriteLine(task.Exception);
                }, TaskScheduler.Default);
                pending = null;
            }
            base.Dispose(disposing);
        }

        static HudCanvas Render(Size size, float scale, Padding pad, Action<Graphics, SizeF, Padding> draw)
        {
            var surface = new HudCanvas(size.Width + Theme.Px(pad.Left, scale) + Theme.Px(pad.Right, scale),
                size.Height + Theme.Px(pad.Top, scale) + Theme.Px(pad.Bottom, scale));
            try {
                using (var g = Graphics.FromImage(surface.Bitmap)) {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.ScaleTransform(scale, scale);
                    g.TranslateTransform(pad.Left, pad.Top);
                    draw(g, new SizeF(size.Width / scale, size.Height / scale), pad);
                }
                return surface;
            } catch { surface.Dispose(); throw; }
        }
    }

    sealed class TakeoverFrameForm : WindowEffect
    {
        public TakeoverFrameForm() : base(DrawGlow) { }
        protected override Padding ShadowPad => new Padding(14);

        static void DrawGlow(Graphics g, SizeF size, Padding pad)
        {
            const float radius = 8f;
            var winRect = new RectangleF(0f, 0f, size.Width, size.Height);
            GraphicsState saved = g.Save();
            try {
                using (var inner = Theme.Rounded(winRect, radius)) {
                    g.SetClip(inner, CombineMode.Exclude);
                    const int steps = 14;
                    for (int i = steps; i >= 1; i--) {
                        float t = i / (float)steps, inv = 1f - t, spread = 12f * t;
                        int alpha = Math.Max(1, (int)Math.Round(42f * inv * inv + 1.5f));
                        using (var gp = Theme.Rounded(RectangleF.Inflate(winRect, spread, spread), radius + spread * 0.72f))
                        using (var fill = new SolidBrush(Color.FromArgb(alpha, Theme.Accent))) g.FillPath(fill, gp);
                    }
                }
            } finally { g.Restore(saved); }
        }
    }

    sealed class LiftShadowForm : WindowEffect
    {
        public LiftShadowForm() : base(DrawShadow) { }
        protected override Padding ShadowPad => new Padding(112, 80, 112, 144);

        static void DrawShadow(Graphics g, SizeF size, Padding pad)
        {
            const float scale = 0.25f;
            int w = (int)Math.Ceiling((size.Width + pad.Horizontal) * scale), h = (int)Math.Ceiling((size.Height + pad.Vertical) * scale);
            using (var mask = new Bitmap(w, h, PixelFormat.Format32bppPArgb)) {
                using (var layer = Graphics.FromImage(mask)) {
                    layer.ScaleTransform(scale, scale); layer.TranslateTransform(pad.Left, pad.Top);
                    HudShadow.DrawRounded(layer, new RectangleF(6, 6, size.Width - 12, size.Height - 12), 8, 32, 76, 214);
                }
                using (var window = Theme.Rounded(new RectangleF(0, 0, size.Width, size.Height), 8)) g.SetClip(window, CombineMode.Exclude);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(mask, new RectangleF(-pad.Left, -pad.Top, w / scale, h / scale));
            }
        }
    }

    // Top-right 28x28 circular controls: [ Pin ] [ Minus (Hide to tray) ] plus [ Close ].
    sealed class CornerHudForm : InteractiveHudForm
    {
        static readonly HudGlyph[] Glyphs = { HudGlyph.Pin, HudGlyph.Minus, HudGlyph.Close };
        readonly HudTip tip;
        readonly AnnexButton[] proxies;
        readonly RectangleF[] circles = new RectangleF[3];
        bool pinned, glass;

        protected override Padding ShadowPad => new Padding(18, 14, 18, 22);
        protected override HudTip SharedTip => tip;

        public CornerHudForm(HudTip sharedTip, Control proxyParent, EventHandler onPin, EventHandler onTray, EventHandler onClose)
        {
            tip = sharedTip;
            proxies = new[] { MakeProxy("Pin on top", onPin), MakeProxy("Minimize to tray", onTray), MakeProxy("Close", onClose) };
            (proxyParent ?? this).Controls.AddRange(proxies);
        }

        public bool Pinned { get => pinned; set { if (pinned != value) { pinned = value; proxies[0].AccessibleName = value ? "Unpin from top" : "Pin on top"; RepaintLayered(); } } }
        public bool Glass { get => glass; set { if (glass != value) { glass = value; HoverIndex = DownIndex = -1; RepaintLayered(); } } }

        public Size DesiredSize(float scale)
        {
            int count = circles.Length;
            return new Size((int)Math.Ceiling((28f * count + 5f * (count - 1) + 2f) * scale), (int)Math.Ceiling(30f * scale));
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            int count = circles.Length;
            for (int i = 0; i < count; i++) circles[i] = new RectangleF(1f + i * 33f, 1f, 28f, 28f);
            if (glass) HudShadow.DrawLayeredEllipses(g, circles, count, 4f, 11f, 96);
            Color restBg = Theme.HighContrast ? HudPalette.CornerGlass : Color.FromArgb(glass ? 204 : 1, 15, 18, 26);
            for (int i = 0; i < count; i++) {
                RectangleF rect = circles[i];
                bool hov = HoverIndex == i, dn = DownIndex == i, isClose = i == 2, isPin = i == 0 && pinned;
                Color bg = isClose && hov ? HudPalette.CloseHover : isPin ? Color.FromArgb(228, 30, 40, 60) : dn ? Color.FromArgb(240, 44, 50, 68) : hov ? Color.FromArgb(236, HudPalette.Hover) : restBg;
                Color ink = isClose && hov ? HudPalette.AppBg : isPin ? Theme.Accent : Theme.Text;
                using (var circlePath = new GraphicsPath()) {
                    circlePath.AddEllipse(rect);
                    using (var fill = new SolidBrush(bg)) g.FillPath(fill, circlePath);
                    if (isClose && hov) using (var pen = new Pen(Theme.Bad, 1f)) g.DrawPath(pen, circlePath);
                    else if (isPin) using (var pen = new Pen(Color.FromArgb(140, Theme.Accent), 1f)) g.DrawPath(pen, circlePath);
                    else if (glass || hov) HudChrome.DrawGlassBorder(g, circlePath, rect, 1f);
                }
                float pad = i == 0 ? 7.5f : 7f;
                HudIcons.Draw(g, Glyphs[i], RectangleF.Inflate(rect, -pad, -pad), ink, isPin);
            }
        }

        protected override int HitTest(PointF pt)
        {
            int count = circles.Length;
            for (int i = 0; i < count; i++) {
                RectangleF r = circles[i];
                float dx = pt.X - (r.X + r.Width / 2f), dy = pt.Y - (r.Y + r.Height / 2f), rad = r.Width / 2f;
                if (dx * dx + dy * dy <= rad * rad) return i;
            }
            return -1;
        }

        protected override void OnHoverChanged(int idx)
        {
            if (idx < 0) { tip.HideTip(grace: true); return; }
            RectangleF r = circles[idx];
            bool rightEdge = idx == circles.Length - 1;
            string label = idx == 0 ? (pinned ? "Unpin from top" : "Pin on top") : idx == 1 ? "Minimize to tray" : "Close Annex";
            tip.ShowFor(LogicalToScreen(new PointF(rightEdge ? r.Right : r.X + r.Width / 2f, r.Bottom)), label, null, true, rightEdge, OverlayScale);
        }

        protected override void OnItemActivated(int index) { RepaintLayered(); proxies[index].PerformClick(); }
    }

    struct TakeoverNudge
    {
        public static readonly TakeoverNudge None = new TakeoverNudge { Scale = 1f };
        public float AngleDeg, OffsetY, Scale;
        public bool IsActive => Math.Abs(AngleDeg) > 0.01f || Math.Abs(OffsetY) > 0.01f || Math.Abs(Scale - 1f) > 0.001f;
        public bool NearlyEquals(TakeoverNudge other) => Math.Abs(AngleDeg - other.AngleDeg) < 0.01f && Math.Abs(OffsetY - other.OffsetY) < 0.01f && Math.Abs(Scale - other.Scale) < 0.001f;
    }

    static class WiggleKinematics
    {
        public const int DurationMs = 560, ComboWindowMs = 1800;
        const float BaseAmplitudeDeg = 9f, StepAmplitudeDeg = 3.5f, MaxAmplitudeDeg = 26f;
        const int HalfSteps = 6;

        public static float AmplitudeForHit(int hitCount) => Math.Min(MaxAmplitudeDeg, BaseAmplitudeDeg + (Math.Max(1, hitCount) - 1) * StepAmplitudeDeg);

        public static TakeoverNudge Evaluate(float elapsedMs, int hitCount)
        {
            if (elapsedMs <= 0f || elapsedMs >= DurationMs) return TakeoverNudge.None;
            float p = HudMotion.CubicBezier(elapsedMs / DurationMs, 0.36f, 0.07f, 0.19f, 0.97f);
            int streak = Math.Max(1, hitCount);
            float amplitude = AmplitudeForHit(streak), ratio = amplitude / BaseAmplitudeDeg;
            float dropY = 1.5f * (1f + (ratio - 1f) * 0.65f), popScale = 1f + 0.03f * (1f + (ratio - 1f) * 0.75f);
            float startDir = (streak % 2 == 1) ? -1f : 1f, scaled = p * HalfSteps;
            int idx = Math.Min(HalfSteps - 1, Math.Max(0, (int)Math.Floor(scaled)));
            float local = scaled - idx;
            Keyframe(idx, amplitude, dropY, popScale, startDir, out float rotA, out float yA, out float sA);
            Keyframe(idx + 1, amplitude, dropY, popScale, startDir, out float rotB, out float yB, out float sB);
            return new TakeoverNudge { AngleDeg = rotA + (rotB - rotA) * local, OffsetY = yA + (yB - yA) * local, Scale = sA + (sB - sA) * local };
        }

        static void Keyframe(int i, float amplitude, float dropY, float popScale, float startDir, out float rot, out float y, out float scale)
        {
            if (i <= 0 || i >= HalfSteps) { rot = 0f; y = 0f; scale = 1f; return; }
            float tDecay = (i - 1) / (float)(HalfSteps - 1);
            float decay = (float)(Math.Exp(-0.55 * 2.8 * tDecay) * (1.0 - 0.14 * tDecay));
            rot = ((i % 2 == 1) ? startDir : -startDir) * amplitude * decay;
            y = i <= 2 ? dropY : 0f;
            scale = i <= 2 ? popScale : 1f;
        }
    }

    static class HudMotion
    {
        public static bool Enabled => !Theme.HighContrast && SystemInformation.IsMenuAnimationEnabled;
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

    // Compact Floating Top Pill Dock shared by windowed and fullscreen modes.
    sealed class PillDockForm : HudForm
    {
        sealed class Slot
        {
            public AnnexButton Proxy;
            public HudGlyph Glyph;
            public string Label = "", Tip = "", Shortcut = "";
            public bool IsPrimary, IsArmed, IsActive, ShowGreenDot, Visible = true;
            public RectangleF Bounds;
        }

        enum MoveGesture { Idle, Pressed, Grip, Dragging }

        readonly HudTip tip;
        readonly Slot primarySlot, appSlot, hostSlot, sessionSlot, fullscreenSlot;
        readonly Slot[] slots;
        readonly Stopwatch resizeClock = new Stopwatch();
        bool isConnected, splitRelease, hoverGrip;
        int hoverIndex = -1, downIndex = -1;
        const float GripWidth = 28f, ResizeDuration = 180f;
        MoveGesture gesture;
        Point cursorOrigin, windowOrigin;
        float dragScale, nudgeRemaining, gripOffset, moveProgress;
        float primaryWidth = 106, startWidth, targetWidth = 106, gripAmount, startGrip, armedAmount, startArmed;
        TakeoverNudge nudge = TakeoverNudge.None;
        Bitmap dockShadow;
        SizeF shadowSize;
        float shadowScale;

        protected override Padding ShadowPad => new Padding(28, 24, 28, 36);
        (bool Connected, bool Setup, bool Busy, bool Ending, ViewerInputMode Mode, bool Running,
            bool Apps, bool Host, bool Session, bool Fullscreen)? configuration;
        public bool MovingWindow => gesture == MoveGesture.Grip || gesture == MoveGesture.Dragging;
        public bool ResizingPill => resizeClock.IsRunning;
        public bool HasVisiblePrimary => isConnected;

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

        void BeginResize(bool animate)
        {
            float width = splitRelease ? 124f : primarySlot.IsArmed ? 94f : 106f;
            if (width == targetWidth) return;
            startWidth = primaryWidth; startGrip = gripAmount; startArmed = armedAmount; targetWidth = width;
            resizeClock.Restart();
            if (!animate) FinishResize();
        }

        public void FinishResize()
        {
            primaryWidth = targetWidth; gripAmount = splitRelease ? 1 : 0; armedAmount = primarySlot.IsArmed ? 1 : 0;
            resizeClock.Reset();
            InvalidateSurface();
        }

        bool coordinatesDirty;
        public bool TickMotion(float dt)
        {
            bool resizing = ResizingPill;
            if (resizing) {
                float elapsed = resizeClock.ElapsedMilliseconds;
                if (elapsed >= ResizeDuration) FinishResize();
                else {
                    float t = HudMotion.CubicBezier(elapsed / ResizeDuration, 0.32f, 0.1f, 0.22f, 1f);
                    primaryWidth = startWidth + (targetWidth - startWidth) * t;
                    gripAmount = startGrip + ((splitRelease ? 1 : 0) - startGrip) * t;
                    armedAmount = startArmed + ((primarySlot.IsArmed ? 1 : 0) - startArmed) * t;
                }
            }
            float target = MovingWindow ? 1f : 0f;
            if (!coordinatesDirty && !resizing && nudgeRemaining <= 0 && moveProgress == target) return false;
            coordinatesDirty = false;
            moveProgress = MovingWindow ? Math.Min(1f, moveProgress + dt / 120f) : Math.Max(0f, moveProgress - dt / 120f);
            nudgeRemaining = Math.Max(0, nudgeRemaining - dt);
            float phase = 1f - nudgeRemaining / 340f;
            gripOffset = (float)(-5 * Math.Sin(phase * Math.PI * 3) * (1 - phase));
            InvalidateSurface();
            return true;
        }

        public void SetTakeoverNudge(TakeoverNudge value) { if (!nudge.NearlyEquals(value)) { nudge = value; RepaintLayered(); } }

        void ShowDockTip(string text, string shortcut = null)
        {
            Rectangle dock = ContentBounds;
            if (!isConnected && hoverIndex >= 0) {
                RectangleF r = slots[hoverIndex].Bounds;
                tip.ShowFor(LogicalToScreen(new PointF(r.Left + r.Width / 2, r.Bottom)), text, shortcut, true, false, OverlayScale);
                return;
            }
            var center = new Point(dock.Left + dock.Width / 2, dock.Top + dock.Height / 2);
            tip.ShowFor(center, text, shortcut, false, false, OverlayScale, dock);
        }

        void SetPrimary(string label, string proxyName, HudGlyph glyph, bool armed, bool enabled, string tipText, string shortcut = "")
        {
            primarySlot.Label = label; primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = proxyName;
            primarySlot.Glyph = glyph; primarySlot.IsArmed = armed; primarySlot.Proxy.Enabled = enabled;
            primarySlot.Tip = tipText; primarySlot.Shortcut = shortcut;
        }

        public void Configure(bool connected, bool setupReady, bool busy, bool ending, ViewerInputMode inputMode,
            bool hostRunning, bool appsPopoverOpen, bool hostPopoverOpen, bool sessionPopoverOpen, bool isFullscreen)
        {
            var next = (connected, setupReady, busy, ending, inputMode, hostRunning, appsPopoverOpen,
                hostPopoverOpen, sessionPopoverOpen, isFullscreen);
            if (configuration == next) return;
            configuration = next;
            bool animate = Visible && isConnected && connected;
            bool split = connected && setupReady && !isFullscreen && inputMode == ViewerInputMode.Takeover;
            if (split != splitRelease || isConnected != connected) {
                splitRelease = split; gesture = MoveGesture.Idle; hoverGrip = false; moveProgress = nudgeRemaining = gripOffset = 0;
                if (Capture) Capture = false;
                hoverIndex = downIndex = -1; Cursor = Cursors.Default; tip.HideTip();
            }
            isConnected = connected;

            if (!setupReady) SetPrimary("Troubleshoot", "Troubleshoot", HudGlyph.Pulse, false, !ending, "Check Windows settings");
            else if (!connected) SetPrimary("Attach", "Start desktop", HudGlyph.Play, false, !ending, "Attach Annex desktop");
            else if (inputMode == ViewerInputMode.ViewOnly) SetPrimary("Takeover", "Takeover", HudGlyph.Pointer, false, !ending, "Control Annex desktop");
            else SetPrimary("Release", "Release", HudGlyph.LockOpen, true, true, "Release input", "Hold both Shift keys");

            BeginResize(animate && HudMotion.Enabled);
            primarySlot.Visible = appSlot.Visible = connected;
            appSlot.IsActive = appsPopoverOpen; appSlot.Proxy.Enabled = connected && !busy && !ending;
            hostSlot.Visible = sessionSlot.Visible = true;
            fullscreenSlot.Visible = connected;
            hostSlot.ShowGreenDot = hostRunning; hostSlot.IsActive = hostPopoverOpen; hostSlot.Proxy.Enabled = !ending;
            sessionSlot.IsActive = sessionPopoverOpen; sessionSlot.Proxy.Enabled = true;
            fullscreenSlot.Glyph = isFullscreen ? HudGlyph.Minimize : HudGlyph.Maximize;
            fullscreenSlot.Tip = fullscreenSlot.Proxy.Text = fullscreenSlot.Proxy.AccessibleName = isFullscreen ? "Exit fullscreen" : "Fullscreen";
            InvalidateSurface();
        }

        SizeF LayoutLogical()
        {
            const float btnH = 30f;
            float pad = isConnected ? 6f : 0f, h = btnH + 2 * pad, gap = 2f;
            float x = pad;
            bool any = false;
            foreach (Slot s in slots) {
                if (!s.Visible) { s.Bounds = RectangleF.Empty; continue; }
                if (any) x += gap;
                float w = s.IsPrimary ? primaryWidth : btnH;
                s.Bounds = new RectangleF(x, pad, w, btnH);
                x += w; any = true;
            }
            return new SizeF(x + pad, h);
        }

        public Size DesiredSize(float scale)
        {
            SizeF logical = LayoutLogical();
            return new Size(ResizingPill ? (int)Math.Round(logical.Width * scale) : (int)Math.Ceiling(logical.Width * scale), (int)Math.Round(logical.Height * scale));
        }

        void DrawDockShadow(Graphics g, RectangleF outer)
        {
            using (var transform = g.Transform) {
                float scale = transform.Elements[0];
                int width = (int)Math.Round((outer.Width + 1) * scale);
                if (HasVisiblePrimary) outer.Width = 277f;
                int crop = (int)Math.Ceiling((outer.Width + 1) * scale) - width;
                if (dockShadow == null || shadowSize != outer.Size || shadowScale != scale) {
                    dockShadow?.Dispose(); shadowSize = outer.Size; shadowScale = scale;
                    Padding pad = ShadowPad;
                    dockShadow = new Bitmap((int)Math.Ceiling((outer.Width + 1 + pad.Horizontal) * scale), (int)Math.Ceiling((outer.Height + 1 + pad.Vertical) * scale), PixelFormat.Format32bppPArgb);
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
                    g.SetClip(new Rectangle(0, 0, mid, dockShadow.Height)); g.DrawImageUnscaled(dockShadow, 0, 0);
                    g.SetClip(new Rectangle(mid, 0, dockShadow.Width - mid, dockShadow.Height)); g.DrawImageUnscaled(dockShadow, -crop, 0);
                    g.Restore(state);
                }
                g.Transform = transform;
            }
        }

        protected override void Dispose(bool disposing) { if (disposing) dockShadow?.Dispose(); base.Dispose(disposing); }

        static Color BlendOverOpaque(Color baseRgb, Color overlay)
        {
            int a = overlay.A, inv = 255 - a;
            return Color.FromArgb(255, (overlay.R * a + baseRgb.R * inv + 127) / 255, (overlay.G * a + baseRgb.G * inv + 127) / 255, (overlay.B * a + baseRgb.B * inv + 127) / 255);
        }

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            LayoutLogical();
            if (isConnected) {
                var outer = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
                DrawDockShadow(g, outer);
                using (var path = Theme.Rounded(outer, outer.Height / 2f)) {
                    using (var fill = new SolidBrush(HudPalette.HudGlass)) g.FillPath(fill, path);
                    if (MovingWindow) using (var rim = new Pen(Color.FromArgb(166, Theme.Accent), 1.5f)) g.DrawPath(rim, path);
                    else HudChrome.DrawGlassBorder(g, path, outer);
                }
            } else {
                // A fully transparent pixel in a layered window passes clicks through to the stage.
                using (var hit = new SolidBrush(Color.FromArgb(1, Color.Black)))
                    foreach (Slot slot in slots) if (slot.Visible) g.FillEllipse(hit, slot.Bounds);
            }

            float fade = 1f - (1f - moveProgress) * (1f - moveProgress);
            int coordAlpha = 17 * (int)Math.Round(fade * 15), extraAlpha = 255 - (int)Math.Round(fade * 194);
            for (int i = 0; i < slots.Length; i++) {
                Slot s = slots[i];
                if (!s.Visible) continue;
                RectangleF r = s.Bounds;
                bool enabled = s.Proxy.Enabled, hov = enabled && hoverIndex == i, dn = enabled && downIndex == i;

                if (s.IsPrimary) {
                    if (splitRelease) r.X += gripOffset;
                    bool nudging = !s.IsArmed && nudge.IsActive;
                    var pivot = new PointF(r.X + r.Width * 0.5f, r.Y + r.Height * 0.85f);
                    GraphicsState saved = null;
                    if (nudging) {
                        saved = g.Save();
                        g.TranslateTransform(pivot.X, pivot.Y + nudge.OffsetY); g.RotateTransform(nudge.AngleDeg); g.ScaleTransform(nudge.Scale, nudge.Scale); g.TranslateTransform(-pivot.X, -pivot.Y);
                    }
                    using (var ppath = Theme.Rounded(r, r.Height / 2f)) {
                        Color idle = hov || dn ? HudPalette.PureWhite : HudPalette.OffWhite, armed = hov || dn ? Theme.AccentHover : Theme.Accent;
                        Color bg = !enabled ? HudPalette.Elevated : armedAmount == 0 ? idle : BlendOverOpaque(idle, Color.FromArgb((int)(255 * armedAmount), armed));
                        if (MovingWindow) { bg = Theme.AccentHeld; using (var ring = new Pen(Color.FromArgb(72, Theme.Accent), 5f)) g.DrawPath(ring, ppath); }
                        using (var fill = new SolidBrush(bg)) g.FillPath(fill, ppath);
                    }
                    Color ink = enabled ? HudPalette.AppBg : Theme.Faint;
                    if (gripAmount > 0) {
                        float shift = (gripAmount - 1) * 8;
                        using (var dot = new SolidBrush(Color.FromArgb((int)(255 * gripAmount), ink)))
                            for (int col = 0; col < 2; col++) for (int row = 0; row < 3; row++) g.FillEllipse(dot, r.X + shift + 12f + col * 5f, r.Y + 9f + row * 5f, 2.5f, 2.5f);
                        using (var tick = new Pen(Color.FromArgb((int)(56 * gripAmount), ink))) g.DrawLine(tick, r.X + GripWidth + shift, r.Y + 9f, r.X + GripWidth + shift, r.Bottom - 9f);
                        r.X += GripWidth * gripAmount; r.Width -= GripWidth * gripAmount;
                        if (coordAlpha > 0) {
                            Point pos = Owner.Location;
                            string value = FormattableString.Invariant($"{pos.X}, {pos.Y}");
                            var coords = r; coords.Y += 3f * (1 - fade);
                            DrawText(value, HudFontStyle.Mono, Math.Min(11.5f, 140f / value.Length), Color.FromArgb(coordAlpha, ink), coords, StringAlignment.Center);
                            if (coordAlpha == 255) continue;
                            r.Y -= 3f * fade; ink = Color.FromArgb(255 - coordAlpha, ink);
                        }
                    }
                    var ib = new RectangleF(r.X + (r.Width - (s.IsArmed ? 66f : 80f)) / 2f, r.Y + (r.Height - 14f) / 2f, 14f, 14f);
                    HudIcons.Draw(g, s.Glyph, ib, ink, false);
                    if (saved != null) g.Restore(saved);
                    DrawText(s.Label, HudFontStyle.Semibold, 12.5f, ink, new RectangleF(ib.Right + 7f, r.Y, r.Right - ib.Right - 7f, r.Height),
                        StringAlignment.Near, false, StringAlignment.Center, false, nudging ? nudge.AngleDeg : 0f, pivot, nudging ? nudge.OffsetY : 0f, nudging ? nudge.Scale : 1f);
                } else {
                    Color surface = s.IsActive ? HudPalette.AccentSoft : dn ? HudPalette.IconActive : HudPalette.IconHover;
                    if (!MovingWindow && (s.IsActive || hov || dn)) using (var fill = new SolidBrush(surface)) g.FillEllipse(fill, r);
                    Color ink = Color.FromArgb(extraAlpha, !enabled ? Theme.Faint : s.IsActive ? HudPalette.SelectedIcon : Theme.Text);
                    HudIcons.Draw(g, s.Glyph, RectangleF.Inflate(r, -6.5f, -6.5f), ink, s.IsActive);
                    if (s.ShowGreenDot) {
                        var dotRect = new RectangleF(r.Right - 10.5f, r.Y + 4.5f, 6f, 6f);
                        Color koColor = Theme.HighContrast ? SystemColors.Window : !MovingWindow && (s.IsActive || dn || hov) ? BlendOverOpaque(HudPalette.HudGlass, surface) : Color.FromArgb(255, HudPalette.HudGlass.R, HudPalette.HudGlass.G, HudPalette.HudGlass.B);
                        using (var ko = new SolidBrush(koColor)) g.FillEllipse(ko, RectangleF.Inflate(dotRect, 1.5f, 1.5f));
                        using (var df = new SolidBrush(Color.FromArgb(extraAlpha, Theme.Good))) g.FillEllipse(df, dotRect);
                    }
                }
            }
        }

        int HitSlot(PointF pt)
        {
            for (int i = 0; i < slots.Length; i++) if (slots[i].Visible && slots[i].Bounds.Contains(pt)) return i;
            return -1;
        }

        bool IsGrip(int index, PointF pt) => splitRelease && index == 0 && pt.X < primarySlot.Bounds.Left + GripWidth;

        void TrackMove()
        {
            Point cur = Cursor.Position;
            int dx = cur.X - cursorOrigin.X, dy = cur.Y - cursorOrigin.Y;
            float threshold = (gesture == MoveGesture.Grip ? 2f : 5f) * dragScale;
            if (gesture != MoveGesture.Dragging && (double)dx * dx + (double)dy * dy <= threshold * threshold) return;
            gesture = MoveGesture.Dragging;
            Cursor = Cursors.SizeAll;
            Point target = new Point(windowOrigin.X + dx, windowOrigin.Y + dy);
            int gripCenter = (Owner.Width - ContentBounds.Width) / 2 + (int)(21 * dragScale), margin = (int)(GripWidth / 2 * dragScale);
            Rectangle area = Screen.FromPoint(new Point(target.X + gripCenter, cur.Y)).WorkingArea;
            target.X = Math.Max(area.Left + margin - gripCenter, Math.Min(area.Right - margin - gripCenter, target.X));
            target.Y = Math.Max(area.Top, Math.Min(area.Bottom - ContentBounds.Height - (int)(12 * dragScale), target.Y));
            if (Owner.Location == target) return;
            // Position changes are immediate. Coalesce coordinate text updates to the next frame.
            coordinatesDirty = true;
            Owner.Location = target;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (gesture != MoveGesture.Idle) { TrackMove(); return; }
            PointF pt = PointToLogical(e.Location);
            int idx = HitSlot(pt);
            bool grip = IsGrip(idx, pt);
            if (idx == hoverIndex && grip == hoverGrip) return;
            hoverGrip = grip; hoverIndex = idx;
            Cursor = grip ? Cursors.SizeAll : idx >= 0 && slots[idx].Proxy.Enabled ? Cursors.Hand : Cursors.Default;
            RepaintLayered();
            if (idx < 0 || !slots[idx].Proxy.Enabled || string.IsNullOrEmpty(slots[idx].Tip)) { tip.HideTip(grace: true); return; }
            if (grip) ShowDockTip("Move window", "Drag");
            else ShowDockTip(slots[idx].Tip, slots[idx].Shortcut);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (gesture != MoveGesture.Idle) return;
            if (hoverIndex >= 0 || downIndex >= 0) { hoverIndex = downIndex = -1; RepaintLayered(); }
            tip.HideTip(grace: true);
        }

        protected override void OnOverlayHidden()
        {
            gesture = MoveGesture.Idle; hoverGrip = false;
            if (hoverIndex >= 0 || downIndex >= 0) { hoverIndex = downIndex = -1; Cursor = Cursors.Default; InvalidateSurface(); }
            tip.HideTip();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            PointF pt = PointToLogical(e.Location);
            int idx = HitSlot(pt);
            if (splitRelease && idx == 0) {
                nudgeRemaining = gripOffset = 0;
                gesture = IsGrip(idx, pt) ? MoveGesture.Grip : MoveGesture.Pressed;
                cursorOrigin = Cursor.Position; windowOrigin = Owner.Location; dragScale = OverlayScale; Capture = true;
            }
            downIndex = idx >= 0 && slots[idx].Proxy.Enabled ? idx : -1;
            tip.HideTip();
            RepaintLayered();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (gesture != MoveGesture.Idle) {
                TrackMove();
                if (gesture == MoveGesture.Grip && HudMotion.Enabled) nudgeRemaining = 340f;
                if (MovingWindow || IsGrip(0, PointToLogical(e.Location))) downIndex = -1;
                gesture = MoveGesture.Idle;
            }
            int hit = HitSlot(PointToLogical(e.Location));
            int fire = downIndex >= 0 && hit == downIndex && slots[hit].Proxy.Enabled ? hit : -1;
            downIndex = -1;
            RepaintLayered();
            if (fire < 0) return;
            slots[fire].Proxy.PerformClick();
        }
    }

    enum ToastKind { Confirmation, Warning, Error }

    sealed class NoticeToastForm : HudForm
    {
        string message = "";
        ToastKind kind;
        protected override bool ClickThrough => true;
        protected override Padding ShadowPad => new Padding(22, 16, 22, 28);

        public void Configure(string text, ToastKind kind) { message = text ?? ""; this.kind = kind; RepaintLayered(); }

        public Size DesiredSize(float scale) =>
            new Size((int)Math.Ceiling((43f + Math.Min(360f, HudText.Measure(message, HudFontStyle.Ui, 12f).Width)) * scale), Theme.Px(32, scale));

        protected override void PaintSurface(Graphics g, SizeF size)
        {
            var pill = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
            HudShadow.DrawLayeredRounded(g, pill, pill.Height / 2f, 6f, 14f, 132);
            Color accent = kind == ToastKind.Error ? Theme.Bad : kind == ToastKind.Warning ? Theme.Warn : Theme.Accent;
            using (var path = Theme.Rounded(pill, pill.Height / 2f)) {
                using (var fill = new SolidBrush(Color.FromArgb(236, 15, 18, 25))) g.FillPath(fill, path);
                using (var pen = new Pen(Color.FromArgb(kind == ToastKind.Confirmation ? 90 : 130, accent), 1f)) g.DrawPath(pen, path);
            }
            using (var dot = new SolidBrush(accent)) g.FillEllipse(dot, 13f, (size.Height - 6f) / 2f, 6f, 6f);
            DrawText(message, HudFontStyle.Ui, 12f, Theme.Text, new RectangleF(26f, 0f, size.Width - 38f, size.Height), StringAlignment.Near, true);
        }
    }
}
