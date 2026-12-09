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
    Takeover,
    Release,
    Apps,
    Host,
    Sliders,
    FullscreenEnter,
    FullscreenExit,
    Pin,
    Tray,
    Close,
    Play,
    Repair
}

static class HudWin32
{
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WM_MOUSEACTIVATE = 0x0021;
    public const int MA_NOACTIVATE = 3;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_SHOWWINDOW = 0x0040;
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

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void SetCornerPreference(IntPtr hwnd, bool rounded)
    {
        try {
            int pref = rounded ? 2 : 1; // DWMWCP_ROUND = 2, DWMWCP_DONOTROUND = 1
            DwmSetWindowAttribute(hwnd, 33, ref pref, 4);
        } catch { }
    }

    public static void SetBorderColor(IntPtr hwnd, Color color)
    {
        try {
            int bgr = color.R | (color.G << 8) | (color.B << 16);
            DwmSetWindowAttribute(hwnd, 34, ref bgr, 4);
        } catch { }
    }

    public static void CommitLayeredBitmap(IntPtr hwnd, Point screenLocation, Bitmap surface, byte masterAlpha)
    {
        if (hwnd == IntPtr.Zero || surface == null || surface.Width <= 0 || surface.Height <= 0) return;
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return;
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        try {
            hBitmap = surface.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);
            var dst = new POINT(screenLocation.X, screenLocation.Y);
            var size = new SIZE(surface.Width, surface.Height);
            var src = new POINT(0, 0);
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = masterAlpha, AlphaFormat = 1 };
            UpdateLayeredWindow(hwnd, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
        } finally {
            if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
static class HudIcons
{
    public static void Draw(Graphics g, HudGlyph glyph, RectangleF box, Color color, float scale, bool active)
    {
        if (glyph == HudGlyph.None) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float cx = box.X + box.Width / 2f, cy = box.Y + box.Height / 2f;
        float r = Math.Min(box.Width, box.Height) * 0.34f;
        using (var pen = new Pen(color, Math.Max(1.4f, 1.55f * scale)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
        using (var fill = new SolidBrush(color))
        {
            switch (glyph)
            {
                case HudGlyph.Takeover:
                    PointF[] arrow = {
                        new PointF(cx - r * 0.65f, cy - r * 0.85f),
                        new PointF(cx - r * 0.65f, cy + r * 0.75f),
                        new PointF(cx - r * 0.15f, cy + r * 0.35f),
                        new PointF(cx + r * 0.22f, cy + r * 0.92f),
                        new PointF(cx + r * 0.48f, cy + r * 0.76f),
                        new PointF(cx + r * 0.12f, cy + r * 0.20f),
                        new PointF(cx + r * 0.68f, cy + r * 0.18f)
                    };
                    g.FillPolygon(fill, arrow);
                    break;
                case HudGlyph.Release:
                    g.DrawArc(pen, cx - r * 0.75f, cy - r * 0.75f, r * 1.5f, r * 1.5f, 35, 290);
                    g.DrawLine(pen, cx + r * 0.1f, cy, cx + r * 0.9f, cy);
                    g.DrawLine(pen, cx + r * 0.55f, cy - r * 0.38f, cx + r * 0.9f, cy);
                    g.DrawLine(pen, cx + r * 0.55f, cy + r * 0.38f, cx + r * 0.9f, cy);
                    break;
                case HudGlyph.Apps:
                    float cell = r * 0.68f, gap = r * 0.24f;
                    for (int row = 0; row < 2; row++)
                        for (int col = 0; col < 2; col++) {
                            var sq = new RectangleF(cx - cell - gap / 2f + col * (cell + gap), cy - cell - gap / 2f + row * (cell + gap), cell, cell);
                            using (var p = Theme.Rounded(sq, 1.8f * scale)) g.DrawPath(pen, p);
                        }
                    break;
                case HudGlyph.Sliders:
                    float y1 = cy - r * 0.48f, y2 = cy + r * 0.48f;
                    g.DrawLine(pen, cx - r * 0.85f, y1, cx + r * 0.85f, y1);
                    g.DrawLine(pen, cx - r * 0.85f, y2, cx + r * 0.85f, y2);
                    float k = r * 0.34f;
                    using (var bg = new SolidBrush(Theme.Card)) {
                        g.FillEllipse(bg, cx + r * 0.25f - k, y1 - k, k * 2, k * 2);
                        g.DrawEllipse(pen, cx + r * 0.25f - k, y1 - k, k * 2, k * 2);
                        g.FillEllipse(bg, cx - r * 0.28f - k, y2 - k, k * 2, k * 2);
                        g.DrawEllipse(pen, cx - r * 0.28f - k, y2 - k, k * 2, k * 2);
                    }
                    break;
                case HudGlyph.FullscreenEnter:
                    float e = r * 0.82f, arm = r * 0.46f;
                    g.DrawLines(pen, new[] { new PointF(cx - e, cy - e + arm), new PointF(cx - e, cy - e), new PointF(cx - e + arm, cy - e) });
                    g.DrawLines(pen, new[] { new PointF(cx + e - arm, cy - e), new PointF(cx + e, cy - e), new PointF(cx + e, cy - e + arm) });
                    g.DrawLines(pen, new[] { new PointF(cx - e, cy + e - arm), new PointF(cx - e, cy + e), new PointF(cx - e + arm, cy + e) });
                    g.DrawLines(pen, new[] { new PointF(cx + e - arm, cy + e), new PointF(cx + e, cy + e), new PointF(cx + e, cy + e - arm) });
                    break;
                case HudGlyph.FullscreenExit:
                    float o = r * 0.88f, i = r * 0.36f;
                    g.DrawLines(pen, new[] { new PointF(cx - o, cy - i), new PointF(cx - i, cy - i), new PointF(cx - i, cy - o) });
                    g.DrawLines(pen, new[] { new PointF(cx + o, cy - i), new PointF(cx + i, cy - i), new PointF(cx + i, cy - o) });
                    g.DrawLines(pen, new[] { new PointF(cx - o, cy + i), new PointF(cx - i, cy + i), new PointF(cx - i, cy + o) });
                    g.DrawLines(pen, new[] { new PointF(cx + o, cy + i), new PointF(cx + i, cy + i), new PointF(cx + i, cy + o) });
                    break;
                case HudGlyph.Pin:
                    var head = new RectangleF(cx - r * 0.48f, cy - r * 0.78f, r * 0.96f, r * 0.68f);
                    using (var p = Theme.Rounded(head, 2f * scale)) {
                        if (active) g.FillPath(fill, p);
                        g.DrawPath(pen, p);
                    }
                    g.DrawLine(pen, cx - r * 0.68f, cy - r * 0.10f, cx + r * 0.68f, cy - r * 0.10f);
                    g.DrawLine(pen, cx, cy - r * 0.10f, cx, cy + r * 0.82f);
                    break;
                case HudGlyph.Tray:
                    g.DrawLine(pen, cx, cy - r * 0.75f, cx, cy + r * 0.25f);
                    g.DrawLines(pen, new[] { new PointF(cx - r * 0.45f, cy - r * 0.18f), new PointF(cx, cy + r * 0.28f), new PointF(cx + r * 0.45f, cy - r * 0.18f) });
                    g.DrawLines(pen, new[] { new PointF(cx - r * 0.75f, cy + r * 0.35f), new PointF(cx - r * 0.75f, cy + r * 0.75f), new PointF(cx + r * 0.75f, cy + r * 0.75f), new PointF(cx + r * 0.75f, cy + r * 0.35f) });
                    break;
                case HudGlyph.Close:
                    float c = r * 0.62f;
                    g.DrawLine(pen, cx - c, cy - c, cx + c, cy + c);
                    g.DrawLine(pen, cx + c, cy - c, cx - c, cy + c);
                    break;
                case HudGlyph.Play:
                    PointF[] tri = { new PointF(cx - r * 0.45f, cy - r * 0.72f), new PointF(cx - r * 0.45f, cy + r * 0.72f), new PointF(cx + r * 0.72f, cy) };
                    g.FillPolygon(fill, tri);
                    break;
                case HudGlyph.Repair:
                    g.DrawEllipse(pen, cx - r * 0.68f, cy - r * 0.68f, r * 1.36f, r * 1.36f);
                    g.FillEllipse(fill, cx - r * 0.22f, cy - r * 0.22f, r * 0.44f, r * 0.44f);
                    break;
            }
        }
    }
}
// Animated dark layered tooltip with smooth opacity + vertical slide transition.
sealed class AnimatedDarkTip : Form
{
    readonly Timer anim = new Timer { Interval = 16 };
    readonly Font labelFont = new Font("Segoe UI", 8.5f, FontStyle.Regular);
    readonly Font keyFont = new Font("Segoe UI Semibold", 7.8f, FontStyle.Bold);
    string tipText = "", shortcutText = "";
    Point anchorScreen;
    bool placeBelow;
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

    public void ShowFor(Point anchor, string text, string shortcut, bool below)
    {
        if (string.IsNullOrEmpty(text)) { HideTip(); return; }
        if (showing && tipText == text && shortcutText == (shortcut ?? "") && Math.Abs(anchorScreen.X - anchor.X) <= 2 && Math.Abs(anchorScreen.Y - anchor.Y) <= 2) return;
        tipText = text;
        shortcutText = shortcut ?? "";
        anchorScreen = anchor;
        placeBelow = below;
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
        if (elapsed < 150) return;
        progress = Math.Min(1f, (elapsed - 150) / 110f);
        float eased = 1f - (1f - progress) * (1f - progress);
        Render(eased);
        if (progress >= 1f) anim.Stop();
    }

    void Render(float eased)
    {
        float scale = DeviceDpi / 96f;
        Size textSz, keySz = Size.Empty;
        using (var probe = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
        using (var g = Graphics.FromImage(probe)) {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            SizeF tf = g.MeasureString(tipText, labelFont);
            textSz = new Size((int)Math.Ceiling(tf.Width), (int)Math.Ceiling(tf.Height));
            if (shortcutText.Length > 0) {
                SizeF kf = g.MeasureString(shortcutText, keyFont);
                keySz = new Size((int)Math.Ceiling(kf.Width) + (int)(10 * scale), (int)Math.Ceiling(kf.Height) + (int)(2 * scale));
            }
        }
        int padX = (int)(10 * scale), padY = (int)(6 * scale), gap = shortcutText.Length > 0 ? (int)(6 * scale) : 0;
        int w = padX * 2 + textSz.Width + gap + keySz.Width;
        int h = Math.Max(textSz.Height, keySz.Height) + padY * 2;
        int slide = (int)Math.Round((1f - eased) * 5f * scale);
        int x = anchorScreen.X - w / 2;
        int y = placeBelow ? anchorScreen.Y + (int)(8 * scale) - slide : anchorScreen.Y - h - (int)(8 * scale) + slide;
        Screen scr = Screen.FromPoint(anchorScreen);
        if (x < scr.WorkingArea.Left + 4) x = scr.WorkingArea.Left + 4;
        if (x + w > scr.WorkingArea.Right - 4) x = scr.WorkingArea.Right - w - 4;

        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
        using (var g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var rect = new RectangleF(0.5f, 0.5f, w - 1.5f, h - 1.5f);
            using (var path = Theme.Rounded(rect, 7f * scale)) {
                using (var fill = new SolidBrush(Color.FromArgb(242, Theme.Card))) g.FillPath(fill, path);
                using (var pen = new Pen(Color.FromArgb(220, Theme.Border), 1f)) g.DrawPath(pen, path);
            }
            using (var ink = new SolidBrush(Theme.Text))
                g.DrawString(tipText, labelFont, ink, padX, (h - textSz.Height) / 2f);
            if (shortcutText.Length > 0) {
                var badge = new RectangleF(padX + textSz.Width + gap, (h - keySz.Height) / 2f, keySz.Width, keySz.Height);
                using (var bpath = Theme.Rounded(badge, 4f * scale))
                using (var bfill = new SolidBrush(Color.FromArgb(220, Theme.Surface)))
                using (var bpen = new Pen(Theme.Border, 1f)) {
                    g.FillPath(bfill, bpath);
                    g.DrawPath(bpen, bpath);
                }
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                using (var muted = new SolidBrush(Theme.Muted))
                    g.DrawString(shortcutText, keyFont, muted, badge, sf);
            }
            if (!Visible) HudWin32.ShowWindow(Handle, HudWin32.SW_SHOWNOACTIVATE);
            HudWin32.CommitLayeredBitmap(Handle, new Point(x, y), bmp, (byte)Math.Max(1, Math.Min(255, (int)(eased * 248))));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { anim.Dispose(); labelFont.Dispose(); keyFont.Dispose(); }
        base.Dispose(disposing);
    }
}
// Base per-pixel alpha layered HUD overlay that never steals focus from LauncherWindow.
abstract class LayeredHudForm : Form
{
    byte currentAlpha = 255;

    protected LayeredHudForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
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
        base.WndProc(ref m);
    }

    public void ShowOverlay(Rectangle screenBounds, byte alpha)
    {
        currentAlpha = alpha;
        if (screenBounds.Width <= 0 || screenBounds.Height <= 0 || alpha == 0) {
            HideOverlay();
            return;
        }
        if (!IsHandleCreated) CreateHandle();
        Bounds = screenBounds;
        if (!Visible) HudWin32.ShowWindow(Handle, HudWin32.SW_SHOWNOACTIVATE);
        RepaintLayered();
    }

    public void HideOverlay()
    {
        if (IsHandleCreated && Visible) Hide();
    }

    public void RepaintLayered()
    {
        if (!IsHandleCreated || !Visible || Width <= 0 || Height <= 0) return;
        using (var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb))
        using (var g = Graphics.FromImage(bmp)) {
            PaintSurface(g, new Size(Width, Height), DeviceDpi / 96f);
            HudWin32.CommitLayeredBitmap(Handle, Location, bmp, currentAlpha);
        }
    }

    public void PaintComposite(Graphics target, Point localOrigin, Size size, float scale)
    {
        if (size.Width <= 0 || size.Height <= 0) return;
        GraphicsState saved = target.Save();
        try {
            target.TranslateTransform(localOrigin.X, localOrigin.Y);
            PaintSurface(target, size, scale);
        } finally {
            target.Restore(saved);
        }
    }

    protected abstract void PaintSurface(Graphics g, Size size, float scale);
}

// Non-layout-shifting 2px accent frame displayed over the 16:9 stage while Takeover is armed.
sealed class TakeoverFrameForm : LayeredHudForm
{
    public bool RoundedCorners = true;
    protected override bool ClickThrough { get { return true; } }

    protected override void PaintSurface(Graphics g, Size size, float scale)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float stroke = Math.Max(2f, 2f * scale);
        var rect = new RectangleF(stroke / 2f, stroke / 2f, size.Width - stroke - 0.5f, size.Height - stroke - 0.5f);
        float radius = RoundedCorners ? 8f * scale : 0f;
        using (var path = Theme.Rounded(rect, radius))
        using (var pen = new Pen(Color.FromArgb(225, Theme.Accent), stroke))
            g.DrawPath(pen, path);
    }
}

// Slim top-center status pill visible during Takeover with 1-click Release and Ctrl+Alt hint.
sealed class TakeoverBannerForm : LayeredHudForm
{
    readonly Font textFont = new Font("Segoe UI Semibold", 8.5f, FontStyle.Bold);
    readonly Font keyFont = new Font("Segoe UI Semibold", 7.8f, FontStyle.Bold);
    RectangleF releaseRect;
    bool hoverRelease, downRelease;
    public event EventHandler ReleaseRequested;

    public Size DesiredSize(float scale)
    {
        return new Size((int)Math.Round(228 * scale), (int)Math.Round(30 * scale));
    }

    protected override void PaintSurface(Graphics g, Size size, float scale)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var pill = new RectangleF(0.5f, 0.5f, size.Width - 1.5f, size.Height - 1.5f);
        using (var path = Theme.Rounded(pill, (size.Height - 1f) / 2f)) {
            using (var fill = new SolidBrush(Color.FromArgb(228, Theme.Rail))) g.FillPath(fill, path);
            using (var pen = new Pen(Color.FromArgb(190, Theme.Accent), 1.1f)) g.DrawPath(pen, path);
        }
        float dot = 6.5f * scale;
        float dotX = 11f * scale, dotY = (size.Height - dot) / 2f;
        using (var halo = new SolidBrush(Color.FromArgb(65, Theme.Accent)))
            g.FillEllipse(halo, dotX - 2f * scale, dotY - 2f * scale, dot + 4f * scale, dot + 4f * scale);
        using (var dotFill = new SolidBrush(Theme.Accent))
            g.FillEllipse(dotFill, dotX, dotY, dot, dot);

        using (var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center })
        using (var ink = new SolidBrush(Theme.Text))
            g.DrawString("Live input", textFont, ink, new RectangleF(dotX + dot + 6f * scale, 0, 82f * scale, size.Height), sf);

        var keyBox = new RectangleF(92f * scale, 5f * scale, 54f * scale, size.Height - 10f * scale);
        using (var kp = Theme.Rounded(keyBox, 4f * scale))
        using (var kf = new SolidBrush(Color.FromArgb(215, Theme.Surface)))
        using (var kpen = new Pen(Theme.Border, 1f)) {
            g.FillPath(kf, kp);
            g.DrawPath(kpen, kp);
        }
        using (var csf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        using (var muted = new SolidBrush(Theme.Muted))
            g.DrawString("Ctrl+Alt", keyFont, muted, keyBox, csf);

        releaseRect = new RectangleF(152f * scale, 3.5f * scale, size.Width - 156f * scale, size.Height - 7f * scale);
        using (var rp = Theme.Rounded(releaseRect, (releaseRect.Height) / 2f)) {
            Color rbg = downRelease ? Theme.Border : hoverRelease ? Theme.SurfaceHover : Color.FromArgb(210, Theme.Surface);
            using (var rf = new SolidBrush(rbg)) g.FillPath(rf, rp);
            using (var csf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            using (var accent = new SolidBrush(Theme.Accent))
                g.DrawString("Release", textFont, accent, releaseRect, csf);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool hit = releaseRect.Contains(e.Location);
        if (hit != hoverRelease) { hoverRelease = hit; Cursor = hit ? Cursors.Hand : Cursors.Default; RepaintLayered(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoverRelease || downRelease) { hoverRelease = downRelease = false; RepaintLayered(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && releaseRect.Contains(e.Location)) { downRelease = true; RepaintLayered(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        bool fire = downRelease && e.Button == MouseButtons.Left && releaseRect.Contains(e.Location);
        downRelease = false;
        RepaintLayered();
        if (fire && ReleaseRequested != null) ReleaseRequested(this, EventArgs.Empty);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { textFont.Dispose(); keyFont.Dispose(); }
        base.Dispose(disposing);
    }
}
// Floating bottom pill dock: Takeover/Start, Open app, Streaming host chip, Session options, Fullscreen.
sealed class PillDockForm : LayeredHudForm
{
    sealed class Slot
    {
        public AnnexButton Proxy;
        public HudGlyph Glyph;
        public string Label = "";
        public string Tip = "";
        public string Shortcut = "";
        public bool Primary;
        public bool Active;
        public bool HasDot;
        public Color DotColor = Theme.Faint;
        public bool IconOnly;
        public RectangleF Bounds;
    }

    readonly AnimatedDarkTip tip;
    readonly Font labelFont = new Font("Segoe UI Semibold", 9f, FontStyle.Bold);
    readonly Slot primarySlot, appSlot, hostSlot, sessionSlot, fullscreenSlot;
    readonly Slot[] slots;
    int hoverIndex = -1, downIndex = -1;

    public PillDockForm(AnimatedDarkTip sharedTip, Control proxyParent, EventHandler onPrimary, EventHandler onOpenApp,
        EventHandler onHost, EventHandler onSession, EventHandler onFullscreen)
    {
        tip = sharedTip;
        primarySlot = new Slot { Proxy = MakeProxy("Start desktop", onPrimary), Glyph = HudGlyph.Play, Label = "Start desktop", Primary = true };
        appSlot = new Slot { Proxy = MakeProxy("Open app", onOpenApp), Glyph = HudGlyph.Apps, Label = "Open app", Tip = "Launch app in Annex desktop" };
        hostSlot = new Slot { Proxy = MakeProxy("Streaming host", onHost), HasDot = true, Label = "Host", Tip = "Streaming host" };
        sessionSlot = new Slot { Proxy = MakeProxy("Session options", onSession), Glyph = HudGlyph.Sliders, IconOnly = true, Tip = "Display & session" };
        fullscreenSlot = new Slot { Proxy = MakeProxy("Fullscreen", onFullscreen), Glyph = HudGlyph.FullscreenEnter, IconOnly = true, Tip = "Fullscreen", Shortcut = "F11" };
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

    public AnnexButton PrimaryButton { get { return primarySlot.Proxy; } }
    public AnnexButton OpenAppButton { get { return appSlot.Proxy; } }
    public AnnexButton HostButton { get { return hostSlot.Proxy; } }
    public AnnexButton SessionButton { get { return sessionSlot.Proxy; } }
    public AnnexButton FullscreenButton { get { return fullscreenSlot.Proxy; } }

    public void ConfigureState(bool connected, bool setupReady, bool busy, bool ending, ViewerInputMode inputMode,
        string hostChipLabel, Color hostDot, bool hostPopoverOpen, bool sessionPopoverOpen, bool isFullscreen)
    {
        if (!setupReady) {
            primarySlot.Label = "Setup / repair";
            primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Setup / repair";
            primarySlot.Glyph = HudGlyph.Repair;
            primarySlot.Primary = true;
            primarySlot.Active = false;
            primarySlot.Proxy.Enabled = !ending;
            primarySlot.Tip = "Configure Windows child sessions";
            primarySlot.Shortcut = "";
        } else if (!connected) {
            primarySlot.Label = "Start desktop";
            primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Start desktop";
            primarySlot.Glyph = HudGlyph.Play;
            primarySlot.Primary = true;
            primarySlot.Active = false;
            primarySlot.Proxy.Enabled = !ending;
            primarySlot.Tip = "Attach Annex desktop";
            primarySlot.Shortcut = "";
        } else if (inputMode == ViewerInputMode.ViewOnly) {
            primarySlot.Label = "Takeover";
            primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Takeover";
            primarySlot.Glyph = HudGlyph.Takeover;
            primarySlot.Primary = true;
            primarySlot.Active = false;
            primarySlot.Proxy.Enabled = !ending;
            primarySlot.Tip = "Send mouse & keyboard to desktop";
            primarySlot.Shortcut = "";
        } else {
            primarySlot.Label = "Release";
            primarySlot.Proxy.Text = primarySlot.Proxy.AccessibleName = "Release";
            primarySlot.Glyph = HudGlyph.Release;
            primarySlot.Primary = false;
            primarySlot.Active = true;
            primarySlot.Proxy.Enabled = true;
            primarySlot.Tip = "Return to view-only";
            primarySlot.Shortcut = "Ctrl+Alt";
        }

        appSlot.Proxy.Enabled = connected && !busy && !ending;
        hostSlot.Label = hostChipLabel;
        hostSlot.DotColor = hostDot;
        hostSlot.Active = hostPopoverOpen;
        hostSlot.Proxy.Enabled = !ending;

        sessionSlot.Active = sessionPopoverOpen;
        sessionSlot.Proxy.Enabled = true;

        fullscreenSlot.Glyph = isFullscreen ? HudGlyph.FullscreenExit : HudGlyph.FullscreenEnter;
        fullscreenSlot.Active = isFullscreen;
        fullscreenSlot.Proxy.Text = fullscreenSlot.Proxy.AccessibleName = isFullscreen ? "Exit fullscreen" : "Fullscreen";
        fullscreenSlot.Tip = isFullscreen ? "Exit fullscreen" : "Fullscreen";
    }

    public Size MeasureDock(float scale)
    {
        int h = (int)Math.Round(44 * scale);
        float x = 6f * scale;
        using (var probe = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
        using (var g = Graphics.FromImage(probe)) {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int i = 0; i < slots.Length; i++) {
                Slot s = slots[i];
                float w;
                if (s.IconOnly) w = 34f * scale;
                else {
                    float tw = g.MeasureString(s.Label, labelFont).Width;
                    float iconSpace = (s.Glyph != HudGlyph.None || s.HasDot) ? 18f * scale : 0f;
                    w = tw + iconSpace + 22f * scale;
                }
                s.Bounds = new RectangleF(x, 5f * scale, w, h - 10f * scale);
                x += w + 4f * scale;
                if (i == 0 || i == 2) x += 7f * scale; // subtle divider gap after primary action and after host chip
            }
        }
        return new Size((int)Math.Ceiling(x + 2f * scale), h);
    }

    public Point SlotAnchorScreen(int slotIndex)
    {
        RectangleF r = slots[slotIndex].Bounds;
        return PointToScreen(new Point((int)Math.Round(r.X + r.Width / 2f), 0));
    }

    protected override void PaintSurface(Graphics g, Size size, float scale)
    {
        MeasureDock(scale);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var outer = new RectangleF(1f, 1f, size.Width - 2.5f, size.Height - 2.5f);
        using (var shadowPath = Theme.Rounded(new RectangleF(outer.X, outer.Y + 1f * scale, outer.Width, outer.Height), (outer.Height) / 2f))
        using (var shadow = new SolidBrush(Color.FromArgb(60, 0, 0, 0)))
            g.FillPath(shadow, shadowPath);

        using (var path = Theme.Rounded(outer, outer.Height / 2f)) {
            using (var fill = new SolidBrush(Color.FromArgb(232, Theme.Rail))) g.FillPath(fill, path);
            using (var pen = new Pen(Color.FromArgb(210, Theme.Border), 1f)) g.DrawPath(pen, path);
        }

        for (int i = 0; i < slots.Length; i++) {
            Slot s = slots[i];
            RectangleF r = s.Bounds;
            bool enabled = s.Proxy.Enabled;
            bool hov = enabled && hoverIndex == i;
            bool dn = enabled && downIndex == i;

            using (var bpath = Theme.Rounded(r, r.Height / 2f)) {
                if (s.Primary && enabled) {
                    Color c1 = dn ? Theme.Accent2 : hov ? Lighten(Theme.Accent, 16) : Theme.Accent;
                    Color c2 = dn ? Theme.Accent2 : hov ? Lighten(Theme.Accent2, 16) : Theme.Accent2;
                    using (var grad = new LinearGradientBrush(r, c1, c2, LinearGradientMode.ForwardDiagonal))
                        g.FillPath(grad, bpath);
                } else if (s.Active && enabled) {
                    using (var fill = new SolidBrush(Color.FromArgb(235, 34, 43, 62))) g.FillPath(fill, bpath);
                    using (var pen = new Pen(Color.FromArgb(180, Theme.Accent), 1f)) g.DrawPath(pen, bpath);
                } else if (hov || dn) {
                    using (var fill = new SolidBrush(dn ? Theme.Border : Theme.SurfaceHover)) g.FillPath(fill, bpath);
                }
            }

            Color ink = !enabled ? Theme.Faint
                : s.Primary ? Theme.OnAccent
                : s.Active ? Theme.Accent
                : hov ? Theme.Text
                : Theme.Muted;
            if (!s.IconOnly && enabled && !s.Primary && !s.Active) ink = Theme.Text;

            if (s.IconOnly) {
                HudIcons.Draw(g, s.Glyph, RectangleF.Inflate(r, -8f * scale, -8f * scale), ink, scale, s.Active);
            } else {
                float left = r.X + 11f * scale;
                if (s.HasDot) {
                    float d = 7f * scale, dy = r.Y + (r.Height - d) / 2f;
                    Color dc = enabled ? s.DotColor : Theme.Faint;
                    using (var halo = new SolidBrush(Color.FromArgb(52, dc)))
                        g.FillEllipse(halo, left - 2f * scale, dy - 2f * scale, d + 4f * scale, d + 4f * scale);
                    using (var df = new SolidBrush(dc))
                        g.FillEllipse(df, left, dy, d, d);
                    left += d + 7f * scale;
                } else if (s.Glyph != HudGlyph.None) {
                    var ib = new RectangleF(left - 2f * scale, r.Y + (r.Height - 16f * scale) / 2f, 16f * scale, 16f * scale);
                    HudIcons.Draw(g, s.Glyph, ib, ink, scale, s.Active);
                    left += 17f * scale;
                }
                var textBox = new RectangleF(left, r.Y, r.Right - left - 8f * scale, r.Height);
                using (var sf = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
                using (var brush = new SolidBrush(ink))
                    g.DrawString(s.Label, labelFont, brush, textBox, sf);
            }

            if (i == 0 || i == 2) {
                float divX = r.Right + 5.5f * scale;
                using (var divPen = new Pen(Color.FromArgb(160, Theme.Border), 1f))
                    g.DrawLine(divPen, divX, size.Height * 0.28f, divX, size.Height * 0.72f);
            }
        }
    }

    static Color Lighten(Color c, int delta)
    {
        return Color.FromArgb(c.A, Math.Min(255, c.R + delta), Math.Min(255, c.G + delta), Math.Min(255, c.B + delta));
    }

    int HitSlot(Point pt)
    {
        for (int i = 0; i < slots.Length; i++)
            if (slots[i].Bounds.Contains(pt)) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int idx = HitSlot(e.Location);
        if (idx != hoverIndex) {
            hoverIndex = idx;
            Cursor = idx >= 0 && slots[idx].Proxy.Enabled ? Cursors.Hand : Cursors.Default;
            RepaintLayered();
            if (idx < 0 || !slots[idx].Proxy.Enabled || string.IsNullOrEmpty(slots[idx].Tip)) tip.HideTip();
            else {
                RectangleF r = slots[idx].Bounds;
                Point anchor = PointToScreen(new Point((int)(r.X + r.Width / 2f), 0));
                tip.ShowFor(anchor, slots[idx].Tip, slots[idx].Shortcut, false);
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
        if (e.Button == MouseButtons.Left) {
            int idx = HitSlot(e.Location);
            downIndex = idx >= 0 && slots[idx].Proxy.Enabled ? idx : -1;
            tip.HideTip();
            RepaintLayered();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int hit = HitSlot(e.Location);
        int fire = (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex && slots[hit].Proxy.Enabled) ? hit : -1;
        downIndex = -1;
        RepaintLayered();
        if (fire >= 0) slots[fire].Proxy.PerformClick();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) labelFont.Dispose();
        base.Dispose(disposing);
    }
}
// Top-right standalone circular controls: Pin on top, Minimize to tray, Close.
sealed class CornerHudForm : LayeredHudForm
{
    readonly AnimatedDarkTip tip;
    readonly AnnexButton pinProxy, trayProxy, closeProxy;
    RectangleF[] circles = new RectangleF[3];
    int hoverIndex = -1, downIndex = -1;
    bool pinned;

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

    public Size DesiredSize(float scale)
    {
        int d = (int)Math.Round(32 * scale), gap = (int)Math.Round(8 * scale);
        return new Size(d * 3 + gap * 2 + 4, d + 4);
    }

    protected override void PaintSurface(Graphics g, Size size, float scale)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float d = 32f * scale, gap = 8f * scale;
        HudGlyph[] glyphs = { HudGlyph.Pin, HudGlyph.Tray, HudGlyph.Close };
        for (int i = 0; i < 3; i++) {
            var rect = new RectangleF(2f + i * (d + gap), 2f, d, d);
            circles[i] = rect;
            bool hov = hoverIndex == i, dn = downIndex == i;
            bool isClose = i == 2, isPin = i == 0 && pinned;
            Color bg = isClose && hov ? Color.FromArgb(228, 190, 58, 86)
                : isPin ? Color.FromArgb(232, 36, 48, 72)
                : dn ? Color.FromArgb(238, Theme.Border)
                : hov ? Color.FromArgb(235, Theme.SurfaceHover)
                : Color.FromArgb(214, Theme.Rail);
            Color border = isClose && hov ? Theme.Bad
                : isPin ? Theme.Accent
                : Color.FromArgb(190, Theme.Border);
            Color ink = isClose && hov ? Color.White
                : isPin ? Theme.Accent
                : hov ? Theme.Text
                : Theme.Muted;
            using (var shadow = new SolidBrush(Color.FromArgb(48, 0, 0, 0)))
                g.FillEllipse(shadow, rect.X, rect.Y + 1.2f * scale, rect.Width, rect.Height);
            using (var fill = new SolidBrush(bg))
                g.FillEllipse(fill, rect);
            using (var pen = new Pen(border, 1f))
                g.DrawEllipse(pen, rect);
            HudIcons.Draw(g, glyphs[i], RectangleF.Inflate(rect, -6.5f * scale, -6.5f * scale), ink, scale, isPin);
        }
    }

    int HitIndex(Point pt)
    {
        for (int i = 0; i < circles.Length; i++) {
            RectangleF r = circles[i];
            float dx = pt.X - (r.X + r.Width / 2f), dy = pt.Y - (r.Y + r.Height / 2f), rad = r.Width / 2f;
            if (dx * dx + dy * dy <= rad * rad) return i;
        }
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int idx = HitIndex(e.Location);
        if (idx != hoverIndex) {
            hoverIndex = idx;
            Cursor = idx >= 0 ? Cursors.Hand : Cursors.Default;
            RepaintLayered();
            if (idx < 0) tip.HideTip();
            else {
                RectangleF r = circles[idx];
                Point anchor = PointToScreen(new Point((int)(r.X + r.Width / 2f), (int)r.Bottom));
                string label = idx == 0 ? (pinned ? "Pinned on top" : "Pin on top") : idx == 1 ? "Minimize to tray" : "Close";
                tip.ShowFor(anchor, label, null, true);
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
        if (e.Button == MouseButtons.Left) { downIndex = HitIndex(e.Location); tip.HideTip(); RepaintLayered(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int hit = HitIndex(e.Location);
        int fire = (e.Button == MouseButtons.Left && downIndex >= 0 && hit == downIndex) ? hit : -1;
        downIndex = -1;
        RepaintLayered();
        if (fire == 0) pinProxy.PerformClick();
        else if (fire == 1) trayProxy.PerformClick();
        else if (fire == 2) closeProxy.PerformClick();
    }
}
// Base borderless DWM-rounded popover anchored above the floating pill dock.
class DockPopoverForm : Form
{
    public bool SuppressAutoClose;

    public DockPopoverForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Card;
        ForeColor = Theme.Text;
        Font = new Font("Segoe UI", 9.2f);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Padding = new Padding(16, 14, 16, 14);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        KeyPreview = true;
    }

    protected override CreateParams CreateParams
    {
        get {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= HudWin32.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!Theme.HighContrast) {
            HudWin32.SetCornerPreference(Handle, true);
            HudWin32.SetBorderColor(Handle, Theme.Border);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape) { Hide(); e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!SuppressAutoClose && Visible) {
            BeginInvoke(new Action(delegate {
                if (!SuppressAutoClose && Visible && !ContainsFocus) Hide();
            }));
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using (var pen = new Pen(Theme.Border))
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    public void ShowAbove(Point anchorScreen, Rectangle ownerBounds)
    {
        PerformLayout();
        if (ownerBounds.Left < -10000 || ownerBounds.Top < -10000) {
            Location = new Point(ownerBounds.Left, ownerBounds.Top);
            if (!Visible) HudWin32.ShowWindow(Handle, HudWin32.SW_SHOWNOACTIVATE);
            Visible = true;
            return;
        }
        int x = anchorScreen.X - Width / 2;
        int y = anchorScreen.Y - Height - (int)(10 * DeviceDpi / 96f);
        Screen scr = Screen.FromRectangle(ownerBounds);
        Rectangle area = scr.WorkingArea;
        if (x < area.Left + 8) x = area.Left + 8;
        if (x + Width > area.Right - 8) x = area.Right - Width - 8;
        if (y < area.Top + 8) y = Math.Max(area.Top + 8, ownerBounds.Top + 16);
        Location = new Point(x, y);
        if (!Visible) Show(Owner);
        Activate();
    }
}
