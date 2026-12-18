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
        bool changingAspect;
        int SoftenDuration => changingAspect ? 255 : 135;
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

        public void Start(Bitmap previous, Bitmap softened, Rectangle outgoing, Rectangle destination, AmbientLight light)
        {
            desktop.Rounded = veil.Rounded = outgoing.IsEmpty;
            changingAspect = outgoing != destination;
            desktop.OriginalSize = veil.OriginalSize = previous.Size;
            desktop.SetFrame(previous, bounds, 255, outgoing, light);
            SetSoftFrame(veil, softened, outgoing, light, 1);
            clock.Start();
        }

        // Composite before softening so the old and new viewport edges never form a double frame.
        void SetSoftFrame(Layer layer, Bitmap frame, Rectangle view, AmbientLight light, byte alpha)
        {
            if (!changingAspect || view.Size == bounds.Size) {
                layer.SetFrame(frame, bounds, alpha, view, light);
                return;
            }
            using var scene = new Bitmap(frame.Width, frame.Height);
            ComposeSoftScene(scene, frame, bounds.Size, view, light);
            layer.SetFrame(scene, bounds, alpha, new Rectangle(Point.Empty, bounds.Size));
        }

        internal static void ComposeSoftScene(Bitmap scene, Bitmap frame, Size extent, Rectangle view, AmbientLight light)
        {
            using (var g = Graphics.FromImage(scene)) {
                g.Clear(HudPalette.Dialog);
                g.ScaleTransform((float)scene.Width / extent.Width, (float)scene.Height / extent.Height);
                light?.Draw(g);
                g.DrawImage(frame, view, 0, 0, frame.Width, frame.Height, GraphicsUnit.Pixel);
            }
            FrameBlur.BlurNonBlackInPlace(scene, 3, 3, false);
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
                veil.ShowOverlay(bounds, (byte)Math.Max(1, Math.Round(255 * Ease(ms, 0, SoftenDuration))), 1);
                if (ms < SoftenDuration || (ms < probeAt && ms < 1300)) return true;
                if (!TrySample(ms >= 1300, out var next)) return true;
                using (next) {
                    if (disposed) return false;
                    if (next == null) {
                        if (ms < 1300) { probeAt = ms + 85; return true; }
                        // Don't uncover the stale sharp frame on timeout.
                        desktop.HideOverlay();
                    } else {
                        desktop.OriginalSize = Size.Empty;
                        SetSoftFrame(desktop, next, incoming, margins, 255);
                    }
                }
                releasing = true;
                clock.Restart();
                return true;
            }

            // During a change of aspect only one full-screen layer fades at a time.
            // Finish blending the two soft scenes before exposing sharp pixels.
            int blendEnd = changingAspect ? 145 : 165;
            int revealStart = changingAspect ? blendEnd : 65;
            int revealEnd = revealStart + 220;
            if (ms >= revealEnd) return false;
            if (veil.Visible)
                veil.ShowOverlay(bounds, (byte)Math.Round(255 * (1 - Ease(ms, 0, blendEnd))), 1);
            if (desktop.Visible && ms >= revealStart)
                desktop.ShowOverlay(bounds, (byte)Math.Round(255 * (1 - Ease(ms, revealStart, revealEnd))), 1);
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
