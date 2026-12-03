using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Tamarillo.Engines
{
    /// <summary>
    /// What the vector tracer reads: how much "ink" each pixel holds (0..255), so anti-aliased edge pixels place
    /// the outline between pixels. Ink is whatever is not the background: transparency when the image has a
    /// transparent surround, otherwise the colour distance from the background (read from the border), scaled so
    /// the solid ink colour is 255. Works for dark-on-light, light-on-dark and coloured subjects alike.
    /// </summary>
    internal sealed class VectorMask
    {
        private const double MaxDistance = 441.6729559300637; // |(255,255,255)|
        private const int Band = 64;

        public int Width;
        public int Height;
        public byte[] Coverage;
        public byte R, G, B;

        /// <summary>Hard-edged source (no anti-aliasing): the outline has pixel stairs that must be fitted through.</summary>
        public bool Aliased;

        public bool IsEmpty;

        /// <summary>How many pixels wide an edge's soft transition is (≈1 crisp, more when blurry or upscaled).</summary>
        public double EdgeWidth = 1;

        public string FillHex => "#" + R.ToString("x2") + G.ToString("x2") + B.ToString("x2");

        public static VectorMask From(BitmapSource source, CancellationToken token)
        {
            BitmapSource bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int w = bgra.PixelWidth, h = bgra.PixelHeight;
            var mask = new VectorMask { Width = w, Height = h, Coverage = new byte[w * h] };
            int stride = w * 4;
            var buffer = new byte[stride * Band];

            // Pass 1: the border ring tells the background (colour, or transparent).
            var borderA = new List<byte>();
            var borderR = new List<byte>();
            var borderG = new List<byte>();
            var borderB = new List<byte>();
            ForEachBand(bgra, buffer, token, (y0, rows) =>
            {
                for (int r = 0; r < rows; r++)
                {
                    int y = y0 + r;
                    int o = r * stride;
                    bool edgeRow = y == 0 || y == h - 1;
                    for (int x = 0; x < w; x += edgeRow ? 1 : Math.Max(1, w - 1))
                    {
                        int i = o + x * 4;
                        byte a = buffer[i + 3];
                        borderA.Add(a);
                        borderB.Add(OverWhite(buffer[i], a));
                        borderG.Add(OverWhite(buffer[i + 1], a));
                        borderR.Add(OverWhite(buffer[i + 2], a));
                    }
                }
            });
            bool alphaMode = Median(borderA) < 128;
            int bgR = Median(borderR), bgG = Median(borderG), bgB = Median(borderB);

            // Pass 2 (colour mode): distance histogram → background and solid-ink levels.
            double dBg = 0, dInk = 255;
            if (!alphaMode)
            {
                var hist = new long[256];
                ForEachBand(bgra, buffer, token, (y0, rows) =>
                {
                    int n = rows * stride;
                    for (int i = 0; i < n; i += 4)
                    {
                        hist[Bin(Distance(buffer, i, bgR, bgG, bgB))]++;
                    }
                });
                int threshold = Otsu(hist);
                if (threshold < 0)
                {
                    mask.IsEmpty = true;
                    return mask;
                }
                dBg = Peak(hist, 0, threshold);
                dInk = Peak(hist, threshold + 1, 255);
                if (dInk - dBg < 8)
                {
                    mask.IsEmpty = true;
                    return mask;
                }
            }

            // Pass 3: coverage, and the dominant colour of the solid ink.
            var count = new int[32768];
            var sumR = new long[32768];
            var sumG = new long[32768];
            var sumB = new long[32768];
            byte[] coverage = mask.Coverage;
            double scale = 1.0 / (dInk - dBg);
            ForEachBand(bgra, buffer, token, (y0, rows) =>
            {
                for (int r = 0; r < rows; r++)
                {
                    int o = r * stride;
                    int c = (y0 + r) * w;
                    for (int x = 0; x < w; x++, c++)
                    {
                        int i = o + x * 4;
                        byte a = buffer[i + 3];
                        byte value;
                        int pr, pg, pb;
                        if (alphaMode)
                        {
                            value = a;
                            pr = buffer[i + 2];
                            pg = buffer[i + 1];
                            pb = buffer[i];
                        }
                        else
                        {
                            double v = (Bin(Distance(buffer, i, bgR, bgG, bgB), exact: true) - dBg) * scale;
                            value = (byte)(v <= 0 ? 0 : v >= 1 ? 255 : (int)Math.Round(v * 255));
                            pr = OverWhite(buffer[i + 2], a);
                            pg = OverWhite(buffer[i + 1], a);
                            pb = OverWhite(buffer[i], a);
                        }
                        coverage[c] = value;
                        if (value >= 248)
                        {
                            int key = ((pr >> 3) << 10) | ((pg >> 3) << 5) | (pb >> 3);
                            count[key]++;
                            sumR[key] += pr;
                            sumG[key] += pg;
                            sumB[key] += pb;
                        }
                    }
                }
            });

            int best = 0;
            for (int k = 1; k < count.Length; k++)
            {
                if (count[k] > count[best])
                {
                    best = k;
                }
            }
            if (count[best] == 0)
            {
                // No pixel is solid ink (tiny or faint marks): fall back to the darkest-looking guess.
                mask.R = mask.G = mask.B = 0;
            }
            else
            {
                mask.R = (byte)(sumR[best] / count[best]);
                mask.G = (byte)(sumG[best] / count[best]);
                mask.B = (byte)(sumB[best] / count[best]);
            }

            // Inside pixels anywhere? Anti-aliased or hard-edged?
            long mid = 0, boundary = 0, inside = 0, transitions = 0;
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    byte v = coverage[row + x];
                    bool ink = v >= 128;
                    if (ink)
                    {
                        inside++;
                    }
                    if (v >= 38 && v <= 217)
                    {
                        mid++;
                    }
                    if (x + 1 < w && ink != coverage[row + x + 1] >= 128)
                    {
                        transitions++;
                    }
                    if (y + 1 < h && ink != coverage[row + w + x] >= 128)
                    {
                        transitions++;
                    }
                    // Only edges that are not straight horizontal/vertical runs tell anti-aliased from hard:
                    // pixel-aligned straight edges are crisp either way.
                    if (x + 1 < w && ink != coverage[row + x + 1] >= 128
                        && !(y > 0 && y + 1 < h && Edge(coverage, row - w + x, 1) && Edge(coverage, row + w + x, 1)))
                    {
                        boundary++;
                    }
                    if (y + 1 < h && ink != coverage[row + w + x] >= 128
                        && !(x > 0 && x + 1 < w && Edge(coverage, row + x - 1, w) && Edge(coverage, row + x + 1, w)))
                    {
                        boundary++;
                    }
                }
            }
            mask.IsEmpty = inside == 0;
            mask.Aliased = boundary > 0 && mid < boundary * 0.25;
            // Partly covered pixels per edge crossing: about 1 for crisp artwork, several for a blurry or upscaled image.
            mask.EdgeWidth = transitions > 0 ? (double)mid / transitions : 1;
            return mask;
        }

        private static void ForEachBand(BitmapSource bitmap, byte[] buffer, CancellationToken token, Action<int, int> body)
        {
            int w = bitmap.PixelWidth, h = bitmap.PixelHeight, stride = w * 4;
            for (int y = 0; y < h; y += Band)
            {
                token.ThrowIfCancellationRequested();
                int rows = Math.Min(Band, h - y);
                bitmap.CopyPixels(new Int32Rect(0, y, w, rows), buffer, stride, 0);
                body(y, rows);
            }
        }

        private static bool Edge(byte[] coverage, int i, int step) => coverage[i] >= 128 != coverage[i + step] >= 128;

        private static byte OverWhite(byte channel, byte alpha) => alpha == 255 ? channel : (byte)((channel * alpha + 255 * (255 - alpha) + 127) / 255);

        private static double Distance(byte[] px, int i, int bgR, int bgG, int bgB)
        {
            byte a = px[i + 3];
            int db = OverWhite(px[i], a) - bgB;
            int dg = OverWhite(px[i + 1], a) - bgG;
            int dr = OverWhite(px[i + 2], a) - bgR;
            return Math.Sqrt(dr * dr + dg * dg + db * db);
        }

        private static int Bin(double distance) => Math.Min(255, (int)(distance * 255 / MaxDistance));

        private static double Bin(double distance, bool exact) => distance * 255 / MaxDistance;

        private static int Median(List<byte> values)
        {
            if (values.Count == 0)
            {
                return 255;
            }
            var hist = new int[256];
            foreach (byte v in values)
            {
                hist[v]++;
            }
            int half = values.Count / 2, seen = 0;
            for (int i = 0; i < 256; i++)
            {
                seen += hist[i];
                if (seen > half)
                {
                    return i;
                }
            }
            return 255;
        }

        /// <summary>Otsu threshold (last bin of the low class), or -1 when one class is empty.</summary>
        private static int Otsu(long[] hist)
        {
            long total = 0;
            double sum = 0;
            for (int i = 0; i < 256; i++)
            {
                total += hist[i];
                sum += i * (double)hist[i];
            }
            long wB = 0;
            double sumB = 0, best = -1;
            int threshold = -1;
            for (int t = 0; t < 255; t++)
            {
                wB += hist[t];
                if (wB == 0)
                {
                    continue;
                }
                long wF = total - wB;
                if (wF == 0)
                {
                    break;
                }
                sumB += t * (double)hist[t];
                double mB = sumB / wB, mF = (sum - sumB) / wF;
                double between = (double)wB * wF * (mB - mF) * (mB - mF);
                if (between > best)
                {
                    best = between;
                    threshold = t;
                }
            }
            return threshold;
        }

        /// <summary>Centre of the most populated bin in [from, to], smoothed over ±1 bin.</summary>
        private static double Peak(long[] hist, int from, int to)
        {
            int best = from;
            long bestValue = -1;
            for (int i = from; i <= to; i++)
            {
                long v = hist[i] + (i > from ? hist[i - 1] : 0) + (i < to ? hist[i + 1] : 0);
                if (v > bestValue)
                {
                    bestValue = v;
                    best = i;
                }
            }
            // Sub-bin centre of mass around the peak.
            double weight = 0, moment = 0;
            for (int i = Math.Max(from, best - 1); i <= Math.Min(to, best + 1); i++)
            {
                weight += hist[i];
                moment += hist[i] * (i + 0.5);
            }
            return weight > 0 ? moment / weight : best + 0.5;
        }
    }
}
