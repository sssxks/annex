using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace Annex.Hud
{
    enum ViewerInputMode { ViewOnly, Takeover }

    enum HudGlyph
    {
        None,
        Pointer,
        LockOpen,
        AppWindowPlus,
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
        ChevronRight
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
        public static readonly Color IconHover = Pick(Color.FromArgb(30, 255, 255, 255), SystemColors.Highlight);
        public static readonly Color IconActive = Pick(Color.FromArgb(42, 255, 255, 255), SystemColors.Highlight);
        public static readonly Color DangerSoft = Pick(Color.FromArgb(40, 243, 139, 168), SystemColors.Window);
        public static readonly Color CloseHover = Pick(Color.FromArgb(226, 243, 139, 168), SystemColors.Highlight);
    }

    // Soft multi-pass feathered ARGB drop shadows painted in 1x logical CSS coordinates.
    static class HudShadow
    {
        public static void DrawRounded(Graphics g, RectangleF rect, float radius, float yOffset, float blur, int maxAlpha)
        {
            const int steps = 7;
            for (int i = steps; i >= 1; i--) {
                float t = i / (float)steps;
                float spread = blur * t;
                float dy = yOffset * (0.35f + 0.65f * t);
                int alpha = Math.Max(1, (int)Math.Round(maxAlpha * (1f - t) * (1f - t) * 0.42f + 2f));
                var r = new RectangleF(rect.X - spread * 0.55f, rect.Y + dy - spread * 0.35f,
                    rect.Width + spread * 1.1f, rect.Height + spread * 0.9f);
                using (var path = Theme.Rounded(r, radius + spread * 0.45f))
                using (var br = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0)))
                    g.FillPath(br, path);
            }
        }

        public static void DrawEllipse(Graphics g, RectangleF rect, float yOffset, float blur, int maxAlpha)
        {
            const int steps = 5;
            for (int i = steps; i >= 1; i--) {
                float t = i / (float)steps;
                float spread = blur * t;
                float dy = yOffset * (0.35f + 0.65f * t);
                int alpha = Math.Max(1, (int)Math.Round(maxAlpha * (1f - t) * (1f - t) * 0.45f + 2f));
                var r = new RectangleF(rect.X - spread * 0.5f, rect.Y + dy - spread * 0.35f,
                    rect.Width + spread, rect.Height + spread);
                using (var br = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0)))
                    g.FillEllipse(br, r);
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
                }
            }
        }
    }
}
