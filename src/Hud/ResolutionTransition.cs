using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace Annex.Hud
{
    // Keep one fully opaque layer over ActiveX through both smart-sizing nudges.
    // The lower layer changes from the old pixels to the softened new desktop
    // only when the upper layer is opaque. HUD windows remain above both.
    sealed class ResolutionTransition : DesktopTransition
    {
        readonly Layer desktop = new Layer(), veil = new Layer();
        readonly Rectangle bounds;
        readonly Stopwatch clock = new Stopwatch();
        readonly Size requested;
        long probeAt;
        bool releasing;
        Rectangle incoming;
        AmbientLight margins;

        public void SetDestination(Rectangle viewport, AmbientLight light)
        {
            incoming = viewport;
            margins = light;
        }

        public ResolutionTransition(Form owner, Rectangle bounds, Size requested, bool sizeChanged, Func<Bitmap> capture, Func<Bitmap, Bitmap> soften)
            : base(capture, soften)
        {
            this.bounds = bounds;
            this.requested = requested;
            // DPI-only changes need not fire OnRemoteDesktopSizeChange.
            probeAt = sizeChanged ? 650 : 240;
            owner.AddOwnedForm(desktop);
            owner.AddOwnedForm(veil);
        }

        public void Start(Bitmap previous, Bitmap softened, bool rounded, Rectangle outgoing, AmbientLight light)
        {
            desktop.Rounded = veil.Rounded = rounded;
            desktop.OriginalSize = veil.OriginalSize = previous.Size;
            desktop.SetFrame(previous, bounds, 255, outgoing, light);
            veil.SetFrame(softened, bounds, 1, outgoing, light);
            clock.Start();
        }

        public void Resized(int width, int height)
        {
            if (!releasing && requested.Width == width && requested.Height == height)
                probeAt = clock.ElapsedMilliseconds + 110;
        }

        public override bool Tick()
        {
            long ms = clock.ElapsedMilliseconds;
            if (!releasing) {
                veil.ShowOverlay(bounds, (byte)Math.Max(1, Math.Round(255 * Ease(ms, 0, 135))), 1);
                if (ms < 135 || (ms < probeAt && ms < 1300)) return true;
                if (!TrySample(ms >= 1300, out var next)) return true;
                using (next) {
                    if (disposed) return false;
                    if (next == null) {
                        if (ms < 1300) { probeAt = ms + 85; return true; }
                        // Don't uncover the stale sharp frame on timeout.
                        desktop.HideOverlay();
                    } else {
                        desktop.OriginalSize = Size.Empty;
                        desktop.SetFrame(next, bounds, 255, incoming, margins);
                    }
                }
                releasing = true;
                clock.Restart();
                return true;
            }

            if (ms >= 285) return false;
            veil.ShowOverlay(bounds, (byte)Math.Round(255 * (1 - Ease(ms, 0, 165))), 1);
            if (desktop.Visible)
                desktop.ShowOverlay(bounds, (byte)Math.Round(255 * (1 - Ease(ms, 65, 285))), 1);
            return true;
        }

        public override void Dispose()
        {
            if (disposed) return;
            base.Dispose();
            veil.Dispose();
            desktop.Dispose();
        }
    }
}
