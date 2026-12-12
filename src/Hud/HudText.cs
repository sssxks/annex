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
        public float CssPx;
        public Color Color;
        public RectangleF LogicalRect;
        public StringAlignment HAlign;
        public StringAlignment VAlign;
        public bool Ellipsis;
        public bool Wrap;
        public float RotateDeg;
        public PointF RotateCenterLogical;
        public float OffsetYLogical;
        public float Scale;
    }

    // Pixel-unit font cache: prefers Windows 11 Segoe UI Variable Text/Display with clean
    // Segoe UI Semibold/Regular fallbacks and Cascadia Mono -> Consolas, paired with
    // StringFormat.GenericTypographic so HUD text matches CSS 1:1.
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
            if (candidates != null) {
                for (int i = 0; i < candidates.Length; i++) {
                    string name = candidates[i];
                    if (string.IsNullOrEmpty(name)) continue;
                    try { using (var probe = new FontFamily(name)) return probe.Name; }
                    catch { }
                }
            }
            return "Segoe UI";
        }

        public static Font Ui(float cssPx, float scale = 1f) { return Get(UiFamily, cssPx, FontStyle.Regular, scale); }
        public static Font Semibold(float cssPx, float scale = 1f)
        {
            FontStyle st = semiboldFamily.IndexOf("Semib", StringComparison.OrdinalIgnoreCase) >= 0 ? FontStyle.Regular : FontStyle.Bold;
            return Get(semiboldFamily, cssPx, st, scale);
        }
        public static Font Display(float cssPx, float scale = 1f)
        {
            FontStyle st = displayGdiFamily.IndexOf("Semib", StringComparison.OrdinalIgnoreCase) >= 0 ? FontStyle.Regular : FontStyle.Bold;
            return Get(displayGdiFamily, cssPx, st, scale);
        }
        public static Font Mono(float cssPx, float scale = 1f) { return Get(MonoFamily, cssPx, FontStyle.Regular, scale); }
        public static Font ForStyle(HudFontStyle style, float cssPx, float scale = 1f)
        {
            if (style == HudFontStyle.Display) return Display(cssPx, scale);
            if (style == HudFontStyle.Semibold) return Semibold(cssPx, scale);
            if (style == HudFontStyle.Mono) return Mono(cssPx, scale);
            return Ui(cssPx, scale);
        }

        public static Font Get(string family, float cssPx, FontStyle style)
        {
            return Get(family, cssPx, style, 1f);
        }

        public static Font Get(string family, float cssPx, FontStyle style, float scale)
        {
            float s = scale > 0.25f ? scale : 1f;
            float px = Math.Max(6f, (float)Math.Round(cssPx * s * 4f) / 4f);
            string key = family + "|" + px.ToString("0.##", CultureInfo.InvariantCulture) + "|" + ((int)style);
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

    // Lightweight top-down 32bpp premultiplied DIB canvas shared by GDI+ vector geometry,
    // Direct2D/DirectWrite text rendering, and zero-copy UpdateLayeredWindow commits.
    sealed class HudCanvas : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public uint biSize; public int biWidth; public int biHeight;
            public ushort biPlanes; public ushort biBitCount; public uint biCompression;
            public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
            public uint biClrUsed; public uint biClrImportant;
        }

        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll", ExactSpelling = true)] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
        [DllImport("gdi32.dll", ExactSpelling = true)] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll", ExactSpelling = true)] static extern bool DeleteObject(IntPtr obj);

        IntPtr hdc, hbmp, oldBmp, bits;
        Bitmap bitmap;
        bool disposed;

        public int Width { get; private set; }
        public int Height { get; private set; }
        public Size Size { get { return new Size(Width, Height); } }
        public IntPtr Hdc { get { return hdc; } }
        public Bitmap Bitmap { get { return bitmap; } }

        public HudCanvas(int width, int height)
        {
            Width = Math.Max(1, width);
            Height = Math.Max(1, height);
            try {
                hdc = CreateCompatibleDC(IntPtr.Zero);
                if (hdc == IntPtr.Zero) throw new InvalidOperationException("CreateCompatibleDC failed.");
                var bmi = new BITMAPINFOHEADER {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = Width,
                    biHeight = -Height, // top-down matching GDI+ Format32bppPArgb scanline order
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                };
                hbmp = CreateDIBSection(hdc, ref bmi, 0, out bits, IntPtr.Zero, 0);
                if (hbmp == IntPtr.Zero || bits == IntPtr.Zero)
                    throw new InvalidOperationException("CreateDIBSection failed.");
                oldBmp = SelectObject(hdc, hbmp);
                bitmap = new Bitmap(Width, Height, Width * 4, PixelFormat.Format32bppPArgb, bits);
            } catch {
                Dispose();
                throw;
            }
        }

        ~HudCanvas() { Dispose(false); }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        void Dispose(bool disposing)
        {
            if (disposed) return;
            disposed = true;
            if (disposing && bitmap != null) { bitmap.Dispose(); bitmap = null; }
            if (hdc != IntPtr.Zero) {
                if (oldBmp != IntPtr.Zero) { SelectObject(hdc, oldBmp); oldBmp = IntPtr.Zero; }
                if (hbmp != IntPtr.Zero) { DeleteObject(hbmp); hbmp = IntPtr.Zero; }
                DeleteDC(hdc); hdc = IntPtr.Zero;
            } else if (hbmp != IntPtr.Zero) {
                DeleteObject(hbmp); hbmp = IntPtr.Zero;
            }
            bits = IntPtr.Zero;
        }
    }

    // Zero-dependency Direct2D + DirectWrite Grayscale text renderer for crisp, solid Windows 11 HUD typography
    // with exact premultiplied alpha on layered glass surfaces and automatic native-DPI GDI+ fallback.
    static class HudText
    {
        const int D2DERR_RECREATE_TARGET = unchecked((int)0x8899000C);

        [StructLayout(LayoutKind.Sequential)] struct D2D1_FACTORY_OPTIONS { public uint debugLevel; }
        [StructLayout(LayoutKind.Sequential)] struct D2D1_PIXEL_FORMAT { public uint format; public uint alphaMode; }
        [StructLayout(LayoutKind.Sequential)] struct D2D1_RENDER_TARGET_PROPERTIES
        {
            public uint type; public D2D1_PIXEL_FORMAT pixelFormat;
            public float dpiX; public float dpiY; public uint usage; public uint minLevel;
        }
        [StructLayout(LayoutKind.Sequential)] struct D2D1_COLOR_F
        {
            public float r, g, b, a;
            public D2D1_COLOR_F(Color c) { r = c.R / 255f; g = c.G / 255f; b = c.B / 255f; a = c.A / 255f; }
        }
        [StructLayout(LayoutKind.Sequential)] struct D2D1_RECT_F { public float left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] struct D2D1_MATRIX_3X2_F { public float m11, m12, m21, m22, m31, m32; }
        [StructLayout(LayoutKind.Sequential)] struct DWRITE_TRIMMING { public uint granularity; public uint delimiter; public uint delimiterCount; }
        [StructLayout(LayoutKind.Sequential)] struct DWRITE_TEXT_METRICS
        {
            public float left, top, width, widthIncludingTrailingWhitespace, height, layoutWidth, layoutHeight;
            public uint maxBidiReorderingDepth, lineCount;
        }

        [DllImport("d2d1.dll")] static extern int D2D1CreateFactory(uint factoryType, ref Guid riid, ref D2D1_FACTORY_OPTIONS options, out IntPtr factory);
        [DllImport("dwrite.dll")] static extern int DWriteCreateFactory(uint factoryType, ref Guid iid, out IntPtr factory);

        [ComImport, Guid("06152247-6f50-465a-9245-118bfd3b6007"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ID2D1Factory
        {
            void _ReloadSystemMetrics();
            void _GetDesktopDpi();
            void _CreateRectangleGeometry();
            void _CreateRoundedRectangleGeometry();
            void _CreateEllipseGeometry();
            void _CreateGeometryGroup();
            void _CreateTransformedGeometry();
            void _CreatePathGeometry();
            void _CreateStrokeStyle();
            void _CreateDrawingStateBlock();
            void _CreateWicBitmapRenderTarget();
            void _CreateHwndRenderTarget();
            void _CreateDxgiSurfaceRenderTarget();
            [PreserveSig] int CreateDCRenderTarget(ref D2D1_RENDER_TARGET_PROPERTIES props, [MarshalAs(UnmanagedType.Interface)] out ID2D1DCRenderTarget dcRenderTarget);
        }

        [ComImport, Guid("1c51bc64-de61-46fd-9899-63a5d8f03950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ID2D1DCRenderTarget
        {
            void _GetFactory();
            void _CreateBitmap();
            void _CreateBitmapFromWicBitmap();
            void _CreateSharedBitmap();
            void _CreateBitmapBrush();
            [PreserveSig] int CreateSolidColorBrush(ref D2D1_COLOR_F color, IntPtr brushProps, out IntPtr brush);
            void _CreateGradientStopCollection();
            void _CreateLinearGradientBrush();
            void _CreateRadialGradientBrush();
            void _CreateCompatibleRenderTarget();
            void _CreateLayer();
            void _CreateMesh();
            void _DrawLine();
            void _DrawRectangle();
            void _FillRectangle();
            void _DrawRoundedRectangle();
            void _FillRoundedRectangle();
            void _DrawEllipse();
            void _FillEllipse();
            void _DrawGeometry();
            void _FillGeometry();
            void _FillMesh();
            void _FillOpacityMask();
            void _DrawBitmap();
            [PreserveSig] void DrawText([MarshalAs(UnmanagedType.LPWStr)] string str, uint stringLength, IntPtr textFormat, ref D2D1_RECT_F layoutRect, IntPtr defaultFillBrush, uint options, uint measuringMode);
            void _DrawTextLayout();
            void _DrawGlyphRun();
            [PreserveSig] void SetTransform(ref D2D1_MATRIX_3X2_F transform);
            void _GetTransform();
            [PreserveSig] void SetAntialiasMode(uint mode);
            void _GetAntialiasMode();
            [PreserveSig] void SetTextAntialiasMode(uint textAntialiasMode);
            void _GetTextAntialiasMode();
            void _SetTextRenderingParams();
            void _GetTextRenderingParams();
            void _SetTags();
            void _GetTags();
            void _PushLayer();
            void _PopLayer();
            void _Flush();
            void _SaveDrawingState();
            void _RestoreDrawingState();
            void _PushAxisAlignedClip();
            void _PopAxisAlignedClip();
            void _Clear();
            [PreserveSig] void BeginDraw();
            [PreserveSig] int EndDraw(out ulong tag1, out ulong tag2);
            void _GetPixelFormat();
            void _SetDpi();
            void _GetDpi();
            void _GetSize();
            void _GetPixelSize();
            void _GetMaximumBitmapSize();
            void _IsSupported();
            [PreserveSig] int BindDC(IntPtr hDC, ref RECT pSubRect);
        }

        [ComImport, Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDWriteFactory
        {
            void _GetSystemFontCollection();
            void _CreateCustomFontCollection();
            void _RegisterFontCollectionLoader();
            void _UnregisterFontCollectionLoader();
            void _CreateFontFileReference();
            void _CreateCustomFontFileReference();
            void _CreateFontFace();
            void _CreateRenderingParams();
            void _CreateMonitorRenderingParams();
            void _CreateCustomRenderingParams();
            void _RegisterFontFileLoader();
            void _UnregisterFontFileLoader();
            [PreserveSig] int CreateTextFormat([MarshalAs(UnmanagedType.LPWStr)] string fontFamilyName, IntPtr fontCollection, uint fontWeight, uint fontStyle, uint fontStretch, float fontSize, [MarshalAs(UnmanagedType.LPWStr)] string localeName, out IntPtr textFormat);
            void _CreateTypography();
            void _GetGdiInterop();
            [PreserveSig] int CreateTextLayout([MarshalAs(UnmanagedType.LPWStr)] string str, uint stringLength, IntPtr textFormat, float maxWidth, float maxHeight, out IntPtr textLayout);
            void _CreateGdiCompatibleTextLayout();
            [PreserveSig] int CreateEllipsisTrimmingSign(IntPtr textFormat, out IntPtr trimmingSign);
        }

        [ComImport, Guid("9c906818-31d7-4fd3-a151-7c5e225db55a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDWriteTextFormat
        {
            [PreserveSig] int SetTextAlignment(uint align);
            [PreserveSig] int SetParagraphAlignment(uint align);
            [PreserveSig] int SetWordWrapping(uint wrap);
            void _SetReadingDirection();
            void _SetFlowDirection();
            void _SetIncrementalTabStop();
            [PreserveSig] int SetTrimming(ref DWRITE_TRIMMING trimmingOptions, IntPtr trimmingSign);
        }

        [ComImport, Guid("53737037-6d14-410b-9bfe-0b182bb70961"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDWriteTextLayout
        {
            // 25 inherited IDWriteTextFormat methods
            void _F00(); void _F01(); void _F02(); void _F03(); void _F04();
            void _F05(); void _F06(); void _F07(); void _F08(); void _F09();
            void _F10(); void _F11(); void _F12(); void _F13(); void _F14();
            void _F15(); void _F16(); void _F17(); void _F18(); void _F19();
            void _F20(); void _F21(); void _F22(); void _F23(); void _F24();
            // 32 IDWriteTextLayout methods preceding GetMetrics (index 32)
            void _L00(); void _L01(); void _L02(); void _L03(); void _L04(); void _L05(); void _L06(); void _L07();
            void _L08(); void _L09(); void _L10(); void _L11(); void _L12(); void _L13(); void _L14(); void _L15();
            void _L16(); void _L17(); void _L18(); void _L19(); void _L20(); void _L21(); void _L22(); void _L23();
            void _L24(); void _L25(); void _L26(); void _L27(); void _L28(); void _L29(); void _L30(); void _L31();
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
            if (rcw != null) {
                if (Marshal.IsComObject(rcw)) Marshal.ReleaseComObject(rcw);
                rcw = null;
            }
        }

        static void EnsureInit()
        {
            if (initAttempted) return;
            initAttempted = true;
            try {
                Guid gD2D = new Guid("06152247-6f50-465a-9245-118bfd3b6007");
                var opts = new D2D1_FACTORY_OPTIONS { debugLevel = 0 };
                IntPtr pD2D = IntPtr.Zero;
                if (D2D1CreateFactory(0, ref gD2D, ref opts, out pD2D) != 0 || pD2D == IntPtr.Zero) return;
                try { d2dFactory = (ID2D1Factory)Marshal.GetObjectForIUnknown(pD2D); }
                finally { Marshal.Release(pD2D); }

                Guid gDW = new Guid("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
                IntPtr pDW = IntPtr.Zero;
                if (DWriteCreateFactory(0, ref gDW, out pDW) != 0 || pDW == IntPtr.Zero) {
                    ReleaseCom(ref d2dFactory);
                    return;
                }
                try { dwFactory = (IDWriteFactory)Marshal.GetObjectForIUnknown(pDW); }
                finally { Marshal.Release(pDW); }

                CreateTarget();
                available = dcTarget != null;
                if (!available) {
                    ReleaseCom(ref dwFactory);
                    ReleaseCom(ref d2dFactory);
                }
            } catch {
                ClearBrushes();
                ReleaseCom(ref dcTarget);
                ReleaseCom(ref dwFactory);
                ReleaseCom(ref d2dFactory);
                available = false;
            }
        }

        static void CreateTarget()
        {
            ClearBrushes();
            ReleaseCom(ref dcTarget);
            if (d2dFactory == null) return;
            var props = new D2D1_RENDER_TARGET_PROPERTIES {
                type = 0, // D2D1_RENDER_TARGET_TYPE_DEFAULT
                pixelFormat = new D2D1_PIXEL_FORMAT { format = 87 /* DXGI_FORMAT_B8G8R8A8_UNORM */, alphaMode = 1 /* PREMULTIPLIED */ },
                dpiX = 96f, dpiY = 96f, usage = 0, minLevel = 0
            };
            ID2D1DCRenderTarget target;
            if (d2dFactory.CreateDCRenderTarget(ref props, out target) == 0)
                dcTarget = target;
        }

        static void ClearBrushes()
        {
            foreach (IntPtr ptr in brushCache.Values) {
                if (ptr != IntPtr.Zero) Marshal.Release(ptr);
            }
            brushCache.Clear();
        }

        static string FamilyFor(HudFontStyle style)
        {
            if (style == HudFontStyle.Mono) return HudFonts.MonoFamily;
            if (style == HudFontStyle.Display) return HudFonts.DisplayFamily;
            return HudFonts.UiFamily;
        }

        static uint WeightFor(HudFontStyle style)
        {
            return (style == HudFontStyle.Semibold || style == HudFontStyle.Display) ? 600u : 400u;
        }

        static IntPtr GetFormat(HudFontStyle style, float pxSize, StringAlignment hAlign, StringAlignment vAlign, bool ellipsis, bool wrap = false)
        {
            float rounded = Math.Max(6f, (float)Math.Round(pxSize * 4f) / 4f);
            string key = ((int)style).ToString(CultureInfo.InvariantCulture) + "|"
                + rounded.ToString("0.##", CultureInfo.InvariantCulture) + "|"
                + ((int)hAlign) + "|" + ((int)vAlign) + "|" + (ellipsis ? "1" : "0") + "|" + (wrap ? "1" : "0");
            IntPtr cached;
            if (formatCache.TryGetValue(key, out cached)) return cached;

            string family = FamilyFor(style);
            uint weight = WeightFor(style);
            IntPtr pFmt = IntPtr.Zero;
            int hr = dwFactory.CreateTextFormat(family, IntPtr.Zero, weight, 0, 5, rounded, "en-us", out pFmt);
            if ((hr != 0 || pFmt == IntPtr.Zero) && style == HudFontStyle.Display
                && !string.Equals(family, HudFonts.UiFamily, StringComparison.OrdinalIgnoreCase)) {
                pFmt = IntPtr.Zero;
                hr = dwFactory.CreateTextFormat(HudFonts.UiFamily, IntPtr.Zero, weight, 0, 5, rounded, "en-us", out pFmt);
            }
            if ((hr != 0 || pFmt == IntPtr.Zero) && !string.Equals(family, "Segoe UI", StringComparison.OrdinalIgnoreCase)) {
                pFmt = IntPtr.Zero;
                hr = dwFactory.CreateTextFormat("Segoe UI", IntPtr.Zero, weight, 0, 5, rounded, "en-us", out pFmt);
            }
            if (hr != 0 || pFmt == IntPtr.Zero) return IntPtr.Zero;
            IDWriteTextFormat fmt = null;
            try {
                fmt = (IDWriteTextFormat)Marshal.GetObjectForIUnknown(pFmt);
                // DWRITE_TEXT_ALIGNMENT: 0=LEADING, 1=TRAILING, 2=CENTER
                uint dwH = hAlign == StringAlignment.Center ? 2u : hAlign == StringAlignment.Far ? 1u : 0u;
                // DWRITE_PARAGRAPH_ALIGNMENT: 0=NEAR, 1=FAR, 2=CENTER
                uint dwV = vAlign == StringAlignment.Center ? 2u : vAlign == StringAlignment.Far ? 1u : 0u;
                fmt.SetTextAlignment(dwH);
                fmt.SetParagraphAlignment(dwV);
                fmt.SetWordWrapping(wrap ? 0u : 1u); // 0=WRAP, 1=NO_WRAP
                if (ellipsis && !wrap) {
                    IntPtr pSign = IntPtr.Zero;
                    if (dwFactory.CreateEllipsisTrimmingSign(pFmt, out pSign) == 0 && pSign != IntPtr.Zero) {
                        try {
                            var trim = new DWRITE_TRIMMING { granularity = 1 /* CHARACTER */, delimiter = 0, delimiterCount = 0 };
                            fmt.SetTrimming(ref trim, pSign);
                        } finally {
                            Marshal.Release(pSign);
                        }
                    }
                }
                formatCache[key] = pFmt;
                return pFmt;
            } catch {
                Marshal.Release(pFmt);
                return IntPtr.Zero;
            } finally {
                ReleaseCom(ref fmt);
            }
        }

        static IntPtr GetBrush(Color color)
        {
            int key = color.ToArgb();
            IntPtr ptr;
            if (brushCache.TryGetValue(key, out ptr)) return ptr;
            var c = new D2D1_COLOR_F(color);
            if (dcTarget.CreateSolidColorBrush(ref c, IntPtr.Zero, out ptr) != 0 || ptr == IntPtr.Zero) return IntPtr.Zero;
            brushCache[key] = ptr;
            return ptr;
        }

        public static SizeF Measure(string text, HudFontStyle style, float cssPx)
        {
            if (string.IsNullOrEmpty(text)) return SizeF.Empty;
            EnsureInit();
            if (available && dwFactory != null) {
                IntPtr pFmt = GetFormat(style, cssPx, StringAlignment.Near, StringAlignment.Near, false);
                if (pFmt != IntPtr.Zero) {
                    IntPtr pLayout = IntPtr.Zero;
                    IDWriteTextLayout layout = null;
                    try {
                        if (dwFactory.CreateTextLayout(text, (uint)text.Length, pFmt, 4096f, 512f, out pLayout) == 0 && pLayout != IntPtr.Zero) {
                            layout = (IDWriteTextLayout)Marshal.GetObjectForIUnknown(pLayout);
                            DWRITE_TEXT_METRICS m;
                            if (layout.GetMetrics(out m) == 0)
                                return new SizeF(m.widthIncludingTrailingWhitespace + 0.8f, m.height);
                        }
                    } catch { }
                    finally {
                        if (layout != null) Marshal.ReleaseComObject(layout);
                        if (pLayout != IntPtr.Zero) Marshal.Release(pLayout);
                    }
                }
            }
            Font fallback = HudFonts.ForStyle(style, cssPx);
            using (var probe = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(probe)) {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                return HudFonts.Measure(g, text, fallback);
            }
        }

        public static float MeasureWrappedHeight(string text, HudFontStyle style, float cssPx, float maxLogicalWidth)
        {
            if (string.IsNullOrEmpty(text) || maxLogicalWidth <= 10f) return cssPx * 1.4f;
            EnsureInit();
            if (available && dwFactory != null) {
                IntPtr pFmt = GetFormat(style, cssPx, StringAlignment.Near, StringAlignment.Near, false, true);
                if (pFmt != IntPtr.Zero) {
                    IntPtr pLayout = IntPtr.Zero;
                    IDWriteTextLayout layout = null;
                    try {
                        if (dwFactory.CreateTextLayout(text, (uint)text.Length, pFmt, maxLogicalWidth, 512f, out pLayout) == 0 && pLayout != IntPtr.Zero) {
                            layout = (IDWriteTextLayout)Marshal.GetObjectForIUnknown(pLayout);
                            DWRITE_TEXT_METRICS m;
                            if (layout.GetMetrics(out m) == 0)
                                return Math.Max(cssPx * 1.4f, m.height + 2f);
                        }
                    } catch { }
                    finally {
                        if (layout != null) Marshal.ReleaseComObject(layout);
                        if (pLayout != IntPtr.Zero) Marshal.Release(pLayout);
                    }
                }
            }
            Font fallback = HudFonts.ForStyle(style, cssPx);
            using (var probe = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(probe)) {
                return g.MeasureString(text, fallback, (int)Math.Ceiling(maxLogicalWidth)).Height + 2f;
            }
        }

        // Flushes a batch of logical-coordinate text calls directly onto a premultiplied DIB surface
        // using Direct2D + DirectWrite Grayscale (exact premul alpha, zero color fringing).
        public static void DrawBatch(HudCanvas surface, IList<HudTextCall> calls, float scale, float offsetLogicalX, float offsetLogicalY)
        {
            if (surface == null || calls == null || calls.Count == 0) return;
            float s = scale > 0.25f ? scale : 1f;
            EnsureInit();
            if (available && dcTarget != null && TryDrawDirectWrite(surface, calls, s, offsetLogicalX, offsetLogicalY))
                return;
            DrawFallbackGdiPlus(surface.Bitmap, calls, s, offsetLogicalX, offsetLogicalY);
        }

        static bool TryDrawDirectWrite(HudCanvas surface, IList<HudTextCall> calls, float s, float ox, float oy)
        {
            try {
                for (int attempt = 0; attempt < 2; attempt++) {
                    if (dcTarget == null) CreateTarget();
                    if (dcTarget == null) return false;
                    var sub = new RECT { left = 0, top = 0, right = surface.Width, bottom = surface.Height };
                    if (dcTarget.BindDC(surface.Hdc, ref sub) != 0) { CreateTarget(); continue; }

                    dcTarget.BeginDraw();
                    var identity = new D2D1_MATRIX_3X2_F { m11 = 1f, m22 = 1f };
                    dcTarget.SetTransform(ref identity);
                    dcTarget.SetTextAntialiasMode(2); // D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE

                    for (int i = 0; i < calls.Count; i++) {
                        HudTextCall call = calls[i];
                        if (string.IsNullOrEmpty(call.Text)) continue;
                        IntPtr pFmt = GetFormat(call.Style, call.CssPx * s, call.HAlign, call.VAlign, call.Ellipsis, call.Wrap);
                        IntPtr pBrush = GetBrush(call.Color);
                        if (pFmt == IntPtr.Zero || pBrush == IntPtr.Zero) continue;
                        float textScale = call.Scale > 0.01f ? call.Scale : 1f;
                        bool transformed = Math.Abs(call.RotateDeg) > 0.01f
                            || Math.Abs(call.OffsetYLogical) > 0.01f
                            || Math.Abs(textScale - 1f) > 0.001f;
                        if (transformed) {
                            float rad = call.RotateDeg * (float)(Math.PI / 180.0);
                            float cos = (float)Math.Cos(rad) * textScale;
                            float sin = (float)Math.Sin(rad) * textScale;
                            float cx = (call.RotateCenterLogical.X + ox) * s;
                            float cy = (call.RotateCenterLogical.Y + oy) * s;
                            float ty = call.OffsetYLogical * s;
                            var xform = new D2D1_MATRIX_3X2_F {
                                m11 = cos, m12 = sin, m21 = -sin, m22 = cos,
                                m31 = cx - cx * cos + cy * sin,
                                m32 = cy + ty - cx * sin - cy * cos
                            };
                            dcTarget.SetTransform(ref xform);
                        }
                        var r = new D2D1_RECT_F {
                            left = (call.LogicalRect.Left + ox) * s,
                            top = (call.LogicalRect.Top + oy) * s,
                            right = (call.LogicalRect.Right + ox) * s,
                            bottom = (call.LogicalRect.Bottom + oy) * s
                        };
                        // options = 1 (D2D1_DRAW_TEXT_OPTIONS_CLIP) prevents ellipsis text bleeding outside box
                        dcTarget.DrawText(call.Text, (uint)call.Text.Length, pFmt, ref r, pBrush, 1u, 0u);
                        if (transformed) dcTarget.SetTransform(ref identity);
                    }

                    ulong t1, t2;
                    int hr = dcTarget.EndDraw(out t1, out t2);
                    if (hr == 0) return true;
                    if (hr == D2DERR_RECREATE_TARGET) { CreateTarget(); continue; }
                    return false;
                }
                return false;
            } catch {
                CreateTarget();
                return false;
            }
        }

        static void DrawFallbackGdiPlus(Bitmap target, IList<HudTextCall> calls, float s, float ox, float oy)
        {
            using (var g = Graphics.FromImage(target)) {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.TextContrast = 0;
                for (int i = 0; i < calls.Count; i++) {
                    HudTextCall call = calls[i];
                    if (string.IsNullOrEmpty(call.Text)) continue;
                    Font f = HudFonts.ForStyle(call.Style, call.CssPx, s);
                    var r = new RectangleF((call.LogicalRect.X + ox) * s, (call.LogicalRect.Y + oy) * s,
                        call.LogicalRect.Width * s, call.LogicalRect.Height * s);
                    float textScale = call.Scale > 0.01f ? call.Scale : 1f;
                    bool transformed = Math.Abs(call.RotateDeg) > 0.01f
                        || Math.Abs(call.OffsetYLogical) > 0.01f
                        || Math.Abs(textScale - 1f) > 0.001f;
                    GraphicsState saved = null;
                    if (transformed) {
                        saved = g.Save();
                        float cx = (call.RotateCenterLogical.X + ox) * s;
                        float cy = (call.RotateCenterLogical.Y + oy) * s;
                        g.TranslateTransform(cx, cy + call.OffsetYLogical * s);
                        g.RotateTransform(call.RotateDeg);
                        g.ScaleTransform(textScale, textScale);
                        g.TranslateTransform(-cx, -cy);
                    }
                    using (var sf = HudFonts.Typographic(call.HAlign, call.Ellipsis && !call.Wrap))
                    using (var br = new SolidBrush(call.Color)) {
                        sf.LineAlignment = call.VAlign;
                        if (call.Wrap) sf.FormatFlags &= ~StringFormatFlags.NoWrap;
                        g.DrawString(call.Text, f, br, r, sf);
                    }
                    if (saved != null) g.Restore(saved);
                }
            }
        }
    }
}
