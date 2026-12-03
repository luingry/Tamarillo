using System;
using System.Globalization;

namespace Tamarillo.Engines
{
    /// <summary>
    /// The part of an upright picture to keep, as fractions (0..1) of its width and height, so one choice made
    /// on a preview applies to the full-size source whatever its resolution.
    /// </summary>
    public struct CropRect
    {
        public CropRect(double x, double y, double width, double height)
        {
            X = Clamp(x);
            Y = Clamp(y);
            Width = Math.Max(0, Math.Min(1 - X, width));
            Height = Math.Max(0, Math.Min(1 - Y, height));
        }

        public double X { get; }

        public double Y { get; }

        public double Width { get; }

        public double Height { get; }

        public static CropRect Full => new CropRect(0, 0, 1, 1);

        /// <summary>Keeps (almost) everything: nothing worth cropping.</summary>
        public bool IsFull => X < 0.0005 && Y < 0.0005 && Width > 0.999 && Height > 0.999;

        /// <summary>
        /// Pixel rectangle on a <paramref name="width"/>×<paramref name="height"/> picture, inside it and at least
        /// 1 px (2 px when <paramref name="even"/>). <paramref name="even"/> rounds offsets and size down to even
        /// numbers, which 4:2:0 video needs.
        /// </summary>
        public PixelRect ToPixels(int width, int height, bool even)
        {
            int step = even ? 2 : 1;
            int x = Snap((int)Math.Round(X * width), step);
            int y = Snap((int)Math.Round(Y * height), step);
            int w = Snap((int)Math.Round(Width * width), step);
            int h = Snap((int)Math.Round(Height * height), step);
            x = Math.Max(0, Math.Min(x, Snap(width - step, step)));
            y = Math.Max(0, Math.Min(y, Snap(height - step, step)));
            w = Math.Max(step, Math.Min(w, Snap(width - x, step)));
            h = Math.Max(step, Math.Min(h, Snap(height - y, step)));
            return new PixelRect(x, y, w, h);
        }

        public override string ToString() => string.Format(CultureInfo.InvariantCulture, "{0:0.###},{1:0.###} {2:0.###}×{3:0.###}", X, Y, Width, Height);

        private static int Snap(int value, int step) => value / step * step;

        private static double Clamp(double value) => double.IsNaN(value) ? 0 : Math.Max(0, Math.Min(1, value));
    }

    public struct PixelRect
    {
        public PixelRect(int x, int y, int width, int height)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }

        public int X { get; }

        public int Y { get; }

        public int Width { get; }

        public int Height { get; }

        public override string ToString() => $"{X},{Y} {Width}×{Height}";
    }
}
