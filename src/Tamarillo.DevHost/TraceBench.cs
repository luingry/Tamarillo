using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Tamarillo.Engines;

namespace Tamarillo.DevHost
{
    /// <summary>
    /// Vector tracer calibration. <c>--trace-bench dir</c> traces synthetic artwork whose exact geometry is known and
    /// reports the true outline error; <c>--trace file dir [x,y,w,h;...]</c> traces a real image, compares the SVG
    /// rendered back against the source and writes zoomed overlays of the given regions.
    /// </summary>
    internal static class TraceBench
    {
        public static int Bench(string dir)
        {
            Directory.CreateDirectory(dir);
            var report = new StringBuilder();
            report.AppendLine("scene                 mode      mean px   max px    L    A    C   ms");
            Geometry part = Part(1.0);
            Run(report, dir, "part-aa", part, 1087, 1447, Variant.Clean);
            Run(report, dir, "part-faceted-jpeg", part, 1087, 1447, Variant.FacetedJpeg);
            Run(report, dir, "part-aliased", part, 1087, 1447, Variant.Aliased);
            Run(report, dir, "part-small", Part(0.3), 327, 435, Variant.Clean);
            Run(report, dir, "shapes-aa", Shapes(), 900, 500, Variant.Clean);
            Run(report, dir, "shapes-aliased", Shapes(), 900, 500, Variant.Aliased);
            Run(report, dir, "text-aa", Text(140), 1300, 420, Variant.Clean);
            Run(report, dir, "text-small", Text(28), 280, 90, Variant.Clean);
            Console.Write(report);
            File.WriteAllText(Path.Combine(dir, "report.txt"), report.ToString());
            return 0;
        }

        public static int TraceFile(string input, string dir, string crops)
        {
            Directory.CreateDirectory(dir);
            ImageEngine.Decoded decoded = ImageEngine.Load(input);
            var sw = Stopwatch.StartNew();
            VectorMask mask = VectorMask.From(decoded.Bitmap, CancellationToken.None);
            long maskMs = sw.ElapsedMilliseconds;
            VectorTracer.Result result = VectorTracer.Trace(mask, CancellationToken.None);
            long totalMs = sw.ElapsedMilliseconds;
            string name = Path.GetFileNameWithoutExtension(input);
            File.WriteAllText(Path.Combine(dir, name + ".svg"), result.Svg);

            Geometry traced = Parse(result.PathData);
            byte[] back = Coverage(Render(traced, mask.Width, mask.Height, false));
            double sum = 0;
            long band = 0, wrong = 0;
            for (int i = 0; i < back.Length; i++)
            {
                int a = mask.Coverage[i], b = back[i];
                if ((a > 5 && a < 250) || (b > 5 && b < 250) || (a >= 128) != (b >= 128))
                {
                    band++;
                    sum += Math.Abs(a - b) / 255.0;
                }
                if ((a >= 160 && b < 96) || (a < 96 && b >= 160))
                {
                    wrong++;
                }
            }
            Console.WriteLine($"{name}: {mask.Width}x{mask.Height} edge={mask.EdgeWidth:0.00} aliased={mask.Aliased} fill={mask.FillHex} mask {maskMs} ms, total {totalMs} ms");
            Console.WriteLine($"  L={result.Lines} A={result.Arcs} C={result.Curves} contours={result.Contours} svg={result.Svg.Length} bytes");
            Console.WriteLine($"  edge-band mean |Δcoverage| = {sum / Math.Max(1, band):0.000} over {band} px; misclassified px = {wrong}");
            Console.WriteLine("  d = " + (result.PathData.Length > 1500 ? result.PathData.Substring(0, 1500) + "…" : result.PathData));

            int index = 0;
            foreach (string crop in (crops ?? string.Empty).Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int[] r = crop.Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
                Overlay(decoded.Bitmap, traced, new Int32Rect(r[0], r[1], r[2], r[3]), Path.Combine(dir, $"{name}-crop{index++}.png"));
            }
            SavePng(Render(traced, mask.Width, mask.Height, false), Path.Combine(dir, name + "-render.png"));
            return 0;
        }

        private enum Variant
        {
            Clean,
            FacetedJpeg,
            Aliased,
        }

        private static void Run(StringBuilder report, string dir, string name, Geometry truth, int w, int h, Variant variant)
        {
            Geometry source = variant == Variant.FacetedJpeg ? truth.GetFlattenedPathGeometry(1.2, ToleranceType.Absolute) : truth;
            BitmapSource bitmap = Render(source, w, h, variant == Variant.Aliased);
            if (variant == Variant.FacetedJpeg)
            {
                var enc = new JpegBitmapEncoder { QualityLevel = 70 };
                enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0)));
                var ms = new MemoryStream();
                enc.Save(ms);
                ms.Position = 0;
                bitmap = BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            }
            var sw = Stopwatch.StartNew();
            VectorMask mask = VectorMask.From(bitmap, CancellationToken.None);
            VectorTracer.Result result = VectorTracer.Trace(mask, CancellationToken.None);
            long ms2 = sw.ElapsedMilliseconds;
            Geometry traced = Parse(result.PathData);
            Distances(truth, traced, out double mean, out double max, out Point worst);
            report.AppendLine($"{name,-21} {(mask.Aliased ? "aliased" : "aa"),-8} e{mask.EdgeWidth:0.00} {mean,8:0.000} {max,8:0.000} {result.Lines,4} {result.Arcs,4} {result.Curves,4} {ms2,4}  worst@{worst.X:0},{worst.Y:0}");
            var box = new Int32Rect((int)worst.X - 15, (int)worst.Y - 15, 30, 30);
            Overlay(bitmap, traced, box, Path.Combine(dir, name + "-worst.png"), truth);
            File.WriteAllText(Path.Combine(dir, name + ".svg"), result.Svg);
            SavePng(bitmap, Path.Combine(dir, name + "-source.png"));
        }

        // ═══ Scenes ═══

        private static Geometry Part(double k)
        {
            Geometry body = new RectangleGeometry(new Rect(140 * k, 128 * k, 761 * k, 1295 * k), 36 * k, 36 * k);
            var cut = new GeometryGroup { FillRule = FillRule.Nonzero };
            cut.Children.Add(new RectangleGeometry(new Rect(478 * k, 310 * k, 85 * k, 181 * k), 42.5 * k, 42.5 * k));
            cut.Children.Add(new RectangleGeometry(new Rect(478 * k, 1054 * k, 85 * k, 184 * k), 42.5 * k, 42.5 * k));
            cut.Children.Add(new RectangleGeometry(new Rect(100 * k, 698 * k, 89 * k, 148 * k), 13 * k, 13 * k));
            cut.Children.Add(new RectangleGeometry(new Rect(853 * k, 698 * k, 89 * k, 148 * k), 13 * k, 13 * k));
            return Geometry.Combine(body, cut, GeometryCombineMode.Exclude, null, 1e-4, ToleranceType.Absolute);
        }

        private static Geometry Shapes()
        {
            var g = new GeometryGroup { FillRule = FillRule.EvenOdd };
            g.Children.Add(new EllipseGeometry(new Point(40, 60), 3, 3));
            g.Children.Add(new EllipseGeometry(new Point(80, 60), 6.3, 6.3));
            g.Children.Add(new EllipseGeometry(new Point(150, 80), 22, 22));
            g.Children.Add(new EllipseGeometry(new Point(320, 140), 90, 90));
            g.Children.Add(new EllipseGeometry(new Point(320, 140), 60, 60));
            var square = new RectangleGeometry(new Rect(480, 60, 160, 160)) { Transform = new RotateTransform(17, 560, 140) };
            g.Children.Add(square);
            g.Children.Add(Polygon(new Point(720, 230), new Point(860, 230), new Point(790, 60)));
            var star = new List<Point>();
            for (int i = 0; i < 10; i++)
            {
                double r = i % 2 == 0 ? 110 : 45, a = -Math.PI / 2 + i * Math.PI / 5;
                star.Add(new Point(200 + r * Math.Cos(a), 360 + r * Math.Sin(a)));
            }
            g.Children.Add(Polygon(star.ToArray()));
            g.Children.Add(new EllipseGeometry(new Point(480, 380), 140, 60));
            g.Children.Add(new RectangleGeometry(new Rect(660, 300, 200, 120), 25, 25));
            g.Children.Add(new RectangleGeometry(new Rect(700, 440, 160, 2.5)));
            return g;
        }

        private static Geometry Polygon(params Point[] pts)
        {
            var fig = new PathFigure { StartPoint = pts[0], IsClosed = true };
            fig.Segments.Add(new PolyLineSegment(pts.Skip(1), true));
            return new PathGeometry(new[] { fig });
        }

        private static Geometry Text(double size)
        {
            var text = new FormattedText("Tamarillo ag&@ 8%", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, Brushes.Black, 1.0);
            return text.BuildGeometry(new Point(size * 0.3, size * 0.5));
        }

        // ═══ Helpers ═══

        private static Geometry Parse(string d) => Geometry.Parse("F0 " + d);

        private static BitmapSource Render(Geometry g, int w, int h, bool aliased)
        {
            var group = new DrawingGroup();
            if (aliased)
            {
                RenderOptions.SetEdgeMode(group, EdgeMode.Aliased);
            }
            using (DrawingContext gc = group.Open())
            {
                gc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
                gc.DrawGeometry(Brushes.Black, null, g);
            }
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawDrawing(group);
            }
            var target = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            target.Freeze();
            return target;
        }

        private static byte[] Coverage(BitmapSource bmp)
        {
            var gray = new FormatConvertedBitmap(bmp, PixelFormats.Gray8, null, 0);
            var px = new byte[gray.PixelWidth * gray.PixelHeight];
            gray.CopyPixels(px, gray.PixelWidth, 0);
            for (int i = 0; i < px.Length; i++)
            {
                px[i] = (byte)(255 - px[i]);
            }
            return px;
        }

        private static void Overlay(BitmapSource source, Geometry traced, Int32Rect r, string path, Geometry truth = null)
        {
            const double zoom = 8;
            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.PushTransform(new ScaleTransform(zoom, zoom));
                dc.PushTransform(new TranslateTransform(-r.X, -r.Y));
                dc.DrawImage(source, new Rect(0, 0, source.PixelWidth, source.PixelHeight));
                dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(70, 0, 160, 255)), new Pen(Brushes.Red, 1.2 / zoom), traced);
                if (truth != null)
                {
                    dc.DrawGeometry(null, new Pen(Brushes.Lime, 1.0 / zoom), truth);
                }
                dc.Pop();
                dc.Pop();
            }
            var target = new RenderTargetBitmap((int)(r.Width * zoom), (int)(r.Height * zoom), 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            SavePng(target, path);
        }

        private static void SavePng(BitmapSource bmp, string path)
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(path))
            {
                enc.Save(fs);
            }
        }

        /// <summary>Mean displacement (symmetric-difference area / perimeter) and Hausdorff distance between two outlines.</summary>
        private static void Distances(Geometry truth, Geometry traced, out double mean, out double max, out Point worst)
        {
            Geometry xor = Geometry.Combine(truth, traced, GeometryCombineMode.Xor, null, 1e-3, ToleranceType.Absolute);
            double area = xor.GetArea(1e-3, ToleranceType.Absolute);
            List<Point[]> a = Segments(truth), b = Segments(traced);
            double perimeter = a.Sum(s => (s[1] - s[0]).Length);
            mean = area / Math.Max(1e-9, perimeter);
            double m1 = Directed(a, b, out Point w1), m2 = Directed(b, a, out Point w2);
            max = Math.Max(m1, m2);
            worst = m1 >= m2 ? w1 : w2;
        }

        private static List<Point[]> Segments(Geometry g)
        {
            var list = new List<Point[]>();
            PathGeometry flat = g.GetFlattenedPathGeometry(0.01, ToleranceType.Absolute);
            foreach (PathFigure f in flat.Figures)
            {
                Point prev = f.StartPoint, start = f.StartPoint;
                foreach (PathSegment s in f.Segments)
                {
                    IEnumerable<Point> pts = s is PolyLineSegment pl ? pl.Points : s is LineSegment ls ? new[] { ls.Point } : Enumerable.Empty<Point>();
                    foreach (Point p in pts)
                    {
                        list.Add(new[] { prev, p });
                        prev = p;
                    }
                }
                if ((prev - start).Length > 1e-9)
                {
                    list.Add(new[] { prev, start });
                }
            }
            return list;
        }

        private static double Directed(List<Point[]> from, List<Point[]> to, out Point at)
        {
            at = default(Point);
            const double cell = 8;
            var grid = new Dictionary<long, List<Point[]>>();
            foreach (Point[] s in to)
            {
                int x0 = (int)Math.Floor(Math.Min(s[0].X, s[1].X) / cell), x1 = (int)Math.Floor(Math.Max(s[0].X, s[1].X) / cell);
                int y0 = (int)Math.Floor(Math.Min(s[0].Y, s[1].Y) / cell), y1 = (int)Math.Floor(Math.Max(s[0].Y, s[1].Y) / cell);
                for (int x = x0; x <= x1; x++)
                {
                    for (int y = y0; y <= y1; y++)
                    {
                        long key = ((long)x << 32) ^ (uint)y;
                        if (!grid.TryGetValue(key, out List<Point[]> l))
                        {
                            grid[key] = l = new List<Point[]>();
                        }
                        l.Add(s);
                    }
                }
            }
            double worst = 0;
            foreach (Point[] s in from)
            {
                double len = (s[1] - s[0]).Length;
                int steps = Math.Max(1, (int)Math.Ceiling(len / 0.5));
                for (int k = 0; k <= steps; k++)
                {
                    Point p = s[0] + (s[1] - s[0]) * ((double)k / steps);
                    double best = double.MaxValue;
                    int cx = (int)Math.Floor(p.X / cell), cy = (int)Math.Floor(p.Y / cell);
                    for (int ring = 0; ring <= 3 && best > ring * cell - cell; ring++)
                    {
                        for (int x = cx - ring; x <= cx + ring; x++)
                        {
                            for (int y = cy - ring; y <= cy + ring; y++)
                            {
                                if (Math.Max(Math.Abs(x - cx), Math.Abs(y - cy)) != ring)
                                {
                                    continue;
                                }
                                if (grid.TryGetValue(((long)x << 32) ^ (uint)y, out List<Point[]> l))
                                {
                                    foreach (Point[] t in l)
                                    {
                                        best = Math.Min(best, SegDist(p, t[0], t[1]));
                                    }
                                }
                            }
                        }
                    }
                    if (best == double.MaxValue)
                    {
                        best = 3 * cell;
                    }
                    if (best > worst)
                    {
                        worst = best;
                        at = p;
                    }
                }
            }
            return worst;
        }

        private static double SegDist(Point p, Point a, Point b)
        {
            Vector ab = b - a, ap = p - a;
            double l2 = ab.LengthSquared;
            double t = l2 > 0 ? Math.Max(0, Math.Min(1, (ap.X * ab.X + ap.Y * ab.Y) / l2)) : 0;
            return (p - (a + ab * t)).Length;
        }
    }
}
