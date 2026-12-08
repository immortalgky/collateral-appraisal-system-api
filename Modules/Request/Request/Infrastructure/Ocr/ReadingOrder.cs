using System.Numerics;
using System.Text.RegularExpressions;

namespace Request.Infrastructure.Ocr;

/// <summary>
/// Port of the model runtime's line ordering: rows by vertical overlap, left to right, after levelling
/// the page's small skew, and a recursive XY-cut so two real text columns are read one after the other.
/// </summary>
internal static partial class ReadingOrder
{
    private readonly record struct Extent(float X0, float X1, float Y0, float Y1);

    /// <summary>Median text-line angle in degrees, from boxes at least 3x wider than tall.</summary>
    public static double PageSkew(IReadOnlyList<Vector2[]> boxes)
    {
        var angles = new List<double>();
        foreach (var b in boxes)
        {
            double dx = b[1].X - b[0].X, dy = b[1].Y - b[0].Y;
            var h = (b[0] - b[3]).Length();
            if (Math.Sqrt(dx * dx + dy * dy) >= 3 * Math.Max(h, 1f))
                angles.Add(Math.Atan2(dy, dx) * 180 / Math.PI);
        }

        return angles.Count == 0 ? 0 : Median(angles);
    }

    /// <summary>Typical line height: median over line-shaped boxes (at least twice as wide as tall).</summary>
    public static float LineHeight(IReadOnlyList<Vector2[]> boxes)
    {
        if (boxes.Count == 0) return 1f;
        var hs = boxes.Select(b => Math.Max((b[0] - b[3]).Length(), 1f)).ToList();
        var lines = boxes.Select((b, i) => (b, h: hs[i])).Where(t => (t.b[0] - t.b[1]).Length() >= 2 * t.h).Select(t => t.h).ToList();
        return (float)Median((lines.Count >= 3 ? lines : hs).Select(x => (double)x).ToList());
    }

    /// <summary>
    /// Rows top to bottom, each left to right, block by block. <paramref name="texts"/> (recognised text
    /// by box) lets the column test reject number columns.
    /// </summary>
    public static List<List<int>> Order(IReadOnlyList<Vector2[]> boxes, double? angle = null, IReadOnlyList<string>? texts = null)
    {
        var rows = new List<List<int>>();
        if (boxes.Count == 0) return rows;

        var a = -(angle ?? PageSkew(boxes)) * Math.PI / 180;
        float cos = (float)Math.Cos(a), sin = (float)Math.Sin(a);
        var ext = boxes.Select(b =>
        {
            var pts = b.Select(p => new Vector2(cos * p.X - sin * p.Y, sin * p.X + cos * p.Y)).ToArray();
            return new Extent(pts.Min(p => p.X), pts.Max(p => p.X), pts.Min(p => p.Y), pts.Max(p => p.Y));
        }).ToArray();

        var hmed = LineHeight(boxes);
        var all = Enumerable.Range(0, boxes.Count).ToList();
        var blocks = Blocks(all, ext, hmed, texts, 0);

        var cy = ext.Select(e => (e.Y0 + e.Y1) / 2).ToArray();
        var rx = ext.Select(e => (e.X0 + e.X1) / 2).ToArray();
        var hs = boxes.Select(b => Math.Max((b[0] - b[3]).Length(), 1f)).ToArray();
        var tol = 0.5f * hmed;

        foreach (var blk in blocks)
        {
            // Rows come from full-height lines only; small boxes (detached marks, a stray symbol) join the
            // nearest row afterwards without moving it, so a chain of mark fragments between two lines
            // cannot merge them into one row.
            var full = blk.Where(i => hs[i] >= 0.6f * hmed).ToList();
            if (full.Count == 0) full = [.. blk];
            var fullSet = full.ToHashSet();
            var small = blk.Where(i => !fullSet.Contains(i)).ToList();

            var brows = new List<List<int>>();
            foreach (var i in full.OrderBy(k => cy[k]))
            {
                if (brows.Count > 0 && Math.Abs(cy[i] - brows[^1].Average(j => cy[j])) <= tol) brows[^1].Add(i);
                else brows.Add([i]);
            }

            var centre = brows.Select(r => r.Average(j => cy[j])).ToList();
            foreach (var i in small)
            {
                var best = -1;
                var bestD = float.MaxValue;
                for (var r = 0; r < centre.Count; r++)
                {
                    var d = Math.Abs(cy[i] - centre[r]);
                    if (d < bestD) (best, bestD) = (r, d);
                }

                if (best >= 0 && bestD <= tol + 0.5f * hs[i]) brows[best].Add(i);
                else
                {
                    brows.Add([i]);
                    centre.Add(cy[i]);
                }
            }

            foreach (var r in Enumerable.Range(0, brows.Count).OrderBy(r => centre[r]))
                rows.Add([.. brows[r].OrderBy(k => rx[k])]);
        }

        return rows;
    }

    private static List<(float Lo, float Hi)> Gaps(IEnumerable<(float Lo, float Hi)> intervals, float minGap)
    {
        var iv = intervals.OrderBy(t => t.Lo).ThenBy(t => t.Hi).ToList();
        var gaps = new List<(float, float)>();
        var reach = iv[0].Hi;
        foreach (var (lo, hi) in iv.Skip(1))
        {
            if (lo - reach >= minGap) gaps.Add((reach, lo));
            reach = Math.Max(reach, hi);
        }

        return gaps;
    }

    /// <summary>
    /// Recursive XY-cut. A vertical cut is taken first, but only between two columns of prose (see
    /// <see cref="Prose"/>); tables and number grids stay in row order. Otherwise the widest horizontal
    /// gap of at least 0.8 line heights splits top from bottom.
    /// </summary>
    private static List<List<int>> Blocks(List<int> idx, Extent[] ext, float hmed, IReadOnlyList<string>? texts, int depth)
    {
        if (idx.Count < 6 || depth > 12) return [idx];

        var cuts = new List<(float Width, List<int> Left, List<int> Right)>();
        foreach (var (g0, g1) in Gaps(idx.Select(i => (ext[i].X0, ext[i].X1)), 0.8f * hmed))
        {
            var left = idx.Where(i => ext[i].X1 <= g0).ToList();
            var right = idx.Where(i => ext[i].X0 >= g1).ToList();
            var lcol = NextTo(left, ext, hmed, true);
            var rcol = NextTo(right, ext, hmed, false);
            if (Prose(lcol, ext, hmed, texts) && Prose(rcol, ext, hmed, texts) && !NumberedAcross(lcol, rcol, ext, hmed, texts))
                cuts.Add((g1 - g0, left, right));
        }

        if (cuts.Count > 0)
        {
            var (_, l, r) = cuts.MaxBy(c => c.Width);
            return [.. Blocks(l, ext, hmed, texts, depth + 1), .. Blocks(r, ext, hmed, texts, depth + 1)];
        }

        var hg = Gaps(idx.Select(i => (ext[i].Y0, ext[i].Y1)), 0.8f * hmed);
        if (hg.Count == 0) return [idx];
        var (y0, y1) = hg.MaxBy(g => g.Hi - g.Lo);
        var top = idx.Where(i => ext[i].Y1 <= y0).ToList();
        var bottom = idx.Where(i => ext[i].Y0 >= y1).ToList();
        return [.. Blocks(top, ext, hmed, texts, depth + 1), .. Blocks(bottom, ext, hmed, texts, depth + 1)];
    }

    /// <summary>The column of <paramref name="side"/> that touches the gutter (a side can hold several).</summary>
    private static List<int> NextTo(List<int> side, Extent[] ext, float hmed, bool gutterOnRight)
    {
        if (side.Count == 0) return side;
        var g = Gaps(side.Select(i => (ext[i].X0, ext[i].X1)), 0.8f * hmed);
        if (g.Count == 0) return side;
        return gutterOnRight
            ? side.Where(i => ext[i].X0 >= g[^1].Hi).ToList()
            : side.Where(i => ext[i].X1 <= g[0].Lo).ToList();
    }

    [GeneratedRegex(@"^\s*\(?([0-9๐-๙]{1,4})\s*[.)]")]
    private static partial Regex EnumPattern();

    private static int? Enum(string text)
    {
        var m = EnumPattern().Match(text);
        return m.Success ? int.Parse(ThaiDigits.ToArabic(m.Groups[1].Value)) : null;
    }

    /// <summary>Most facing lines numbered n (left) and n+1 (right): a list that reads across.</summary>
    private static bool NumberedAcross(List<int> lcol, List<int> rcol, Extent[] ext, float hmed, IReadOnlyList<string>? texts)
    {
        if (texts is null) return false;
        var pairs = 0;
        foreach (var i in lcol)
        {
            var a = Enum(texts[i]);
            if (a is null) continue;
            var cy = (ext[i].Y0 + ext[i].Y1) / 2;
            if (rcol.Any(j => Enum(texts[j]) == a + 1 && Math.Abs((ext[j].Y0 + ext[j].Y1) / 2 - cy) <= 0.5f * hmed))
                pairs++;
        }

        return pairs >= 0.5 * Math.Min(lcol.Count, rcol.Count);
    }

    private static bool Prose(List<int> col, Extent[] ext, float hmed, IReadOnlyList<string>? texts)
    {
        if (col.Count < 12) return false;
        var widths = col.Select(i => ext[i].X1 - ext[i].X0).ToList();
        var span = col.Max(i => ext[i].X1) - col.Min(i => ext[i].X0);
        if (Median(widths.Select(w => (double)w).ToList()) < 7 * hmed || widths.Average(w => w >= 0.75f * span ? 1.0 : 0.0) < 0.5)
            return false;

        if (texts is not null)
        {
            var chars = col.SelectMany(i => texts[i]).Where(c => !char.IsWhiteSpace(c)).ToList();
            if (chars.Count > 0 && chars.Count(c => ThaiDigits.IsDigit(c)) > 0.3 * chars.Count) return false;
        }

        return true;
    }

    private static double Median(List<double> v)
    {
        v.Sort();
        var n = v.Count;
        return n % 2 == 1 ? v[n / 2] : (v[n / 2 - 1] + v[n / 2]) / 2;
    }
}

internal static class ThaiDigits
{
    public static bool IsDigit(char c) => c is >= '0' and <= '9' || c is >= '๐' and <= '๙';

    /// <summary>Thai digits to Arabic; everything else untouched.</summary>
    public static string ToArabic(string s) =>
        string.Create(s.Length, s, (span, src) =>
        {
            for (var i = 0; i < src.Length; i++)
                span[i] = src[i] is >= '๐' and <= '๙' ? (char)('0' + (src[i] - '๐')) : src[i];
        });
}
