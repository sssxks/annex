using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Annex.Hud
{
    enum ViewerInputMode { ViewOnly, Takeover }

    enum HudGlyph
    {
        None, Pointer, LockOpen, AppWindowPlus, AppGrid, Cast, Ellipsis, Maximize, Minimize,
        Pin, Minus, Close, Copy, ExternalLink, Check, ChevronDown, Monitor, Refresh, Pulse, ShieldCheck,
        Play, AppWindow, ChevronRight, Wrench, Power, Search
    }

    static class HudPalette
    {
        static Color Pick(Color dark, Color system) => Theme.HighContrast ? system : dark;
        public static readonly Color AppBg = Theme.Background;
        public static readonly Color Elevated = Theme.Surface;
        public static readonly Color Hover = Pick(Color.FromArgb(37, 42, 57), SystemColors.Highlight);
        public static readonly Color HudGlass = Pick(Color.FromArgb(222, 13, 15, 20), SystemColors.Window);
        public static readonly Color CornerGlass = Pick(Color.FromArgb(178, 13, 15, 20), SystemColors.Window);
        public static readonly Color Dialog = Pick(Color.FromArgb(19, 22, 30), SystemColors.Window);
        public static readonly Color PopoverGlass = Pick(Color.FromArgb(245, Dialog), SystemColors.Window);
        public static readonly Color Hairline = Pick(Color.FromArgb(34, 255, 255, 255), SystemColors.WindowText);
        public static readonly Color StrongBorder = Theme.Border;
        public static readonly Color OffWhite = Pick(Color.FromArgb(245, 235, 241, 255), SystemColors.Highlight);
        public static readonly Color PureWhite = Pick(Color.FromArgb(255, 255, 255), SystemColors.HighlightText);
        public static readonly Color AccentSoft = Pick(Color.FromArgb(42, Theme.Accent), SystemColors.Highlight);
        public static readonly Color SelectedIcon = Pick(Theme.Accent, SystemColors.HighlightText);
        public static readonly Color IconHover = Pick(Color.FromArgb(30, 255, 255, 255), SystemColors.Highlight);
        public static readonly Color IconActive = Pick(Color.FromArgb(42, 255, 255, 255), SystemColors.Highlight);
        public static readonly Color DangerSoft = Pick(Color.FromArgb(40, 243, 139, 168), SystemColors.Window);
        public static readonly Color CloseHover = Pick(Color.FromArgb(226, 243, 139, 168), SystemColors.Highlight);
    }

    // True Gaussian-approximated (3-pass separable box blur) ARGB drop shadows with interior glass knockout.
    static class HudShadow
    {
        static void DrawWithContact(float yOffset, float blur, int maxAlpha, Action<float, float, int> draw)
        {
            draw(yOffset, blur, maxAlpha);
            int contactAlpha = Math.Min(108, (int)Math.Round(maxAlpha * 0.62f));
            if (contactAlpha > 0) draw(Math.Max(1f, yOffset * 0.2f), Math.Max(3f, blur * 0.25f), contactAlpha);
        }

        public static void DrawRounded(Graphics g, RectangleF rect, float radius, float yOffset, float blur, int maxAlpha)
        {
            if (rect.Width <= 0f || rect.Height <= 0f || maxAlpha <= 0) return;
            DrawMasked(g, rect, yOffset, blur, maxAlpha, (mg, br) => { using (var path = Theme.Rounded(rect, radius)) mg.FillPath(br, path); });
        }

        public static void DrawLayeredRounded(Graphics g, RectangleF rect, float radius, float yOffset, float blur, int maxAlpha)
        {
            if (rect.Width > 0f && rect.Height > 0f && maxAlpha > 0)
                DrawWithContact(yOffset, blur, maxAlpha, (y, b, a) => DrawRounded(g, rect, radius, y, b, a));
        }

        public static void DrawEllipses(Graphics g, RectangleF[] rects, int count, float yOffset, float blur, int maxAlpha)
        {
            if (rects == null || count <= 0 || maxAlpha <= 0) return;
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < count; i++) {
                RectangleF r = rects[i];
                if (r.Width <= 0f || r.Height <= 0f) continue;
                minX = Math.Min(minX, r.Left); minY = Math.Min(minY, r.Top); maxX = Math.Max(maxX, r.Right); maxY = Math.Max(maxY, r.Bottom);
            }
            if (minX >= maxX || minY >= maxY) return;
            DrawMasked(g, new RectangleF(minX, minY, maxX - minX, maxY - minY), yOffset, blur, maxAlpha, (mg, br) => {
                for (int i = 0; i < count; i++) if (rects[i].Width > 0f && rects[i].Height > 0f) mg.FillEllipse(br, rects[i]);
            });
        }

        public static void DrawLayeredEllipses(Graphics g, RectangleF[] rects, int count, float yOffset, float blur, int maxAlpha)
        {
            if (rects != null && count > 0 && maxAlpha > 0)
                DrawWithContact(yOffset, blur, maxAlpha, (y, b, a) => DrawEllipses(g, rects, count, y, b, a));
        }

        static void DrawMasked(Graphics g, RectangleF logicalBounds, float yOffset, float blur, int maxAlpha, Action<Graphics, Brush> fillShapes)
        {
            float sx, sy, tx, ty;
            using (Matrix xform = g.Transform) {
                float[] m = xform.Elements;
                sx = Math.Abs(m[0]) > 0.01f ? m[0] : 1f; sy = Math.Abs(m[3]) > 0.01f ? m[3] : sx; tx = m[4]; ty = m[5];
            }
            GaussianBoxRadii(Math.Max(0.25f, blur * 0.5f * Math.Abs(sx)), out int r0, out int r1, out int r2);
            int support = r0 + r1 + r2 + 2;
            float offsetYPx = yOffset * sy;
            float devLeft = logicalBounds.Left * sx + tx, devTop = logicalBounds.Top * sy + ty;
            float devRight = logicalBounds.Right * sx + tx, devBottom = logicalBounds.Bottom * sy + ty;
            int bx = (int)Math.Floor(devLeft) - support, by = (int)Math.Floor(Math.Min(devTop, devTop + offsetYPx)) - support;
            int bw = (int)Math.Ceiling(devRight) + support - bx, bh = (int)Math.Ceiling(Math.Max(devBottom, devBottom + offsetYPx)) + support - by;
            if (bw <= 0 || bh <= 0) return;

            using (var bmp = new Bitmap(bw, bh, PixelFormat.Format32bppPArgb)) {
                using (var mg = Graphics.FromImage(bmp)) {
                    mg.Clear(Color.Transparent); mg.SmoothingMode = SmoothingMode.AntiAlias;
                    mg.TranslateTransform(tx - bx, ty - by); mg.ScaleTransform(sx, sy);
                    using (var white = new SolidBrush(Color.White)) fillShapes(mg, white);
                }

                BitmapData data = bmp.LockBits(new Rectangle(0, 0, bw, bh), ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
                try {
                    int stride = data.Stride, count = bw * bh;
                    byte[] raw = new byte[stride * bh], shapeAlpha = new byte[count];
                    Marshal.Copy(data.Scan0, raw, 0, raw.Length);
                    for (int y = 0; y < bh; y++)
                        for (int x = 0; x < bw; x++) shapeAlpha[y * bw + x] = raw[y * stride + 3 + x * 4];

                    int[] bufA = new int[count], bufB = new int[count];
                    int dyFloor = (int)Math.Floor(offsetYPx), frac = (int)Math.Round((offsetYPx - dyFloor) * 256f), invFrac = 256 - frac;
                    for (int y = 0; y < bh; y++) {
                        int sy0 = y - dyFloor, sy1 = sy0 - 1, dstRow = y * bw;
                        bool in0 = sy0 >= 0 && sy0 < bh, in1 = frac > 0 && sy1 >= 0 && sy1 < bh;
                        if (in0 && in1) for (int x = 0; x < bw; x++) bufA[dstRow + x] = shapeAlpha[sy0 * bw + x] * invFrac + shapeAlpha[sy1 * bw + x] * frac;
                        else if (in0) for (int x = 0; x < bw; x++) bufA[dstRow + x] = shapeAlpha[sy0 * bw + x] * invFrac;
                        else if (in1) for (int x = 0; x < bw; x++) bufA[dstRow + x] = shapeAlpha[sy1 * bw + x] * frac;
                    }

                    if (r0 > 0) BoxBlurSeparable(bufA, bufB, bw, bh, r0);
                    if (r1 > 0) BoxBlurSeparable(bufA, bufB, bw, bh, r1);
                    if (r2 > 0) BoxBlurSeparable(bufA, bufB, bw, bh, r2);

                    int alphaCap = Math.Max(0, Math.Min(255, maxAlpha));
                    Array.Clear(raw, 0, raw.Length);
                    for (int y = 0; y < bh; y++) {
                        int rowRaw = y * stride + 3, rowSrc = y * bw;
                        for (int x = 0; x < bw; x++) {
                            int idx = rowSrc + x, sa = (bufA[idx] * alphaCap + 32640) / 65280;
                            if (sa <= 0) continue;
                            int cov = shapeAlpha[idx];
                            if (cov >= 255) continue;
                            if (cov > 192) sa = (sa * (255 - cov) + 31) / 63;
                            if (sa > 0) raw[rowRaw + x * 4] = (byte)(sa > 255 ? 255 : sa);
                        }
                    }
                    Marshal.Copy(raw, 0, data.Scan0, raw.Length);
                } finally { bmp.UnlockBits(data); }

                GraphicsState saved = g.Save();
                try { g.ResetTransform(); g.DrawImageUnscaled(bmp, bx, by); }
                finally { g.Restore(saved); }
            }
        }

        static void GaussianBoxRadii(float sigma, out int r0, out int r1, out int r2)
        {
            if (sigma <= 0.25f) { r0 = r1 = r2 = 0; return; }
            int wl = Math.Max(1, (int)Math.Floor(Math.Sqrt(4.0 * sigma * sigma + 1.0)));
            if ((wl & 1) == 0) wl = Math.Max(1, wl - 1);
            int wu = wl + 2, m = Math.Max(0, Math.Min(3, (int)Math.Round((12.0 * sigma * sigma - 3.0 * wl * wl - 12.0 * wl - 9.0) / (-4.0 * wl - 4.0))));
            int rl = (wl - 1) / 2, ru = (wu - 1) / 2;
            r0 = m > 0 ? rl : ru; r1 = m > 1 ? rl : ru; r2 = m > 2 ? rl : ru;
        }

        static void BoxBlurSeparable(int[] src, int[] tmp, int w, int h, int radius)
        {
            int div = radius * 2 + 1, half = div / 2;
            for (int y = 0; y < h; y++) {
                int row = y * w, sum = 0, end = Math.Min(w - 1, radius);
                for (int k = 0; k <= end; k++) sum += src[row + k];
                for (int x = 0; x < w; x++) {
                    tmp[row + x] = (sum + half) / div;
                    if (x + radius + 1 < w) sum += src[row + x + radius + 1];
                    if (x - radius >= 0) sum -= src[row + x - radius];
                }
            }
            for (int x = 0; x < w; x++) {
                int sum = 0, end = Math.Min(h - 1, radius);
                for (int k = 0; k <= end; k++) sum += tmp[k * w + x];
                for (int y = 0; y < h; y++) {
                    src[y * w + x] = (sum + half) / div;
                    if (y + radius + 1 < h) sum += tmp[(y + radius + 1) * w + x];
                    if (y - radius >= 0) sum -= tmp[(y - radius) * w + x];
                }
            }
        }
    }

    static class HudChrome
    {
        public static void DrawGlassBorder(Graphics g, GraphicsPath path, RectangleF bounds, float width = 1f)
        {
            if (g == null || path == null || width <= 0f) return;
            if (Theme.HighContrast || bounds.Height <= 1f || bounds.Width <= 1f) {
                using (var pen = new Pen(HudPalette.Hairline, width)) g.DrawPath(pen, path);
                return;
            }
            float pad = Math.Max(0.5f, width * 0.5f);
            using (var brush = new LinearGradientBrush(new PointF(bounds.X, bounds.Top - pad), new PointF(bounds.X, bounds.Bottom + pad), Color.FromArgb(48, 255, 255, 255), Color.FromArgb(14, 255, 255, 255)) { WrapMode = WrapMode.TileFlipXY })
            using (var pen = new Pen(brush, width)) g.DrawPath(pen, path);
        }
    }

    // Data-driven Lucide 24x24 vector icon renderer.
    // Commands (semicolon-separated): L line, M polyline, P polygon, F filled+stroked polygon,
    // R rounded rect (x y w h r), A arc (x y w h start sweep), E filled ellipse,
    // C connected path (space-separated sub-ops: l x1 y1 x2 y2, a x y w h start sweep).
    static class HudIcons
    {
        static readonly Dictionary<HudGlyph, string> Specs = new Dictionary<HudGlyph, string> {
            [HudGlyph.AppGrid] = "R 3 3 7 7 1.5;R 14 3 7 7 1.5;R 3 14 7 7 1.5;R 14 14 7 7 1.5",
            [HudGlyph.Pointer] = "P 5 3.5 19.5 11.2 12.8 13 10.6 19.8;L 13.4 13.6 18.8 19",
            [HudGlyph.LockOpen] = "R 4 11 16 10 2.2;C l 7.5 11 7.5 6.8 a 7.5 2.2 9 9.2 180 120",
            [HudGlyph.AppWindowPlus] = "C l 13 20 4.2 20 a 2 15.6 4.4 4.4 90 90 l 2 17.8 2 6.2 a 2 4 4.4 4.4 180 90 l 4.2 4 19.8 4 a 17.6 4 4.4 4.4 270 90 l 22 6.2 22 12;L 2.2 8.5 21.8 8.5;L 16 18.5 22 18.5;L 19 15.5 19 21.5",
            [HudGlyph.Cast] = "C l 2 8.2 2 6.2 a 2 4 4.4 4.4 180 90 l 4.2 4 19.8 4 a 17.6 4 4.4 4.4 270 90 l 22 6.2 22 17.8 a 17.6 15.6 4.4 4.4 0 90 l 19.8 20 14.2 20;E 1.4 18.4 2.2 2.2;A -3 15 10 10 270 90;A -7 11 18 18 270 90",
            [HudGlyph.Ellipsis] = "E 3 10.2 3.6 3.6;E 10.2 10.2 3.6 3.6;E 17.4 10.2 3.6 3.6",
            [HudGlyph.Maximize] = "M 8 3 3 3 3 8;M 16 3 21 3 21 8;M 3 16 3 21 8 21;M 21 16 21 21 16 21",
            [HudGlyph.Minimize] = "M 3 8 8 8 8 3;M 21 8 16 8 16 3;M 3 16 8 16 8 21;M 21 16 16 16 16 21",
            [HudGlyph.Minus] = "L 5 12 19 12",
            [HudGlyph.Close] = "L 6 6 18 18;L 18 6 6 18",
            [HudGlyph.Copy] = "R 9 9 12 12 2;C l 5 15 4.2 15 a 3 12.6 2.4 2.4 90 90 l 3 13.8 3 4.2 a 3 3 2.4 2.4 180 90 l 4.2 3 13.8 3 a 12.6 3 2.4 2.4 270 90 l 15 4.2 15 5",
            [HudGlyph.ExternalLink] = "C l 18 13.5 18 18.8 a 15.6 17.6 2.4 2.4 0 90 l 16.8 20 5.2 20 a 4 17.6 2.4 2.4 90 90 l 4 18.8 4 7.2 a 4 6 2.4 2.4 180 90 l 5.2 6 10.5 6;M 15 3 21 3 21 9;L 10 14 21 3",
            [HudGlyph.Check] = "M 4.5 12.5 9.5 17.5 19.5 6.5",
            [HudGlyph.ChevronDown] = "M 6.5 9.5 12 15 17.5 9.5",
            [HudGlyph.Search] = "A 3 3 14 14 0 360;L 15 15 21 21",
            [HudGlyph.Monitor] = "R 2.5 3.5 19 13 2;L 8 20.5 16 20.5;L 12 16.5 12 20.5",
            [HudGlyph.Pulse] = "M 2 12 7 12 10 4 14 20 17 12 22 12",
            [HudGlyph.Refresh] = "A 3.5 3.5 17 17 205 135;M 16.5 3.5 20.5 4.2 19.8 8.2;A 3.5 3.5 17 17 25 135;M 7.5 20.5 3.5 19.8 4.2 15.8",
            [HudGlyph.ShieldCheck] = "P 12 2.8 19.5 5.8 19 13 12 21 5 13 4.5 5.8;M 8.8 12 11.2 14.5 15.6 9.5",
            [HudGlyph.AppWindow] = "R 2.5 4 19 16 2.2;L 2.7 8.8 21.3 8.8",
            [HudGlyph.ChevronRight] = "M 9.5 6.5 15 12 9.5 17.5",
            [HudGlyph.Wrench] = "M 20.7 7.5 16.5 11.5 12.5 7.5 16.5 3.3;A 9.5 3 11.5 11.5 208 75;A 9.5 3 11.5 11.5 348 131;M 9.9 10.8 3.4 17.3 3.4 20.6 6.7 20.6 13.2 14.1",
            [HudGlyph.Power] = "L 12 2.5 12 11.5;A 4.5 5.5 15 15 -48 276",
        };

        static float N(string s) => float.Parse(s, CultureInfo.InvariantCulture);
        static PointF P(RectangleF b, float x, float y) => new PointF(b.X + x * b.Width / 24f, b.Y + y * b.Height / 24f);
        static RectangleF R(RectangleF b, float x, float y, float w, float h) => new RectangleF(b.X + x * b.Width / 24f, b.Y + y * b.Height / 24f, w * b.Width / 24f, h * b.Height / 24f);

        static PointF[] Pts(RectangleF box, string[] tok, int start)
        {
            var pts = new PointF[(tok.Length - start) / 2];
            for (int i = 0; i < pts.Length; i++) pts[i] = P(box, N(tok[start + i * 2]), N(tok[start + i * 2 + 1]));
            return pts;
        }

        public static void Draw(Graphics g, HudGlyph glyph, RectangleF box, Color color, bool active)
        {
            if (glyph == HudGlyph.None || box.Width <= 1f || box.Height <= 1f) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float stroke = Math.Max(1.25f, 2.0f * (box.Width / 24f));
            using (var pen = new Pen(color, stroke) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            using (var fill = new SolidBrush(color)) {
                if (glyph == HudGlyph.Play) {
                    using (var triangle = new GraphicsPath()) {
                        triangle.AddBezier(P(box, 4.5f, 4.3f), P(box, 4.5f, 2.3f), P(box, 6.6f, 1.2f), P(box, 8.3f, 2.2f));
                        triangle.AddLine(P(box, 8.3f, 2.2f), P(box, 20.4f, 9.9f));
                        triangle.AddBezier(P(box, 20.4f, 9.9f), P(box, 22f, 10.9f), P(box, 22f, 13.1f), P(box, 20.4f, 14.1f));
                        triangle.AddLine(P(box, 20.4f, 14.1f), P(box, 8.3f, 21.8f));
                        triangle.AddBezier(P(box, 8.3f, 21.8f), P(box, 6.6f, 22.8f), P(box, 4.5f, 21.7f), P(box, 4.5f, 19.7f));
                        triangle.CloseFigure();
                        g.FillPath(fill, triangle);
                    }
                    return;
                }
                if (glyph == HudGlyph.Pin) {
                    GraphicsState saved = g.Save();
                    try {
                        float cx = box.X + box.Width / 2f, cy = box.Y + box.Height / 2f;
                        g.TranslateTransform(cx, cy); g.RotateTransform(45f); g.TranslateTransform(-cx, -cy);
                        PointF[] pin = { P(box, 9.2f, 3.5f), P(box, 14.8f, 3.5f), P(box, 14.2f, 9.8f), P(box, 17.6f, 13.4f), P(box, 6.4f, 13.4f), P(box, 9.8f, 9.8f) };
                        if (active) g.FillPolygon(fill, pin);
                        g.DrawPolygon(pen, pin);
                        g.DrawLine(pen, P(box, 12f, 13.4f), P(box, 12f, 21.2f));
                    } finally { g.Restore(saved); }
                    return;
                }
                if (!Specs.TryGetValue(glyph, out string spec)) return;
                foreach (string cmd in spec.Split(';')) {
                    string[] t = cmd.Split(' ');
                    switch (t[0]) {
                        case "L": g.DrawLine(pen, P(box, N(t[1]), N(t[2])), P(box, N(t[3]), N(t[4]))); break;
                        case "M": g.DrawLines(pen, Pts(box, t, 1)); break;
                        case "P": g.DrawPolygon(pen, Pts(box, t, 1)); break;
                        case "F": { PointF[] poly = Pts(box, t, 1); g.FillPolygon(fill, poly); g.DrawPolygon(pen, poly); break; }
                        case "R": using (var p = Theme.Rounded(R(box, N(t[1]), N(t[2]), N(t[3]), N(t[4])), box.Width * N(t[5]) / 24f)) g.DrawPath(pen, p); break;
                        case "A": g.DrawArc(pen, R(box, N(t[1]), N(t[2]), N(t[3]), N(t[4])), N(t[5]), N(t[6])); break;
                        case "E": g.FillEllipse(fill, R(box, N(t[1]), N(t[2]), N(t[3]), N(t[4]))); break;
                        case "C":
                            using (var path = new GraphicsPath()) {
                                for (int i = 1; i < t.Length;) {
                                    if (t[i] == "l") { path.AddLine(P(box, N(t[i + 1]), N(t[i + 2])), P(box, N(t[i + 3]), N(t[i + 4]))); i += 5; }
                                    else { path.AddArc(R(box, N(t[i + 1]), N(t[i + 2]), N(t[i + 3]), N(t[i + 4])), N(t[i + 5]), N(t[i + 6])); i += 7; }
                                }
                                g.DrawPath(pen, path);
                            }
                            break;
                    }
                }
            }
        }
    }
}
