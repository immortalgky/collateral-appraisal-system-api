using System.Numerics;

namespace Request.Infrastructure.Ocr;

/// <summary>
/// The OpenCV calls the DB text detector's post-processing leans on, in managed code: connected
/// components (findContours), minAreaRect, and the polygon "unclip".
/// A line box is a quad [top-left, top-right, bottom-right, bottom-left].
/// </summary>
internal static class OcrGeometry
{
    /// <summary>
    /// 8-connected foreground components of a bitmap, each reduced to the convex hull of its pixel
    /// centres, then the same for every hole (an enclosed 4-connected background region: its contour is the
    /// foreground pixels touching it). That is the contour list cv2.findContours(RETR_LIST) returns, and
    /// minAreaRect of a contour equals minAreaRect of its hull, so the hull is all that is needed. Holes
    /// matter: a ring-shaped blob around a stamp yields a second, inner box that can pass the score test.
    /// </summary>
    public static IEnumerable<List<(int X, int Y)>> ComponentHulls(bool[] fg, int w, int h)
    {
        var seen = new bool[fg.Length];
        var stack = new Stack<int>();
        var rowMin = new int[h];
        var rowMax = new int[h];
        Array.Fill(rowMin, int.MaxValue);
        var rows = new List<int>();

        for (var start = 0; start < fg.Length; start++)
        {
            if (!fg[start] || seen[start]) continue;

            rows.Clear();
            seen[start] = true;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var p = stack.Pop();
                int x = p % w, y = p / w;
                if (rowMin[y] == int.MaxValue)
                {
                    rows.Add(y);
                    rowMax[y] = int.MinValue;
                }

                if (x < rowMin[y]) rowMin[y] = x;
                if (x > rowMax[y]) rowMax[y] = x;

                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                    var q = ny * w + nx;
                    if (!fg[q] || seen[q]) continue;
                    seen[q] = true;
                    stack.Push(q);
                }
            }

            var pts = new List<(int, int)>(rows.Count * 2);
            foreach (var y in rows)
            {
                pts.Add((rowMin[y], y));
                if (rowMax[y] != rowMin[y]) pts.Add((rowMax[y], y));
            }

            foreach (var y in rows) rowMin[y] = int.MaxValue;
            yield return ConvexHull(pts);
        }

        foreach (var hole in HoleHulls(fg, w, h)) yield return hole;
    }

    private static IEnumerable<List<(int X, int Y)>> HoleHulls(bool[] fg, int w, int h)
    {
        var seen = new bool[fg.Length];
        var stack = new Stack<int>();
        var region = new List<int>();
        for (var start = 0; start < fg.Length; start++)
        {
            if (fg[start] || seen[start]) continue;

            region.Clear();
            var outside = false;
            seen[start] = true;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var p = stack.Pop();
                int x = p % w, y = p / w;
                region.Add(p);
                if (x == 0 || y == 0 || x == w - 1 || y == h - 1) outside = true;
                foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
                {
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                    var q = ny * w + nx;
                    if (fg[q] || seen[q]) continue;
                    seen[q] = true;
                    stack.Push(q);
                }
            }

            if (outside) continue;

            var border = new HashSet<int>();
            foreach (var p in region)
            {
                int x = p % w, y = p / w;
                foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
                    if (nx >= 0 && ny >= 0 && nx < w && ny < h && fg[ny * w + nx]) border.Add(ny * w + nx);
            }

            if (border.Count > 0) yield return ConvexHull(border.Select(q => (q % w, q / w)).ToList());
        }
    }

    /// <summary>Andrew's monotone chain, counter-clockwise, collinear points dropped.</summary>
    public static List<(int X, int Y)> ConvexHull(List<(int X, int Y)> pts)
    {
        pts = pts.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        if (pts.Count <= 2) return pts;

        static long Cross((int X, int Y) o, (int X, int Y) a, (int X, int Y) b) =>
            (long)(a.X - o.X) * (b.Y - o.Y) - (long)(a.Y - o.Y) * (b.X - o.X);

        var hull = new List<(int X, int Y)>();
        foreach (var p in pts)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], p) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }

        var lower = hull.Count + 1;
        for (var i = pts.Count - 2; i >= 0; i--)
        {
            var p = pts[i];
            while (hull.Count >= lower && Cross(hull[^2], hull[^1], p) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }

        hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    /// <summary>Smallest-area rectangle around a hull: its four corners and its shorter side.</summary>
    public static (Vector2[] Box, float Side) MinAreaRect(List<(int X, int Y)> hull)
    {
        if (hull.Count == 1)
        {
            var p = new Vector2(hull[0].X, hull[0].Y);
            return ([p, p, p, p], 0);
        }

        double bestArea = double.MaxValue, bestSweep = 0, bu0 = 0, bu1 = 0, bv0 = 0, bv1 = 0, dx = 1, dy = 0;
        for (var i = 0; i < hull.Count; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Count];
            double ex = b.X - a.X, ey = b.Y - a.Y;
            var len = Math.Sqrt(ex * ex + ey * ey);
            if (len == 0) continue;
            double ux = ex / len, uy = ey / len, nx = -uy, ny = ux;
            double u0 = double.MaxValue, u1 = double.MinValue, v0 = double.MaxValue, v1 = double.MinValue;
            foreach (var (px, py) in hull)
            {
                var u = px * ux + py * uy;
                var v = px * nx + py * ny;
                u0 = Math.Min(u0, u);
                u1 = Math.Max(u1, u);
                v0 = Math.Min(v0, v);
                v1 = Math.Max(v1, v);
            }

            var area = (u1 - u0) * (v1 - v0);

            // A small blob often has several rectangles of exactly the same area. OpenCV's rotating calipers
            // start axis-aligned and turn through the hull edges in order of the angle they have to rotate,
            // keeping the first minimum, so on a tie the edge needing the smallest turn wins.
            var sweep = (-Math.Atan2(ey, ex) * 180 / Math.PI % 90 + 90) % 90;
            var tie = Math.Abs(area - bestArea) <= 1e-6 * bestArea;
            if (area >= bestArea * (1 - 1e-9) && !(tie && sweep < bestSweep - 1e-9)) continue;
            bestArea = area;
            bestSweep = sweep;
            (bu0, bu1, bv0, bv1, dx, dy) = (u0, u1, v0, v1, ux, uy);
        }

        Vector2 Corner(double u, double v) => new((float)(u * dx - v * dy), (float)(u * dy + v * dx));
        var box = new[] { Corner(bu0, bv0), Corner(bu1, bv0), Corner(bu1, bv1), Corner(bu0, bv1) };
        return (box, (float)Math.Min(bu1 - bu0, bv1 - bv0));
    }

    /// <summary>4 points -> top-left, top-right, bottom-right, bottom-left.</summary>
    public static Vector2[] OrderPoints(Vector2[] pts)
    {
        var byX = pts.OrderBy(p => p.X).ToArray();
        var left = byX.Take(2).OrderBy(p => p.Y).ToArray();
        var right = byX.Skip(2).OrderBy(p => p.Y).ToArray();
        return [left[0], right[0], right[1], left[1]];
    }

    /// <summary>
    /// DB "unclip": grow the box by area*ratio/perimeter, then take the minimum-area box of the result.
    /// The detector does the growing with pyclipper (Clipper 6, round joins, integer coordinates): the quad's
    /// corners are truncated to integers, every corner becomes a rounded arc whose points are rounded to
    /// integers. That quantisation moves box edges by up to a pixel of the detector's map (about 3 px on the
    /// page), enough to change what a line crop contains, so it is reproduced step for step.
    /// </summary>
    public static (Vector2[] Box, float Side)? Unclip(Vector2[] box, float ratio)
    {
        double area = 0, length = 0;
        for (var i = 0; i < 4; i++)
        {
            var a = box[i];
            var b = box[(i + 1) % 4];
            area += (double)a.X * b.Y - (double)b.X * a.Y;
            length += (b - a).Length();
        }

        area = Math.Abs(area) / 2;
        if (length == 0) return null;

        // AddPath: float coordinates are truncated to integers, repeated points dropped
        var src = new List<(long X, long Y)>();
        foreach (var p in box)
        {
            var pt = ((long)p.X, (long)p.Y);
            if (src.Count == 0 || src[^1] != pt) src.Add(pt);
        }

        if (src.Count > 1 && src[0] == src[^1]) src.RemoveAt(src.Count - 1);
        if (src.Count < 3) return null;

        var offset = OffsetRound(src, area * ratio / length);
        if (offset.Count == 0) return null;
        var (rect, side) = MinAreaRect(ConvexHull(offset));
        return (OrderPoints(rect), side);
    }

    private static long ClipperRound(double v) => v < 0 ? (long)(v - 0.5) : (long)(v + 0.5);

    // ClipperOffset::DoOffset for one closed polygon with round joins (Clipper 6.4, ArcTolerance 0.25).
    private static List<(int X, int Y)> OffsetRound(List<(long X, long Y)> src, double delta)
    {
        const double arcTolerance = 0.25;
        var n = src.Count;
        var normals = new (double X, double Y)[n];
        for (var j = 0; j < n; j++)
        {
            var (x1, y1) = src[j];
            var (x2, y2) = src[(j + 1) % n];
            double dx = x2 - x1, dy = y2 - y1;
            var len = Math.Sqrt(dx * dx + dy * dy);
            normals[j] = len == 0 ? (0, 0) : (dy / len, -dx / len);
        }

        var steps = Math.PI / Math.Acos(1 - arcTolerance / Math.Abs(delta));
        if (steps > Math.Abs(delta) * Math.PI) steps = Math.Abs(delta) * Math.PI;
        double sin = Math.Sin(2 * Math.PI / steps), cos = Math.Cos(2 * Math.PI / steps);
        var stepsPerRad = steps / (2 * Math.PI);

        var dest = new List<(int, int)>();
        void Add(double x, double y) => dest.Add(((int)ClipperRound(x), (int)ClipperRound(y)));

        for (int j = 0, k = n - 1; j < n; k = j, j++)
        {
            var sinA = normals[k].X * normals[j].Y - normals[j].X * normals[k].Y;
            if (Math.Abs(sinA * delta) < 1.0)
            {
                var cosA = normals[k].X * normals[j].X + normals[j].Y * normals[k].Y;
                if (cosA > 0)
                {
                    Add(src[j].X + normals[k].X * delta, src[j].Y + normals[k].Y * delta);
                    continue;
                }
            }
            else sinA = Math.Clamp(sinA, -1.0, 1.0);

            if (sinA * delta < 0) // concave corner
            {
                Add(src[j].X + normals[k].X * delta, src[j].Y + normals[k].Y * delta);
                dest.Add(((int)src[j].X, (int)src[j].Y));
                Add(src[j].X + normals[j].X * delta, src[j].Y + normals[j].Y * delta);
                continue;
            }

            // DoRound: an arc from the previous edge's normal to this edge's normal
            var a = Math.Atan2(sinA, normals[k].X * normals[j].X + normals[k].Y * normals[j].Y);
            var count = Math.Max((int)ClipperRound(stepsPerRad * Math.Abs(a)), 1);
            double x = normals[k].X, y = normals[k].Y;
            for (var i = 0; i < count; i++)
            {
                Add(src[j].X + x * delta, src[j].Y + y * delta);
                (x, y) = (x * cos - sin * y, x * sin + y * cos);
            }

            Add(src[j].X + normals[j].X * delta, src[j].Y + normals[j].Y * delta);
        }

        return dest;
    }

    /// <summary>
    /// Mean of <paramref name="prob"/> inside the box: cv2.fillPoly of the box (vertices truncated to integers)
    /// on a mask over its bounding rectangle, then cv2.mean under that mask. fillPoly fills the pixels whose
    /// centres lie inside AND draws the polygon's outline with 8-connected lines, so the mask is a little
    /// wider than the exact polygon; that outline is part of the score, and borderline boxes (score near the
    /// 0.4 threshold) are kept or dropped by it.
    /// </summary>
    public static float BoxScore(float[] prob, int w, int h, Vector2[] box)
    {
        var x0 = (int)Math.Clamp(Math.Floor(box.Min(p => p.X)), 0, w - 1);
        var x1 = (int)Math.Clamp(Math.Ceiling(box.Max(p => p.X)), 0, w - 1);
        var y0 = (int)Math.Clamp(Math.Floor(box.Min(p => p.Y)), 0, h - 1);
        var y1 = (int)Math.Clamp(Math.Ceiling(box.Max(p => p.Y)), 0, h - 1);
        int mw = x1 - x0 + 1, mh = y1 - y0 + 1;

        var mask = new bool[mw * mh];
        var v = box.Select(p => ((int)(p.X - x0), (int)(p.Y - y0))).ToArray();
        FillPoly(mask, mw, mh, v);

        double sum = 0;
        var n = 0;
        for (var y = 0; y < mh; y++)
        for (var x = 0; x < mw; x++)
            if (mask[y * mw + x])
            {
                sum += prob[(y0 + y) * w + x0 + x];
                n++;
            }

        return n == 0 ? 0 : (float)(sum / n);
    }

    // cv::fillPoly for a convex polygon, LINE_8: outline first (edge v[n-1]->v[0], then v[0]->v[1] ...), then
    // the interior rows between the two active edges, with OpenCV's 16.16 fixed-point edge positions.
    private static void FillPoly(bool[] mask, int mw, int mh, (int X, int Y)[] v)
    {
        void Set(int x, int y)
        {
            if (x >= 0 && y >= 0 && x < mw && y < mh) mask[y * mw + x] = true;
        }

        var n = v.Length;
        var edges = new List<(int Y0, int Y1, long X, long Dx)>();
        var p0 = v[n - 1];
        foreach (var p1 in v)
        {
            Line(p0, p1, Set);
            if (p0.Y != p1.Y)
            {
                long ax = (long)p0.X << 16, bx = (long)p1.X << 16;
                var dx = (bx - ax) / (p1.Y - p0.Y);
                edges.Add(p0.Y < p1.Y ? (p0.Y, p1.Y, ax, dx) : (p1.Y, p0.Y, bx, dx));
            }

            p0 = p1;
        }

        if (edges.Count == 0) return;
        for (var y = edges.Min(e => e.Y0); y < edges.Max(e => e.Y1); y++)
        {
            long lo = long.MaxValue, hi = long.MinValue;
            foreach (var (ey0, ey1, ex, edx) in edges)
            {
                if (y < ey0 || y >= ey1) continue;
                var x = ex + edx * (y - ey0);
                lo = Math.Min(lo, x);
                hi = Math.Max(hi, x);
            }

            if (lo == long.MaxValue) continue;
            for (var x = (int)((lo + 65535) >> 16); x <= (int)(hi >> 16); x++) Set(x, y);
        }
    }

    // cv::LineIterator (8-connected, left to right): Bresenham from the left end point, the longer axis
    // as the major one, stepping the minor axis whenever the error term goes negative.
    private static void Line((int X, int Y) a, (int X, int Y) b, Action<int, int> set)
    {
        if (a.X > b.X) (a, b) = (b, a);
        int dx = b.X - a.X, dy = b.Y - a.Y;
        var ySign = dy < 0 ? -1 : 1;
        dy = Math.Abs(dy);
        var steep = dy > dx;
        var major = steep ? dy : dx;
        var minor = steep ? dx : dy;
        var err = major - 2 * minor;
        int x = a.X, y = a.Y;
        for (var i = 0; i <= major; i++)
        {
            set(x, y);
            var step = err < 0;
            err += -2 * minor + (step ? 2 * major : 0);
            if (steep)
            {
                y += ySign;
                if (step) x++;
            }
            else
            {
                x++;
                if (step) y += ySign;
            }
        }
    }
}
