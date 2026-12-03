using System;
using System.Collections.Generic;

namespace Tamarillo.Engines
{
    internal struct V
    {
        public double X, Y;

        public V(double x, double y)
        {
            X = x;
            Y = y;
        }

        public static V operator +(V a, V b) => new V(a.X + b.X, a.Y + b.Y);
        public static V operator -(V a, V b) => new V(a.X - b.X, a.Y - b.Y);
        public static V operator -(V a) => new V(-a.X, -a.Y);
        public static V operator *(V a, double k) => new V(a.X * k, a.Y * k);
        public static V operator *(double k, V a) => new V(a.X * k, a.Y * k);

        public double Dot(V b) => X * b.X + Y * b.Y;
        public double Cross(V b) => X * b.Y - Y * b.X;
        public double Length => Math.Sqrt(X * X + Y * Y);
        public double LengthSquared => X * X + Y * Y;
        public V Perp => new V(-Y, X);

        public V Normalized
        {
            get
            {
                double l = Length;
                return l > 1e-12 ? new V(X / l, Y / l) : new V(0, 0);
            }
        }

        public override string ToString() => X.ToString("0.###") + "," + Y.ToString("0.###");
    }

    /// <summary>A straight line: a point on it and a unit direction.</summary>
    internal struct LineGeo
    {
        public V P;
        public V Dir;

        public V Normal => Dir.Perp;
        public double Distance(V q) => (q - P).Dot(Dir.Perp);
        public V Foot(V q) => P + Dir * (q - P).Dot(Dir);
    }

    internal struct FitError
    {
        public double Max;
        public double Rms;

        public bool Within(double max, double rms) => Max <= max && Rms <= rms;
    }

    /// <summary>Least-squares fits of lines, circles and cubic Béziers to runs of outline points.</summary>
    internal static class VectorFit
    {
        // ═══ Lines ═══

        public static LineGeo FitLine(V[] q, int a, int b)
        {
            int n = b - a + 1;
            double mx = 0, my = 0;
            for (int i = a; i <= b; i++)
            {
                mx += q[i].X;
                my += q[i].Y;
            }
            mx /= n;
            my /= n;
            double sxx = 0, syy = 0, sxy = 0;
            for (int i = a; i <= b; i++)
            {
                double dx = q[i].X - mx, dy = q[i].Y - my;
                sxx += dx * dx;
                syy += dy * dy;
                sxy += dx * dy;
            }
            V dir;
            if (sxx + syy < 1e-18)
            {
                dir = n >= 2 ? (q[b] - q[a]).Normalized : new V(1, 0);
            }
            else
            {
                double theta = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
                dir = new V(Math.Cos(theta), Math.Sin(theta));
            }
            if (dir.LengthSquared < 0.5)
            {
                dir = new V(1, 0);
            }
            // Point along the run's direction of travel.
            if (dir.Dot(q[b] - q[a]) < 0)
            {
                dir = -dir;
            }
            return new LineGeo { P = new V(mx, my), Dir = dir };
        }

        public static FitError LineError(LineGeo line, V[] q, int a, int b)
        {
            double max = 0, sum = 0;
            V nrm = line.Normal;
            for (int i = a; i <= b; i++)
            {
                double d = Math.Abs((q[i] - line.P).Dot(nrm));
                if (d > max)
                {
                    max = d;
                }
                sum += d * d;
            }
            return new FitError { Max = max, Rms = Math.Sqrt(sum / (b - a + 1)) };
        }

        // ═══ Circles ═══

        /// <summary>Algebraic (Kåsa) fit refined by Gauss-Newton on the geometric distance. False when degenerate.</summary>
        public static bool FitCircle(V[] q, int a, int b, out V center, out double radius)
        {
            center = default(V);
            radius = 0;
            int n = b - a + 1;
            if (n < 3)
            {
                return false;
            }
            double mx = 0, my = 0;
            for (int i = a; i <= b; i++)
            {
                mx += q[i].X;
                my += q[i].Y;
            }
            mx /= n;
            my /= n;
            // Centred: minimise Σ(u²+v² + D u + E v + F)².
            double suu = 0, svv = 0, suv = 0, su = 0, sv = 0, suz = 0, svz = 0, sz = 0;
            for (int i = a; i <= b; i++)
            {
                double u = q[i].X - mx, v = q[i].Y - my, z = u * u + v * v;
                suu += u * u;
                svv += v * v;
                suv += u * v;
                su += u;
                sv += v;
                suz += u * z;
                svz += v * z;
                sz += z;
            }
            // Normal equations [suu suv su; suv svv sv; su sv n] [D E F] = -[suz svz sz]
            if (!Solve3(suu, suv, su, suv, svv, sv, su, sv, n, -suz, -svz, -sz, out double D, out double E, out double F))
            {
                return false;
            }
            double cx = -D / 2, cy = -E / 2;
            double r2 = cx * cx + cy * cy - F;
            if (!(r2 > 0) || double.IsInfinity(r2))
            {
                return false;
            }
            double r = Math.Sqrt(r2);
            if (r > 1e6)
            {
                return false;
            }
            cx += mx;
            cy += my;
            // Gauss-Newton on (cx, cy, r).
            for (int iter = 0; iter < 4; iter++)
            {
                double j11 = 0, j12 = 0, j13 = 0, j22 = 0, j23 = 0, j33 = 0, g1 = 0, g2 = 0, g3 = 0;
                for (int i = a; i <= b; i++)
                {
                    double dx = q[i].X - cx, dy = q[i].Y - cy;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    if (d < 1e-12)
                    {
                        continue;
                    }
                    double ja = -dx / d, jb = -dy / d, jc = -1;
                    double res = d - r;
                    j11 += ja * ja;
                    j12 += ja * jb;
                    j13 += ja * jc;
                    j22 += jb * jb;
                    j23 += jb * jc;
                    j33 += jc * jc;
                    g1 += ja * res;
                    g2 += jb * res;
                    g3 += jc * res;
                }
                if (!Solve3(j11, j12, j13, j12, j22, j23, j13, j23, j33, -g1, -g2, -g3, out double dcx, out double dcy, out double dr))
                {
                    break;
                }
                cx += dcx;
                cy += dcy;
                r += dr;
                if (Math.Abs(dcx) + Math.Abs(dcy) + Math.Abs(dr) < 1e-7)
                {
                    break;
                }
            }
            if (!(r > 0) || double.IsNaN(cx) || double.IsNaN(cy) || r > 1e6)
            {
                return false;
            }
            center = new V(cx, cy);
            radius = r;
            return true;
        }

        /// <summary>Best centre for a fixed radius (Gauss-Newton from <paramref name="center"/>).</summary>
        public static V FitCenter(V[] q, int a, int b, V center, double radius)
        {
            double cx = center.X, cy = center.Y;
            for (int iter = 0; iter < 6; iter++)
            {
                double j11 = 0, j12 = 0, j22 = 0, g1 = 0, g2 = 0;
                for (int i = a; i <= b; i++)
                {
                    double dx = q[i].X - cx, dy = q[i].Y - cy;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    if (d < 1e-12)
                    {
                        continue;
                    }
                    double ja = -dx / d, jb = -dy / d, res = d - radius;
                    j11 += ja * ja;
                    j12 += ja * jb;
                    j22 += jb * jb;
                    g1 += ja * res;
                    g2 += jb * res;
                }
                double det = j11 * j22 - j12 * j12;
                if (Math.Abs(det) < 1e-12)
                {
                    break;
                }
                double dcx = (-g1 * j22 + g2 * j12) / det;
                double dcy = (-g2 * j11 + g1 * j12) / det;
                cx += dcx;
                cy += dcy;
                if (Math.Abs(dcx) + Math.Abs(dcy) < 1e-7)
                {
                    break;
                }
            }
            return new V(cx, cy);
        }

        /// <summary>
        /// Circle tangent to a line (centre on the side <paramref name="normal"/> points to): fits the position of the
        /// tangent point along the line and, unless <paramref name="fixedRadius"/>, the radius.
        /// </summary>
        public static void FitTangentCircle(V[] q, int a, int b, LineGeo line, V normal, ref V center, ref double radius, bool fixedRadius)
        {
            double t = (center - line.P).Dot(line.Dir);
            double r = radius;
            for (int iter = 0; iter < 8; iter++)
            {
                V c = line.P + line.Dir * t + normal * r;
                double j11 = 0, j12 = 0, j22 = 0, g1 = 0, g2 = 0;
                for (int i = a; i <= b; i++)
                {
                    V d = q[i] - c;
                    double len = d.Length;
                    if (len < 1e-12)
                    {
                        continue;
                    }
                    double jt = -d.Dot(line.Dir) / len;
                    double jr = -d.Dot(normal) / len - 1;
                    double res = len - r;
                    j11 += jt * jt;
                    j12 += jt * jr;
                    j22 += jr * jr;
                    g1 += jt * res;
                    g2 += jr * res;
                }
                double dt, dr = 0;
                if (fixedRadius)
                {
                    if (j11 < 1e-12)
                    {
                        break;
                    }
                    dt = -g1 / j11;
                }
                else
                {
                    double det = j11 * j22 - j12 * j12;
                    if (Math.Abs(det) < 1e-12)
                    {
                        break;
                    }
                    dt = (-g1 * j22 + g2 * j12) / det;
                    dr = (-g2 * j11 + g1 * j12) / det;
                }
                t += dt;
                r += dr;
                if (r <= 0.3)
                {
                    return;
                }
                if (Math.Abs(dt) + Math.Abs(dr) < 1e-7)
                {
                    break;
                }
            }
            center = line.P + line.Dir * t + normal * r;
            radius = r;
        }

        public static FitError CircleError(V center, double radius, V[] q, int a, int b)
        {
            double max = 0, sum = 0;
            for (int i = a; i <= b; i++)
            {
                double d = Math.Abs((q[i] - center).Length - radius);
                if (d > max)
                {
                    max = d;
                }
                sum += d * d;
            }
            return new FitError { Max = max, Rms = Math.Sqrt(sum / (b - a + 1)) };
        }

        /// <summary>Signed angle the points sweep around <paramref name="center"/> (positive = clockwise on screen).</summary>
        public static double Sweep(V center, V[] q, int a, int b)
        {
            double total = 0;
            for (int i = a; i < b; i++)
            {
                V u = q[i] - center, v = q[i + 1] - center;
                total += Math.Atan2(u.Cross(v), u.Dot(v));
            }
            return total;
        }

        private static bool Solve3(double a11, double a12, double a13, double a21, double a22, double a23, double a31, double a32, double a33,
            double b1, double b2, double b3, out double x1, out double x2, out double x3)
        {
            double det = a11 * (a22 * a33 - a23 * a32) - a12 * (a21 * a33 - a23 * a31) + a13 * (a21 * a32 - a22 * a31);
            double scale = Math.Abs(a11) + Math.Abs(a22) + Math.Abs(a33);
            if (Math.Abs(det) < 1e-14 * scale * scale * scale || double.IsNaN(det))
            {
                x1 = x2 = x3 = 0;
                return false;
            }
            x1 = (b1 * (a22 * a33 - a23 * a32) - a12 * (b2 * a33 - a23 * b3) + a13 * (b2 * a32 - a22 * b3)) / det;
            x2 = (a11 * (b2 * a33 - a23 * b3) - b1 * (a21 * a33 - a23 * a31) + a13 * (a21 * b3 - b2 * a31)) / det;
            x3 = (a11 * (a22 * b3 - b2 * a32) - a12 * (a21 * b3 - b2 * a31) + b1 * (a21 * a32 - a22 * a31)) / det;
            return true;
        }

        // ═══ Tangents ═══

        /// <summary>Unit direction of travel at q[i], from the points within <paramref name="reach"/> of it on both sides (clamped to [a, b]).</summary>
        public static V Tangent(V[] q, int a, int b, int i, double reach)
        {
            int lo = i, hi = i;
            while (lo > a && (q[i] - q[lo - 1]).Length <= reach)
            {
                lo--;
            }
            while (hi < b && (q[hi + 1] - q[i]).Length <= reach)
            {
                hi++;
            }
            if (lo == hi)
            {
                lo = Math.Max(a, i - 1);
                hi = Math.Min(b, i + 1);
            }
            if (hi - lo < 1)
            {
                return new V(1, 0);
            }
            LineGeo line = FitLine(q, lo, hi);
            return line.Dir;
        }

        // ═══ Cubic Béziers (Schneider, Graphics Gems I) ═══

        /// <summary>
        /// Fits G1-continuous cubics to q[a..b]. <paramref name="t1"/> points from q[a] into the run,
        /// <paramref name="t2"/> from q[b] back into it. Each cubic is 4 points; consecutive cubics share ends.
        /// </summary>
        public static void FitCubics(V[] q, int a, int b, V t1, V t2, double tolerance, List<V[]> output, int depth = 0)
        {
            int n = b - a + 1;
            if (n == 2 || depth > 40)
            {
                double dist = (q[b] - q[a]).Length / 3;
                output.Add(new[] { q[a], q[a] + t1 * dist, q[b] + t2 * dist, q[b] });
                return;
            }
            double tol2 = tolerance * tolerance;
            double[] u = ChordLength(q, a, b);
            V[] bez = Generate(q, a, b, u, t1, t2);
            double err = MaxError(q, a, b, bez, u, out int split);
            if (err < tol2)
            {
                output.Add(bez);
                return;
            }
            if (err < tol2 * 16)
            {
                for (int iter = 0; iter < 12; iter++)
                {
                    Reparameterize(q, a, b, u, bez);
                    bez = Generate(q, a, b, u, t1, t2);
                    err = MaxError(q, a, b, bez, u, out split);
                    if (err < tol2)
                    {
                        output.Add(bez);
                        return;
                    }
                }
            }
            split = Math.Max(a + 1, Math.Min(b - 1, split));
            V center = Tangent(q, a, b, split, 1.6);
            FitCubics(q, a, split, t1, -center, tolerance, output, depth + 1);
            FitCubics(q, split, b, center, t2, tolerance, output, depth + 1);
        }

        private static double[] ChordLength(V[] q, int a, int b)
        {
            int n = b - a + 1;
            var u = new double[n];
            for (int i = 1; i < n; i++)
            {
                u[i] = u[i - 1] + (q[a + i] - q[a + i - 1]).Length;
            }
            double total = u[n - 1];
            for (int i = 1; i < n; i++)
            {
                u[i] = total > 0 ? u[i] / total : (double)i / (n - 1);
            }
            return u;
        }

        private static V[] Generate(V[] q, int a, int b, double[] u, V t1, V t2)
        {
            int n = b - a + 1;
            V p0 = q[a], p3 = q[b];
            double c00 = 0, c01 = 0, c11 = 0, x0 = 0, x1 = 0;
            for (int i = 0; i < n; i++)
            {
                double t = u[i], mt = 1 - t;
                double b0 = mt * mt * mt, b1 = 3 * t * mt * mt, b2 = 3 * t * t * mt, b3 = t * t * t;
                V a1 = t1 * b1, a2 = t2 * b2;
                c00 += a1.Dot(a1);
                c01 += a1.Dot(a2);
                c11 += a2.Dot(a2);
                V tmp = q[a + i] - (p0 * (b0 + b1) + p3 * (b2 + b3));
                x0 += a1.Dot(tmp);
                x1 += a2.Dot(tmp);
            }
            double det = c00 * c11 - c01 * c01;
            double alphaL = Math.Abs(det) > 1e-12 ? (x0 * c11 - x1 * c01) / det : 0;
            double alphaR = Math.Abs(det) > 1e-12 ? (c00 * x1 - c01 * x0) / det : 0;
            double seg = (p3 - p0).Length;
            double eps = 1e-6 * seg;
            if (alphaL < eps || alphaR < eps || alphaL > seg * 2 || alphaR > seg * 2)
            {
                alphaL = alphaR = seg / 3;
            }
            return new[] { p0, p0 + t1 * alphaL, p3 + t2 * alphaR, p3 };
        }

        public static V Point(V[] bez, double t)
        {
            double mt = 1 - t;
            return bez[0] * (mt * mt * mt) + bez[1] * (3 * mt * mt * t) + bez[2] * (3 * mt * t * t) + bez[3] * (t * t * t);
        }

        private static double MaxError(V[] q, int a, int b, V[] bez, double[] u, out int split)
        {
            int n = b - a + 1;
            double max = 0;
            split = a + n / 2;
            for (int i = 1; i < n - 1; i++)
            {
                double d = (Point(bez, u[i]) - q[a + i]).LengthSquared;
                if (d >= max)
                {
                    max = d;
                    split = a + i;
                }
            }
            return max;
        }

        private static void Reparameterize(V[] q, int a, int b, double[] u, V[] bez)
        {
            V[] d1 = { (bez[1] - bez[0]) * 3, (bez[2] - bez[1]) * 3, (bez[3] - bez[2]) * 3 };
            V[] d2 = { (d1[1] - d1[0]) * 2, (d1[2] - d1[1]) * 2 };
            for (int i = 0; i < u.Length; i++)
            {
                double t = u[i], mt = 1 - t;
                V p = Point(bez, t);
                V p1 = d1[0] * (mt * mt) + d1[1] * (2 * mt * t) + d1[2] * (t * t);
                V p2 = d2[0] * mt + d2[1] * t;
                V diff = p - q[a + i];
                double num = diff.Dot(p1);
                double den = p1.Dot(p1) + diff.Dot(p2);
                if (Math.Abs(den) > 1e-12)
                {
                    double nt = t - num / den;
                    u[i] = nt < 0 ? 0 : nt > 1 ? 1 : nt;
                }
            }
        }
    }
}
