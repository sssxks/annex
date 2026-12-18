using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Threading.Tasks;
using System.Windows.Forms;
using Annex.Platform;

namespace Annex.Hud
{
    // Two independent child surfaces keep the RDP window out of the repaint region.
    sealed class AmbientLight : IDisposable
    {
        const int Bands = 14, Depth = 12, Rows = 6, Length = Bands * Rows;
        readonly Strip first = new Strip(), last = new Strip();
        IntPtr source;
        Rectangle viewport;
        Size extent;
        long next;
        bool sampling;
        int generation;

        public AmbientLight(Control parent)
        {
            parent.Controls.Add(first);
            parent.Controls.Add(last);
        }

        public void Layout(IntPtr handle, Rectangle view, Size stage)
        {
            if (source == handle && viewport == view && stage == extent) return;
            source = handle;
            viewport = view;
            extent = stage;
            generation++;
            next = 0;
            bool sides = view.Width < stage.Width;
            first.Place(sides ? new Rectangle(0, 0, view.Left, stage.Height) : new Rectangle(0, 0, stage.Width, view.Top), sides, true);
            last.Place(sides ? new Rectangle(view.Right, 0, stage.Width - view.Right, stage.Height)
                : new Rectangle(0, view.Bottom, stage.Width, stage.Height - view.Bottom), sides, false);
        }

        public async void Tick(long now)
        {
            if (sampling || source == IntPtr.Zero || now < next) return;
            next = now + 72; // ~13 Hz after WinForms timer quantization.
            int version = generation;
            IntPtr handle = source;
            Size size = viewport.Size;
            bool sides = size.Width < extent.Width;
            sampling = true;
            try {
                var colors = await Task.Run(() => SampleEdges(handle, size, sides));
                if (generation != version || colors == null) return;
                first.UpdateLight(colors, 0);
                last.UpdateLight(colors, Bands);
            } catch (Exception ex) {
                System.Diagnostics.Trace.WriteLine("Ambient light: " + ex.Message);
                next = now + 1000;
            } finally { sampling = false; }
        }

        static Color[] SampleEdges(IntPtr handle, Size size, bool sides)
        {
            if (handle == IntPtr.Zero || size.Width < 2 || size.Height < 2) return null;
            Win32.GetWindowThreadProcessId(handle, out uint owner);
            if (owner != Win32.CurrentProcessId) return null;
            IntPtr dc = Win32.GetDC(handle);
            if (dc == IntPtr.Zero) return null;
            try { return ReadEdges(dc, size, sides); }
            finally { Win32.ReleaseDC(handle, dc); }
        }

        internal static Color[] ReadEdges(IntPtr dc, Size size, bool sides)
        {
            int depth = Math.Max(1, (sides ? size.Width : size.Height) / 10);
            var edge = sides ? new Rectangle(0, 0, depth, size.Height) : new Rectangle(0, 0, size.Width, depth);
            using var sample = new HudCanvas(sides ? Depth : Length, sides ? Length : Depth);
            var pixels = new int[Length * Depth];
            var colors = new Color[Bands * 2];
            for (int side = 0; side < 2; side++) {
                if (!sample.Sample(dc, edge, pixels)) return null;
                Average(pixels, sides, colors, side * Bands);
                edge.Offset(size.Width - edge.Width, size.Height - edge.Height);
            }
            return colors;
        }

        // Overlap neighboring bands for a soft edge without blurring the entire desktop.
        static void Average(int[] pixels, bool sides, Color[] colors, int offset)
        {
            for (int i = 0; i < Bands; i++) {
                int start = Math.Max(0, (i - 1) * Rows), end = Math.Min(Length, (i + 2) * Rows);
                int r = 0, g = 0, b = 0;
                for (int y = start; y < end; y++)
                    for (int x = 0; x < Depth; x++) {
                        int p = pixels[sides ? y * Depth + x : x * Length + y];
                        r += (p >> 16) & 255;
                        g += (p >> 8) & 255;
                        b += p & 255;
                    }
                int count = (end - start) * Depth;
                colors[offset + i] = Color.FromArgb(r / count, g / count, b / count);
            }
        }

        // Freeze the same gradient as the live strips in a resolution cover before relayout.
        public void Draw(Graphics graphics)
        {
            first.Draw(graphics, first.Bounds);
            last.Draw(graphics, last.Bounds);
        }

        public void Dispose()
        {
            generation++;
            source = IntPtr.Zero;
            first.Dispose();
            last.Dispose();
        }

        sealed class Strip : Control
        {
            const int FadeSteps = 12;
            Bitmap field;
            bool sides, leading;
            readonly Color[] current = new Color[Bands];

            public Strip()
            {
                Enabled = Visible = TabStop = false;
                BackColor = HudPalette.Dialog;
                SetStyle(ControlStyles.UserPaint | ControlStyles.Opaque | ControlStyles.OptimizedDoubleBuffer, true);
            }

            public void Place(Rectangle bounds, bool vertical, bool start)
            {
                sides = vertical;
                leading = start;
                field?.Dispose();
                field = null;
                Array.Clear(current, 0, Bands);
                Bounds = bounds;
                Visible = bounds.Width > 0 && bounds.Height > 0;
                Invalidate();
            }

            static int Ease(int a, int b)
            {
                int delta = b - a;
                return a + Math.Sign(delta) * ((Math.Abs(delta) + 3) / 4);
            }

            public void UpdateLight(Color[] colors, int offset)
            {
                if (!Visible) return;
                bool changed = false;
                field ??= new Bitmap(sides ? FadeSteps : Bands, sides ? Bands : FadeSteps, PixelFormat.Format32bppRgb);
                for (int i = 0; i < Bands; i++) {
                    var old = current[i];
                    var target = colors[offset + i];
                    var value = old.IsEmpty ? target : Color.FromArgb(Ease(old.R, target.R), Ease(old.G, target.G), Ease(old.B, target.B));
                    if (value == old) continue;
                    current[i] = value;
                    changed = true;
                    for (int j = 0; j < FadeSteps; j++) {
                        double distance = (leading ? FadeSteps - 1 - j : j) / (FadeSteps - 1.0);
                        double gain = 0.16 + 0.34 * (1 - distance) * (1 - distance);
                        Color tint = Color.FromArgb(9 + (int)(value.R * gain), 11 + (int)(value.G * gain), 16 + (int)(value.B * gain));
                        field.SetPixel(sides ? j : i, sides ? i : j, tint);
                    }
                }
                if (changed) Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e) => Draw(e.Graphics, ClientRectangle);

            public void Draw(Graphics graphics, Rectangle target)
            {
                if (target.Width <= 0 || target.Height <= 0) return;
                if (field == null) {
                    using var fill = new SolidBrush(BackColor);
                    graphics.FillRectangle(fill, target);
                    return;
                }
                graphics.InterpolationMode = InterpolationMode.Bilinear;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                using var attributes = new ImageAttributes();
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                graphics.DrawImage(field, target, 0, 0, field.Width, field.Height, GraphicsUnit.Pixel, attributes);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) field?.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
