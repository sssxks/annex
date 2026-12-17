using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Annex.Hud
{
    abstract class DesktopTransition : IDisposable
    {
        public virtual float DockProgress => 1f;
        public abstract bool Tick();
        public abstract void Dispose();

        protected sealed class Layer : HudForm
        {
            Bitmap source;
            public bool Rounded { get; set; }
            public Size OriginalSize { get; set; }
            protected override bool ClickThrough => true;
            protected override Padding ShadowPad => Padding.Empty;

            public void SetFrame(Bitmap bitmap, Rectangle bounds, byte alpha)
            {
                source = bitmap;
                try {
                    InvalidateSurface();
                    ShowOverlay(bounds, alpha, 1);
                } finally { source = null; }
            }

            protected override void PaintSurface(Graphics g, SizeF size)
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                if (Rounded) {
                    float s = Theme.Scale(Owner);
                    var rect = new RectangleF(s, s, size.Width - 2 * s, size.Height - 2 * s);
                    using (var path = Theme.Rounded(rect, 7 * s)) g.SetClip(path);
                }
                if (source.Size == ContentBounds.Size) g.DrawImageUnscaled(source, Point.Empty);
                else {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    var target = new Rectangle(Point.Empty, ContentBounds.Size);
                    // The blur sample may itself be downscaled non-proportionally.
                    // Crop using the full frame's aspect, keeping its center fixed.
                    if (!OriginalSize.IsEmpty && OriginalSize != target.Size) {
                        double scale = Math.Max((double)target.Width / OriginalSize.Width, (double)target.Height / OriginalSize.Height);
                        int w = (int)Math.Round(OriginalSize.Width * scale), h = (int)Math.Round(OriginalSize.Height * scale);
                        target = new Rectangle((target.Width - w) / 2, (target.Height - h) / 2, w, h);
                    }
                    using (var attributes = new System.Drawing.Imaging.ImageAttributes()) {
                        attributes.SetWrapMode(WrapMode.TileFlipXY);
                        g.DrawImage(source, target, 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
                    }
                }
            }
        }

        protected static float Ease(long ms, int start, int end)
        {
            float t = Math.Max(0, Math.Min(1, (float)(ms - start) / (end - start)));
            return t * t * (3f - 2f * t);
        }
    }

    // RDP paints in a separate child HWND. Keep the outgoing stage above it while the
    // first frame arrives. Each layer uploads once, then only its alpha and position change.
    sealed class FocusTransition : DesktopTransition
    {
        const int WaitLimitMs = 900;
        readonly Layer background = new Layer(), haze = new Layer(), controls = new Layer();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Rectangle bounds, center;
        readonly int rise;
        readonly HudForm corner;
        readonly Func<Bitmap> sample;
        long nextProbe;
        bool started, hasFrame, disposed;
        float dockProgress;
        public override float DockProgress => dockProgress;

        public FocusTransition(Form owner, StagePanel stage, HudForm corner, Func<Bitmap> sample)
        {
            this.sample = sample;
            this.corner = corner;
            bounds = stage.RectangleToScreen(stage.ClientRectangle);
            center = new Rectangle(stage.PointToScreen(stage.ControlsOrigin), stage.ControlsFrame.Size);
            rise = Theme.Px(7, Theme.Scale(stage));
            owner.AddOwnedForm(background);
            owner.AddOwnedForm(haze);
            owner.AddOwnedForm(controls);
            background.SetFrame(stage.BackgroundFrame, bounds, 255);
            using (var snapshot = stage.SnapshotControls()) controls.SetFrame(snapshot, center, 255);
            corner.RaiseOverlay();
        }

        public override bool Tick()
        {
            long ms = clock.ElapsedMilliseconds;
            if (!started) {
                if (ms < nextProbe) return true;
                using (Bitmap first = sample()) {
                    if (disposed) return false;
                    if (first == null && ms < WaitLimitMs) { nextProbe = clock.ElapsedMilliseconds + 100; return true; }
                    if (first != null) {
                        haze.SetFrame(first, bounds, 1);
                        background.RaiseOverlay();
                        controls.RaiseOverlay();
                        corner.RaiseOverlay();
                        hasFrame = true;
                    }
                }
                started = true;
                clock.Restart();
                return true;
            }

            dockProgress = Ease(ms, 205, 420);
            if (ms >= 420) return false;
            float lift = Ease(ms, 0, 170);
            Rectangle moved = center;
            moved.Offset(0, -(int)Math.Round(lift * rise));
            controls.ShowOverlay(moved, (byte)Math.Round(255 * (1 - lift)), 1);
            float incoming = Ease(ms, 0, 335);
            if (hasFrame) {
                // Crossfade through a softened copy of the first frame, leaving the
                // underlying live desktop untouched and at its final pixel size.
                float soft = 1 - Ease(ms, 115, 335);
                haze.ShowOverlay(bounds, (byte)Math.Round(255 * soft), 1);
            }
            background.ShowOverlay(bounds, (byte)Math.Round(255 * (1 - incoming)), 1);
            return true;
        }

        public override void Dispose()
        {
            if (disposed) return;
            disposed = true;
            controls.Dispose();
            haze.Dispose();
            background.Dispose();
        }
    }
}
