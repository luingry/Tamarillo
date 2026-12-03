using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;

namespace Tamarillo.Engines
{
    /// <summary>
    /// Raster → SVG outline tracer for one-colour artwork (logos, drawings, technical parts).
    ///
    /// 1. Marching squares on the coverage field at 50 %, interpolated between pixel centres: anti-aliased
    ///    edges land at their true sub-pixel position, so no pixel stairs ever reach the outline.
    /// 2. Corners are found by multi-scale turning angle (a corner turns the same at two scales, a curve twice as much).
    /// 3. Each stretch between corners is explained by real geometry: straight lines and circular arcs, grown
    ///    greedily, with breakpoints relaxed to where the residuals cross. Lines that fit as exactly horizontal
    ///    or vertical are snapped; arcs of nearly equal radius share one; arcs meet lines and arcs by exact
    ///    tangency (CAD-style fillets); corners are the true intersection of the neighbours, not the rounded
    ///    pixel corner.
    /// 4. Free-form stretches that lines and arcs cannot explain compactly become G1 cubic Béziers.
    /// </summary>
    internal static class VectorTracer
    {
        public sealed class Result
        {
            public string Svg;
            public string PathData;
            public int Contours;
            public int Lines;
            public int Arcs;
            public int Curves;
        }

        private enum Kind
        {
            Line,
            Arc,
        }

        private sealed class Prim
        {
            public Kind Kind;
            public int A, B;
            public LineGeo Line;
            public V C;
            public double R;
            public bool Locked;
            public bool SharedRadius;
            public double Sweep;

            public bool IsLine => Kind == Kind.Line;
        }

        private sealed class Run
        {
            public V[] Q;
            public bool Closed;
            public double Tol, Rms;
            public List<Prim> Prims;
            public List<V[]> Cubics;
            public List<V[]> Fallback;
            public V CornerStart, CornerEnd;
            public double CornerTrim, CornerReach;
            public double BaseTol;
            public V StartPt, EndPt;
            public bool StartSet, EndSet;
            public V[] Source;
            public V[] J;
        }

        private sealed class Outline
        {
            public List<Run> Runs = new List<Run>();
            public bool Closed;
        }

        public static Result Trace(VectorMask mask, CancellationToken token)
        {
            var result = new Result();
            List<V[]> contours = ExtractContours(mask, token);
            // A blurry or upscaled image carries its wobble at the scale of its blur: measure in that unit.
            double soft = Math.Max(1, Math.Min(5, mask.EdgeWidth / 1.2));
            double baseTol = (mask.Aliased ? 0.8 : 0.5) * soft;
            double baseRms = (mask.Aliased ? 0.4 : 0.22) * soft;
            double reach = (mask.Aliased ? 3.0 : 2.0) * soft;

            var outlines = new List<Outline>();
            foreach (V[] contour in contours)
            {
                token.ThrowIfCancellationRequested();
                V[] p = Dedupe(contour);
                if (p.Length < 3)
                {
                    continue;
                }
                double area = Math.Abs(SignedArea(p));
                if (area < 1.0)
                {
                    continue;
                }
                double scale = Math.Min(1, Math.Max(0.5, Math.Sqrt(area) * 0.08));
                outlines.Add(BuildOutline(p, baseTol * scale, baseRms * scale, reach));
            }

            AlignAxes(outlines);
            ShareRadii(outlines);

            var d = new StringBuilder();
            foreach (Outline outline in outlines)
            {
                token.ThrowIfCancellationRequested();
                foreach (Run run in outline.Runs)
                {
                    if (run.Prims != null)
                    {
                        SolveJunctions(run);
                        if (!Faithful(run) && !TryLoose(run))
                        {
                            // The constrained geometry drifted from the pixels: smooth curves are the honest answer.
                            run.Prims = null;
                            run.Cubics = run.Fallback;
                        }
                    }
                }
                SolveCorners(outline, mask);
                Emit(outline, d, result);
                result.Contours++;
            }

            result.PathData = d.ToString().TrimEnd();
            var svg = new StringBuilder();
            svg.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"").Append(mask.Width).Append("\" height=\"").Append(mask.Height)
               .Append("\" viewBox=\"0 0 ").Append(mask.Width).Append(' ').Append(mask.Height).Append("\">\n")
               .Append("<path fill=\"").Append(mask.FillHex).Append("\" fill-rule=\"evenodd\" d=\"").Append(result.PathData).Append("\"/>\n</svg>\n");
            result.Svg = svg.ToString();
            return result;
        }

        // ═══ 1. Contours ═══

        /// <summary>
        /// Oriented marching squares over pixel centres, padded with empty samples so every contour closes.
        /// Saddles are split by the cell-centre average. Each loop keeps the ink on the same side.
        /// </summary>
        private static List<V[]> ExtractContours(VectorMask mask, CancellationToken token)
        {
            int w = mask.Width, h = mask.Height;
            int W = w + 2, H = h + 2;
            byte[] cov = mask.Coverage;
            int vBase = W * H;
            var next = new Dictionary<int, int>();

            int S(int i, int j) => i <= 0 || j <= 0 || i >= W - 1 || j >= H - 1 ? 0 : cov[(j - 1) * w + (i - 1)];

            var types = new int[4];
            var edges = new int[4];
            for (int j = 0; j < H - 1; j++)
            {
                if ((j & 63) == 0)
                {
                    token.ThrowIfCancellationRequested();
                }
                for (int i = 0; i < W - 1; i++)
                {
                    int tl = S(i, j), tr = S(i + 1, j), br = S(i + 1, j + 1), bl = S(i, j + 1);
                    bool a = tl >= 128, b = tr >= 128, c = br >= 128, e = bl >= 128;
                    if (a == b && b == c && c == e)
                    {
                        continue;
                    }
                    // Clockwise walk: T (tl→tr), R (tr→br), B (br→bl), L (bl→tl). +1 leave ink, -1 enter ink.
                    int count = 0;
                    if (a != b) { types[count] = a ? 1 : -1; edges[count++] = j * W + i; }
                    if (b != c) { types[count] = b ? 1 : -1; edges[count++] = vBase + j * W + i + 1; }
                    if (c != e) { types[count] = c ? 1 : -1; edges[count++] = (j + 1) * W + i; }
                    if (e != a) { types[count] = e ? 1 : -1; edges[count++] = vBase + j * W + i; }
                    if (count == 2)
                    {
                        if (types[0] == 1)
                        {
                            next[edges[0]] = edges[1];
                        }
                        else
                        {
                            next[edges[1]] = edges[0];
                        }
                    }
                    else
                    {
                        bool centre = tl + tr + br + bl >= 4 * 128;
                        for (int k = 0; k < 4; k++)
                        {
                            if (types[k] != 1)
                            {
                                continue;
                            }
                            // Ink connected through the centre: a leave pairs with the next enter; else the previous one.
                            int partner = centre ? (k + 1) % 4 : (k + 3) % 4;
                            next[edges[k]] = edges[partner];
                        }
                    }
                }
            }

            V Point(int id)
            {
                bool vertical = id >= vBase;
                int local = vertical ? id - vBase : id;
                int j = local / W, i = local % W;
                if (vertical)
                {
                    double s0 = S(i, j), s1 = S(i, j + 1);
                    double t = (127.5 - s0) / (s1 - s0);
                    return new V(i - 0.5, j + t - 0.5);
                }
                else
                {
                    double s0 = S(i, j), s1 = S(i + 1, j);
                    double t = (127.5 - s0) / (s1 - s0);
                    return new V(i + t - 0.5, j - 0.5);
                }
            }

            var contours = new List<V[]>();
            var starts = next.Keys.ToList();
            var points = new List<V>();
            foreach (int start in starts)
            {
                if (!next.ContainsKey(start))
                {
                    continue;
                }
                points.Clear();
                int id = start;
                while (next.TryGetValue(id, out int to))
                {
                    points.Add(Point(id));
                    next.Remove(id);
                    id = to;
                }
                if (points.Count >= 3)
                {
                    contours.Add(points.ToArray());
                }
            }
            return contours;
        }

        private static V[] Dedupe(V[] p)
        {
            var list = new List<V>(p.Length);
            foreach (V v in p)
            {
                if (list.Count == 0 || (v - list[list.Count - 1]).LengthSquared > 1e-8)
                {
                    list.Add(v);
                }
            }
            while (list.Count > 1 && (list[0] - list[list.Count - 1]).LengthSquared <= 1e-8)
            {
                list.RemoveAt(list.Count - 1);
            }
            return list.ToArray();
        }

        private static double SignedArea(V[] p)
        {
            double a = 0;
            for (int i = 0, j = p.Length - 1; i < p.Length; j = i++)
            {
                a += p[j].Cross(p[i]);
            }
            return a / 2;
        }

        // ═══ 2. Corners and runs ═══

        private static Outline BuildOutline(V[] p, double tol, double rms, double reach)
        {
            int n = p.Length;
            var s = new double[n];
            for (int i = 1; i < n; i++)
            {
                s[i] = s[i - 1] + (p[i] - p[i - 1]).Length;
            }
            double total = s[n - 1] + (p[0] - p[n - 1]).Length;
            List<int> corners = total >= 8 * reach ? FindCorners(p, s, total, reach) : new List<int>();
            MergeTips(p, s, total, corners, reach);

            var outline = new Outline();
            if (corners.Count == 0)
            {
                outline.Closed = true;
                var q = new V[n + 1];
                Array.Copy(p, q, n);
                q[n] = p[0];
                outline.Runs.Add(FitRun(q, true, tol, rms));
                return outline;
            }
            // Anti-aliasing blunts each corner over a distance that grows as the corner sharpens: leave those
            // pixels out of the fit; the corner itself is rebuilt from where its two sides meet.
            var trim = new double[corners.Count];
            var reachOf = new double[corners.Count];
            for (int c = 0; c < corners.Count; c++)
            {
                double at = s[corners[c]];
                V b0 = PointAt(p, s, total, at - 2.5 * reach), b1 = PointAt(p, s, total, at - 0.8 * reach);
                V f0 = PointAt(p, s, total, at + 0.8 * reach), f1 = PointAt(p, s, total, at + 2.5 * reach);
                V u = (b1 - b0).Normalized, v = (f1 - f0).Normalized;
                double turn = Math.Abs(Math.Atan2(u.Cross(v), u.Dot(v)));
                double half = Math.Max(0.1, (Math.PI - turn) / 2);
                trim[c] = Math.Min(4, Math.Max(0.8, 0.75 / Math.Sin(half)));
                reachOf[c] = Math.Min(6, 1.6 * trim[c] + 0.6);
                // Extra trimming only where both sides are straight enough to be extended to a sharp point.
                V uFar = (b0 - PointAt(p, s, total, at - 5 * reach)).Normalized, vFar = (PointAt(p, s, total, at + 5 * reach) - f1).Normalized;
                if (Math.Abs(Math.Atan2(uFar.Cross(u), uFar.Dot(u))) > 0.2 || Math.Abs(Math.Atan2(v.Cross(vFar), v.Dot(vFar))) > 0.2)
                {
                    trim[c] = Math.Min(trim[c], 1.2);
                }
            }
            // Never more than a quarter of either side: on small shapes the angle estimate itself is unreliable.
            for (int c = 0; c < corners.Count; c++)
            {
                int prev = corners[(c - 1 + corners.Count) % corners.Count], cur = corners[c], next = corners[(c + 1) % corners.Count];
                double before = (s[cur] - s[prev] + total) % total, after = (s[next] - s[cur] + total) % total;
                if (corners.Count == 1)
                {
                    before = after = total;
                }
                if (Math.Min(before, after) < 3 * reach)
                {
                    // Too short a side to measure the angle from: assume an ordinary corner.
                    trim[c] = 0.8;
                }
                trim[c] = Math.Min(trim[c], 0.25 * Math.Min(before, after));
            }
            for (int c = 0; c < corners.Count; c++)
            {
                int from = corners[c];
                int to = corners[(c + 1) % corners.Count];
                int len = (to - from + n) % n;
                if (len == 0)
                {
                    len = n;
                }
                double runLength = (s[to] - s[from] + total) % total;
                if (runLength <= 0)
                {
                    runLength = total;
                }
                double t0 = trim[c], t1 = trim[(c + 1) % corners.Count];
                if (t0 + t1 > runLength * 0.6)
                {
                    double k = runLength * 0.6 / (t0 + t1);
                    t0 *= k;
                    t1 *= k;
                }
                var q = new List<V> { PointAt(p, s, total, s[from] + t0) };
                for (int k = 1; k < len; k++)
                {
                    int idx = (from + k) % n;
                    double along = (s[idx] - s[from] + total) % total;
                    if (along > t0 && along < runLength - t1)
                    {
                        q.Add(p[idx]);
                    }
                }
                q.Add(PointAt(p, s, total, s[from] + runLength - t1));
                Run run = FitRun(q.ToArray(), false, tol, rms);
                run.CornerStart = p[from];
                run.CornerEnd = p[to];
                run.CornerTrim = trim[(c + 1) % corners.Count];
                run.CornerReach = reachOf[(c + 1) % corners.Count];
                outline.Runs.Add(run);
            }
            return outline;
        }

        private static List<int> FindCorners(V[] p, double[] s, double total, double reach)
        {
            List<int> coarse = FindCornersAt(p, s, total, reach, 0.45);
            if (coarse.Count == 0 || total < 8 * reach)
            {
                return coarse;
            }
            // A bar thinner than the reach shows its square end as one corner: look again at half the scale and
            // take the pair there instead.
            List<int> fine = FindCornersAt(p, s, total, reach / 2, 1.0);
            var result = new List<int>();
            foreach (int c in coarse)
            {
                var near = fine.Where(f =>
                {
                    double gap = Math.Abs(s[f] - s[c]);
                    return Math.Min(gap, total - gap) <= 1.2 * reach;
                }).ToList();
                if (near.Count >= 2)
                {
                    result.AddRange(near);
                }
                else
                {
                    result.Add(c);
                }
            }
            return result.Distinct().OrderBy(i => i).ToList();
        }

        private static List<int> FindCornersAt(V[] p, double[] s, double total, double reach, double minTurn)
        {
            int n = p.Length;
            V[] f1 = Shifted(p, s, total, reach), b1 = Shifted(p, s, total, total - reach);
            V[] f2 = Shifted(p, s, total, 2 * reach), b2 = Shifted(p, s, total, total - 2 * reach);
            var turn = new double[n];
            var candidates = new List<int>();
            for (int i = 0; i < n; i++)
            {
                double t1 = Turn(b1[i], p[i], f1[i]);
                turn[i] = t1;
                if (t1 < minTurn)
                {
                    continue;
                }
                double t2 = Turn(b2[i], p[i], f2[i]);
                // A corner turns about as much at twice the scale; a curve twice as much. A thin bar's square end turns
                // into a U at the larger scale, which is still two corners, not a curve.
                if (t2 < 1.45 * t1 || (t1 > 1.2 && t2 > 2.5))
                {
                    candidates.Add(i);
                }
            }
            candidates.Sort((x, y) => turn[y].CompareTo(turn[x]));
            var accepted = new List<int>();
            foreach (int c in candidates)
            {
                bool near = false;
                foreach (int a in accepted)
                {
                    double gap = Math.Abs(s[c] - s[a]);
                    if (Math.Min(gap, total - gap) < 0.9 * reach)
                    {
                        near = true;
                        break;
                    }
                }
                if (!near)
                {
                    accepted.Add(c);
                }
            }
            accepted.Sort();
            return accepted;
        }

        /// <summary>
        /// An acute tip is blunted into a short cap with a corner at each end. When the sides around such a pair
        /// meet just beyond the cap, it is one corner (at the cap point nearest that meeting point).
        /// Parallel sides (a hairline's square end) stay two corners.
        /// </summary>
        private static void MergeTips(V[] p, double[] s, double total, List<int> corners, double reach)
        {
            int n = p.Length;
            V At(double arc) => PointAt(p, s, total, arc);
            bool changed = true;
            while (changed && corners.Count >= 2)
            {
                changed = false;
                for (int k = 0; k < corners.Count; k++)
                {
                    int c1 = corners[k], c2 = corners[(k + 1) % corners.Count];
                    double gap = (s[c2] - s[c1] + total) % total;
                    if (gap <= 0 || gap > 1.5 * reach || corners.Count == 2 && total - gap < 4 * reach)
                    {
                        continue;
                    }
                    // Both sides must be long enough to give their direction (small shapes: no guessing).
                    if (corners.Count > 2)
                    {
                        int c0 = corners[(k - 1 + corners.Count) % corners.Count], c3 = corners[(k + 2) % corners.Count];
                        if ((s[c1] - s[c0] + total) % total < 5.5 * reach || (s[c3] - s[c2] + total) % total < 5.5 * reach)
                        {
                            continue;
                        }
                    }
                    V b0 = At(s[c1] - 2.5 * reach), b1 = At(s[c1] - 0.8 * reach);
                    V f0 = At(s[c2] + 0.8 * reach), f1 = At(s[c2] + 2.5 * reach);
                    var la = new LineGeo { P = b1, Dir = (b1 - b0).Normalized };
                    var lb = new LineGeo { P = f0, Dir = (f1 - f0).Normalized };
                    // A tip has straight sides; a curved stroke's square end only looks like one up close.
                    V bFar = (b0 - At(s[c1] - 5 * reach)).Normalized, fFar = (At(s[c2] + 5 * reach) - f1).Normalized;
                    if (Math.Abs(Math.Atan2(bFar.Cross(la.Dir), bFar.Dot(la.Dir))) > 0.2 || Math.Abs(Math.Atan2(lb.Dir.Cross(fFar), lb.Dir.Dot(fFar))) > 0.2)
                    {
                        continue;
                    }
                    double den = la.Dir.Cross(lb.Dir);
                    if (Math.Abs(den) < 0.2)
                    {
                        continue;
                    }
                    double t = (lb.P - la.P).Cross(lb.Dir) / den;
                    V x = la.P + la.Dir * t;
                    // The meeting point must lie ahead on the incoming side and behind on the outgoing one.
                    if (t < 0 || (x - lb.P).Dot(lb.Dir) > 0)
                    {
                        continue;
                    }
                    int best = c1;
                    double bestD = double.MaxValue;
                    for (int i = 0, idx = c1; i <= (c2 - c1 + n) % n; i++, idx = (idx + 1) % n)
                    {
                        double dd = (p[idx] - x).LengthSquared;
                        if (dd < bestD)
                        {
                            bestD = dd;
                            best = idx;
                        }
                    }
                    if (Math.Sqrt(bestD) > 3 * reach)
                    {
                        continue;
                    }
                    int remove = (k + 1) % corners.Count;
                    corners[k] = best;
                    corners.RemoveAt(remove);
                    corners.Sort();
                    changed = true;
                    break;
                }
            }
        }

        private static V PointAt(V[] p, double[] s, double total, double arc)
        {
            int n = p.Length;
            arc %= total;
            if (arc < 0)
            {
                arc += total;
            }
            int lo = 0, hi = n - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (s[mid] <= arc)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            V a = p[lo], b = p[(lo + 1) % n];
            double s1 = lo + 1 < n ? s[lo + 1] : total;
            double t = s1 > s[lo] ? (arc - s[lo]) / (s1 - s[lo]) : 0;
            return a + (b - a) * t;
        }

        private static double Turn(V back, V at, V fwd)
        {
            V a = at - back, b = fwd - at;
            return Math.Abs(Math.Atan2(a.Cross(b), a.Dot(b)));
        }

        /// <summary>For each point, the point <paramref name="d"/> further along the closed outline (0 &lt; d &lt; total).</summary>
        private static V[] Shifted(V[] p, double[] s, double total, double d)
        {
            int n = p.Length;
            var result = new V[n];
            int k = 0;
            double S(int idx) => s[idx % n] + (idx / n) * total;
            for (int i = 0; i < n; i++)
            {
                double target = s[i] + d;
                while (S(k + 1) < target)
                {
                    k++;
                }
                double s0 = S(k), s1 = S(k + 1);
                double t = s1 > s0 ? (target - s0) / (s1 - s0) : 0;
                V a = p[k % n], b = p[(k + 1) % n];
                result[i] = a + (b - a) * t;
            }
            return result;
        }

        // ═══ 3. Lines and arcs ═══

        private static Run FitRun(V[] q, bool closed, double tol, double rms)
        {
            var run = new Run { Closed = closed, Tol = tol, Rms = rms, BaseTol = tol, Source = q };
            V[] qs = q;
            List<Prim> strict = FitPrims(ref qs, closed, tol, rms);
            List<V[]> cubics = Cubics(qs, closed, tol);
            // Lines and arcs only when they explain the stretch compactly; otherwise smooth cubics.
            if (strict.Count <= cubics.Count * 1.25 + 2)
            {
                run.Q = qs;
                run.Prims = strict;
                run.Fallback = cubics;
                return run;
            }
            // An imperfect source (faceted arcs, a wobbly scan) of genuinely simple geometry: a looser fit that
            // needs far fewer pieces than curves would is the geometry the drawing meant.
            V[] ql = q;
            List<Prim> loose = FitPrims(ref ql, closed, tol * 2, rms * 2);
            if (loose.Count * 2 <= cubics.Count && loose.Count < strict.Count)
            {
                run.Q = ql;
                run.Prims = loose;
                run.Tol = tol * 2;
                run.Rms = rms * 2;
                run.Fallback = Cubics(ql, closed, tol);
                return run;
            }
            run.Q = qs;
            run.Cubics = cubics;
            run.Fallback = cubics;
            return run;
        }

        /// <summary>Second chance for a run whose strict lines and arcs failed the fidelity check: the looser fit, if it stays compact and faithful.</summary>
        private static bool TryLoose(Run run)
        {
            if (run.Tol > run.BaseTol)
            {
                return false;
            }
            V[] q = run.Source;
            List<Prim> loose = FitPrims(ref q, run.Closed, run.BaseTol * 2, run.Rms * 2);
            if (loose.Count * 3 > run.Fallback.Count)
            {
                return false;
            }
            var saved = new { run.Q, run.Prims, run.J, run.Tol, run.Rms, run.Fallback };
            run.Q = q;
            run.Prims = loose;
            run.Tol = run.BaseTol * 2;
            run.Rms = saved.Rms * 2;
            run.Fallback = Cubics(q, run.Closed, run.BaseTol);
            V start = saved.J[0], end = saved.J[saved.J.Length - 1];
            SolveJunctions(run);
            if (!run.Closed)
            {
                run.J[0] = start;
                run.J[run.J.Length - 1] = end;
            }
            if (Faithful(run))
            {
                return true;
            }
            run.Q = saved.Q;
            run.Prims = saved.Prims;
            run.J = saved.J;
            run.Tol = saved.Tol;
            run.Rms = saved.Rms;
            run.Fallback = saved.Fallback;
            return false;
        }

        private static List<V[]> Cubics(V[] q, bool closed, double tol)
        {
            var cubics = new List<V[]>();
            int last = q.Length - 1;
            V t1, t2;
            if (closed)
            {
                t1 = ClosedTangent(q);
                t2 = -t1;
            }
            else
            {
                t1 = VectorFit.Tangent(q, 0, last, 0, 2.0);
                t2 = -VectorFit.Tangent(q, 0, last, last, 2.0);
            }
            VectorFit.FitCubics(q, 0, last, t1, t2, tol, cubics);
            return cubics;
        }

        /// <summary>Lines and arcs for a run; a closed run's points may be rotated (<paramref name="q"/> is updated).</summary>
        private static List<Prim> FitPrims(ref V[] q, bool closed, double tol, double rms)
        {
            List<Prim> prims = Greedy(q, tol, rms);
            if (closed && prims.Count > 1)
            {
                // Start the loop at a real breakpoint so no primitive is cut by the arbitrary start.
                q = Rotate(q, prims[0].B);
                prims = Greedy(q, tol, rms);
            }
            Merge(q, prims, tol, rms);
            for (int iter = 0; iter < 3; iter++)
            {
                Relax(q, prims);
                Refit(q, prims);
            }
            if (closed && prims.Count > 1)
            {
                // Relax the wrap-around breakpoint too: make it internal by rotating to the first junction.
                int shift = prims[0].B;
                q = Rotate(q, shift);
                int n = q.Length - 1;
                var rotated = new List<Prim>();
                for (int k = 1; k < prims.Count; k++)
                {
                    Prim pr = prims[k];
                    pr.A -= shift;
                    pr.B -= shift;
                    rotated.Add(pr);
                }
                Prim first = prims[0];
                first.A = n - shift;
                first.B = n;
                rotated.Add(first);
                prims = rotated;
                Merge(q, prims, tol, rms);
                for (int iter = 0; iter < 2; iter++)
                {
                    Relax(q, prims);
                    Refit(q, prims);
                }
            }
            Absorb(q, prims, tol, rms, !closed);
            Straighten(q, prims, tol);
            foreach (Prim pr in prims)
            {
                if (pr.IsLine)
                {
                    SnapAxis(q, pr, tol, rms);
                }
                else
                {
                    pr.Sweep = VectorFit.Sweep(pr.C, q, pr.A, pr.B);
                }
            }
            return prims;
        }

        private static V ClosedTangent(V[] q)
        {
            int n = q.Length - 1;
            var window = new List<V>();
            for (int k = Math.Min(6, n / 3); k >= 1; k--)
            {
                window.Add(q[n - k]);
            }
            int centre = window.Count;
            for (int k = 0; k <= Math.Min(6, n / 3); k++)
            {
                window.Add(q[k]);
            }
            V[] arr = window.ToArray();
            return VectorFit.Tangent(arr, 0, arr.Length - 1, centre, 1.6);
        }

        private static V[] Rotate(V[] closed, int start)
        {
            int n = closed.Length - 1;
            var q = new V[n + 1];
            for (int k = 0; k < n; k++)
            {
                q[k] = closed[(start + k) % n];
            }
            q[n] = q[0];
            return q;
        }

        private static List<Prim> Greedy(V[] q, double tol, double rms)
        {
            var prims = new List<Prim>();
            int last = q.Length - 1;
            int a = 0;
            while (a < last)
            {
                int bl = Longest(a, last, 1, (x, y) => LineFits(q, x, y, tol, rms));
                int ba = Longest(a, last, 4, (x, y) => ArcFits(q, x, y, tol, rms, out _, out _));
                double ll = Arc(q, a, bl), la = ba > 0 ? Arc(q, a, ba) : 0;
                if (ba > 0 && la > ll * 1.25 && ArcFits(q, a, ba, tol, rms, out V c, out double r))
                {
                    prims.Add(new Prim { Kind = Kind.Arc, A = a, B = ba, C = c, R = r });
                    a = ba;
                }
                else
                {
                    prims.Add(new Prim { Kind = Kind.Line, A = a, B = bl, Line = VectorFit.FitLine(q, a, bl) });
                    a = bl;
                }
            }
            return prims;
        }

        private static double Arc(V[] q, int a, int b)
        {
            double len = 0;
            for (int i = a; i < b; i++)
            {
                len += (q[i + 1] - q[i]).Length;
            }
            return len;
        }

        /// <summary>Largest b in [a+min, last] with fits(a, b), by doubling then bisection; a+1 when even the minimum fails for lines, -1 otherwise.</summary>
        private static int Longest(int a, int last, int min, Func<int, int, bool> fits)
        {
            int lo = a + min;
            if (lo > last)
            {
                return min == 1 ? last : -1;
            }
            if (!fits(a, lo))
            {
                return min == 1 ? a + 1 : -1;
            }
            int step = Math.Max(2, min);
            int hi;
            while (true)
            {
                int nb = Math.Min(last, lo + step);
                if (nb == lo)
                {
                    return lo;
                }
                if (fits(a, nb))
                {
                    lo = nb;
                    step *= 2;
                }
                else
                {
                    hi = nb;
                    break;
                }
            }
            while (hi - lo > 1)
            {
                int mid = (lo + hi) / 2;
                if (fits(a, mid))
                {
                    lo = mid;
                }
                else
                {
                    hi = mid;
                }
            }
            return lo;
        }

        private static bool LineFits(V[] q, int a, int b, double tol, double rms)
        {
            if (b - a < 2)
            {
                return true;
            }
            LineGeo line = VectorFit.FitLine(q, a, b);
            return VectorFit.LineError(line, q, a, b).Within(tol, rms);
        }

        private static bool ArcFits(V[] q, int a, int b, double tol, double rms, out V c, out double r)
        {
            if (!VectorFit.FitCircle(q, a, b, out c, out r) || r < 0.6)
            {
                return false;
            }
            if (!VectorFit.CircleError(c, r, q, a, b).Within(tol, rms))
            {
                return false;
            }
            double sweep = Math.Abs(VectorFit.Sweep(c, q, a, b));
            return sweep < 2 * Math.PI + 0.2;
        }

        private static void Merge(V[] q, List<Prim> prims, double tol, double rms)
        {
            for (int k = 0; k + 1 < prims.Count; )
            {
                Prim p = prims[k], n = prims[k + 1];
                if (p.Kind == n.Kind)
                {
                    if (p.IsLine && LineFits(q, p.A, n.B, tol, rms))
                    {
                        p.B = n.B;
                        p.Line = VectorFit.FitLine(q, p.A, p.B);
                        prims.RemoveAt(k + 1);
                        continue;
                    }
                    if (!p.IsLine && ArcFits(q, p.A, n.B, tol, rms, out V c, out double r))
                    {
                        p.B = n.B;
                        p.C = c;
                        p.R = r;
                        prims.RemoveAt(k + 1);
                        continue;
                    }
                }
                k++;
            }
        }

        /// <summary>
        /// Drops slivers (a primitive a couple of pixels long between two others) when the neighbours, refitted over
        /// its points, still fit: they are breakpoint noise, not geometry.
        /// </summary>
        private static void Absorb(V[] q, List<Prim> prims, double tol, double rms, bool open)
        {
            for (int k = 0; k < prims.Count && prims.Count > 1; k++)
            {
                Prim s = prims[k];
                if (Arc(q, s.A, s.B) > 3.0)
                {
                    continue;
                }
                Prim p = k > 0 ? prims[k - 1] : null, n = k + 1 < prims.Count ? prims[k + 1] : null;
                if (p == null && n == null)
                {
                    continue;
                }
                var saved = prims.Select(x => new Prim { Kind = x.Kind, A = x.A, B = x.B, Line = x.Line, C = x.C, R = x.R }).ToList();
                if (p != null && n != null)
                {
                    int mid = (s.A + s.B) / 2;
                    p.B = mid;
                    n.A = mid;
                }
                else if (p != null)
                {
                    p.B = s.B;
                }
                else
                {
                    n.A = s.A;
                }
                prims.RemoveAt(k);
                Merge(q, prims, tol, rms);
                for (int iter = 0; iter < 2; iter++)
                {
                    Relax(q, prims);
                    Refit(q, prims);
                }
                bool ok = prims.All(x => Fits(q, x, tol * 1.2, rms * 1.2, open));
                if (ok)
                {
                    k = -1; // indices shifted: start over (slivers are few)
                    continue;
                }
                prims.Clear();
                prims.AddRange(saved);
            }
        }

        /// <summary>Fit check; in an open run the blunted pixels next to the corners at its ends are left out.</summary>
        private static bool Fits(V[] q, Prim p, double tol, double rms, bool open)
        {
            int a = p.A, b = p.B, last = q.Length - 1;
            if (open)
            {
                while (a < b - 2 && (q[a] - q[0]).Length < 1.0 && a < last)
                {
                    a++;
                }
                while (b > a + 2 && (q[b] - q[last]).Length < 1.0)
                {
                    b--;
                }
            }
            return p.IsLine ? VectorFit.LineError(p.Line, q, a, b).Within(tol, rms) : VectorFit.CircleError(p.C, p.R, q, a, b).Within(tol, rms);
        }

        /// <summary>An arc that bulges less than a fraction of the tolerance over its length is a straight line.</summary>
        private static void Straighten(V[] q, List<Prim> prims, double tol)
        {
            foreach (Prim p in prims)
            {
                if (p.IsLine)
                {
                    continue;
                }
                double chord = (q[p.B] - q[p.A]).Length;
                double sagitta = chord * chord / (8 * p.R);
                if (sagitta < 0.15 * tol && chord > 0)
                {
                    p.Kind = Kind.Line;
                    p.Line = VectorFit.FitLine(q, p.A, p.B);
                }
            }
            for (int k = 0; k + 1 < prims.Count; )
            {
                Prim a = prims[k], b = prims[k + 1];
                if (a.IsLine && b.IsLine && LineFits(q, a.A, b.B, tol, tol))
                {
                    a.B = b.B;
                    a.Line = VectorFit.FitLine(q, a.A, a.B);
                    prims.RemoveAt(k + 1);
                    continue;
                }
                k++;
            }
        }

        private static double Residual(Prim p, V v) => p.IsLine ? Math.Abs(p.Line.Distance(v)) : Math.Abs((v - p.C).Length - p.R);

        /// <summary>Moves every internal breakpoint to where the two neighbours' squared residuals balance best.</summary>
        private static void Relax(V[] q, List<Prim> prims)
        {
            for (int k = 0; k + 1 < prims.Count; k++)
            {
                Prim p = prims[k], n = prims[k + 1];
                int from = p.A + (p.IsLine ? 2 : 4);
                int to = n.B - (n.IsLine ? 2 : 4);
                if (from > to)
                {
                    continue;
                }
                // cost(j) = Σ_{p.A..j} rp² + Σ_{j..n.B} rn²
                int len = n.B - p.A + 1;
                var cp = new double[len + 1];
                var cn = new double[len + 1];
                for (int i = 0; i < len; i++)
                {
                    double rp = Residual(p, q[p.A + i]);
                    double rn = Residual(n, q[p.A + i]);
                    cp[i + 1] = cp[i] + rp * rp;
                    cn[i + 1] = cn[i] + rn * rn;
                }
                int best = p.B;
                double bestCost = double.MaxValue;
                for (int j = from; j <= to; j++)
                {
                    int jj = j - p.A;
                    double cost = cp[jj + 1] + (cn[len] - cn[jj]);
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        best = j;
                    }
                }
                p.B = best;
                n.A = best;
            }
        }

        private static void Refit(V[] q, List<Prim> prims)
        {
            foreach (Prim p in prims)
            {
                // Leave out the breakpoint itself: it belongs to both neighbours.
                int a = p.A, b = p.B;
                if (p.IsLine)
                {
                    if (b - a >= 4)
                    {
                        a++;
                        b--;
                    }
                    p.Line = VectorFit.FitLine(q, a, b);
                    if (p.Line.Dir.Dot(q[p.B] - q[p.A]) < 0)
                    {
                        p.Line.Dir = -p.Line.Dir;
                    }
                }
                else
                {
                    if (b - a >= 6)
                    {
                        a++;
                        b--;
                    }
                    if (VectorFit.FitCircle(q, a, b, out V c, out double r))
                    {
                        p.C = c;
                        p.R = r;
                    }
                }
            }
        }

        private static void SnapAxis(V[] q, Prim p, double tol, double rms)
        {
            const double limit = 0.035; // ≈ 2°
            V dir = p.Line.Dir;
            bool horizontal = Math.Abs(dir.Y) < limit, vertical = Math.Abs(dir.X) < limit;
            if (!horizontal && !vertical)
            {
                return;
            }
            double mx = 0, my = 0;
            int a = p.A, b = p.B;
            if (b - a >= 4)
            {
                a++;
                b--;
            }
            for (int i = a; i <= b; i++)
            {
                mx += q[i].X;
                my += q[i].Y;
            }
            mx /= b - a + 1;
            my /= b - a + 1;
            var snapped = new LineGeo
            {
                P = new V(mx, my),
                Dir = horizontal ? new V(Math.Sign(dir.X), 0) : new V(0, Math.Sign(dir.Y)),
            };
            if (VectorFit.LineError(snapped, q, a, b).Within(tol, rms))
            {
                p.Line = snapped;
            }
        }

        /// <summary>
        /// Horizontal and vertical lines a fraction of a pixel apart (the two halves of an edge broken by a notch,
        /// mirrored features) share one coordinate when every one of them still fits its pixels.
        /// </summary>
        private static void AlignAxes(List<Outline> outlines)
        {
            foreach (bool horizontal in new[] { true, false })
            {
                var lines = new List<KeyValuePair<Prim, Run>>();
                foreach (Outline o in outlines)
                {
                    foreach (Run run in o.Runs)
                    {
                        if (run.Prims == null)
                        {
                            continue;
                        }
                        foreach (Prim p in run.Prims)
                        {
                            if (p.IsLine && (horizontal ? p.Line.Dir.Y == 0 : p.Line.Dir.X == 0))
                            {
                                lines.Add(new KeyValuePair<Prim, Run>(p, run));
                            }
                        }
                    }
                }
                double Key(Prim p) => horizontal ? p.Line.P.Y : p.Line.P.X;
                lines.Sort((x, y) => Key(x.Key).CompareTo(Key(y.Key)));
                int start = 0;
                while (start < lines.Count)
                {
                    int end = start;
                    while (end + 1 < lines.Count && Key(lines[end + 1].Key) - Key(lines[start].Key) <= 0.4)
                    {
                        end++;
                    }
                    if (end > start)
                    {
                        double sum = 0, weight = 0;
                        for (int k = start; k <= end; k++)
                        {
                            double len = Arc(lines[k].Value.Q, lines[k].Key.A, lines[k].Key.B);
                            sum += Key(lines[k].Key) * len;
                            weight += len;
                        }
                        double shared = sum / weight;
                        bool all = true;
                        for (int k = start; k <= end && all; k++)
                        {
                            Prim p = lines[k].Key;
                            Run run = lines[k].Value;
                            LineGeo moved = p.Line;
                            moved.P = horizontal ? new V(moved.P.X, shared) : new V(shared, moved.P.Y);
                            all = VectorFit.LineError(moved, run.Q, p.A, p.B).Within(run.Tol, run.Rms);
                        }
                        if (all)
                        {
                            for (int k = start; k <= end; k++)
                            {
                                Prim p = lines[k].Key;
                                p.Line.P = horizontal ? new V(p.Line.P.X, shared) : new V(shared, p.Line.P.Y);
                            }
                        }
                    }
                    start = end + 1;
                }
            }
        }

        /// <summary>Arcs whose radii are within a few percent of each other get one shared radius when they still fit.</summary>
        private static void ShareRadii(List<Outline> outlines)
        {
            var arcs = new List<KeyValuePair<Prim, Run>>();
            foreach (Outline o in outlines)
            {
                foreach (Run run in o.Runs)
                {
                    if (run.Prims == null)
                    {
                        continue;
                    }
                    foreach (Prim p in run.Prims)
                    {
                        if (!p.IsLine && Math.Abs(p.Sweep) >= 0.35)
                        {
                            arcs.Add(new KeyValuePair<Prim, Run>(p, run));
                        }
                    }
                }
            }
            arcs.Sort((x, y) => x.Key.R.CompareTo(y.Key.R));
            int start = 0;
            while (start < arcs.Count)
            {
                double rMin = arcs[start].Key.R;
                int end = start;
                while (end + 1 < arcs.Count && arcs[end + 1].Key.R - rMin <= Math.Max(0.35, 0.04 * rMin))
                {
                    end++;
                }
                if (end > start)
                {
                    double sum = 0, weight = 0;
                    for (int k = start; k <= end; k++)
                    {
                        double len = Math.Abs(arcs[k].Key.Sweep) * arcs[k].Key.R;
                        sum += arcs[k].Key.R * len;
                        weight += len;
                    }
                    double shared = sum / weight;
                    for (int k = start; k <= end; k++)
                    {
                        Prim p = arcs[k].Key;
                        Run run = arcs[k].Value;
                        V c = VectorFit.FitCenter(run.Q, p.A, p.B, p.C, shared);
                        if (VectorFit.CircleError(c, shared, run.Q, p.A, p.B).Within(run.Tol, run.Rms))
                        {
                            p.C = c;
                            p.R = shared;
                            p.SharedRadius = true;
                        }
                    }
                }
                start = end + 1;
            }
        }

        // ═══ Junctions ═══

        private static void SolveJunctions(Run run)
        {
            List<Prim> prims = run.Prims;
            int k = prims.Count;
            run.J = new V[k + 1];
            var done = new bool[k + 1];
            V[] q = run.Q;
            double tol = run.Tol * 1.5, rms = run.Rms * 1.5;

            if (k == 1)
            {
                Prim only = prims[0];
                if (run.Closed && !only.IsLine)
                {
                    run.J[0] = run.J[1] = only.C + (q[0] - only.C).Normalized * only.R;
                }
                else
                {
                    run.J[0] = q[0];
                    run.J[1] = q[q.Length - 1];
                }
                return;
            }

            bool Has(int j) => run.Closed ? true : j >= 1 && j <= k - 1;
            Prim Before(int j) => prims[(j - 1 + k) % k];
            Prim After(int j) => prims[j % k];
            void Set(int j, V v)
            {
                int idx = run.Closed ? j % k : j;
                run.J[idx] = v;
                done[idx] = true;
                if (run.Closed && idx == 0)
                {
                    run.J[k] = v;
                    done[k] = true;
                }
            }
            bool IsDone(int j) => done[run.Closed ? j % k : j];

            // Fillets: an arc between two lines becomes exactly tangent to both.
            for (int i = 0; i < k; i++)
            {
                Prim arc = prims[i];
                if (arc.IsLine || !Has(i) || !Has(i + 1))
                {
                    continue;
                }
                Prim l1 = Before(i), l2 = After(i + 1);
                if (!l1.IsLine || !l2.IsLine || l1 == l2)
                {
                    continue;
                }
                if (TryFillet(q, l1.Line, arc, l2.Line, tol, rms))
                {
                    arc.Locked = true;
                    Set(i, l1.Line.Foot(arc.C));
                    Set(i + 1, l2.Line.Foot(arc.C));
                }
            }

            int first = run.Closed ? 0 : 1, lastJ = run.Closed ? k - 1 : k - 1;

            // Line ↔ arc: slide the arc's centre along the line's normal until it is tangent.
            for (int j = first; j <= lastJ; j++)
            {
                if (IsDone(j))
                {
                    continue;
                }
                Prim p = Before(j), n = After(j);
                if (p.IsLine == n.IsLine)
                {
                    continue;
                }
                Prim line = p.IsLine ? p : n, arc = p.IsLine ? n : p;
                V nrm = line.Line.Normal;
                double dist = (arc.C - line.Line.P).Dot(nrm);
                if (dist < 0)
                {
                    nrm = -nrm;
                    dist = -dist;
                }
                if (!arc.Locked)
                {
                    V c = arc.C + nrm * (arc.R - dist);
                    double r = arc.R;
                    VectorFit.FitTangentCircle(q, arc.A, arc.B, line.Line, nrm, ref c, ref r, arc.SharedRadius);
                    if (VectorFit.CircleError(c, r, q, arc.A, arc.B).Within(tol, rms))
                    {
                        arc.C = c;
                        arc.R = r;
                        arc.Locked = true;
                        Set(j, line.Line.Foot(c));
                    }
                }
                else if (Math.Abs(dist - arc.R) < 0.02)
                {
                    Set(j, line.Line.Foot(arc.C));
                }
            }

            // Arc ↔ arc: move the free one along the line of centres until the circles touch.
            for (int j = first; j <= lastJ; j++)
            {
                if (IsDone(j))
                {
                    continue;
                }
                Prim p = Before(j), n = After(j);
                if (p.IsLine || n.IsLine)
                {
                    continue;
                }
                Prim fixedArc = n.Locked && !p.Locked ? n : p;
                Prim free = fixedArc == p ? n : p;
                V u = (free.C - fixedArc.C);
                double d = u.Length;
                if (d < 1e-9)
                {
                    continue;
                }
                u = u * (1 / d);
                double ext = fixedArc.R + free.R, inr = Math.Abs(fixedArc.R - free.R);
                bool external = Math.Abs(d - ext) <= Math.Abs(d - inr);
                double target = external ? ext : inr;
                if (target < 1e-6)
                {
                    continue;
                }
                if (!free.Locked)
                {
                    V c = fixedArc.C + u * target;
                    if (!VectorFit.CircleError(c, free.R, q, free.A, free.B).Within(tol, rms))
                    {
                        continue;
                    }
                    free.C = c;
                    free.Locked = true;
                    fixedArc.Locked = true;
                }
                else if (Math.Abs(d - target) > 0.02)
                {
                    continue;
                }
                V touch = external || fixedArc.R > free.R ? fixedArc.C + u * fixedArc.R : fixedArc.C - u * fixedArc.R;
                Set(j, touch);
            }

            // Everything else: the nearest true intersection, or the breakpoint on the line.
            for (int j = first; j <= lastJ; j++)
            {
                if (IsDone(j))
                {
                    continue;
                }
                Prim p = Before(j), n = After(j);
                Set(j, Meet(p, n, q[n.A], 2 * run.Tol));
            }
            if (!run.Closed)
            {
                run.J[0] = q[0];
                run.J[k] = q[q.Length - 1];
            }
        }

        /// <summary>
        /// Checks the segments as they will be written (SVG arcs re-derive their centre from the end points) against
        /// every outline point of the run, except the blunted few pixels next to a corner.
        /// </summary>
        private static bool Faithful(Run run)
        {
            V[] q = run.Q;
            double limit = run.Tol * 1.5 + 0.05;
            double skip = 0;
            double total = Arc(q, 0, q.Length - 1);
            var s = new double[q.Length];
            for (int i = 1; i < q.Length; i++)
            {
                s[i] = s[i - 1] + (q[i] - q[i - 1]).Length;
            }
            int count = run.Prims.Count;
            var centers = new V[count];
            var radii = new double[count];
            var starts = new double[count];
            var spans = new double[count];
            for (int k = 0; k < count; k++)
            {
                Prim p = run.Prims[k];
                if (!p.IsLine)
                {
                    ArcCenter(run.J[k], run.J[k + 1], p.R, p.Sweep >= 0, p, out centers[k], out radii[k], out starts[k], out spans[k]);
                    // The drawn arc must turn about as far as the pixels do (a slipped end point flips it the long way round).
                    // (It may turn somewhat further: the neighbouring lines own the ends of a fillet's pixels.)
                    if (spans[k] > Math.Abs(p.Sweep) * 1.25 + 1.2)
                    {
                        return false;
                    }
                }
            }

            double Dist(int k, V v)
            {
                Prim p = run.Prims[k];
                V from = run.J[k], to = run.J[k + 1];
                if (p.IsLine)
                {
                    return SegmentDistance(v, from, to);
                }
                V d = v - centers[k];
                double ang = Math.Atan2(d.Y, d.X) - starts[k];
                if (p.Sweep < 0)
                {
                    ang = -ang;
                }
                while (ang < 0)
                {
                    ang += 2 * Math.PI;
                }
                while (ang >= 2 * Math.PI)
                {
                    ang -= 2 * Math.PI;
                }
                return ang <= spans[k] || spans[k] >= 2 * Math.PI - 1e-3 ? Math.Abs(d.Length - radii[k]) : Math.Min((v - from).Length, (v - to).Length);
            }

            for (int k = 0; k < count; k++)
            {
                Prim p = run.Prims[k];
                for (int i = p.A; i <= p.B; i++)
                {
                    if (s[i] < skip || total - s[i] < skip)
                    {
                        continue;
                    }
                    // A breakpoint sits near, not exactly at, the junction: the neighbours may own the point.
                    double dist = Dist(k, q[i]);
                    if (dist > limit && (k > 0 || run.Closed))
                    {
                        dist = Math.Min(dist, Dist((k - 1 + count) % count, q[i]));
                    }
                    if (dist > limit && (k + 1 < count || run.Closed))
                    {
                        dist = Math.Min(dist, Dist((k + 1) % count, q[i]));
                    }
                    if (dist > limit)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static double SegmentDistance(V p, V a, V b)
        {
            V ab = b - a;
            double l2 = ab.LengthSquared;
            double t = l2 > 0 ? Math.Max(0, Math.Min(1, (p - a).Dot(ab) / l2)) : 0;
            return (p - (a + ab * t)).Length;
        }

        /// <summary>The circle an SVG arc command actually draws (SVG 1.1 F.6.5), with its start angle and swept span.</summary>
        private static bool ArcCenter(V from, V to, double radius, bool clockwise, Prim p, out V c, out double r, out double a0, out double span)
        {
            c = p.C;
            r = radius;
            double d0 = Math.Atan2(from.Y - p.C.Y, from.X - p.C.X), d1 = Math.Atan2(to.Y - p.C.Y, to.X - p.C.X);
            double delta = clockwise ? d1 - d0 : d0 - d1;
            while (delta < 0)
            {
                delta += 2 * Math.PI;
            }
            bool full = Math.Abs(p.Sweep) > Math.PI && (delta < 0.02 || delta > 2 * Math.PI - 0.02);
            if (full)
            {
                a0 = d0;
                span = 2 * Math.PI;
                return true;
            }
            bool large = delta > Math.PI;
            V half = (from - to) * 0.5;
            double h2 = half.LengthSquared;
            if (h2 < 1e-12)
            {
                a0 = d0;
                span = 0;
                return true;
            }
            if (h2 > r * r)
            {
                r = Math.Sqrt(h2);
            }
            double coef = Math.Sqrt(Math.Max(0, (r * r - h2) / h2));
            if (large == clockwise)
            {
                coef = -coef;
            }
            // SVG: c' = ±coef (y1', -x1') in its own frame, where x1' = (from - to)/2 and the y axis points down.
            V cPrime = new V(coef * half.Y, -coef * half.X);
            c = cPrime + (from + to) * 0.5;
            double s0 = Math.Atan2(from.Y - c.Y, from.X - c.X), s1 = Math.Atan2(to.Y - c.Y, to.X - c.X);
            span = clockwise ? s1 - s0 : s0 - s1;
            while (span < 0)
            {
                span += 2 * Math.PI;
            }
            a0 = s0;
            return true;
        }

        private static bool TryFillet(V[] q, LineGeo l1, Prim arc, LineGeo l2, double tol, double rms)
        {
            V n1 = l1.Normal, n2 = l2.Normal;
            if ((arc.C - l1.P).Dot(n1) < 0)
            {
                n1 = -n1;
            }
            if ((arc.C - l2.P).Dot(n2) < 0)
            {
                n2 = -n2;
            }
            double det = n1.X * n2.Y - n1.Y * n2.X;
            if (Math.Abs(det) < 0.05)
            {
                // Parallel sides (a slot end): the radius is half the gap; the centre stays where the data put it.
                if (n1.Dot(n2) > -0.9)
                {
                    return false;
                }
                double gap = (l2.P - l1.P).Dot(n1);
                if (gap <= 0)
                {
                    return false;
                }
                double r = gap / 2;
                V c = arc.C + n1 * (l1.P.Dot(n1) + r - arc.C.Dot(n1));
                VectorFit.FitTangentCircle(q, arc.A, arc.B, l1, n1, ref c, ref r, fixedRadius: true);
                if (!VectorFit.CircleError(c, r, q, arc.A, arc.B).Within(tol, rms))
                {
                    return false;
                }
                arc.C = c;
                arc.R = r;
                return true;
            }

            V CenterFor(double r)
            {
                double b1 = l1.P.Dot(n1) + r, b2 = l2.P.Dot(n2) + r;
                return new V((b1 * n2.Y - n1.Y * b2) / det, (n1.X * b2 - b1 * n2.X) / det);
            }
            double Cost(double r) => VectorFit.CircleError(CenterFor(r), r, q, arc.A, arc.B).Rms;

            double radius = arc.R;
            if (!arc.SharedRadius || !VectorFit.CircleError(CenterFor(radius), radius, q, arc.A, arc.B).Within(tol, rms))
            {
                // One free parameter left: golden-section search on the radius.
                double lo = arc.R * 0.6, hi = arc.R * 1.6;
                const double g = 0.6180339887498949;
                double x1 = hi - g * (hi - lo), x2 = lo + g * (hi - lo);
                double f1 = Cost(x1), f2 = Cost(x2);
                for (int it = 0; it < 40; it++)
                {
                    if (f1 < f2)
                    {
                        hi = x2;
                        x2 = x1;
                        f2 = f1;
                        x1 = hi - g * (hi - lo);
                        f1 = Cost(x1);
                    }
                    else
                    {
                        lo = x1;
                        x1 = x2;
                        f1 = f2;
                        x2 = lo + g * (hi - lo);
                        f2 = Cost(x2);
                    }
                }
                radius = (lo + hi) / 2;
            }
            V centre = CenterFor(radius);
            if (!VectorFit.CircleError(centre, radius, q, arc.A, arc.B).Within(tol, rms))
            {
                return false;
            }
            arc.C = centre;
            arc.R = radius;
            return true;
        }

        /// <summary>Where two neighbouring primitives meet: their intersection nearest <paramref name="near"/> (within <paramref name="reach"/>), else a sensible projection.</summary>
        private static V Meet(Prim p, Prim n, V near, double reach)
        {
            var candidates = new List<V>();
            if (p.IsLine && n.IsLine)
            {
                if (LineLine(p.Line, n.Line, out V x))
                {
                    candidates.Add(x);
                }
            }
            else if (p.IsLine || n.IsLine)
            {
                Prim line = p.IsLine ? p : n, arc = p.IsLine ? n : p;
                LineCircle(line.Line, arc.C, arc.R, candidates);
            }
            else
            {
                CircleCircle(p.C, p.R, n.C, n.R, candidates);
            }
            V best = near;
            double bestDist = reach;
            bool found = false;
            foreach (V c in candidates)
            {
                double dist = (c - near).Length;
                if (dist <= bestDist)
                {
                    bestDist = dist;
                    best = c;
                    found = true;
                }
            }
            if (found)
            {
                return best;
            }
            if (p.IsLine)
            {
                return p.Line.Foot(near);
            }
            if (n.IsLine)
            {
                return n.Line.Foot(near);
            }
            return p.C + (near - p.C).Normalized * p.R;
        }

        private static bool LineLine(LineGeo a, LineGeo b, out V x)
        {
            double den = a.Dir.Cross(b.Dir);
            if (Math.Abs(den) < 1e-9)
            {
                x = default(V);
                return false;
            }
            double t = (b.P - a.P).Cross(b.Dir) / den;
            x = a.P + a.Dir * t;
            return true;
        }

        private static void LineCircle(LineGeo l, V c, double r, List<V> output)
        {
            V f = l.Foot(c);
            double h2 = r * r - (f - c).LengthSquared;
            if (h2 < 0)
            {
                if (h2 > -0.25 * r)
                {
                    output.Add(f);
                }
                return;
            }
            double h = Math.Sqrt(h2);
            output.Add(f + l.Dir * h);
            output.Add(f - l.Dir * h);
        }

        private static void CircleCircle(V c1, double r1, V c2, double r2, List<V> output)
        {
            V d = c2 - c1;
            double dist = d.Length;
            if (dist < 1e-9)
            {
                return;
            }
            double a = (r1 * r1 - r2 * r2 + dist * dist) / (2 * dist);
            double h2 = r1 * r1 - a * a;
            V u = d * (1 / dist);
            V m = c1 + u * a;
            if (h2 < 0)
            {
                output.Add(m);
                return;
            }
            double h = Math.Sqrt(h2);
            output.Add(m + u.Perp * h);
            output.Add(m - u.Perp * h);
        }

        // ═══ Corners ═══

        private static void SolveCorners(Outline outline, VectorMask mask)
        {
            if (outline.Closed)
            {
                return;
            }
            int count = outline.Runs.Count;
            for (int r = 0; r < count; r++)
            {
                Run a = outline.Runs[r], b = outline.Runs[(r + 1) % count];
                V near = a.CornerEnd;
                // The sides meet within the blunted stretch (which grows as the corner sharpens), never further.
                double reach = Math.Max(Math.Min(5, 1.6 * a.CornerTrim + 0.6), a.CornerReach);
                Prim pa = a.Prims != null ? a.Prims[a.Prims.Count - 1] : EndLine(a.Cubics[a.Cubics.Count - 1], end: true);
                Prim pb = b.Prims != null ? b.Prims[0] : EndLine(b.Cubics[0], end: false);
                // A side only a few pixels long has no trustworthy direction: put the corner on the other side instead.
                bool shortA = Arc(a.Q, 0, a.Q.Length - 1) < 3, shortB = Arc(b.Q, 0, b.Q.Length - 1) < 3;
                V corner;
                if (shortA && shortB)
                {
                    corner = near;
                }
                else if (shortA || shortB)
                {
                    Prim other = shortA ? pb : pa;
                    corner = other.IsLine ? other.Line.Foot(near) : other.C + (near - other.C).Normalized * other.R;
                }
                else
                {
                    corner = Meet(pa, pb, near, reach);
                    if ((corner - near).Length > 0.7 && !Plausible(mask, near, corner))
                    {
                        corner = Meet(pa, pb, near, 1.2);
                    }
                }
                // Moving an end point must not flip or bend a side away from its pixels.
                if (!TryCorner(a, b, corner) && !TryCorner(a, b, near))
                {
                    SetEnd(a, near);
                    SetStart(b, near);
                    foreach (Run side in new[] { a, b })
                    {
                        if (side.Prims != null && !Faithful(side))
                        {
                            V s0 = side.J[0], s1 = side.J[side.J.Length - 1];
                            side.Prims = null;
                            side.Cubics = side.Fallback;
                            SetStart(side, s0);
                            SetEnd(side, s1);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// A rebuilt corner beyond the traced outline is real only if the pixels on the way there are partly
        /// covered (a sharp tip anti-aliases to faint ink, a crotch to faint background); a pure-background or
        /// pure-ink pixel there means the sides were extended into a spike that is not in the image.
        /// </summary>
        private static bool Plausible(VectorMask mask, V from, V to)
        {
            V m = from + (to - from) * 0.5;
            double c = Sample(mask, m.X, m.Y);
            return c > 0.05 * 255 && c < 0.95 * 255;
        }

        private static double Sample(VectorMask mask, double x, double y)
        {
            double fx = x - 0.5, fy = y - 0.5;
            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
            double tx = fx - x0, ty = fy - y0;
            double At(int px, int py) => px < 0 || py < 0 || px >= mask.Width || py >= mask.Height ? 0 : mask.Coverage[py * mask.Width + px];
            return (At(x0, y0) * (1 - tx) + At(x0 + 1, y0) * tx) * (1 - ty) + (At(x0, y0 + 1) * (1 - tx) + At(x0 + 1, y0 + 1) * tx) * ty;
        }

        private static bool TryCorner(Run a, Run b, V corner)
        {
            V oldEnd = a.Prims != null ? a.J[a.J.Length - 1] : a.Cubics[a.Cubics.Count - 1][3];
            V oldStart = b.Prims != null ? b.J[0] : b.Cubics[0][0];
            SetEnd(a, corner);
            SetStart(b, corner);
            if (Holds(a) && Holds(b))
            {
                return true;
            }
            SetEnd(a, oldEnd);
            SetStart(b, oldStart);
            return false;
        }

        private static bool Holds(Run run) => run.Prims != null ? Faithful(run) : FaithfulCubics(run);

        /// <summary>The cubics, as they will be written, still pass within tolerance of every outline point.</summary>
        private static bool FaithfulCubics(Run run)
        {
            var samples = new List<V>();
            foreach (V[] c in run.Cubics)
            {
                for (int k = samples.Count == 0 ? 0 : 1; k <= 16; k++)
                {
                    samples.Add(VectorFit.Point(c, k / 16.0));
                }
            }
            double limit = run.BaseTol * 1.5 + 0.05;
            int hint = 0;
            foreach (V v in run.Q)
            {
                double best = double.MaxValue;
                // Points and samples advance together: search near the last match first.
                for (int k = Math.Max(0, hint - 40); k < Math.Min(samples.Count - 1, hint + 40); k++)
                {
                    double d = SegmentDistance(v, samples[k], samples[k + 1]);
                    if (d < best)
                    {
                        best = d;
                        hint = k;
                    }
                }
                if (best > limit)
                {
                    for (int k = 0; k + 1 < samples.Count; k++)
                    {
                        best = Math.Min(best, SegmentDistance(v, samples[k], samples[k + 1]));
                    }
                    if (best > limit)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static Prim EndLine(V[] bez, bool end)
        {
            V p = end ? bez[3] : bez[0];
            V dir = end ? bez[3] - bez[2] : bez[1] - bez[0];
            if (dir.LengthSquared < 1e-12)
            {
                dir = end ? bez[3] - bez[1] : bez[2] - bez[0];
            }
            return new Prim { Kind = Kind.Line, Line = new LineGeo { P = p, Dir = dir.Normalized } };
        }

        private static void SetEnd(Run run, V v)
        {
            if (run.Prims != null)
            {
                run.J[run.J.Length - 1] = v;
                return;
            }
            run.EndPt = v;
            run.EndSet = true;
            RefitCubics(run);
        }

        /// <summary>
        /// Refits a curved side through its corner points: shifting an end (and its handle) would bend the whole
        /// first curve, while a refit passes through the corner and still follows every pixel.
        /// </summary>
        private static void RefitCubics(Run run)
        {
            V[] q = run.Q;
            int last = q.Length - 1;
            var pts = new List<V>(q.Length + 2);
            if (run.StartSet && (run.StartPt - q[0]).LengthSquared > 1e-10)
            {
                pts.Add(run.StartPt);
            }
            pts.AddRange(q);
            if (run.EndSet && (run.EndPt - q[last]).LengthSquared > 1e-10)
            {
                pts.Add(run.EndPt);
            }
            V t1 = VectorFit.Tangent(q, 0, last, 0, 2.0);
            V t2 = -VectorFit.Tangent(q, 0, last, last, 2.0);
            V[] arr = pts.ToArray();
            // The corner lies on the extension of the side: aim the end tangents at it.
            if (run.StartSet && (arr[1] - arr[0]).LengthSquared > 1e-10)
            {
                t1 = (arr[1] - arr[0]).Normalized.Dot(t1) > 0.5 ? t1 : (arr[1] - arr[0]).Normalized;
            }
            if (run.EndSet && (arr[arr.Length - 2] - arr[arr.Length - 1]).LengthSquared > 1e-10)
            {
                V back = (arr[arr.Length - 2] - arr[arr.Length - 1]).Normalized;
                t2 = back.Dot(t2) > 0.5 ? t2 : back;
            }
            var cubics = new List<V[]>();
            VectorFit.FitCubics(arr, 0, arr.Length - 1, t1, t2, run.BaseTol, cubics);
            run.Cubics = cubics;
        }

        private static void SetStart(Run run, V v)
        {
            if (run.Prims != null)
            {
                run.J[0] = v;
                return;
            }
            run.StartPt = v;
            run.StartSet = true;
            RefitCubics(run);
        }

        // ═══ Output ═══

        private static void Emit(Outline outline, StringBuilder d, Result result)
        {
            Run start = outline.Runs[0];
            V origin = start.Prims != null ? start.J[0] : start.Cubics[0][0];
            d.Append('M').Append(F(origin.X)).Append(' ').Append(F(origin.Y));
            foreach (Run run in outline.Runs)
            {
                if (run.Prims == null)
                {
                    foreach (V[] c in run.Cubics)
                    {
                        d.Append('C').Append(F(c[1].X)).Append(' ').Append(F(c[1].Y)).Append(' ')
                         .Append(F(c[2].X)).Append(' ').Append(F(c[2].Y)).Append(' ')
                         .Append(F(c[3].X)).Append(' ').Append(F(c[3].Y));
                        result.Curves++;
                    }
                    continue;
                }
                for (int k = 0; k < run.Prims.Count; k++)
                {
                    Prim p = run.Prims[k];
                    V from = run.J[k], to = run.J[k + 1];
                    if (p.IsLine)
                    {
                        if (k == run.Prims.Count - 1 && run == outline.Runs[outline.Runs.Count - 1] && Same(to, origin))
                        {
                            result.Lines++;
                            continue; // Z closes it
                        }
                        AppendLine(d, from, to);
                        result.Lines++;
                        continue;
                    }
                    int sweepFlag = p.Sweep >= 0 ? 1 : 0;
                    double a0 = Math.Atan2(from.Y - p.C.Y, from.X - p.C.X);
                    double a1 = Math.Atan2(to.Y - p.C.Y, to.X - p.C.X);
                    double delta = sweepFlag == 1 ? a1 - a0 : a0 - a1;
                    while (delta < 0)
                    {
                        delta += 2 * Math.PI;
                    }
                    while (delta >= 2 * Math.PI)
                    {
                        delta -= 2 * Math.PI;
                    }
                    bool full = Math.Abs(p.Sweep) > Math.PI && (delta < 0.02 || delta > 2 * Math.PI - 0.02);
                    if (full)
                    {
                        // A whole circle: two half arcs through the opposite point.
                        V opposite = p.C * 2 - from;
                        AppendArc(d, p.R, false, sweepFlag, opposite);
                        AppendArc(d, p.R, false, sweepFlag, to);
                        result.Arcs += 2;
                        continue;
                    }
                    if (delta < 1e-4)
                    {
                        AppendLine(d, from, to);
                        result.Lines++;
                        continue;
                    }
                    AppendArc(d, p.R, delta > Math.PI, sweepFlag, to);
                    result.Arcs++;
                }
            }
            d.Append("Z ");
        }

        private static bool Same(V a, V b) => Math.Abs(a.X - b.X) < 0.005 && Math.Abs(a.Y - b.Y) < 0.005;

        private static void AppendLine(StringBuilder d, V from, V to)
        {
            if (F(from.X) == F(to.X))
            {
                d.Append('V').Append(F(to.Y));
            }
            else if (F(from.Y) == F(to.Y))
            {
                d.Append('H').Append(F(to.X));
            }
            else
            {
                d.Append('L').Append(F(to.X)).Append(' ').Append(F(to.Y));
            }
        }

        private static void AppendArc(StringBuilder d, double r, bool large, int sweep, V to)
        {
            string rs = F(r);
            d.Append('A').Append(rs).Append(' ').Append(rs).Append(" 0 ").Append(large ? '1' : '0').Append(' ').Append(sweep)
             .Append(' ').Append(F(to.X)).Append(' ').Append(F(to.Y));
        }

        private static string F(double v)
        {
            string s = Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture);
            return s == "-0" ? "0" : s;
        }
    }
}
