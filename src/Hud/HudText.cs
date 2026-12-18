using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Annex.Hud
{
    enum HudFontStyle { Ui, Semibold, Mono, Display }

    struct HudTextCall
    {
        public string Text;
        public HudFontStyle Style;
        public float CssPx, RotateDeg, OffsetYLogical, Scale;
        public Color Color;
        public RectangleF LogicalRect;
        public StringAlignment HAlign, VAlign;
        public bool Ellipsis, Wrap;
        public PointF RotateCenterLogical;
    }

    static class HudFonts
    {
        static readonly Dictionary<string, Font> cache = new Dictionary<string, Font>(StringComparer.Ordinal);
        public static readonly string UiFamily = PickInstalled("Segoe UI Variable Text", "Segoe UI");
        public static readonly string DisplayFamily = PickInstalled("Segoe UI Variable Display", "Segoe UI Variable Text", "Segoe UI");
        static readonly string semiboldFamily = PickInstalled("Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI");
        static readonly string displayGdiFamily = PickInstalled("Segoe UI Variable Display Semib", "Segoe UI Variable Display", "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI");
        public static readonly string MonoFamily = PickInstalled("Cascadia Mono", "Consolas");

        static string PickInstalled(params string[] candidates)
        {
            foreach (string name in candidates) {
                if (string.IsNullOrEmpty(name)) continue;
                try { using (var probe = new FontFamily(name)) return probe.Name; } catch { }
            }
            return "Segoe UI";
        }

        static FontStyle SemiStyle(string family) => family.IndexOf("Semib", StringComparison.OrdinalIgnoreCase) >= 0 ? FontStyle.Regular : FontStyle.Bold;
        public static Font Ui(float cssPx, float scale = 1f) => Get(UiFamily, cssPx, FontStyle.Regular, scale);
        public static Font Semibold(float cssPx, float scale = 1f) => Get(semiboldFamily, cssPx, SemiStyle(semiboldFamily), scale);
        public static Font Display(float cssPx, float scale = 1f) => Get(displayGdiFamily, cssPx, SemiStyle(displayGdiFamily), scale);
        public static Font Mono(float cssPx, float scale = 1f) => Get(MonoFamily, cssPx, FontStyle.Regular, scale);

        public static Font ForStyle(HudFontStyle style, float cssPx, float scale = 1f) =>
            style == HudFontStyle.Display ? Display(cssPx, scale) : style == HudFontStyle.Semibold ? Semibold(cssPx, scale) : style == HudFontStyle.Mono ? Mono(cssPx, scale) : Ui(cssPx, scale);

        public static Font Get(string family, float cssPx, FontStyle style, float scale = 1f)
        {
            float px = Math.Max(6f, (float)Math.Round(cssPx * (scale > 0.25f ? scale : 1f) * 4f) / 4f);
            string key = family + "|" + px.ToString("0.##", CultureInfo.InvariantCulture) + "|" + ((int)style);
            if (!cache.TryGetValue(key, out Font font)) cache[key] = font = new Font(family, px, style, GraphicsUnit.Pixel);
            return font;
        }

        public static StringFormat Typographic(StringAlignment align = StringAlignment.Near, bool ellipsis = false)
        {
            var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = align, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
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

    sealed class HudCanvas : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)] static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        static extern bool StretchBlt(IntPtr dest, int x, int y, int width, int height,
            IntPtr src, int sx, int sy, int sw, int sh, uint operation);
        [DllImport("gdi32.dll", ExactSpelling = true)]
        static extern int SetStretchBltMode(IntPtr dc, int mode);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        static extern bool GdiFlush();

        public bool Sample(IntPtr source, Rectangle area, int[] pixels)
        {
            if (pixels.Length != Width * Height) throw new ArgumentException("Unexpected sample size.", nameof(pixels));
            // COLORONCOLOR selects sparse pixels. The caller averages them in bands.
            SetStretchBltMode(Hdc, 3);
            if (!StretchBlt(Hdc, 0, 0, Width, Height, source, area.X, area.Y, area.Width, area.Height, 0x00CC0020)
                || !GdiFlush()) return false;
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return true;
        }

        // Only for opaque images and an unclipped, untransformed destination.
        public bool StretchOpaque(Graphics target, Size size)
        {
            IntPtr dc = target.GetHdc();
            try {
                int previous = SetStretchBltMode(dc, 3); // COLORONCOLOR
                try { return StretchBlt(dc, 0, 0, size.Width, size.Height, Hdc, 0, 0, Width, Height, 0x00CC0020); }
                finally { SetStretchBltMode(dc, previous); }
            } finally { target.ReleaseHdc(dc); }
        }

        IntPtr hdc, hbmp, oldBmp, bits;
        Bitmap bitmap;
        bool disposed;

        public int Width { get; }
        public int Height { get; }
        public Size Size => new Size(Width, Height);
        public IntPtr Hdc => hdc;
        public Bitmap Bitmap => bitmap;

        public HudCanvas(int width, int height)
        {
            Width = Math.Max(1, width);
            Height = Math.Max(1, height);
            try {
                hdc = CreateCompatibleDC(IntPtr.Zero);
                if (hdc == IntPtr.Zero) throw new InvalidOperationException("CreateCompatibleDC failed.");
                var bmi = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = Width, biHeight = -Height, biPlanes = 1, biBitCount = 32 };
                hbmp = CreateDIBSection(hdc, ref bmi, 0, out bits, IntPtr.Zero, 0);
                if (hbmp == IntPtr.Zero || bits == IntPtr.Zero) throw new InvalidOperationException("CreateDIBSection failed.");
                oldBmp = SelectObject(hdc, hbmp);
                bitmap = new Bitmap(Width, Height, Width * 4, PixelFormat.Format32bppPArgb, bits);
            } catch { Dispose(); throw; }
        }

        ~HudCanvas() { Dispose(false); }
        public void Dispose() { Dispose(true); GC.SuppressFinalize(this); }

        void Dispose(bool disposing)
        {
            if (disposed) return;
            disposed = true;
            if (disposing) { bitmap?.Dispose(); bitmap = null; }
            if (hdc != IntPtr.Zero) {
                if (oldBmp != IntPtr.Zero) { SelectObject(hdc, oldBmp); oldBmp = IntPtr.Zero; }
                if (hbmp != IntPtr.Zero) { DeleteObject(hbmp); hbmp = IntPtr.Zero; }
                DeleteDC(hdc); hdc = IntPtr.Zero;
            } else if (hbmp != IntPtr.Zero) { DeleteObject(hbmp); hbmp = IntPtr.Zero; }
            bits = IntPtr.Zero;
        }
    }

    // Zero-dependency Direct2D + DirectWrite Grayscale text renderer with automatic GDI+ fallback.
    static class HudText
    {
        const int D2DERR_RECREATE_TARGET = unchecked((int)0x8899000C);

        [StructLayout(LayoutKind.Sequential)] struct D2D1_FACTORY_OPTIONS { public uint debugLevel; }
        [StructLayout(LayoutKind.Sequential)] struct D2D1_PIXEL_FORMAT { public uint format, alphaMode; }
        [StructLayout(LayoutKind.Sequential)] struct D2D1_RENDER_TARGET_PROPERTIES { public uint type; public D2D1_PIXEL_FORMAT pixelFormat; public float dpiX, dpiY; public uint usage, minLevel; }
        [StructLayout(LayoutKind.Sequential)] struct D2D1_COLOR_F { public float r, g, b, a; public D2D1_COLOR_F(Color c) { r = c.R / 255f; g = c.G / 255f; b = c.B / 255f; a = c.A / 255f; } }
        [StructLayout(LayoutKind.Sequential)] struct D2D1_RECT_F { public float left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] struct D2D1_MATRIX_3X2_F { public float m11, m12, m21, m22, m31, m32; }
        [StructLayout(LayoutKind.Sequential)] struct DWRITE_TRIMMING { public uint granularity, delimiter, delimiterCount; }
        [StructLayout(LayoutKind.Sequential)] struct DWRITE_TEXT_METRICS { public float left, top, width, widthIncludingTrailingWhitespace, height, layoutWidth, layoutHeight; public uint maxBidiReorderingDepth, lineCount; }

        [DllImport("d2d1.dll")] static extern int D2D1CreateFactory(uint factoryType, ref Guid riid, ref D2D1_FACTORY_OPTIONS options, out IntPtr factory);
        [DllImport("dwrite.dll")] static extern int DWriteCreateFactory(uint factoryType, ref Guid iid, out IntPtr factory);

        [ComImport, Guid("06152247-6f50-465a-9245-118bfd3b6007"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ID2D1Factory
        {
            void _00(); void _01(); void _02(); void _03(); void _04(); void _05(); void _06(); void _07(); void _08(); void _09(); void _10(); void _11(); void _12();
            [PreserveSig] int CreateDCRenderTarget(ref D2D1_RENDER_TARGET_PROPERTIES props, [MarshalAs(UnmanagedType.Interface)] out ID2D1DCRenderTarget dcRenderTarget);
        }

        [ComImport, Guid("1c51bc64-de61-46fd-9899-63a5d8f03950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ID2D1DCRenderTarget
        {
            void _00(); void _01(); void _02(); void _03(); void _04();
            [PreserveSig] int CreateSolidColorBrush(ref D2D1_COLOR_F color, IntPtr brushProps, out IntPtr brush);
            void _06(); void _07(); void _08(); void _09(); void _10(); void _11(); void _12(); void _13(); void _14(); void _15();
            void _16(); void _17(); void _18(); void _19(); void _20(); void _21(); void _22(); void _23();
            [PreserveSig] void DrawText([MarshalAs(UnmanagedType.LPWStr)] string str, uint stringLength, IntPtr textFormat, ref D2D1_RECT_F layoutRect, IntPtr defaultFillBrush, uint options, uint measuringMode);
            void _25(); void _26();
            [PreserveSig] void SetTransform(ref D2D1_MATRIX_3X2_F transform);
            void _28();
            [PreserveSig] void SetAntialiasMode(uint mode);
            void _30();
            [PreserveSig] void SetTextAntialiasMode(uint textAntialiasMode);
            void _32(); void _33(); void _34(); void _35(); void _36(); void _37(); void _38(); void _39(); void _40(); void _41(); void _42(); void _43(); void _44();
            [PreserveSig] void BeginDraw();
            [PreserveSig] int EndDraw(out ulong tag1, out ulong tag2);
            void _47(); void _48(); void _49(); void _50(); void _51(); void _52(); void _53();
            [PreserveSig] int BindDC(IntPtr hDC, ref RECT pSubRect);
        }

        [ComImport, Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDWriteFactory
        {
            void _00(); void _01(); void _02(); void _03(); void _04(); void _05(); void _06(); void _07(); void _08(); void _09(); void _10(); void _11();
            [PreserveSig] int CreateTextFormat([MarshalAs(UnmanagedType.LPWStr)] string fontFamilyName, IntPtr fontCollection, uint fontWeight, uint fontStyle, uint fontStretch, float fontSize, [MarshalAs(UnmanagedType.LPWStr)] string localeName, out IntPtr textFormat);
            void _13(); void _14();
            [PreserveSig] int CreateTextLayout([MarshalAs(UnmanagedType.LPWStr)] string str, uint stringLength, IntPtr textFormat, float maxWidth, float maxHeight, out IntPtr textLayout);
            void _16();
            [PreserveSig] int CreateEllipsisTrimmingSign(IntPtr textFormat, out IntPtr trimmingSign);
        }

        [ComImport, Guid("9c906818-31d7-4fd3-a151-7c5e225db55a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDWriteTextFormat
        {
            [PreserveSig] int SetTextAlignment(uint align);
            [PreserveSig] int SetParagraphAlignment(uint align);
            [PreserveSig] int SetWordWrapping(uint wrap);
            void _03(); void _04(); void _05();
            [PreserveSig] int SetTrimming(ref DWRITE_TRIMMING trimmingOptions, IntPtr trimmingSign);
        }

        [ComImport, Guid("53737037-6d14-410b-9bfe-0b182bb70961"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDWriteTextLayout
        {
            void _F00(); void _F01(); void _F02(); void _F03(); void _F04(); void _F05(); void _F06(); void _F07(); void _F08(); void _F09();
            void _F10(); void _F11(); void _F12(); void _F13(); void _F14(); void _F15(); void _F16(); void _F17(); void _F18(); void _F19();
            void _F20(); void _F21(); void _F22(); void _F23(); void _F24();
            void _L00(); void _L01(); void _L02(); void _L03(); void _L04(); void _L05(); void _L06(); void _L07(); void _L08(); void _L09();
            void _L10(); void _L11(); void _L12(); void _L13(); void _L14(); void _L15(); void _L16(); void _L17(); void _L18(); void _L19();
            void _L20(); void _L21(); void _L22(); void _L23(); void _L24(); void _L25(); void _L26(); void _L27(); void _L28(); void _L29();
            void _L30(); void _L31();
            [PreserveSig] int GetMetrics(out DWRITE_TEXT_METRICS metrics);
        }

        static bool initAttempted, available;
        static ID2D1Factory d2dFactory;
        static IDWriteFactory dwFactory;
        static ID2D1DCRenderTarget dcTarget;
        static readonly Dictionary<string, IntPtr> formatCache = new Dictionary<string, IntPtr>(StringComparer.Ordinal);
        static readonly Dictionary<int, IntPtr> brushCache = new Dictionary<int, IntPtr>();

        static void ReleaseCom<T>(ref T rcw) where T : class
        {
            if (rcw != null) { if (Marshal.IsComObject(rcw)) Marshal.ReleaseComObject(rcw); rcw = null; }
        }

        static void EnsureInit()
        {
            if (initAttempted) return;
            initAttempted = true;
            try {
                Guid gD2D = typeof(ID2D1Factory).GUID, gDW = typeof(IDWriteFactory).GUID;
                var opts = new D2D1_FACTORY_OPTIONS();
                if (D2D1CreateFactory(0, ref gD2D, ref opts, out IntPtr pD2D) != 0 || pD2D == IntPtr.Zero) return;
                try { d2dFactory = (ID2D1Factory)Marshal.GetObjectForIUnknown(pD2D); } finally { Marshal.Release(pD2D); }
                if (DWriteCreateFactory(0, ref gDW, out IntPtr pDW) != 0 || pDW == IntPtr.Zero) { ReleaseCom(ref d2dFactory); return; }
                try { dwFactory = (IDWriteFactory)Marshal.GetObjectForIUnknown(pDW); } finally { Marshal.Release(pDW); }
                CreateTarget();
                available = dcTarget != null;
                if (!available) { ReleaseCom(ref dwFactory); ReleaseCom(ref d2dFactory); }
            } catch {
                ClearBrushes(); ReleaseCom(ref dcTarget); ReleaseCom(ref dwFactory); ReleaseCom(ref d2dFactory);
                available = false;
            }
        }

        static void CreateTarget()
        {
            ClearBrushes();
            ReleaseCom(ref dcTarget);
            if (d2dFactory == null) return;
            var props = new D2D1_RENDER_TARGET_PROPERTIES {
                pixelFormat = new D2D1_PIXEL_FORMAT { format = 87, alphaMode = 1 }, dpiX = 96f, dpiY = 96f
            };
            if (d2dFactory.CreateDCRenderTarget(ref props, out ID2D1DCRenderTarget target) == 0) dcTarget = target;
        }

        static void ClearBrushes()
        {
            foreach (IntPtr ptr in brushCache.Values) if (ptr != IntPtr.Zero) Marshal.Release(ptr);
            brushCache.Clear();
        }

        static IntPtr GetFormat(HudFontStyle style, float pxSize, StringAlignment hAlign, StringAlignment vAlign, bool ellipsis, bool wrap = false)
        {
            float rounded = Math.Max(6f, (float)Math.Round(pxSize * 4f) / 4f);
            string key = ((int)style).ToString(CultureInfo.InvariantCulture) + "|" + rounded.ToString("0.##", CultureInfo.InvariantCulture) + "|"
                + ((int)hAlign) + "|" + ((int)vAlign) + "|" + (ellipsis ? "1" : "0") + "|" + (wrap ? "1" : "0");
            if (formatCache.TryGetValue(key, out IntPtr cached)) return cached;

            string family = style == HudFontStyle.Mono ? HudFonts.MonoFamily : style == HudFontStyle.Display ? HudFonts.DisplayFamily : HudFonts.UiFamily;
            uint weight = (style == HudFontStyle.Semibold || style == HudFontStyle.Display) ? 600u : 400u;
            IntPtr pFmt = IntPtr.Zero;
            int hr = dwFactory.CreateTextFormat(family, IntPtr.Zero, weight, 0, 5, rounded, "en-us", out pFmt);
            if ((hr != 0 || pFmt == IntPtr.Zero) && style == HudFontStyle.Display && !string.Equals(family, HudFonts.UiFamily, StringComparison.OrdinalIgnoreCase))
                hr = dwFactory.CreateTextFormat(HudFonts.UiFamily, IntPtr.Zero, weight, 0, 5, rounded, "en-us", out pFmt);
            if ((hr != 0 || pFmt == IntPtr.Zero) && !string.Equals(family, "Segoe UI", StringComparison.OrdinalIgnoreCase))
                hr = dwFactory.CreateTextFormat("Segoe UI", IntPtr.Zero, weight, 0, 5, rounded, "en-us", out pFmt);
            if (hr != 0 || pFmt == IntPtr.Zero) return IntPtr.Zero;
            IDWriteTextFormat fmt = null;
            try {
                fmt = (IDWriteTextFormat)Marshal.GetObjectForIUnknown(pFmt);
                fmt.SetTextAlignment(hAlign == StringAlignment.Center ? 2u : hAlign == StringAlignment.Far ? 1u : 0u);
                fmt.SetParagraphAlignment(vAlign == StringAlignment.Center ? 2u : vAlign == StringAlignment.Far ? 1u : 0u);
                fmt.SetWordWrapping(wrap ? 0u : 1u);
                if (ellipsis && !wrap && dwFactory.CreateEllipsisTrimmingSign(pFmt, out IntPtr pSign) == 0 && pSign != IntPtr.Zero) {
                    try { var trim = new DWRITE_TRIMMING { granularity = 1 }; fmt.SetTrimming(ref trim, pSign); }
                    finally { Marshal.Release(pSign); }
                }
                return formatCache[key] = pFmt;
            } catch { Marshal.Release(pFmt); return IntPtr.Zero; }
            finally { ReleaseCom(ref fmt); }
        }

        static IntPtr GetBrush(Color color)
        {
            int key = color.ToArgb();
            if (brushCache.TryGetValue(key, out IntPtr ptr)) return ptr;
            var c = new D2D1_COLOR_F(color);
            if (dcTarget.CreateSolidColorBrush(ref c, IntPtr.Zero, out ptr) != 0 || ptr == IntPtr.Zero) return IntPtr.Zero;
            return brushCache[key] = ptr;
        }

        static bool TryMeasureLayout(string text, HudFontStyle style, float cssPx, float maxW, bool wrap, out DWRITE_TEXT_METRICS metrics)
        {
            metrics = default;
            EnsureInit();
            if (!available || dwFactory == null) return false;
            IntPtr pFmt = GetFormat(style, cssPx, StringAlignment.Near, StringAlignment.Near, false, wrap);
            if (pFmt == IntPtr.Zero) return false;
            IntPtr pLayout = IntPtr.Zero;
            IDWriteTextLayout layout = null;
            try {
                if (dwFactory.CreateTextLayout(text, (uint)text.Length, pFmt, maxW, 512f, out pLayout) == 0 && pLayout != IntPtr.Zero) {
                    layout = (IDWriteTextLayout)Marshal.GetObjectForIUnknown(pLayout);
                    return layout.GetMetrics(out metrics) == 0;
                }
            } catch { }
            finally {
                if (layout != null) Marshal.ReleaseComObject(layout);
                if (pLayout != IntPtr.Zero) Marshal.Release(pLayout);
            }
            return false;
        }

        public static SizeF Measure(string text, HudFontStyle style, float cssPx)
        {
            if (string.IsNullOrEmpty(text)) return SizeF.Empty;
            if (TryMeasureLayout(text, style, cssPx, 4096f, false, out DWRITE_TEXT_METRICS m))
                return new SizeF(m.widthIncludingTrailingWhitespace + 0.8f, m.height);
            using (var probe = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(probe)) {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                return HudFonts.Measure(g, text, HudFonts.ForStyle(style, cssPx));
            }
        }

        public static float MeasureWrappedHeight(string text, HudFontStyle style, float cssPx, float maxLogicalWidth)
        {
            if (string.IsNullOrEmpty(text) || maxLogicalWidth <= 10f) return cssPx * 1.4f;
            if (TryMeasureLayout(text, style, cssPx, maxLogicalWidth, true, out DWRITE_TEXT_METRICS m))
                return Math.Max(cssPx * 1.4f, m.height + 2f);
            using (var probe = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(probe))
                return g.MeasureString(text, HudFonts.ForStyle(style, cssPx), (int)Math.Ceiling(maxLogicalWidth)).Height + 2f;
        }

        public static void DrawBatch(HudCanvas surface, IList<HudTextCall> calls, float scale, float offsetLogicalX, float offsetLogicalY)
        {
            if (surface == null || calls == null || calls.Count == 0) return;
            float s = scale > 0.25f ? scale : 1f;
            EnsureInit();
            if (available && dcTarget != null && TryDrawDirectWrite(surface, calls, s, offsetLogicalX, offsetLogicalY)) return;
            DrawFallbackGdiPlus(surface.Bitmap, calls, s, offsetLogicalX, offsetLogicalY);
        }

        static bool TryDrawDirectWrite(HudCanvas surface, IList<HudTextCall> calls, float s, float ox, float oy)
        {
            try {
                for (int attempt = 0; attempt < 2; attempt++) {
                    if (dcTarget == null) CreateTarget();
                    if (dcTarget == null) return false;
                    var sub = new RECT { right = surface.Width, bottom = surface.Height };
                    if (dcTarget.BindDC(surface.Hdc, ref sub) != 0) { CreateTarget(); continue; }

                    dcTarget.BeginDraw();
                    var identity = new D2D1_MATRIX_3X2_F { m11 = 1f, m22 = 1f };
                    dcTarget.SetTransform(ref identity);
                    dcTarget.SetTextAntialiasMode(2);

                    for (int i = 0; i < calls.Count; i++) {
                        HudTextCall call = calls[i];
                        if (string.IsNullOrEmpty(call.Text)) continue;
                        IntPtr pFmt = GetFormat(call.Style, call.CssPx * s, call.HAlign, call.VAlign, call.Ellipsis, call.Wrap);
                        IntPtr pBrush = GetBrush(call.Color);
                        if (pFmt == IntPtr.Zero || pBrush == IntPtr.Zero) continue;
                        float textScale = call.Scale > 0.01f ? call.Scale : 1f;
                        bool transformed = Math.Abs(call.RotateDeg) > 0.01f || Math.Abs(call.OffsetYLogical) > 0.01f || Math.Abs(textScale - 1f) > 0.001f;
                        if (transformed) {
                            float rad = call.RotateDeg * (float)(Math.PI / 180.0), cos = (float)Math.Cos(rad) * textScale, sin = (float)Math.Sin(rad) * textScale;
                            float cx = (call.RotateCenterLogical.X + ox) * s, cy = (call.RotateCenterLogical.Y + oy) * s, ty = call.OffsetYLogical * s;
                            var xform = new D2D1_MATRIX_3X2_F { m11 = cos, m12 = sin, m21 = -sin, m22 = cos, m31 = cx - cx * cos + cy * sin, m32 = cy + ty - cx * sin - cy * cos };
                            dcTarget.SetTransform(ref xform);
                        }
                        var r = new D2D1_RECT_F { left = (call.LogicalRect.Left + ox) * s, top = (call.LogicalRect.Top + oy) * s, right = (call.LogicalRect.Right + ox) * s, bottom = (call.LogicalRect.Bottom + oy) * s };
                        dcTarget.DrawText(call.Text, (uint)call.Text.Length, pFmt, ref r, pBrush, 1u, 0u);
                        if (transformed) dcTarget.SetTransform(ref identity);
                    }
                    int hr = dcTarget.EndDraw(out _, out _);
                    if (hr == 0) return true;
                    if (hr == D2DERR_RECREATE_TARGET) { CreateTarget(); continue; }
                    return false;
                }
                return false;
            } catch { CreateTarget(); return false; }
        }

        static void DrawFallbackGdiPlus(Bitmap target, IList<HudTextCall> calls, float s, float ox, float oy)
        {
            using (var g = Graphics.FromImage(target)) {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.TextContrast = 0;
                for (int i = 0; i < calls.Count; i++) {
                    HudTextCall call = calls[i];
                    if (string.IsNullOrEmpty(call.Text)) continue;
                    var r = new RectangleF((call.LogicalRect.X + ox) * s, (call.LogicalRect.Y + oy) * s, call.LogicalRect.Width * s, call.LogicalRect.Height * s);
                    float textScale = call.Scale > 0.01f ? call.Scale : 1f;
                    bool transformed = Math.Abs(call.RotateDeg) > 0.01f || Math.Abs(call.OffsetYLogical) > 0.01f || Math.Abs(textScale - 1f) > 0.001f;
                    GraphicsState saved = null;
                    if (transformed) {
                        saved = g.Save();
                        float cx = (call.RotateCenterLogical.X + ox) * s, cy = (call.RotateCenterLogical.Y + oy) * s;
                        g.TranslateTransform(cx, cy + call.OffsetYLogical * s); g.RotateTransform(call.RotateDeg); g.ScaleTransform(textScale, textScale); g.TranslateTransform(-cx, -cy);
                    }
                    using (var sf = HudFonts.Typographic(call.HAlign, call.Ellipsis && !call.Wrap))
                    using (var br = new SolidBrush(call.Color)) {
                        sf.LineAlignment = call.VAlign;
                        if (call.Wrap) sf.FormatFlags &= ~StringFormatFlags.NoWrap;
                        g.DrawString(call.Text, HudFonts.ForStyle(call.Style, call.CssPx, s), br, r, sf);
                    }
                    if (saved != null) g.Restore(saved);
                }
            }
        }
    }
}
