using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

enum ViewerInputMode { ViewOnly, Takeover }

enum HudGlyph
{
    None,
    Pointer,
    LockOpen,
    Lock,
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

// Pixel-unit font cache: uses true Segoe UI Variable Text / Semibold (Regular, never faux-bold)
// and Cascadia Mono -> Consolas, paired with StringFormat.GenericTypographic so HUD text matches CSS 1:1.
static class HudFonts
{
    static readonly Dictionary<string, Font> cache = new Dictionary<string, Font>();
    static readonly string uiFamily = "Segoe UI";
    static readonly string semiboldFamily = PickInstalled("Segoe UI Semibold", "Segoe UI");
    static readonly string monoFamily = PickInstalled("Cascadia Mono", "Consolas");

    static string PickInstalled(string preferred, string fallback)
    {
        try {
            using (var probe = new FontFamily(preferred)) return probe.Name;
        } catch { return fallback; }
    }

    public static Font Ui(float cssPx, float scale = 1f) { return Get(uiFamily, cssPx, FontStyle.Regular, scale); }
    public static Font Semibold(float cssPx, float scale = 1f)
    {
        FontStyle st = semiboldFamily.IndexOf("Semibold", StringComparison.OrdinalIgnoreCase) >= 0 ? FontStyle.Regular : FontStyle.Bold;
        return Get(semiboldFamily, cssPx, st, scale);
    }
    public static Font Mono(float cssPx, float scale = 1f) { return Get(monoFamily, cssPx, FontStyle.Regular, scale); }

    public static Font Get(string family, float cssPx, FontStyle style)
    {
        return Get(family, cssPx, style, 1f);
    }

    public static Font Get(string family, float cssPx, FontStyle style, float scale)
    {
        float s = scale > 0.25f ? scale : 1f;
        float px = Math.Max(6f, (float)Math.Round(cssPx * s * 4f) / 4f);
        string key = family + "|" + px.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "|" + ((int)style);
        Font font;
        if (!cache.TryGetValue(key, out font)) {
            font = new Font(family, px, style, GraphicsUnit.Pixel);
            cache[key] = font;
        }
        return font;
    }

    public static StringFormat Typographic(StringAlignment align = StringAlignment.Near, bool ellipsis = false)
    {
        var sf = new StringFormat(StringFormat.GenericTypographic) {
            Alignment = align,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        if (ellipsis) sf.Trimming = StringTrimming.EllipsisCharacter;
        return sf;
    }

    public static SizeF Measure(Graphics g, string text, Font font)
    {
        if (string.IsNullOrEmpty(text)) return SizeF.Empty;
        using (var sf = Typographic()) {
            SizeF sz = g.MeasureString(text, font, new PointF(0, 0), sf);
            return new SizeF(sz.Width + 0.8f, sz.Height);
        }
    }
}

static class HudWin32
{
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WM_MOUSEACTIVATE = 0x0021;
    public const int MA_NOACTIVATE = 3;
    public const int SW_SHOWNOACTIVATE = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE { public int CX, CY; public SIZE(int cx, int cy) { CX = cx; CY = cy; } }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern IntPtr CreateCompatibleDC(IntPtr hDC);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    public static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    public static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
    static readonly IntPtr HWND_TOP = IntPtr.Zero;

    public static Point PointFromLParam(IntPtr lParam)
    {
        long lp = lParam.ToInt64();
        return new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
    }

    public static void MoveWindowNoRepaint(IntPtr hwnd, int x, int y)
    {
        if (hwnd != IntPtr.Zero) SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    public static void BringToFrontNoActivate(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MARGINS { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    public static void SetCornerPreference(IntPtr hwnd, bool rounded)
    {
        try {
            int pref = rounded ? 2 : 1;
            DwmSetWindowAttribute(hwnd, 33, ref pref, 4);
        } catch { }
    }

    public static void SetBorderColor(IntPtr hwnd, Color color)
    {
        try {
            int colorRef = color.R | (color.G << 8) | (color.B << 16);
            DwmSetWindowAttribute(hwnd, 34, ref colorRef, 4);
        } catch { }
    }

    public static void ResetBorderColor(IntPtr hwnd)
    {
        try {
            int def = unchecked((int)0xFFFFFFFF); // DWMWA_COLOR_DEFAULT (native Windows 11 OS border)
            DwmSetWindowAttribute(hwnd, 34, ref def, 4);
        } catch { }
    }

    public static void HideBorderColor(IntPtr hwnd)
    {
        try {
            int none = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
            DwmSetWindowAttribute(hwnd, 34, ref none, 4);
        } catch { }
    }

    public static void EnableDwmShadow(IntPtr hwnd)
    {
        try {
            var m = new MARGINS { Left = 0, Right = 0, Top = 0, Bottom = 1 };
            DwmExtendFrameIntoClientArea(hwnd, ref m);
        } catch { }
    }

    public static void CommitLayeredHdc(IntPtr hwnd, Point screenLocation, IntPtr srcHdc, Size size, byte masterAlpha)
    {
        if (hwnd == IntPtr.Zero || srcHdc == IntPtr.Zero || size.Width <= 0 || size.Height <= 0) return;
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return;
        try {
            var dst = new POINT(screenLocation.X, screenLocation.Y);
            var sz = new SIZE(size.Width, size.Height);
            var src = new POINT(0, 0);
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = masterAlpha, AlphaFormat = 1 };
            UpdateLayeredWindow(hwnd, screenDc, ref dst, ref sz, srcHdc, ref src, 0, ref blend, 2);
        } finally {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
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

    public static void Draw(Graphics g, HudGlyph glyph, RectangleF box, Color color, float scale, bool active)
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

                case HudGlyph.Lock:
                    using (var body = Theme.Rounded(R(box, 5f, 11f, 14f, 10f), box.Width * 2f / 24f))
                        g.DrawPath(pen, body);
                    using (var shackle = new GraphicsPath()) {
                        shackle.AddLine(P(box, 7f, 11f), P(box, 7f, 7f));
                        shackle.AddArc(R(box, 7f, 2.2f, 10f, 9.6f), 180f, 180f);
                        shackle.AddLine(P(box, 17f, 7f), P(box, 17f, 11f));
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

// Animated dark layered tooltip matching [data-tip] in shared.css.
sealed class AnimatedDarkTip : Form
{
    readonly Timer anim = new Timer { Interval = 16 };
    string tipText = "", shortcutText = "";
    Point anchorScreen;
    float tipScale = 1f;
    bool placeBelow, alignRight;
    long hoverSince;
    float progress;
    bool showing;

    public AnimatedDarkTip()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        anim.Tick += OnTick;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= HudWin32.WS_EX_LAYERED | HudWin32.WS_EX_TRANSPARENT | HudWin32.WS_EX_TOOLWINDOW | HudWin32.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public void ShowFor(Point anchor, string text, string shortcut, bool below, bool rightAlign, float scale)
    {
        if (string.IsNullOrEmpty(text)) { HideTip(); return; }
        float s = scale > 0.25f ? scale : Theme.Scale(this);
        if (showing && tipText == text && shortcutText == (shortcut ?? "") && Math.Abs(anchorScreen.X - anchor.X) <= 2 && Math.Abs(anchorScreen.Y - anchor.Y) <= 2 && Math.Abs(tipScale - s) < 0.01f) return;
        tipText = text;
        shortcutText = shortcut ?? "";
        anchorScreen = anchor;
        tipScale = s;
        placeBelow = below;
        alignRight = rightAlign;
        hoverSince = Environment.TickCount;
        progress = 0f;
        showing = true;
        if (!IsHandleCreated) CreateHandle();
        anim.Start();
    }

    public void HideTip()
    {
        showing = false;
        anim.Stop();
        if (IsHandleCreated && Visible) Hide();
    }

    void OnTick(object sender, EventArgs e)
    {
        if (!showing) { HideTip(); return; }
        long elapsed = unchecked((uint)(Environment.TickCount - (int)hoverSince));
        if (elapsed < 120) return;
        progress = Math.Min(1f, (elapsed - 120) / 120f);
        float eased = 1f - (1f - progress) * (1f - progress);
        Render(eased);
        if (progress >= 1f) anim.Stop();
    }

    void Render(float eased)
    {
        float scale = tipScale > 0.25f ? tipScale : Theme.Scale(this);
        SizeF tf = HudText.Measure(tipText, HudFontStyle.Ui, 11.5f);
        float textW = tf.Width, textH = tf.Height, keyW = 0f, keyH = 0f;
        if (shortcutText.Length > 0) {
            SizeF kf = HudText.Measure(shortcutText, HudFontStyle.Mono, 10.5f);
            keyW = kf.Width + 10f; keyH = Math.Max(17f, kf.Height + 3f);
        }
        float padX = 9f, padY = 5f, gap = shortcutText.Length > 0 ? 7f : 0f;
        float lw = padX * 2f + textW + gap + keyW;
        float lh = Math.Max(textH, keyH) + padY * 2f;
        const float spL = 12f, spT = 6f, spR = 12f, spB = 16f;
        int cw = (int)Math.Ceiling(lw * scale), ch = (int)Math.Ceiling(lh * scale);
        int bw = (int)Math.Ceiling((lw + spL + spR) * scale), bh = (int)Math.Ceiling((lh + spT + spB) * scale);
        int cx = alignRight ? anchorScreen.X - cw : anchorScreen.X - cw / 2;
        int cy = placeBelow ? anchorScreen.Y + (int)Math.Round(8 * scale) : anchorScreen.Y - ch - (int)Math.Round(9 * scale);
        Screen scr = Screen.FromPoint(anchorScreen);
        if (cx < scr.WorkingArea.Left + 4) cx = scr.WorkingArea.Left + 4;
        if (cx + cw > scr.WorkingArea.Right - 4) cx = scr.WorkingArea.Right - cw - 4;
        int bx = cx - (int)Math.Round(spL * scale), by = cy - (int)Math.Round(spT * scale);

        var textCalls = new List<HudTextCall>(2);
        using (var dib = new HudDibSurface(bw, bh)) {
            using (var g = Graphics.FromImage(dib.Bitmap)) {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(scale, scale);
                g.TranslateTransform(spL, spT);
                var rect = new RectangleF(0.5f, 0.5f, lw - 1f, lh - 1f);
                HudShadow.DrawRounded(g, rect, 6f, 5f, 10f, 110);
                using (var path = Theme.Rounded(rect, 6f)) {
                    using (var fill = new SolidBrush(Color.FromArgb(245, HudPalette.Elevated))) g.FillPath(fill, path);
                    using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, path);
                }
                textCalls.Add(new HudTextCall {
                    Text = tipText, Style = HudFontStyle.Ui, CssPx = 11.5f, Color = Theme.Text,
                    LogicalRect = new RectangleF(padX, 0f, textW + 2f, lh),
                    HAlign = StringAlignment.Near, VAlign = StringAlignment.Center
                });
                if (shortcutText.Length > 0) {
                    var badge = new RectangleF(padX + textW + gap, (lh - keyH) / 2f, keyW, keyH);
                    using (var bpath = Theme.Rounded(badge, 4f))
                    using (var bfill = new SolidBrush(Color.FromArgb(24, 255, 255, 255)))
                        g.FillPath(bfill, bpath);
                    textCalls.Add(new HudTextCall {
                        Text = shortcutText, Style = HudFontStyle.Mono, CssPx = 10.5f, Color = Theme.Text,
                        LogicalRect = badge, HAlign = StringAlignment.Center, VAlign = StringAlignment.Center
                    });
                }
            }
            HudText.DrawBatch(dib, textCalls, scale, spL, spT);
            HudWin32.CommitLayeredHdc(Handle, new Point(bx, by), dib.Hdc, dib.Size, (byte)Math.Max(1, Math.Min(255, (int)(eased * 250))));
            if (!Visible) HudWin32.ShowWindow(Handle, HudWin32.SW_SHOWNOACTIVATE);
            HudWin32.BringToFrontNoActivate(Handle);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) anim.Dispose();
        base.Dispose(disposing);
    }
}

// Base per-pixel alpha layered overlay window: paints in pure 1x CSS pixels via g.ScaleTransform,
// adds soft feathered ARGB drop-shadow margins automatically, and caches the rendered surface so
// dragging moves overlays via SetWindowPos with zero GDI+ repaints.
abstract class LayeredHudForm : Form
{
    byte currentAlpha = 255;
    float currentScale = 1f;
    Rectangle contentBounds;
    Rectangle outerBounds;
    HudDibSurface cachedSurface;
    Size cachedPixelSize;
    float cachedScale;
    bool surfaceDirty = true;
    readonly List<HudTextCall> pendingText = new List<HudTextCall>();

    protected LayeredHudForm()
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
    }

    protected float OverlayScale { get { return currentScale > 0.25f ? currentScale : Theme.Scale(Owner ?? (Control)this); } }
    protected virtual Padding ShadowPad { get { return new Padding(18, 10, 18, 22); } }
    public Rectangle ContentBounds { get { return contentBounds; } }
    public Rectangle OuterBounds { get { return outerBounds; } }

    protected PointF PointToLogical(Point clientPt)
    {
        float s = OverlayScale;
        Padding pad = ShadowPad;
        return new PointF(clientPt.X / s - pad.Left, clientPt.Y / s - pad.Top);
    }

    protected Point LogicalToScreen(PointF logicalPt)
    {
        float s = OverlayScale;
        Padding pad = ShadowPad;
        int ox = (int)Math.Round((logicalPt.X + pad.Left) * s);
        int oy = (int)Math.Round((logicalPt.Y + pad.Top) * s);
        if (!outerBounds.IsEmpty) return new Point(outerBounds.X + ox, outerBounds.Y + oy);
        return PointToScreen(new Point(ox, oy));
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= HudWin32.WS_EX_LAYERED | HudWin32.WS_EX_TOOLWINDOW | HudWin32.WS_EX_NOACTIVATE;
            if (ClickThrough) cp.ExStyle |= HudWin32.WS_EX_TRANSPARENT;
            return cp;
        }
    }

    protected virtual bool ClickThrough { get { return false; } }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == HudWin32.WM_MOUSEACTIVATE) {
            m.Result = new IntPtr(HudWin32.MA_NOACTIVATE);
            return;
        }
        if (m.Msg == 0x0084 && !ClickThrough && !contentBounds.IsEmpty) { // WM_NCHITTEST
            if (!contentBounds.Contains(HudWin32.PointFromLParam(m.LParam))) {
                m.Result = new IntPtr(-1); // HTTRANSPARENT: let shadow-margin clicks hit resize grips/underneath
                return;
            }
        }
        base.WndProc(ref m);
    }

    public void ShowOverlay(Rectangle contentScreenRect, byte alpha)
    {
        ShowOverlay(contentScreenRect, alpha, Theme.Scale(Owner ?? (Control)this));
    }

    public void ShowOverlay(Rectangle contentScreenRect, byte alpha, float scale)
    {
        float s = scale > 0.25f ? scale : Theme.Scale(Owner ?? (Control)this);
        if (contentScreenRect.Width <= 0 || contentScreenRect.Height <= 0 || alpha == 0) {
            HideOverlay();
            return;
        }
        contentBounds = contentScreenRect;
        Padding pad = ShadowPad;
        int padL = (int)Math.Round(pad.Left * s), padT = (int)Math.Round(pad.Top * s);
        int padR = (int)Math.Round(pad.Right * s), padB = (int)Math.Round(pad.Bottom * s);
        var outer = new Rectangle(contentScreenRect.X - padL, contentScreenRect.Y - padT,
            contentScreenRect.Width + padL + padR, contentScreenRect.Height + padT + padB);

        if (!IsHandleCreated) CreateHandle();
        bool wasVisible = Visible;
        bool cacheHit = !surfaceDirty && cachedSurface != null && cachedPixelSize == outer.Size && Math.Abs(cachedScale - s) < 0.005f;
        bool alphaChanged = alpha != currentAlpha;
        bool posChanged = !wasVisible || outerBounds.Location != outer.Location;
        currentAlpha = alpha;
        currentScale = s;
        outerBounds = outer;

        if (!wasVisible) {
            if (cacheHit) HudWin32.CommitLayeredHdc(Handle, outer.Location, cachedSurface.Hdc, cachedSurface.Size, currentAlpha);
            else RebuildAndCommit(outer, s);
            HudWin32.ShowWindow(Handle, HudWin32.SW_SHOWNOACTIVATE);
            return;
        }
        if (cacheHit) {
            if (!alphaChanged) {
                if (posChanged) HudWin32.MoveWindowNoRepaint(Handle, outer.X, outer.Y);
            } else {
                HudWin32.CommitLayeredHdc(Handle, outer.Location, cachedSurface.Hdc, cachedSurface.Size, currentAlpha);
            }
            return;
        }

        RebuildAndCommit(outer, s);
    }

    protected void InvalidateSurface() { surfaceDirty = true; }
    protected virtual void OnOverlayHidden() { }

    public void HideOverlay()
    {
        bool wasVisible = IsHandleCreated && Visible;
        OnOverlayHidden();
        if (wasVisible) Hide();
    }

    public void RepaintLayered()
    {
        surfaceDirty = true;
        if (!IsHandleCreated || !Visible || outerBounds.Width <= 0 || outerBounds.Height <= 0) return;
        RebuildAndCommit(outerBounds, OverlayScale);
    }

    protected void DrawText(string text, HudFontStyle style, float cssPx, Color color, RectangleF rect,
        StringAlignment align = StringAlignment.Near, bool ellipsis = false, StringAlignment vAlign = StringAlignment.Center,
        bool wrap = false, float rotateDeg = 0f, PointF rotateCenter = default(PointF))
    {
        if (string.IsNullOrEmpty(text)) return;
        pendingText.Add(new HudTextCall {
            Text = text, Style = style, CssPx = cssPx, Color = color,
            LogicalRect = rect, HAlign = align, VAlign = vAlign, Ellipsis = ellipsis,
            Wrap = wrap, RotateDeg = rotateDeg, RotateCenterLogical = rotateCenter
        });
    }

    void RenderIntoSurface(HudDibSurface dib, float logicalW, float logicalH, float s, Padding pad)
    {
        pendingText.Clear();
        using (var g = Graphics.FromImage(dib.Bitmap)) {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.ScaleTransform(s, s);
            g.TranslateTransform(pad.Left, pad.Top);
            PaintSurface(g, new SizeF(logicalW, logicalH));
        }
        if (pendingText.Count > 0)
            HudText.DrawBatch(dib, pendingText, s, pad.Left, pad.Top);
    }

    void RebuildAndCommit(Rectangle outer, float s)
    {
        if (outer.Width <= 0 || outer.Height <= 0) return;
        Padding pad = ShadowPad;
        float logicalW = contentBounds.Width > 0 ? contentBounds.Width / s : Math.Max(1f, outer.Width / s - pad.Horizontal);
        float logicalH = contentBounds.Height > 0 ? contentBounds.Height / s : Math.Max(1f, outer.Height / s - pad.Vertical);
        HudDibSurface dib = cachedSurface;
        bool created = false;
        if (dib == null || dib.Width != outer.Width || dib.Height != outer.Height) {
            if (cachedSurface != null) { cachedSurface.Dispose(); cachedSurface = null; }
            dib = new HudDibSurface(outer.Width, outer.Height);
            created = true;
        }
        try {
            RenderIntoSurface(dib, logicalW, logicalH, s, pad);
        } catch {
            if (created) dib.Dispose();
            throw;
        }
        cachedSurface = dib;
        cachedPixelSize = outer.Size;
        cachedScale = s;
        surfaceDirty = false;
        HudWin32.CommitLayeredHdc(Handle, outer.Location, cachedSurface.Hdc, cachedSurface.Size, currentAlpha);
    }

    public void PaintComposite(Graphics target, Point contentOriginPx, Size contentSizePx, float scale)
    {
        if (contentSizePx.Width <= 0 || contentSizePx.Height <= 0) return;
        float s = scale > 0.25f ? scale : 1f;
        Padding pad = ShadowPad;
        int padL = (int)Math.Round(pad.Left * s), padT = (int)Math.Round(pad.Top * s);
        int padR = (int)Math.Round(pad.Right * s), padB = (int)Math.Round(pad.Bottom * s);
        using (var dib = new HudDibSurface(contentSizePx.Width + padL + padR, contentSizePx.Height + padT + padB)) {
            RenderIntoSurface(dib, contentSizePx.Width / s, contentSizePx.Height / s, s, pad);
            target.DrawImageUnscaled(dib.Bitmap, contentOriginPx.X - padL, contentOriginPx.Y - padT);
        }
    }

    protected abstract void PaintSurface(Graphics g, SizeF size);

    protected override void Dispose(bool disposing)
    {
        if (disposing && cachedSurface != null) { cachedSurface.Dispose(); cachedSurface = null; }
        base.Dispose(disposing);
    }
}

// Soft feathered #89b4fa outward glow radiating strictly outside the window's 8px Win11 rounded corners,
// paired with DWM's native 1px accent border so zero pixels overlap the child desktop.
sealed class TakeoverFrameForm : LayeredHudForm
{
    public bool RoundedCorners = true;
    protected override bool ClickThrough { get { return true; } }
    protected override Padding ShadowPad { get { return new Padding(14); } }

    protected override void PaintSurface(Graphics g, SizeF size)
    {
        float radius = RoundedCorners ? 8f : 0f;
        var winRect = new RectangleF(0f, 0f, size.Width, size.Height);
        GraphicsState saved = g.Save();
        try {
            using (var inner = Theme.Rounded(winRect, radius)) {
                g.SetClip(inner, CombineMode.Exclude);
                const int steps = 8;
                for (int i = steps; i >= 1; i--) {
                    float t = i / (float)steps;
                    float spread = 11.5f * t;
                    int alpha = Math.Max(2, (int)Math.Round(76f * (1f - t) * (1f - t) + 3f));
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

// Top-right 28x28 circular controls: [ Pin ] [ Minus (Hide to tray) ] when connected/booting,
// plus [ Close ] only when disconnected (0 ms exit with no active child session).
sealed class CornerHudForm : LayeredHudForm
{
    readonly AnimatedDarkTip tip;
    readonly AnnexButton pinProxy, trayProxy, closeProxy;
    readonly RectangleF[] circles = new RectangleF[3];
    int hoverIndex = -1, downIndex = -1;
    bool pinned, showClose = true;

    protected override Padding ShadowPad { get { return new Padding(8, 5, 8, 12); } }

    public CornerHudForm(AnimatedDarkTip sharedTip, Control proxyParent, EventHandler onPin, EventHandler onTray, EventHandler onClose)
    {
        tip = sharedTip;
        pinProxy = MakeProxy("Pin on top", onPin);
        trayProxy = MakeProxy("Minimize to tray", onTray);
        closeProxy = MakeProxy("Close", onClose);
        (proxyParent ?? this).Controls.AddRange(new Control[] { pinProxy, trayProxy, closeProxy });
    }

    static AnnexButton MakeProxy(string name, EventHandler click)
    {
        var b = new AnnexButton { Text = name, AccessibleName = name, Size = new Size(1, 1), Location = new Point(-100, -100), TabStop = false };
        if (click != null) b.Click += click;
        return b;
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
        for (int i = 0; i < count; i++) {
            var rect = new RectangleF(1f + i * (d + gap), 1f, d, d);
            circles[i] = rect;
            bool hov = hoverIndex == i, dn = downIndex == i;
            bool isClose = i == 2, isPin = i == 0 && pinned;
            Color bg = isClose && hov ? HudPalette.CloseHover
                : isPin ? Color.FromArgb(228, 30, 40, 60)
                : dn ? Color.FromArgb(240, 44, 50, 68)
                : hov ? Color.FromArgb(236, HudPalette.Hover)
                : HudPalette.CornerGlass;
            Color border = isClose && hov ? Theme.Bad
                : isPin ? Color.FromArgb(140, Theme.Accent)
                : HudPalette.Hairline;
            Color ink = isClose && hov ? HudPalette.AppBg
                : isPin ? Theme.Accent
                : Theme.Text;

            HudShadow.DrawEllipse(g, rect, 3.5f, 7f, 88);
            using (var fill = new SolidBrush(bg)) g.FillEllipse(fill, rect);
            using (var pen = new Pen(border, 1f)) g.DrawEllipse(pen, rect);
            float pad = i == 0 ? 7.5f : 7f;
            HudIcons.Draw(g, glyphs[i], RectangleF.Inflate(rect, -pad, -pad), ink, 1f, isPin);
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

// Compact Floating Bottom Pill Dock supporting 3 modes:
// - Connected:    [ Takeover / Release ] [ App+ ] [ Cast (+dot) ] [ Ellipsis ] [ Fullscreen ]
// - Disconnected: [ Cast (+dot) ] [ Ellipsis ] [ Fullscreen ] (single CTA lives on the Stage)
// - Booting:      [ Cancel ] [ Setup & repair ]
sealed class PillDockForm : LayeredHudForm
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

    readonly AnimatedDarkTip tip;
    readonly Slot primarySlot, appSlot, hostSlot, sessionSlot, fullscreenSlot;
    readonly Slot[] slots;
    RectangleF bootCancelBounds, bootSetupBounds;
    bool isConnected, isBooting, canBootSetup = true;
    int hoverIndex = -1, downIndex = -1; // normal mode: slot index 0..4; boot mode: 0=Cancel, 1=Setup
    float nudgeAngleDeg, nudgeGlow;

    protected override Padding ShadowPad { get { return new Padding(20, 10, 20, 24); } }

    public event EventHandler CancelClicked, SetupClicked;
    public bool HasVisiblePrimary { get { return isConnected && !isBooting; } }
    public bool InBootMode { get { return isBooting; } }

    public void SetTakeoverNudge(float angleDeg, float glow)
    {
        if (Math.Abs(nudgeAngleDeg - angleDeg) < 0.01f && Math.Abs(nudgeGlow - glow) < 0.01f) return;
        nudgeAngleDeg = angleDeg;
        nudgeGlow = glow;
        RepaintLayered();
    }

    public PillDockForm(AnimatedDarkTip sharedTip, Control proxyParent, EventHandler onPrimary, EventHandler onOpenApp,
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

    static AnnexButton MakeProxy(string name, EventHandler click)
    {
        var b = new AnnexButton { Text = name, AccessibleName = name, Size = new Size(1, 1), Location = new Point(-100, -100), TabStop = false };
        if (click != null) b.Click += click;
        return b;
    }

    public void ConfigureState(bool connected, bool setupReady, bool booting, bool busy, bool ending, ViewerInputMode inputMode,
        bool hostRunning, bool appsPopoverOpen, bool hostPopoverOpen, bool sessionPopoverOpen, bool isFullscreen)
    {
        isConnected = connected;
        isBooting = !connected && booting;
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
            primarySlot.Tip = "";
            primarySlot.Shortcut = "";
        } else {
            primarySlot.Label = "Release";
            primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Release";
            primarySlot.Glyph = HudGlyph.LockOpen;
            primarySlot.IsArmed = true;
            primarySlot.Proxy.Enabled = true;
            primarySlot.Tip = "Release input";
            primarySlot.Shortcut = "";
        }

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
                float tw = HudText.Measure(s.Label, HudFontStyle.Semibold, 12.5f).Width;
                float pw = 13f + 14f + 7f + tw + 13f;
                s.Bounds = new RectangleF(x, top, pw, btnH);
                x += pw;
            } else {
                s.Bounds = new RectangleF(x, top, btnH, btnH);
                x += btnH;
            }
            any = true;
        }
        return new SizeF(x + 7f, h);
    }

    public Size MeasureDock(float scale)
    {
        SizeF logical = LayoutLogical();
        return new Size((int)Math.Ceiling(logical.Width * scale), (int)Math.Round(logical.Height * scale));
    }

    protected override void PaintSurface(Graphics g, SizeF size)
    {
        LayoutLogical();
        var outer = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
        HudShadow.DrawRounded(g, outer, outer.Height / 2f, 9f, 18f, 145);
        using (var path = Theme.Rounded(outer, outer.Height / 2f)) {
            using (var fill = new SolidBrush(HudPalette.HudGlass)) g.FillPath(fill, path);
            using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, path);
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
            HudIcons.Draw(g, HudGlyph.ShieldCheck, RectangleF.Inflate(bootSetupBounds, -7.5f, -7.5f), canBootSetup ? Theme.Text : Theme.Faint, 1f, false);
            return;
        }

        for (int i = 0; i < slots.Length; i++) {
            Slot s = slots[i];
            if (!s.Visible) continue;
            RectangleF r = s.Bounds;
            bool enabled = s.Proxy.Enabled;
            bool hov = enabled && hoverIndex == i;
            bool dn = enabled && downIndex == i;

            if (s.IsPrimary) {
                bool nudging = !s.IsArmed && (Math.Abs(nudgeAngleDeg) > 0.01f || nudgeGlow > 0.01f);
                PointF pivot = new PointF(r.X + r.Width / 2f, r.Y + r.Height / 2f);
                GraphicsState saved = null;
                if (nudging) {
                    saved = g.Save();
                    g.TranslateTransform(pivot.X, pivot.Y);
                    g.RotateTransform(nudgeAngleDeg);
                    g.TranslateTransform(-pivot.X, -pivot.Y);
                }
                using (var ppath = Theme.Rounded(r, r.Height / 2f)) {
                    Color bg = !enabled ? HudPalette.Elevated
                        : s.IsArmed ? (hov ? Color.FromArgb(158, 196, 255) : Theme.Accent)
                        : (hov ? HudPalette.PureWhite : HudPalette.OffWhite);
                    if (dn && enabled) bg = s.IsArmed ? Theme.Accent2 : Color.FromArgb(215, 224, 245);
                    if (nudging && nudgeGlow > 0.01f) {
                        using (var glowPen = new Pen(Color.FromArgb((int)Math.Round(nudgeGlow * 185f), Theme.Accent), 2.5f))
                            g.DrawPath(glowPen, ppath);
                    }
                    using (var fill = new SolidBrush(bg)) g.FillPath(fill, ppath);
                }
                Color ink = enabled ? HudPalette.AppBg : Theme.Faint;
                var ib = new RectangleF(r.X + 12f, r.Y + (r.Height - 14f) / 2f, 14f, 14f);
                HudIcons.Draw(g, s.Glyph, ib, ink, 1f, false);
                if (saved != null) g.Restore(saved);
                var tb = new RectangleF(ib.Right + 7f, r.Y, r.Right - ib.Right - 10f, r.Height);
                DrawText(s.Label, HudFontStyle.Semibold, 12.5f, ink, tb, StringAlignment.Near, false, StringAlignment.Center,
                    false, nudging ? nudgeAngleDeg : 0f, pivot);
            } else {
                if (s.IsActive || hov || dn) {
                    using (var fill = new SolidBrush(dn || s.IsActive ? HudPalette.IconActive : HudPalette.IconHover))
                        g.FillEllipse(fill, r);
                }
                Color ink = enabled ? Theme.Text : Theme.Faint;
                var ib = new RectangleF(r.X + (r.Width - 15f) / 2f, r.Y + (r.Height - 15f) / 2f, 15f, 15f);
                HudIcons.Draw(g, s.Glyph, ib, ink, 1f, s.IsActive);

                if (s.ShowGreenDot) {
                    var dotRect = new RectangleF(r.Right - 10.5f, r.Y + 4.5f, 6f, 6f);
                    // Dark knockout ring separates the active status dot from the Cast icon corner stroke.
                    using (var ko = new SolidBrush(HudPalette.AppBg))
                        g.FillEllipse(ko, RectangleF.Inflate(dotRect, 1.5f, 1.5f));
                    using (var df = new SolidBrush(Theme.Good))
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

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int idx = HitSlot(PointToLogical(e.Location));
        if (idx != hoverIndex) {
            hoverIndex = idx;
            if (isBooting) {
                bool active = idx == 0 || (idx == 1 && canBootSetup);
                Cursor = active ? Cursors.Hand : Cursors.Default;
                RepaintLayered();
                if (idx == 0) tip.ShowFor(LogicalToScreen(new PointF(bootCancelBounds.X + bootCancelBounds.Width / 2f, 0f)), "Cancel attach", "Esc", false, false, OverlayScale);
                else if (idx == 1 && canBootSetup) tip.ShowFor(LogicalToScreen(new PointF(bootSetupBounds.X + bootSetupBounds.Width / 2f, 0f)), "Setup and repair", null, false, false, OverlayScale);
                else tip.HideTip();
                return;
            }
            Cursor = idx >= 0 && slots[idx].Proxy.Enabled ? Cursors.Hand : Cursors.Default;
            RepaintLayered();
            if (idx < 0 || !slots[idx].Proxy.Enabled || string.IsNullOrEmpty(slots[idx].Tip)) tip.HideTip();
            else {
                RectangleF r = slots[idx].Bounds;
                Point anchor = LogicalToScreen(new PointF(r.X + r.Width / 2f, 0f));
                tip.ShowFor(anchor, slots[idx].Tip, slots[idx].Shortcut, false, false, OverlayScale);
            }
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoverIndex >= 0 || downIndex >= 0) { hoverIndex = downIndex = -1; RepaintLayered(); }
        tip.HideTip();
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

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) {
            int idx = HitSlot(PointToLogical(e.Location));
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
        int hit = HitSlot(PointToLogical(e.Location));
        bool valid = isBooting
            ? (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex && (hit == 0 || canBootSetup))
            : (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex && slots[hit].Proxy.Enabled);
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

// Top-center Fullscreen notch: [ Release / Takeover / Attach / Setup ] [ App+ (when connected) ] [ Minimize ]
sealed class FullscreenNotchForm : LayeredHudForm
{
    readonly AnimatedDarkTip tip;
    RectangleF takeoverBounds, appBounds, exitBounds;
    int hoverIndex = -1, downIndex = -1;
    bool connected, setupReady = true, armed, canOpenApp;
    float nudgeAngleDeg, nudgeGlow;

    protected override Padding ShadowPad { get { return new Padding(18, 8, 18, 20); } }

    public event EventHandler ToggleTakeoverRequested, OpenAppRequested, ExitFullscreenRequested;

    public FullscreenNotchForm(AnimatedDarkTip sharedTip)
    {
        tip = sharedTip;
    }

    public void SetTakeoverNudge(float angleDeg, float glow)
    {
        if (Math.Abs(nudgeAngleDeg - angleDeg) < 0.01f && Math.Abs(nudgeGlow - glow) < 0.01f) return;
        nudgeAngleDeg = angleDeg;
        nudgeGlow = glow;
        RepaintLayered();
    }

    public void Configure(bool isConnected, bool isSetupReady, bool isArmed, bool appEnabled)
    {
        connected = isConnected;
        setupReady = isSetupReady;
        armed = isConnected && isArmed;
        canOpenApp = isConnected && appEnabled;
        RepaintLayered();
    }

    string PrimaryLabel()
    {
        if (!setupReady) return "Setup";
        if (!connected) return "Attach";
        return armed ? "Release" : "Takeover";
    }

    public string CurrentPrimaryLabel { get { return PrimaryLabel(); } }
    public bool ShowsAppButton { get { return connected; } }

    HudGlyph PrimaryGlyph()
    {
        if (!setupReady) return HudGlyph.ShieldCheck;
        if (!connected) return HudGlyph.Play;
        return armed ? HudGlyph.LockOpen : HudGlyph.Pointer;
    }

    SizeF LayoutLogical()
    {
        const float h = 40f, btnH = 28f, top = (h - btnH) / 2f, gap = 5f;
        float x = 7f;
        string label = PrimaryLabel();
        float tw = HudText.Measure(label, HudFontStyle.Semibold, 12.5f).Width;
        float pw = 12f + 14f + 6f + tw + 12f;
        takeoverBounds = new RectangleF(x, top, pw, btnH);
        x += pw + gap;
        if (connected) {
            appBounds = new RectangleF(x, top, btnH, btnH);
            x += btnH + gap;
        } else {
            appBounds = RectangleF.Empty;
        }
        exitBounds = new RectangleF(x, top, btnH, btnH);
        x += btnH;
        return new SizeF(x + 7f, h);
    }

    public Size MeasureNotch(float scale)
    {
        SizeF logical = LayoutLogical();
        return new Size((int)Math.Ceiling(logical.Width * scale), (int)Math.Round(logical.Height * scale));
    }

    protected override void PaintSurface(Graphics g, SizeF size)
    {
        LayoutLogical();
        var outer = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
        HudShadow.DrawRounded(g, outer, outer.Height / 2f, 8f, 15f, 135);
        using (var path = Theme.Rounded(outer, outer.Height / 2f)) {
            using (var fill = new SolidBrush(HudPalette.HudGlass)) g.FillPath(fill, path);
            using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, path);
        }

        bool nudging = connected && !armed && (Math.Abs(nudgeAngleDeg) > 0.01f || nudgeGlow > 0.01f);
        PointF pivot = new PointF(takeoverBounds.X + takeoverBounds.Width / 2f, takeoverBounds.Y + takeoverBounds.Height / 2f);
        GraphicsState saved = null;
        if (nudging) {
            saved = g.Save();
            g.TranslateTransform(pivot.X, pivot.Y);
            g.RotateTransform(nudgeAngleDeg);
            g.TranslateTransform(-pivot.X, -pivot.Y);
        }
        using (var ppath = Theme.Rounded(takeoverBounds, takeoverBounds.Height / 2f)) {
            Color bg = armed
                ? (downIndex == 0 ? Theme.Accent2 : hoverIndex == 0 ? Color.FromArgb(158, 196, 255) : Theme.Accent)
                : (downIndex == 0 ? Color.FromArgb(215, 224, 245) : hoverIndex == 0 ? HudPalette.PureWhite : HudPalette.OffWhite);
            if (nudging && nudgeGlow > 0.01f) {
                using (var glowPen = new Pen(Color.FromArgb((int)Math.Round(nudgeGlow * 185f), Theme.Accent), 2.5f))
                    g.DrawPath(glowPen, ppath);
            }
            using (var fill = new SolidBrush(bg)) g.FillPath(fill, ppath);
        }
        var ib = new RectangleF(takeoverBounds.X + 11f, takeoverBounds.Y + (takeoverBounds.Height - 14f) / 2f, 14f, 14f);
        HudIcons.Draw(g, PrimaryGlyph(), ib, HudPalette.AppBg, 1f, false);
        if (saved != null) g.Restore(saved);
        DrawText(PrimaryLabel(), HudFontStyle.Semibold, 12.5f, HudPalette.AppBg,
            new RectangleF(ib.Right + 6f, takeoverBounds.Y, takeoverBounds.Right - ib.Right - 8f, takeoverBounds.Height),
            StringAlignment.Near, false, StringAlignment.Center, false, nudging ? nudgeAngleDeg : 0f, pivot);

        if (connected) {
            if (downIndex == 1 && canOpenApp) using (var fill = new SolidBrush(HudPalette.IconActive)) g.FillEllipse(fill, appBounds);
            else if (hoverIndex == 1 && canOpenApp) using (var fill = new SolidBrush(HudPalette.IconHover)) g.FillEllipse(fill, appBounds);
            HudIcons.Draw(g, HudGlyph.AppWindowPlus, RectangleF.Inflate(appBounds, -6.5f, -6.5f), canOpenApp ? Theme.Text : Theme.Faint, 1f, false);
        }

        if (downIndex == 2) using (var fill = new SolidBrush(HudPalette.IconActive)) g.FillEllipse(fill, exitBounds);
        else if (hoverIndex == 2) using (var fill = new SolidBrush(HudPalette.IconHover)) g.FillEllipse(fill, exitBounds);
        HudIcons.Draw(g, HudGlyph.Minimize, RectangleF.Inflate(exitBounds, -6.5f, -6.5f), Theme.Text, 1f, false);
    }

    int Hit(PointF pt)
    {
        if (takeoverBounds.Contains(pt)) return 0;
        if (appBounds.Contains(pt)) return 1;
        if (exitBounds.Contains(pt)) return 2;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int idx = Hit(PointToLogical(e.Location));
        if (idx != hoverIndex) {
            hoverIndex = idx;
            Cursor = (idx == 0 || idx == 2 || (idx == 1 && canOpenApp)) ? Cursors.Hand : Cursors.Default;
            RepaintLayered();
            if (idx == 1 && canOpenApp) tip.ShowFor(LogicalToScreen(new PointF(appBounds.X + appBounds.Width / 2f, appBounds.Bottom)), "Open app in Annex", null, true, false, OverlayScale);
            else if (idx == 2) tip.ShowFor(LogicalToScreen(new PointF(exitBounds.X + exitBounds.Width / 2f, exitBounds.Bottom)), "Exit fullscreen", "F11", true, false, OverlayScale);
            else tip.HideTip();
        }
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

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hoverIndex = downIndex = -1;
        tip.HideTip();
        RepaintLayered();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { downIndex = Hit(PointToLogical(e.Location)); tip.HideTip(); RepaintLayered(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int hit = Hit(PointToLogical(e.Location));
        int fire = (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex) ? hit : -1;
        downIndex = -1;
        RepaintLayered();
        if (fire == 0 && ToggleTakeoverRequested != null) ToggleTakeoverRequested(this, EventArgs.Empty);
        else if (fire == 1 && canOpenApp && OpenAppRequested != null) OpenAppRequested(this, EventArgs.Empty);
        else if (fire == 2 && ExitFullscreenRequested != null) ExitFullscreenRequested(this, EventArgs.Empty);
    }
}

// 282px Centered Streaming Host Popover matching p2-host.html 1:1.
sealed class StreamPopoverForm : LayeredHudForm
{
    readonly AnimatedDarkTip tip;
    readonly Timer copyFlashTimer = new Timer { Interval = 1200 };

    string stateWord = "Disabled";
    Color stateColor = Theme.Faint;
    string selectedLabel = "No host (Local desktop only)";
    bool localOnly = true;
    string addressValue = "gaming-pc:48989";
    bool canCopyAddress;
    string actionText = "Start Host";
    bool actionEnabled, actionRunning, canOpenWeb, dropdownOpen;
    int webPort;
    bool copyFlashed;

    RectangleF selectRect, copyRect, actionRect, webRect;
    int hoverPart = -1, downPart = -1; // 0=select, 1=copy, 2=action, 3=web

    protected override Padding ShadowPad { get { return new Padding(22, 12, 22, 26); } }

    public event EventHandler SelectorClicked, CopyAddressClicked, PrimaryActionClicked, OpenWebClicked;

    public StreamPopoverForm(AnimatedDarkTip sharedTip)
    {
        tip = sharedTip;
        copyFlashTimer.Tick += delegate { copyFlashed = false; copyFlashTimer.Stop(); RepaintLayered(); };
    }

    public bool DropdownOpen
    {
        get { return dropdownOpen; }
        set { if (dropdownOpen == value) return; dropdownOpen = value; RepaintLayered(); }
    }

    public void Configure(string statusWord, Color statusColor, string selectedProfileLabel, bool isLocalOnly,
        string clientAddr, bool copyEnabled, string primaryLabel, bool primaryEnabled, bool isRunning, bool webEnabled, int webUiPort)
    {
        stateWord = statusWord;
        stateColor = statusColor;
        selectedLabel = selectedProfileLabel;
        localOnly = isLocalOnly;
        addressValue = clientAddr;
        canCopyAddress = copyEnabled;
        actionText = primaryLabel;
        actionEnabled = primaryEnabled;
        actionRunning = isRunning;
        canOpenWeb = webEnabled;
        webPort = webUiPort;
        RepaintLayered();
    }

    public void FlashCopied()
    {
        copyFlashed = true;
        copyFlashTimer.Stop();
        copyFlashTimer.Start();
        RepaintLayered();
    }

    public Size DesiredSize(float scale)
    {
        return new Size((int)Math.Round(282 * scale), (int)Math.Round((localOnly ? 80 : 150) * scale));
    }

    public Rectangle SelectorBoundsScreen()
    {
        Point tl = LogicalToScreen(new PointF(12f, 36f));
        return new Rectangle(tl.X, tl.Y, (int)Math.Round(258f * OverlayScale), (int)Math.Round(30f * OverlayScale));
    }

    protected override void PaintSurface(Graphics g, SizeF size)
    {
        var card = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
        HudShadow.DrawRounded(g, card, 12f, 11f, 20f, 155);
        using (var path = Theme.Rounded(card, 12f)) {
            using (var fill = new SolidBrush(HudPalette.PopoverGlass)) g.FillPath(fill, path);
            using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, path);
        }

        const float pad = 12f;
        float innerW = size.Width - pad * 2f;
        // Row 1: Streaming Host ......... (dot) Running / Disabled
        var headLeft = new RectangleF(pad + 2f, 11f, innerW * 0.58f, 18f);
        var headRight = new RectangleF(pad, 11f, innerW - 2f, 18f);
        DrawText("Streaming Host", HudFontStyle.Semibold, 11.5f, Theme.Muted, headLeft);
        if (actionRunning) {
            float sw = HudText.Measure(stateWord, HudFontStyle.Semibold, 11.5f).Width;
            float dotX = headRight.Right - sw - 12f;
            float dotY = 11f + (18f - 6f) / 2f;
            using (var halo = new SolidBrush(Color.FromArgb(60, Theme.Good)))
                g.FillEllipse(halo, dotX - 2.5f, dotY - 2.5f, 11f, 11f);
            using (var dot = new SolidBrush(Theme.Good))
                g.FillEllipse(dot, dotX, dotY, 6f, 6f);
        }
        DrawText(stateWord, HudFontStyle.Semibold, 11.5f, stateColor, headRight, StringAlignment.Far);

        // Row 2: Custom Styled Profile Selector
        selectRect = new RectangleF(pad, 36f, innerW, 30f);
        using (var spath = Theme.Rounded(selectRect, 6f)) {
            Color sbg = (hoverPart == 0 || dropdownOpen) ? HudPalette.Hover : HudPalette.Elevated;
            using (var sfill = new SolidBrush(sbg)) g.FillPath(sfill, spath);
            using (var spen = new Pen(dropdownOpen ? Color.FromArgb(140, Theme.Accent) : HudPalette.StrongBorder, 1f)) g.DrawPath(spen, spath);
        }
        DrawText(selectedLabel, HudFontStyle.Ui, 12f, Theme.Text, new RectangleF(selectRect.X + 9f, selectRect.Y, selectRect.Width - 28f, selectRect.Height), StringAlignment.Near, true);
        var chev = new RectangleF(selectRect.Right - 21f, selectRect.Y + (selectRect.Height - 13f) / 2f, 13f, 13f);
        HudIcons.Draw(g, HudGlyph.ChevronDown, chev, Theme.Muted, 1f, false);

        if (localOnly) {
            copyRect = actionRect = webRect = RectangleF.Empty;
            return;
        }

        // Row 3: Monospace Address Box + Copy Icon
        var kvRect = new RectangleF(pad, 74f, innerW, 28f);
        using (var kpath = Theme.Rounded(kvRect, 6f))
        using (var kfill = new SolidBrush(HudPalette.AppBg))
            g.FillPath(kfill, kpath);

        DrawText(addressValue, HudFontStyle.Mono, 11.5f, canCopyAddress ? Theme.Text : Theme.Faint, new RectangleF(kvRect.X + 9f, kvRect.Y, kvRect.Width - 36f, kvRect.Height), StringAlignment.Near, true);

        copyRect = new RectangleF(kvRect.Right - 26f, kvRect.Y + 2f, 24f, 24f);
        if (hoverPart == 1 && canCopyAddress) {
            using (var cpath = Theme.Rounded(copyRect, 5f))
            using (var cfill = new SolidBrush(HudPalette.IconHover))
                g.FillPath(cfill, cpath);
        }
        Color copyInk = copyFlashed ? Theme.Good : canCopyAddress ? (hoverPart == 1 ? Theme.Text : Theme.Muted) : Theme.Faint;
        HudIcons.Draw(g, copyFlashed ? HudGlyph.Check : HudGlyph.Copy, RectangleF.Inflate(copyRect, -5.5f, -5.5f), copyInk, 1f, false);

        // Row 4: Full-pill Start/Stop Host + 30x30 Circular Open Web UI button
        const float btnH = 30f, gap = 6f;
        actionRect = new RectangleF(pad, 110f, innerW - btnH - gap, btnH);
        webRect = new RectangleF(actionRect.Right + gap, 110f, btnH, btnH);

        using (var apath = Theme.Rounded(actionRect, btnH / 2f)) {
            Color abg = !actionEnabled ? HudPalette.Elevated
                : downPart == 2 ? Theme.Accent2
                : hoverPart == 2 ? Color.FromArgb(158, 196, 255)
                : Theme.Accent;
            using (var afill = new SolidBrush(abg)) g.FillPath(afill, apath);
            if (!actionEnabled) using (var apen = new Pen(HudPalette.StrongBorder, 1f)) g.DrawPath(apen, apath);
        }
        DrawText(actionText, HudFontStyle.Semibold, 12.5f, actionEnabled ? HudPalette.AppBg : Theme.Faint, actionRect, StringAlignment.Center);

        Color wbg = downPart == 3 && canOpenWeb ? HudPalette.IconActive : hoverPart == 3 && canOpenWeb ? HudPalette.IconHover : Color.Transparent;
        if (wbg != Color.Transparent) using (var wfill = new SolidBrush(wbg)) g.FillEllipse(wfill, webRect);
        using (var wpen = new Pen(HudPalette.Hairline, 1f)) g.DrawEllipse(wpen, webRect);
        HudIcons.Draw(g, HudGlyph.ExternalLink, RectangleF.Inflate(webRect, -8f, -8f), canOpenWeb ? Theme.Text : Theme.Faint, 1f, false);
    }

    int HitPart(PointF pt)
    {
        if (selectRect.Contains(pt)) return 0;
        if (!localOnly) {
            if (copyRect.Contains(pt) && canCopyAddress) return 1;
            if (actionRect.Contains(pt) && actionEnabled) return 2;
            if (webRect.Contains(pt) && canOpenWeb) return 3;
        }
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int p = HitPart(PointToLogical(e.Location));
        if (p != hoverPart) {
            hoverPart = p;
            Cursor = p >= 0 ? Cursors.Hand : Cursors.Default;
            RepaintLayered();
            if (p == 1) tip.ShowFor(LogicalToScreen(new PointF(copyRect.X + copyRect.Width / 2f, copyRect.Y)), copyFlashed ? "Copied" : "Copy client address", null, false, false, OverlayScale);
            else if (p == 3) tip.ShowFor(LogicalToScreen(new PointF(webRect.Right, webRect.Y)), webPort > 0 ? ("Open Web UI (" + webPort + ")") : "Open Web UI", null, false, true, OverlayScale);
            else tip.HideTip();
        }
    }

    protected override void OnOverlayHidden()
    {
        if (hoverPart >= 0 || downPart >= 0) {
            hoverPart = downPart = -1;
            Cursor = Cursors.Default;
            InvalidateSurface();
        }
        tip.HideTip();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hoverPart = downPart = -1;
        tip.HideTip();
        RepaintLayered();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { downPart = HitPart(PointToLogical(e.Location)); tip.HideTip(); RepaintLayered(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int hit = HitPart(PointToLogical(e.Location));
        int fire = (e.Button == MouseButtons.Left && downPart >= 0 && hit == downPart) ? hit : -1;
        downPart = -1;
        RepaintLayered();
        if (fire == 0 && SelectorClicked != null) SelectorClicked(this, EventArgs.Empty);
        else if (fire == 1 && CopyAddressClicked != null) CopyAddressClicked(this, EventArgs.Empty);
        else if (fire == 2 && PrimaryActionClicked != null) PrimaryActionClicked(this, EventArgs.Empty);
        else if (fire == 3 && OpenWebClicked != null) OpenWebClicked(this, EventArgs.Empty);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) copyFlashTimer.Dispose();
        base.Dispose(disposing);
    }
}

// 224px Session Menu Popover matching #morePopover in ov-interactive.html 1:1.
// Guest resolution opens the shared rounded FloatingDropdownForm beside/below Row 0.
sealed class MorePopoverForm : LayeredHudForm
{
    string resMeta = "1080p";
    bool resMenuOpen;
    bool canReconnect, canEndSession;
    readonly RectangleF[] rowRects = new RectangleF[4];
    int hoverRow = -1, downRow = -1;

    protected override Padding ShadowPad { get { return new Padding(22, 12, 22, 26); } }

    public event EventHandler ResolutionMenuRequested, ReconnectClicked, SetupClicked, EndSessionClicked;

    public bool ResolutionMenuOpen
    {
        get { return resMenuOpen; }
        set { if (resMenuOpen == value) return; resMenuOpen = value; RepaintLayered(); }
    }

    public void Configure(int guestW, int guestH, bool reconnectEnabled, bool endEnabled)
    {
        resMeta = guestH == 720 ? "720p" : guestH == 1080 ? "1080p" : guestH == 1440 ? "1440p" : (guestW + "x" + guestH);
        canReconnect = reconnectEnabled;
        canEndSession = endEnabled;
        RepaintLayered();
    }

    public Size DesiredSize(float scale)
    {
        // 8 top + 3 rows*32 + 2 gaps*2 + 9 divider + 1 row*32 + 8 bottom = 157px logical
        return new Size((int)Math.Round(224 * scale), (int)Math.Round(157 * scale));
    }

    public Rectangle ResolutionRowBoundsScreen()
    {
        Point tl = LogicalToScreen(new PointF(8f, 8f));
        return new Rectangle(tl.X, tl.Y, (int)Math.Round(208f * OverlayScale), (int)Math.Round(32f * OverlayScale));
    }

    protected override void PaintSurface(Graphics g, SizeF size)
    {
        var card = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
        HudShadow.DrawRounded(g, card, 12f, 11f, 20f, 155);
        using (var path = Theme.Rounded(card, 12f)) {
            using (var fill = new SolidBrush(HudPalette.PopoverGlass)) g.FillPath(fill, path);
            using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, path);
        }

        const float pad = 8f, rowH = 32f, gap = 2f;
        float y = pad, w = size.Width - pad * 2f;

        DrawMenuRow(g, 0, new RectangleF(pad, y, w, rowH), HudGlyph.Monitor, "Guest resolution", resMeta, true, false, true, resMenuOpen);
        y += rowH + gap;

        DrawMenuRow(g, 1, new RectangleF(pad, y, w, rowH), HudGlyph.Refresh, "Reconnect viewer", null, canReconnect, false, false, false);
        y += rowH + gap;

        DrawMenuRow(g, 2, new RectangleF(pad, y, w, rowH), HudGlyph.ShieldCheck, "Setup and repair", null, true, false, false, false);
        y += rowH + 4f;

        // Hairline separator above destructive End session action
        using (var pen = new Pen(HudPalette.Hairline, 1f))
            g.DrawLine(pen, pad + 6f, y, size.Width - pad - 6f, y);
        y += 5f;

        DrawMenuRow(g, 3, new RectangleF(pad, y, w, rowH), HudGlyph.None, "End session", null, canEndSession, true, false, false);
    }

    void DrawMenuRow(Graphics g, int index, RectangleF r, HudGlyph glyph, string text, string meta, bool enabled, bool danger, bool showChevron, bool active)
    {
        rowRects[index] = r;
        bool hov = enabled && (hoverRow == index || active);
        if (hov) {
            using (var rpath = Theme.Rounded(r, 7f))
            using (var rfill = new SolidBrush(danger ? HudPalette.DangerSoft : HudPalette.Hover))
                g.FillPath(rfill, rpath);
        }
        Color ink = !enabled ? Theme.Faint : danger ? Theme.Bad : Theme.Text;
        float left = r.X + 10f;
        if (!danger) {
            var ib = new RectangleF(left, r.Y + (r.Height - 14f) / 2f, 14f, 14f);
            if (glyph != HudGlyph.None)
                HudIcons.Draw(g, glyph, ib, enabled ? Theme.Muted : Theme.Faint, 1f, false);
            left += 22f;
        }
        float rightReserve = showChevron ? 64f : (meta != null ? 54f : 8f);
        DrawText(text, danger ? HudFontStyle.Semibold : HudFontStyle.Ui, danger ? 12f : 12.5f, ink,
            new RectangleF(left, r.Y, r.Right - left - rightReserve, r.Height), StringAlignment.Near, true);

        if (!string.IsNullOrEmpty(meta)) {
            float metaRight = showChevron ? 22f : 10f;
            DrawText(meta, HudFontStyle.Mono, 11f, Theme.Faint, new RectangleF(r.X, r.Y, r.Width - metaRight, r.Height), StringAlignment.Far);
        }
        if (showChevron) {
            var cb = new RectangleF(r.Right - 18f, r.Y + (r.Height - 11f) / 2f, 11f, 11f);
            HudIcons.Draw(g, HudGlyph.ChevronRight, cb, Theme.Faint, 1f, false);
        }
    }

    bool IsRowEnabled(int idx)
    {
        if (idx < 0 || idx >= rowRects.Length) return false;
        if (idx == 1) return canReconnect;
        if (idx == 3) return canEndSession;
        return true;
    }

    int HitRow(PointF pt)
    {
        for (int i = 0; i < rowRects.Length; i++)
            if (rowRects[i].Contains(pt) && IsRowEnabled(i)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int idx = HitRow(PointToLogical(e.Location));
        if (idx != hoverRow) {
            hoverRow = idx;
            Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
            RepaintLayered();
        }
    }

    protected override void OnOverlayHidden()
    {
        if (hoverRow >= 0 || downRow >= 0) {
            hoverRow = downRow = -1;
            Cursor = Cursors.Default;
            InvalidateSurface();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hoverRow = downRow = -1;
        RepaintLayered();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { downRow = HitRow(PointToLogical(e.Location)); RepaintLayered(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int hit = HitRow(PointToLogical(e.Location));
        int fire = (e.Button == MouseButtons.Left && downRow >= 0 && hit == downRow) ? hit : -1;
        downRow = -1;
        if (fire < 0) { RepaintLayered(); return; }

        if (fire == 0) {
            RepaintLayered();
            if (ResolutionMenuRequested != null) ResolutionMenuRequested(this, EventArgs.Empty);
            return;
        }
        HideOverlay();
        if (fire == 1 && ReconnectClicked != null) ReconnectClicked(this, EventArgs.Empty);
        else if (fire == 2 && SetupClicked != null) SetupClicked(this, EventArgs.Empty);
        else if (fire == 3 && EndSessionClicked != null) EndSessionClicked(this, EventArgs.Empty);
    }
}

sealed class DropdownEntry
{
    public string Label = "";
    public string Meta = "";
    public bool Checked;
    public bool Enabled = true;
    public bool SeparatorBefore;
    public Action OnClick;
}

// Shared rounded dark-glass floating dropdown used by both Streaming Host selector and Session -> Guest Resolution.
sealed class FloatingDropdownForm : LayeredHudForm
{
    readonly List<DropdownEntry> entries = new List<DropdownEntry>();
    readonly List<RectangleF> rowRects = new List<RectangleF>();
    float logicalWidth = 220f, logicalHeight = 42f;
    int hoverIndex = -1, downIndex = -1;

    protected override Padding ShadowPad { get { return new Padding(18, 10, 18, 22); } }

    public bool IsOpen { get { return Visible; } }
    public int EntryCount { get { return entries.Count; } }

    public void Open(IList<DropdownEntry> items, Rectangle anchorScreen, bool preferSide, float minLogicalWidth, float scale)
    {
        entries.Clear();
        if (items != null) entries.AddRange(items);
        hoverIndex = downIndex = -1;
        InvalidateSurface();
        MeasureLogical(minLogicalWidth);

        int pw = (int)Math.Ceiling(logicalWidth * scale);
        int ph = (int)Math.Ceiling(logicalHeight * scale);
        Rectangle work = Screen.FromPoint(anchorScreen.Location).WorkingArea;
        int x, y;
        if (preferSide) {
            x = anchorScreen.Right + (int)Math.Round(6 * scale);
            y = anchorScreen.Top - (int)Math.Round(6 * scale);
            if (x + pw > work.Right - 6) x = anchorScreen.Left - pw - (int)Math.Round(6 * scale);
            x = Math.Max(work.Left + 6, Math.Min(work.Right - pw - 6, x));
            y = Math.Max(work.Top + 6, Math.Min(work.Bottom - ph - 6, y));
        } else {
            x = anchorScreen.Left;
            y = anchorScreen.Bottom + (int)Math.Round(4 * scale);
            if (y + ph > work.Bottom - 6) y = anchorScreen.Top - ph - (int)Math.Round(4 * scale);
            x = Math.Max(work.Left + 6, Math.Min(work.Right - pw - 6, x));
            y = Math.Max(work.Top + 6, Math.Min(work.Bottom - ph - 6, y));
        }
        ShowOverlay(new Rectangle(x, y, pw, ph), 255, scale);
        HudWin32.BringToFrontNoActivate(Handle);
    }

    public void CloseDropdown()
    {
        hoverIndex = downIndex = -1;
        InvalidateSurface();
        HideOverlay();
    }

    void MeasureLogical(float minLogicalWidth)
    {
        const float pad = 6f, rowH = 30f, gap = 2f, sepH = 9f;
        float maxW = minLogicalWidth;
        float h = pad * 2f;
        for (int i = 0; i < entries.Count; i++) {
            DropdownEntry item = entries[i];
            if (item.SeparatorBefore && i > 0) h += sepH;
            else if (i > 0) h += gap;
            h += rowH;
            float lw = 12f + 28f + HudText.Measure(item.Label, HudFontStyle.Ui, 12f).Width + 14f;
            if (!string.IsNullOrEmpty(item.Meta)) lw += 14f + HudText.Measure(item.Meta, HudFontStyle.Mono, 11f).Width;
            if (lw > maxW) maxW = lw;
        }
        logicalWidth = Math.Min(360f, maxW);
        logicalHeight = Math.Max(42f, h);
    }

    protected override void PaintSurface(Graphics g, SizeF size)
    {
        var card = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
        HudShadow.DrawRounded(g, card, 10f, 10f, 18f, 150);
        using (var path = Theme.Rounded(card, 10f)) {
            using (var fill = new SolidBrush(HudPalette.PopoverGlass)) g.FillPath(fill, path);
            using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, path);
        }

        rowRects.Clear();
        const float pad = 6f, rowH = 30f, gap = 2f;
        float y = pad, w = size.Width - pad * 2f;

        for (int i = 0; i < entries.Count; i++) {
            DropdownEntry item = entries[i];
            if (item.SeparatorBefore && i > 0) {
                y += 4f;
                using (var pen = new Pen(HudPalette.Hairline, 1f))
                    g.DrawLine(pen, pad + 6f, y, size.Width - pad - 6f, y);
                y += 5f;
            } else if (i > 0) {
                y += gap;
            }

            var r = new RectangleF(pad, y, w, rowH);
            rowRects.Add(r);
            bool hov = item.Enabled && hoverIndex == i;
            if (hov) {
                using (var rpath = Theme.Rounded(r, 7f))
                using (var rfill = new SolidBrush(downIndex == i ? HudPalette.IconActive : HudPalette.Hover))
                    g.FillPath(rfill, rpath);
            }
            if (item.Checked) {
                var cb = new RectangleF(r.X + 9f, r.Y + (r.Height - 13f) / 2f, 13f, 13f);
                HudIcons.Draw(g, HudGlyph.Check, cb, Theme.Accent, 1f, false);
            }
            float textLeft = r.X + 28f;
            float rightReserve = !string.IsNullOrEmpty(item.Meta) ? 54f : 10f;
            Color ink = !item.Enabled ? Theme.Faint : item.Checked ? HudPalette.PureWhite : Theme.Text;
            DrawText(item.Label, HudFontStyle.Ui, 12f, ink, new RectangleF(textLeft, r.Y, r.Right - textLeft - rightReserve, r.Height), StringAlignment.Near, true);

            if (!string.IsNullOrEmpty(item.Meta)) {
                DrawText(item.Meta, HudFontStyle.Mono, 11f, item.Checked ? Theme.Accent : Theme.Faint, new RectangleF(r.X, r.Y, r.Width - 10f, r.Height), StringAlignment.Far);
            }
            y += rowH;
        }
    }

    int HitRow(PointF pt)
    {
        for (int i = 0; i < rowRects.Count && i < entries.Count; i++)
            if (rowRects[i].Contains(pt) && entries[i].Enabled) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int idx = HitRow(PointToLogical(e.Location));
        if (idx != hoverIndex) {
            hoverIndex = idx;
            Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
            RepaintLayered();
        }
    }

    protected override void OnOverlayHidden()
    {
        if (hoverIndex != -1 || downIndex != -1) {
            hoverIndex = downIndex = -1;
            Cursor = Cursors.Default;
            InvalidateSurface();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hoverIndex = downIndex = -1;
        RepaintLayered();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { downIndex = HitRow(PointToLogical(e.Location)); RepaintLayered(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int hit = HitRow(PointToLogical(e.Location));
        int fire = (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex && hit < entries.Count && entries[hit].Enabled) ? hit : -1;
        downIndex = -1;
        if (fire < 0) { RepaintLayered(); return; }
        Action callback = entries[fire].OnClick;
        CloseDropdown();
        if (callback != null) callback();
    }
}

// 248px Quick-Launch "Launch in Annex" Popover above the bottom Pill Dock.
sealed class AppsPopoverForm : LayeredHudForm
{
    readonly List<AgentApp> apps = new List<AgentApp>();
    readonly List<RectangleF> appRects = new List<RectangleF>();
    RectangleF browseRect;
    string emptyMessage = "Loading apps...";
    int hoverIndex = -1, downIndex = -1; // 0..apps.Count-1 = quick app, -2 = Browse footer

    protected override Padding ShadowPad { get { return new Padding(22, 12, 22, 26); } }

    public event Action<string> AppLaunched;
    public event EventHandler BrowseAllClicked;

    public int DisplayedCount { get { return apps.Count; } }

    public void Configure(AgentApp[] list, string statusMessage)
    {
        apps.Clear();
        if (list != null) {
            for (int i = 0; i < list.Length && apps.Count < 6; i++)
                if (list[i] != null && !string.IsNullOrEmpty(list[i].Name)) apps.Add(list[i]);
        }
        emptyMessage = string.IsNullOrEmpty(statusMessage) ? "No apps discovered yet" : statusMessage;
        hoverIndex = downIndex = -1;
        RepaintLayered();
    }

    float EmptyBlockHeight()
    {
        // Card inner text width: 248 - 16 outer pad - 16 inner pad = 216 logical px
        float h = HudText.MeasureWrappedHeight(emptyMessage, HudFontStyle.Ui, 12f, 216f);
        return Math.Max(32f, Math.Min(96f, h + 10f));
    }

    public Size DesiredSize(float scale)
    {
        float bodyH = apps.Count > 0
            ? (apps.Count * 32f + (apps.Count - 1) * 2f)
            : EmptyBlockHeight();
        // 10 top + 18 header + 6 gap + bodyH + 9 divider + 32 footer + 8 bottom
        float lh = 10f + 18f + 6f + bodyH + 9f + 32f + 8f;
        return new Size((int)Math.Round(248 * scale), (int)Math.Round(lh * scale));
    }

    protected override void PaintSurface(Graphics g, SizeF size)
    {
        var card = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
        HudShadow.DrawRounded(g, card, 12f, 11f, 20f, 155);
        using (var path = Theme.Rounded(card, 12f)) {
            using (var fill = new SolidBrush(HudPalette.PopoverGlass)) g.FillPath(fill, path);
            using (var pen = new Pen(HudPalette.Hairline, 1f)) g.DrawPath(pen, path);
        }

        const float pad = 8f, rowH = 32f, gap = 2f;
        float w = size.Width - pad * 2f;
        DrawText("Launch in Annex", HudFontStyle.Semibold, 11.5f, Theme.Muted, new RectangleF(pad + 6f, 10f, w - 12f, 18f));

        float y = 34f;
        appRects.Clear();
        if (apps.Count == 0) {
            float eh = EmptyBlockHeight();
            bool multiLine = eh > 34f;
            DrawText(emptyMessage, HudFontStyle.Ui, 12f, Theme.Muted,
                new RectangleF(pad + 8f, multiLine ? y + 4f : y, w - 16f, multiLine ? eh - 8f : eh),
                StringAlignment.Near, false, multiLine ? StringAlignment.Near : StringAlignment.Center, true);
            y += eh;
        } else {
            for (int i = 0; i < apps.Count; i++) {
                if (i > 0) y += gap;
                var r = new RectangleF(pad, y, w, rowH);
                appRects.Add(r);
                if (hoverIndex == i) {
                    using (var rpath = Theme.Rounded(r, 7f))
                    using (var rfill = new SolidBrush(downIndex == i ? HudPalette.IconActive : HudPalette.Hover))
                        g.FillPath(rfill, rpath);
                }
                var ib = new RectangleF(r.X + 10f, r.Y + (r.Height - 14f) / 2f, 14f, 14f);
                HudIcons.Draw(g, HudGlyph.AppWindow, ib, hoverIndex == i ? Theme.Accent : Theme.Muted, 1f, false);
                DrawText(apps[i].Name, HudFontStyle.Ui, 12.5f, Theme.Text, new RectangleF(ib.Right + 8f, r.Y, r.Right - ib.Right - 14f, r.Height), StringAlignment.Near, true);
                y += rowH;
            }
        }

        y += 4f;
        using (var pen = new Pen(HudPalette.Hairline, 1f))
            g.DrawLine(pen, pad + 6f, y, size.Width - pad - 6f, y);
        y += 5f;

        browseRect = new RectangleF(pad, y, w, rowH);
        if (hoverIndex == -2) {
            using (var rpath = Theme.Rounded(browseRect, 7f))
            using (var rfill = new SolidBrush(downIndex == -2 ? HudPalette.IconActive : HudPalette.Hover))
                g.FillPath(rfill, rpath);
        }
        DrawText("All apps / Browse...", HudFontStyle.Semibold, 12f, Theme.Accent, new RectangleF(browseRect.X + 10f, browseRect.Y, browseRect.Width - 28f, browseRect.Height));
        var chev = new RectangleF(browseRect.Right - 18f, browseRect.Y + (browseRect.Height - 11f) / 2f, 11f, 11f);
        HudIcons.Draw(g, HudGlyph.ChevronRight, chev, Theme.Accent, 1f, false);
    }

    int Hit(PointF pt)
    {
        for (int i = 0; i < appRects.Count; i++)
            if (appRects[i].Contains(pt)) return i;
        if (browseRect.Contains(pt)) return -2;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int idx = Hit(PointToLogical(e.Location));
        if (idx != hoverIndex) {
            hoverIndex = idx;
            Cursor = idx != -1 ? Cursors.Hand : Cursors.Default;
            RepaintLayered();
        }
    }

    protected override void OnOverlayHidden()
    {
        if (hoverIndex != -1 || downIndex != -1) {
            hoverIndex = downIndex = -1;
            Cursor = Cursors.Default;
            InvalidateSurface();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hoverIndex = downIndex = -1;
        RepaintLayered();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { downIndex = Hit(PointToLogical(e.Location)); RepaintLayered(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int hit = Hit(PointToLogical(e.Location));
        int fire = (e.Button == MouseButtons.Left && downIndex != -1 && hit == downIndex) ? hit : -1;
        downIndex = -1;
        if (fire == -1) { RepaintLayered(); return; }
        HideOverlay();
        if (fire == -2) {
            if (BrowseAllClicked != null) BrowseAllClicked(this, EventArgs.Empty);
        } else if (fire >= 0 && fire < apps.Count) {
            if (AppLaunched != null) AppLaunched(apps[fire].Id);
        }
    }
}

// Selective click-through notice toast for errors and explicit user actions.
sealed class NoticeToastForm : LayeredHudForm
{
    string message = "";
    bool isError;
    protected override bool ClickThrough { get { return true; } }
    protected override Padding ShadowPad { get { return new Padding(16, 8, 16, 18); } }

    public void Configure(string text, bool error)
    {
        message = text ?? "";
        isError = error;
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
        HudShadow.DrawRounded(g, pill, pill.Height / 2f, 6f, 13f, 130);
        Color accent = isError ? Theme.Bad : Theme.Accent;
        using (var path = Theme.Rounded(pill, pill.Height / 2f)) {
            using (var fill = new SolidBrush(Color.FromArgb(236, 15, 18, 25))) g.FillPath(fill, path);
            using (var pen = new Pen(Color.FromArgb(isError ? 130 : 90, accent), 1f)) g.DrawPath(pen, path);
        }
        using (var dot = new SolidBrush(accent))
            g.FillEllipse(dot, 13f, (size.Height - 6f) / 2f, 6f, 6f);
        DrawText(message, HudFontStyle.Ui, 12f, Theme.Text, new RectangleF(26f, 0f, size.Width - 38f, size.Height), StringAlignment.Near, true);
    }
}
