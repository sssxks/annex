using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Annex.Hud
{
    static class FrameBlur
    {
        public static bool BlurNonBlackInPlace(Bitmap bmp, int radius, int passes, bool skipBlank)
        {
            int w = bmp.Width, h = bmp.Height;
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try {
                int stride = data.Stride;
                byte[] src = new byte[stride * h], tmp = new byte[stride * h];
                Marshal.Copy(data.Scan0, src, 0, src.Length);
                // Skip near-black / unrendered frames so we never overwrite a valid backdrop with black.
                long lumaSum = 0; int samples = 0, low = 765, high = 0;
                for (int y = 4; y < h - 4; y += 6)
                    for (int x = 4; x < w - 4; x += 8) {
                        int i = y * stride + x * 4, light = src[i] + src[i + 1] + src[i + 2];
                        low = Math.Min(low, light); high = Math.Max(high, light);
                        lumaSum += light; samples++;
                    }
                if (samples == 0 || lumaSum / samples < 18 || (skipBlank && high - low < 12)) return false;

                for (int p = 0; p < passes; p++) {
                    for (int y = 0; y < h; y++) {
                        int row = y * stride;
                        for (int x = 0; x < w; x++) {
                            int b = 0, g = 0, r = 0, x0 = Math.Max(0, x - radius), x1 = Math.Min(w - 1, x + radius), cnt = x1 - x0 + 1;
                            for (int k = x0; k <= x1; k++) { int i = row + k * 4; b += src[i]; g += src[i + 1]; r += src[i + 2]; }
                            int d = row + x * 4; tmp[d] = (byte)(b / cnt); tmp[d + 1] = (byte)(g / cnt); tmp[d + 2] = (byte)(r / cnt); tmp[d + 3] = 255;
                        }
                    }
                    for (int y = 0; y < h; y++) {
                        int y0 = Math.Max(0, y - radius), y1 = Math.Min(h - 1, y + radius), cnt = y1 - y0 + 1;
                        for (int x = 0; x < w; x++) {
                            int b = 0, g = 0, r = 0;
                            for (int k = y0; k <= y1; k++) { int i = k * stride + x * 4; b += tmp[i]; g += tmp[i + 1]; r += tmp[i + 2]; }
                            int d = y * stride + x * 4; src[d] = (byte)(b / cnt); src[d + 1] = (byte)(g / cnt); src[d + 2] = (byte)(r / cnt); src[d + 3] = 255;
                        }
                    }
                }
                Marshal.Copy(src, 0, data.Scan0, src.Length);
                return true;
            } finally { bmp.UnlockBits(data); }
        }
    }
}
