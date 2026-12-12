using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Annex.Hud
{
    enum ViewerInputMode { ViewOnly, Takeover }

    enum HudGlyph
    {
        None,
        Pointer,
        LockOpen,
        AppWindowPlus,
        AppGrid,
        Cast,
        Ellipsis,
        Maximize,
        Minimize,
        Pin,
        Minus,
        Close,
        Copy,
        ExternalLink,
        Check,
        ChevronDown,
        Monitor,
        Refresh,
        ShieldCheck,
        Play,
        AppWindow,
        ChevronRight,
        Power,
        Info,
        AlertCircle
    }

    static class HudPalette
    {
        static Color Pick(Color dark, Color system) { return Theme.HighContrast ? system : dark; }
        public static readonly Color AppBg = Pick(Color.FromArgb(13, 15, 20), SystemColors.Window);
        public static readonly Color Elevated = Pick(Color.FromArgb(27, 31, 42), SystemColors.Window);
        public static readonly Color Hover = Pick(Color.FromArgb(37, 42, 57), SystemColors.Highlight);
        public static readonly Color HudGlass = Pick(Color.FromArgb(222, 13, 15, 20), SystemColors.Window);
        public static readonly Color CornerGlass = Pick(Color.FromArgb(178, 13, 15, 20), SystemColors.Window);
        public static readonly Color PopoverGlass = Pick(Color.FromArgb(245, 19, 22, 30), SystemColors.Window);
        public static readonly Color Hairline = Pick(Color.FromArgb(34, 255, 255, 255), SystemColors.WindowText);
        public static readonly Color StrongBorder = Pick(Color.FromArgb(38, 43, 56), SystemColors.WindowText);
        public static readonly Color OffWhite = Pick(Color.FromArgb(245, 235, 241, 255), SystemColors.Highlight);
        public static readonly Color PureWhite = Pick(Color.FromArgb(255, 255, 255), SystemColors.HighlightText);
        public static readonly Color AccentSoft = Pick(Color.FromArgb(42, Theme.Accent), SystemColors.Highlight);
        public static readonly Color SelectedIcon = Pick(Theme.Accent, SystemColors.HighlightText);
        public static readonly Color IconHover = Pick(Color.FromArgb(30, 255, 255, 255), SystemColors.Highlight);
        public static readonly Color IconActive = Pick(Color.FromArgb(42, 255, 255, 255), SystemColors.Highlight);
        public static readonly Color DangerSoft = Pick(Color.FromArgb(40, 243, 139, 168), SystemColors.Window);
        public static readonly Color CloseHover = Pick(Color.FromArgb(226, 243, 139, 168), SystemColors.Highlight);
    }

    // True Gaussian-approximated (3-pass separable box blur) ARGB drop shadows matching CSS box-shadow:
    // smooth falloff with 16-bit intermediate precision (zero banding) and interior knockout so
    // shadows never muddy semi-transparent glass fills.
    static class HudShadow
    {
        public static void DrawRounded(Graphics g, RectangleF rect, float radius, float yOffset, float blur, int maxAlpha)
        {
            if (rect.Width <= 0f || rect.Height <= 0f || maxAlpha <= 0) return;
            DrawMasked(g, rect, yOffset, blur, maxAlpha, (mg, br) => {
                using (var path = Theme.Rounded(rect, radius))
                    mg.FillPath(br, path);
            });
        }

        public static void DrawLayeredRounded(Graphics g, RectangleF rect, float radius, float yOffset, float blur, int maxAlpha)
        {
            if (rect.Width <= 0f || rect.Height <= 0f || maxAlpha <= 0) return;
            DrawRounded(g, rect, radius, yOffset, blur, maxAlpha);
            float contactY = Math.Max(1f, yOffset * 0.2f);
            float contactBlur = Math.Max(3f, blur * 0.25f);
            int contactAlpha = Math.Min(108, (int)Math.Round(maxAlpha * 0.62f));
            if (contactAlpha > 0)
                DrawRounded(g, rect, radius, contactY, contactBlur, contactAlpha);
        }

        public static void DrawEllipse(Graphics g, RectangleF rect, float yOffset, float blur, int maxAlpha)
        {
            DrawEllipses(g, new[] { rect }, 1, yOffset, blur, maxAlpha);
        }

        public static void DrawEllipses(Graphics g, RectangleF[] rects, int count, float yOffset, float blur, int maxAlpha)
        {
            if (rects == null || count <= 0 || maxAlpha <= 0) return;
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < count; i++) {
                RectangleF r = rects[i];
                if (r.Width <= 0f || r.Height <= 0f) continue;
                if (r.Left < minX) minX = r.Left;
                if (r.Top < minY) minY = r.Top;
                if (r.Right > maxX) maxX = r.Right;
                if (r.Bottom > maxY) maxY = r.Bottom;
            }
            if (minX >= maxX || minY >= maxY) return;
            var union = new RectangleF(minX, minY, maxX - minX, maxY - minY);
            DrawMasked(g, union, yOffset, blur, maxAlpha, (mg, br) => {
                for (int i = 0; i < count; i++) {
                    RectangleF r = rects[i];
                    if (r.Width > 0f && r.Height > 0f) mg.FillEllipse(br, r);
                }
            });
        }

        public static void DrawLayeredEllipses(Graphics g, RectangleF[] rects, int count, float yOffset, float blur, int maxAlpha)
        {
            if (rects == null || count <= 0 || maxAlpha <= 0) return;
            DrawEllipses(g, rects, count, yOffset, blur, maxAlpha);
            float contactY = Math.Max(1f, yOffset * 0.2f);
            float contactBlur = Math.Max(3f, blur * 0.25f);
            int contactAlpha = Math.Min(108, (int)Math.Round(maxAlpha * 0.62f));
            if (contactAlpha > 0)
                DrawEllipses(g, rects, count, contactY, contactBlur, contactAlpha);
        }

        static void DrawMasked(Graphics g, RectangleF logicalBounds, float yOffset, float blur, int maxAlpha, Action<Graphics, Brush> fillShapes)
        {
            float sx, sy, tx, ty;
            using (Matrix xform = g.Transform) {
                float[] m = xform.Elements;
                sx = Math.Abs(m[0]) > 0.01f ? m[0] : 1f;
                sy = Math.Abs(m[3]) > 0.01f ? m[3] : sx;
                tx = m[4];
                ty = m[5];
            }

            float sigmaPx = Math.Max(0.25f, blur * 0.5f * Math.Abs(sx));
            int r0, r1, r2;
            GaussianBoxRadii(sigmaPx, out r0, out r1, out r2);
            int support = r0 + r1 + r2 + 2;
            float offsetYPx = yOffset * sy;

            float devLeft = logicalBounds.Left * sx + tx;
            float devTop = logicalBounds.Top * sy + ty;
            float devRight = logicalBounds.Right * sx + tx;
            float devBottom = logicalBounds.Bottom * sy + ty;

            int bx = (int)Math.Floor(devLeft) - support;
            int by = (int)Math.Floor(Math.Min(devTop, devTop + offsetYPx)) - support;
            int bw = (int)Math.Ceiling(devRight) + support - bx;
            int bh = (int)Math.Ceiling(Math.Max(devBottom, devBottom + offsetYPx)) + support - by;
            if (bw <= 0 || bh <= 0) return;

            using (var bmp = new Bitmap(bw, bh, PixelFormat.Format32bppPArgb)) {
                using (var mg = Graphics.FromImage(bmp)) {
                    mg.Clear(Color.Transparent);
                    mg.SmoothingMode = SmoothingMode.AntiAlias;
                    mg.TranslateTransform(tx - bx, ty - by);
                    mg.ScaleTransform(sx, sy);
                    using (var white = new SolidBrush(Color.White))
                        fillShapes(mg, white);
                }

                var lockRect = new Rectangle(0, 0, bw, bh);
                BitmapData data = bmp.LockBits(lockRect, ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
                try {
                    int stride = data.Stride;
                    byte[] raw = new byte[stride * bh];
                    Marshal.Copy(data.Scan0, raw, 0, raw.Length);

                    int count = bw * bh;
                    byte[] shapeAlpha = new byte[count];
                    for (int y = 0; y < bh; y++) {
                        int rowRaw = y * stride + 3;
                        int rowDst = y * bw;
                        for (int x = 0; x < bw; x++)
                            shapeAlpha[rowDst + x] = raw[rowRaw + x * 4];
                    }

                    // Shift casting mask vertically by exact subpixel offsetYPx into 8.8 fixed-point buffer.
                    int[] bufA = new int[count];
                    int[] bufB = new int[count];
                    int dyFloor = (int)Math.Floor(offsetYPx);
                    int frac = (int)Math.Round((offsetYPx - dyFloor) * 256f);
                    int invFrac = 256 - frac;
                    for (int y = 0; y < bh; y++) {
                        int sy0 = y - dyFloor;
                        int sy1 = sy0 - 1;
                        int dstRow = y * bw;
                        bool in0 = sy0 >= 0 && sy0 < bh;
                        bool in1 = frac > 0 && sy1 >= 0 && sy1 < bh;
                        if (in0 && in1) {
                            int r0Off = sy0 * bw, r1Off = sy1 * bw;
                            for (int x = 0; x < bw; x++)
                                bufA[dstRow + x] = shapeAlpha[r0Off + x] * invFrac + shapeAlpha[r1Off + x] * frac;
                        } else if (in0) {
                            int r0Off = sy0 * bw;
                            for (int x = 0; x < bw; x++)
                                bufA[dstRow + x] = shapeAlpha[r0Off + x] * invFrac;
                        } else if (in1) {
                            int r1Off = sy1 * bw;
                            for (int x = 0; x < bw; x++)
                                bufA[dstRow + x] = shapeAlpha[r1Off + x] * frac;
                        }
                    }

                    // 3 separable O(1)-per-pixel box blur passes closely approximate a true Gaussian kernel.
                    if (r0 > 0) BoxBlurSeparable(bufA, bufB, bw, bh, r0);
                    if (r1 > 0) BoxBlurSeparable(bufA, bufB, bw, bh, r1);
                    if (r2 > 0) BoxBlurSeparable(bufA, bufB, bw, bh, r2);

                    int alphaCap = Math.Max(0, Math.Min(255, maxAlpha));
                    Array.Clear(raw, 0, raw.Length);
                    for (int y = 0; y < bh; y++) {
                        int rowRaw = y * stride + 3;
                        int rowSrc = y * bw;
                        for (int x = 0; x < bw; x++) {
                            int idx = rowSrc + x;
                            int sa = (bufA[idx] * alphaCap + 32640) / 65280; // (bufA / 256) * alphaCap / 255
                            if (sa <= 0) continue;
                            // Knock out strictly interior pixels so shadows never bleed through translucent glass,
                            // while preserving the 1px outer AA edge so no bright hairline seam opens under borders.
                            int cov = shapeAlpha[idx];
                            if (cov >= 255) continue;
                            if (cov > 192) sa = (sa * (255 - cov) + 31) / 63;
                            if (sa > 0) raw[rowRaw + x * 4] = (byte)(sa > 255 ? 255 : sa);
                        }
                    }
                    Marshal.Copy(raw, 0, data.Scan0, raw.Length);
                } finally {
                    bmp.UnlockBits(data);
                }

                GraphicsState saved = g.Save();
                try {
                    g.ResetTransform();
                    g.DrawImageUnscaled(bmp, bx, by);
                } finally {
                    g.Restore(saved);
                }
            }
        }

        static void GaussianBoxRadii(float sigma, out int r0, out int r1, out int r2)
        {
            if (sigma <= 0.25f) { r0 = r1 = r2 = 0; return; }
            double wIdeal = Math.Sqrt(4.0 * sigma * sigma + 1.0);
            int wl = (int)Math.Floor(wIdeal);
            if ((wl & 1) == 0) wl--;
            if (wl < 1) wl = 1;
            int wu = wl + 2;
            double mIdeal = (12.0 * sigma * sigma - 3.0 * wl * wl - 12.0 * wl - 9.0) / (-4.0 * wl - 4.0);
            int m = Math.Max(0, Math.Min(3, (int)Math.Round(mIdeal)));
            int rl = (wl - 1) / 2, ru = (wu - 1) / 2;
            r0 = m > 0 ? rl : ru;
            r1 = m > 1 ? rl : ru;
            r2 = m > 2 ? rl : ru;
        }

        static void BoxBlurSeparable(int[] src, int[] tmp, int w, int h, int radius)
        {
            int div = radius * 2 + 1;
            int half = div / 2;

            // Horizontal pass (zero-padded outside bounds)
            for (int y = 0; y < h; y++) {
                int row = y * w;
                int sum = 0;
                int initEnd = Math.Min(w - 1, radius);
                for (int k = 0; k <= initEnd; k++) sum += src[row + k];
                for (int x = 0; x < w; x++) {
                    tmp[row + x] = (sum + half) / div;
                    int addX = x + radius + 1;
                    int subX = x - radius;
                    if (addX < w) sum += src[row + addX];
                    if (subX >= 0) sum -= src[row + subX];
                }
            }

            // Vertical pass (zero-padded outside bounds)
            for (int x = 0; x < w; x++) {
                int sum = 0;
                int initEnd = Math.Min(h - 1, radius);
                for (int k = 0; k <= initEnd; k++) sum += tmp[k * w + x];
                for (int y = 0; y < h; y++) {
                    src[y * w + x] = (sum + half) / div;
                    int addY = y + radius + 1;
                    int subY = y - radius;
                    if (addY < h) sum += tmp[addY * w + x];
                    if (subY >= 0) sum -= tmp[subY * w + x];
                }
            }
        }
    }

    // Specular top-to-bottom glass rim highlight for translucent dark HUD surfaces.
    static class HudChrome
    {
        public static void DrawGlassBorder(Graphics g, GraphicsPath path, RectangleF bounds, float width = 1f)
        {
            if (g == null || path == null || width <= 0f) return;
            if (Theme.HighContrast || bounds.Height <= 1f || bounds.Width <= 1f) {
                using (var pen = new Pen(HudPalette.Hairline, width))
                    g.DrawPath(pen, path);
                return;
            }
            float pad = Math.Max(0.5f, width * 0.5f);
            using (var brush = new LinearGradientBrush(
                new PointF(bounds.X, bounds.Top - pad),
                new PointF(bounds.X, bounds.Bottom + pad),
                Color.FromArgb(48, 255, 255, 255),
                Color.FromArgb(14, 255, 255, 255))) {
                brush.WrapMode = WrapMode.TileFlipXY;
                using (var pen = new Pen(brush, width))
                    g.DrawPath(pen, path);
            }
        }
    }

    // Lucide-matched 24x24 vector icon renderer so every HUD button matches the approved Artideck prototype 1:1.
    static class HudIcons
    {
        static PointF P(RectangleF box, float x, float y)
        {
            return new PointF(box.X + x * box.Width / 24f, box.Y + y * box.Height / 24f);
        }

        static RectangleF R(RectangleF box, float x, float y, float w, float h)
        {
            return new RectangleF(box.X + x * box.Width / 24f, box.Y + y * box.Height / 24f, w * box.Width / 24f, h * box.Height / 24f);
        }

        public static void Draw(Graphics g, HudGlyph glyph, RectangleF box, Color color, bool active)
        {
            if (glyph == HudGlyph.None || box.Width <= 1f || box.Height <= 1f) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Lucide 2.0px stroke on a 24x24 grid so 13-15px icons stay airy and crisp.
            float stroke = Math.Max(1.25f, 2.0f * (box.Width / 24f));
            using (var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var fill = new SolidBrush(color))
            {
                switch (glyph)
                {
                    case HudGlyph.AppGrid:
                        for (int row = 0; row < 2; row++)
                            for (int col = 0; col < 2; col++)
                                using (var cell = Theme.Rounded(R(box, 3 + col * 11, 3 + row * 11, 7, 7), box.Width / 16))
                                    g.DrawPath(pen, cell);
                        break;
                    case HudGlyph.Pointer:
                        // Clean Lucide pointer-cursor outline (distinct and legible at 13-14px).
                        PointF[] arrow = { P(box, 5f, 3.5f), P(box, 19.5f, 11.2f), P(box, 12.8f, 13.0f), P(box, 10.6f, 19.8f) };
                        g.DrawPolygon(pen, arrow);
                        g.DrawLine(pen, P(box, 13.4f, 13.6f), P(box, 18.8f, 19.0f));
                        break;

                    case HudGlyph.LockOpen:
                        using (var body = Theme.Rounded(R(box, 4f, 11f, 16f, 10f), box.Width * 2.2f / 24f))
                            g.DrawPath(pen, body);
                        // Clearly lifted & open right-side shackle (distinct from locked padlock at 14px).
                        using (var shackle = new GraphicsPath()) {
                            shackle.AddLine(P(box, 7.5f, 11f), P(box, 7.5f, 6.8f));
                            shackle.AddArc(R(box, 7.5f, 2.2f, 9f, 9.2f), 180f, 120f);
                            g.DrawPath(pen, shackle);
                        }
                        break;

                    case HudGlyph.AppWindowPlus:
                        using (var frame = new GraphicsPath()) {
                            frame.AddLine(P(box, 13f, 20f), P(box, 4.2f, 20f));
                            frame.AddArc(R(box, 2f, 15.6f, 4.4f, 4.4f), 90f, 90f);
                            frame.AddLine(P(box, 2f, 17.8f), P(box, 2f, 6.2f));
                            frame.AddArc(R(box, 2f, 4f, 4.4f, 4.4f), 180f, 90f);
                            frame.AddLine(P(box, 4.2f, 4f), P(box, 19.8f, 4f));
                            frame.AddArc(R(box, 17.6f, 4f, 4.4f, 4.4f), 270f, 90f);
                            frame.AddLine(P(box, 22f, 6.2f), P(box, 22f, 12f));
                            g.DrawPath(pen, frame);
                        }
                        g.DrawLine(pen, P(box, 2.2f, 8.5f), P(box, 21.8f, 8.5f));
                        g.DrawLine(pen, P(box, 16f, 18.5f), P(box, 22f, 18.5f));
                        g.DrawLine(pen, P(box, 19f, 15.5f), P(box, 19f, 21.5f));
                        break;

                    case HudGlyph.Cast:
                        using (var tv = new GraphicsPath()) {
                            tv.AddLine(P(box, 2f, 8.2f), P(box, 2f, 6.2f));
                            tv.AddArc(R(box, 2f, 4f, 4.4f, 4.4f), 180f, 90f);
                            tv.AddLine(P(box, 4.2f, 4f), P(box, 19.8f, 4f));
                            tv.AddArc(R(box, 17.6f, 4f, 4.4f, 4.4f), 270f, 90f);
                            tv.AddLine(P(box, 22f, 6.2f), P(box, 22f, 17.8f));
                            tv.AddArc(R(box, 17.6f, 15.6f, 4.4f, 4.4f), 0f, 90f);
                            tv.AddLine(P(box, 19.8f, 20f), P(box, 14.2f, 20f));
                            g.DrawPath(pen, tv);
                        }
                        g.FillEllipse(fill, R(box, 1.4f, 18.4f, 2.2f, 2.2f));
                        g.DrawArc(pen, R(box, -3f, 15f, 10f, 10f), 270f, 90f);
                        g.DrawArc(pen, R(box, -7f, 11f, 18f, 18f), 270f, 90f);
                        break;

                    case HudGlyph.Ellipsis:
                        g.FillEllipse(fill, R(box, 3.0f, 10.2f, 3.6f, 3.6f));
                        g.FillEllipse(fill, R(box, 10.2f, 10.2f, 3.6f, 3.6f));
                        g.FillEllipse(fill, R(box, 17.4f, 10.2f, 3.6f, 3.6f));
                        break;

                    case HudGlyph.Maximize:
                        g.DrawLines(pen, new[] { P(box, 8f, 3f), P(box, 3f, 3f), P(box, 3f, 8f) });
                        g.DrawLines(pen, new[] { P(box, 16f, 3f), P(box, 21f, 3f), P(box, 21f, 8f) });
                        g.DrawLines(pen, new[] { P(box, 3f, 16f), P(box, 3f, 21f), P(box, 8f, 21f) });
                        g.DrawLines(pen, new[] { P(box, 21f, 16f), P(box, 21f, 21f), P(box, 16f, 21f) });
                        break;

                    case HudGlyph.Minimize:
                        g.DrawLines(pen, new[] { P(box, 3f, 8f), P(box, 8f, 8f), P(box, 8f, 3f) });
                        g.DrawLines(pen, new[] { P(box, 21f, 8f), P(box, 16f, 8f), P(box, 16f, 3f) });
                        g.DrawLines(pen, new[] { P(box, 3f, 16f), P(box, 8f, 16f), P(box, 8f, 21f) });
                        g.DrawLines(pen, new[] { P(box, 21f, 16f), P(box, 16f, 16f), P(box, 16f, 21f) });
                        break;

                    case HudGlyph.Pin:
                        // Lucide 45-degree diagonal pushpin (filled when pinned).
                        GraphicsState pinState = g.Save();
                        try {
                            float cx = box.X + box.Width / 2f, cy = box.Y + box.Height / 2f;
                            g.TranslateTransform(cx, cy);
                            g.RotateTransform(45f);
                            g.TranslateTransform(-cx, -cy);
                            PointF[] pinBody = { P(box, 9.2f, 3.5f), P(box, 14.8f, 3.5f), P(box, 14.2f, 9.8f), P(box, 17.6f, 13.4f), P(box, 6.4f, 13.4f), P(box, 9.8f, 9.8f) };
                            if (active) g.FillPolygon(fill, pinBody);
                            g.DrawPolygon(pen, pinBody);
                            g.DrawLine(pen, P(box, 12f, 13.4f), P(box, 12f, 21.2f));
                        } finally { g.Restore(pinState); }
                        break;

                    case HudGlyph.Minus:
                        g.DrawLine(pen, P(box, 5f, 12f), P(box, 19f, 12f));
                        break;

                    case HudGlyph.Close:
                        g.DrawLine(pen, P(box, 6f, 6f), P(box, 18f, 18f));
                        g.DrawLine(pen, P(box, 18f, 6f), P(box, 6f, 18f));
                        break;

                    case HudGlyph.Copy:
                        using (var front = Theme.Rounded(R(box, 9f, 9f, 12f, 12f), box.Width * 2f / 24f))
                            g.DrawPath(pen, front);
                        using (var back = new GraphicsPath()) {
                            back.AddLine(P(box, 5f, 15f), P(box, 4.2f, 15f));
                            back.AddArc(R(box, 3f, 12.6f, 2.4f, 2.4f), 90f, 90f);
                            back.AddLine(P(box, 3f, 13.8f), P(box, 3f, 4.2f));
                            back.AddArc(R(box, 3f, 3f, 2.4f, 2.4f), 180f, 90f);
                            back.AddLine(P(box, 4.2f, 3f), P(box, 13.8f, 3f));
                            back.AddArc(R(box, 12.6f, 3f, 2.4f, 2.4f), 270f, 90f);
                            back.AddLine(P(box, 15f, 4.2f), P(box, 15f, 5f));
                            g.DrawPath(pen, back);
                        }
                        break;

                    case HudGlyph.ExternalLink:
                        using (var ext = new GraphicsPath()) {
                            ext.AddLine(P(box, 18f, 13.5f), P(box, 18f, 18.8f));
                            ext.AddArc(R(box, 15.6f, 17.6f, 2.4f, 2.4f), 0f, 90f);
                            ext.AddLine(P(box, 16.8f, 20f), P(box, 5.2f, 20f));
                            ext.AddArc(R(box, 4f, 17.6f, 2.4f, 2.4f), 90f, 90f);
                            ext.AddLine(P(box, 4f, 18.8f), P(box, 4f, 7.2f));
                            ext.AddArc(R(box, 4f, 6f, 2.4f, 2.4f), 180f, 90f);
                            ext.AddLine(P(box, 5.2f, 6f), P(box, 10.5f, 6f));
                            g.DrawPath(pen, ext);
                        }
                        g.DrawLines(pen, new[] { P(box, 15f, 3f), P(box, 21f, 3f), P(box, 21f, 9f) });
                        g.DrawLine(pen, P(box, 10f, 14f), P(box, 21f, 3f));
                        break;

                    case HudGlyph.Check:
                        g.DrawLines(pen, new[] { P(box, 4.5f, 12.5f), P(box, 9.5f, 17.5f), P(box, 19.5f, 6.5f) });
                        break;

                    case HudGlyph.ChevronDown:
                        g.DrawLines(pen, new[] { P(box, 6.5f, 9.5f), P(box, 12f, 15f), P(box, 17.5f, 9.5f) });
                        break;

                    case HudGlyph.Monitor:
                        using (var mon = Theme.Rounded(R(box, 2.5f, 3.5f, 19f, 13f), box.Width * 2f / 24f))
                            g.DrawPath(pen, mon);
                        g.DrawLine(pen, P(box, 8f, 20.5f), P(box, 16f, 20.5f));
                        g.DrawLine(pen, P(box, 12f, 16.5f), P(box, 12f, 20.5f));
                        break;

                    case HudGlyph.Refresh:
                        g.DrawArc(pen, R(box, 3.5f, 3.5f, 17f, 17f), 205f, 135f);
                        g.DrawLines(pen, new[] { P(box, 16.5f, 3.5f), P(box, 20.5f, 4.2f), P(box, 19.8f, 8.2f) });
                        g.DrawArc(pen, R(box, 3.5f, 3.5f, 17f, 17f), 25f, 135f);
                        g.DrawLines(pen, new[] { P(box, 7.5f, 20.5f), P(box, 3.5f, 19.8f), P(box, 4.2f, 15.8f) });
                        break;

                    case HudGlyph.ShieldCheck:
                        PointF[] shield = { P(box, 12f, 2.8f), P(box, 19.5f, 5.8f), P(box, 19.0f, 13.0f), P(box, 12f, 21.0f), P(box, 5.0f, 13.0f), P(box, 4.5f, 5.8f) };
                        g.DrawPolygon(pen, shield);
                        g.DrawLines(pen, new[] { P(box, 8.8f, 12f), P(box, 11.2f, 14.5f), P(box, 15.6f, 9.5f) });
                        break;

                    case HudGlyph.Play:
                        PointF[] tri = { P(box, 7.2f, 4.5f), P(box, 19.5f, 12f), P(box, 7.2f, 19.5f) };
                        g.FillPolygon(fill, tri);
                        g.DrawPolygon(pen, tri);
                        break;

                    case HudGlyph.AppWindow:
                        using (var win = Theme.Rounded(R(box, 2.5f, 4f, 19f, 16f), box.Width * 2.2f / 24f))
                            g.DrawPath(pen, win);
                        g.DrawLine(pen, P(box, 2.7f, 8.8f), P(box, 21.3f, 8.8f));
                        break;

                    case HudGlyph.ChevronRight:
                        g.DrawLines(pen, new[] { P(box, 9.5f, 6.5f), P(box, 15f, 12f), P(box, 9.5f, 17.5f) });
                        break;

                    case HudGlyph.Power:
                        g.DrawLine(pen, P(box, 12f, 2.5f), P(box, 12f, 11.5f));
                        g.DrawArc(pen, R(box, 4.5f, 5.5f, 15f, 15f), -48f, 276f);
                        break;

                    case HudGlyph.Info:
                        g.DrawEllipse(pen, R(box, 3f, 3f, 18f, 18f));
                        g.DrawLine(pen, P(box, 12f, 11.5f), P(box, 12f, 16.5f));
                        g.FillEllipse(fill, R(box, 10.9f, 7.1f, 2.2f, 2.2f));
                        break;

                    case HudGlyph.AlertCircle:
                        g.DrawEllipse(pen, R(box, 3f, 3f, 18f, 18f));
                        g.DrawLine(pen, P(box, 12f, 7.5f), P(box, 12f, 12.8f));
                        g.FillEllipse(fill, R(box, 10.9f, 15.1f, 2.2f, 2.2f));
                        break;
                }
            }
        }
    }
}
