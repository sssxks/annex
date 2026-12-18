using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Annex.Hud
{
    abstract class DesktopTransition : IDisposable
    {
        public virtual float DockProgress => 1f;
        public abstract bool Tick();
        readonly Func<Bitmap> capture;
        readonly Func<Bitmap, Bitmap> soften;
        Task<Bitmap> pending;

        protected DesktopTransition(Func<Bitmap> capture, Func<Bitmap, Bitmap> soften)
        {
            this.capture = capture;
            this.soften = soften;
        }

        // Capture on the HWND thread. A single worker owns the detached bitmap
        // while the previous layer continues covering the desktop.
        protected bool TrySample(bool timedOut, out Bitmap frame)
        {
            frame = null;
            if (pending == null) {
                var raw = capture();
                if (raw == null) return true;
                if (disposed) { raw.Dispose(); return true; }
                pending = Task.Run(() => { using (raw) return soften(raw); });
            }
            if (!pending.IsCompleted) return timedOut;
            if (pending.Status == TaskStatus.RanToCompletion) frame = pending.Result;
            else Trace.WriteLine(pending.Exception);
            pending = null;
            return true;
        }

        protected bool disposed;
        public virtual void Dispose()
        {
            disposed = true;
            _ = pending?.ContinueWith(task => {
                if (task.Status == TaskStatus.RanToCompletion) task.Result?.Dispose();
                else Trace.WriteLine(task.Exception);
            }, TaskScheduler.Default);
            pending = null;
        }

        protected sealed class Layer : HudForm
        {
            Bitmap source;
            Rectangle viewport;
            AmbientLight margins;
            public bool Rounded { get; set; }
            public Size OriginalSize { get; set; }
            protected override bool ClickThrough => true;
            protected override Padding ShadowPad => Padding.Empty;

            public void SetFrame(Bitmap bitmap, Rectangle bounds, byte alpha, Rectangle viewport = default, AmbientLight margins = null)
            {
                source = bitmap;
                this.viewport = viewport;
                this.margins = margins;
                try {
                    InvalidateSurface();
                    ShowOverlay(bounds, alpha, 1);
                } finally { source = null; this.margins = null; }
            }

            protected override void PaintSurface(Graphics g, SizeF size)
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                if (Rounded) {
                    float s = Theme.Scale(Owner);
                    var rect = new RectangleF(s, s, size.Width - 2 * s, size.Height - 2 * s);
                    using (var path = Theme.Rounded(rect, 7 * s)) g.SetClip(path);
                }
                var target = viewport.IsEmpty ? new Rectangle(Point.Empty, ContentBounds.Size) : viewport;
                if (target.Size != ContentBounds.Size) {
                    g.Clear(HudPalette.Dialog);
                    margins?.Draw(g);
                }
                if (source.Size == target.Size) g.DrawImageUnscaled(source, target.Location);
                else {
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    // The blur sample may itself be downscaled non-proportionally.
                    // Crop using the full frame's aspect, keeping its center fixed.
                    if (viewport.IsEmpty && !OriginalSize.IsEmpty && OriginalSize != target.Size) {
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
        long nextProbe;
        bool started, hasFrame;
        float dockProgress;
        public override float DockProgress => dockProgress;

        public FocusTransition(Form owner, StagePanel stage, HudForm corner, Func<Bitmap> capture, Func<Bitmap, Bitmap> soften)
            : base(capture, soften)
        {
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
                if (ms < nextProbe || !TrySample(ms >= WaitLimitMs, out var first)) return true;
                using (first) {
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
            base.Dispose();
            controls.Dispose();
            haze.Dispose();
            background.Dispose();
        }
    }
}
