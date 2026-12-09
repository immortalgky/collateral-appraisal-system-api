using System.Globalization;

namespace Request.Infrastructure.Ocr;

/// <summary>
/// Counts the strokes of the Roman quadrant (I, II, III) in a rawang line "7421 III 3366-13".
///
/// The recogniser cannot spell III: it looks at the line in 8 px frames, the three bars of a III fall in about
/// two of them, and CTC needs a blank frame between two identical characters. So the quadrant is read from the
/// ink instead. The gap between the first 4-digit group and the 4-digit group before the dash is found from the
/// recogniser's own character positions; in it the bars are narrow, full-height columns.
///
/// Returns null (the caller keeps the text as read) whenever the count is not certain: no gap, a V (IV), more than
/// 3 bars, ink other than the bars (smudge, hatching), or a bar-shaped mark near the numeral that is not counted
/// (a digit's edge or stem next to it). Nothing is ever left out of the count silently.
/// ponytail: widths are relative to the line height but tuned on 300 DPI scans of one print weight; a much
/// heavier or lighter face needs the 0.17 / 0.25 / 0.35 factors looked at again.
/// </summary>
internal static class QuadrantStrokes
{
    private const double MaxBarWidth = 0.17;   // of the line height: a bar is a thin column (about 3-5 px at 48 px)
    private const double ChainGap = 0.17;      // bars of one numeral are at most this far apart (a space is about 0.25)
    private const double Edge = 0.25;          // a numeral stands at least this far from both ends of the gap
    // Frame positions, as measured on real scans: the left end (the first group's last frame) lies at that digit's right
    // edge, within ~2 px; the right end (the second group's first frame) lies LATE, up to ~0.3 of the height after the
    // digit's ink has begun. So only the right end needs a wide zone, and ink touching an end is that neighbour's digit.
    private const double Margin = 0.35;        // right-end zone: a bar ending inside it may be the next digit's, not a numeral's
    private const double StartGuard = 0.10;    // left-end zone
    private const double MinGap = 2 * Margin;  // a narrower gap has no room for a numeral, its clearances and the zones

    /// <param name="spans">Characters of the line with their columns, in reading order.</param>
    /// <param name="line">The 48 px high line image: dark text (below 128) on white, one channel.</param>
    public static int? Count(IReadOnlyList<CharSpan> spans, Raster line)
    {
        if (!FindGap(spans, out var x0, out var x1)) return null;
        int h = line.Height, w = line.Width;
        x1 = Math.Min(x1, w - 2);
        if (x1 - x0 < MinGap * h || x0 < 1) return null;

        var ink = new int[w];
        for (var x = 0; x < w; x++)
        {
            for (var y = 0; y < h; y++)
            {
                if (line.Data[y * w + x] < 128) ink[x]++;
            }
        }

        var tall = ink.Where(v => v > 0).Order().ToList();
        if (tall.Count == 0) return null;
        var reference = tall[(int)(tall.Count * 0.9)];
        var bar = 0.5 * reference;
        var faint = 0.2 * reference;

        // Every narrow run of dark columns inside the gap with blank columns on both sides is bar-shaped. Those with
        // ink on the far side of a flank (the arcs of a 0, 6, 8 or 9 next to its edge) are a digit's, not a numeral's;
        // those inside either end zone may be one (a 1 is a bare stem) or the numeral's own last bar.
        var shaped = new List<(int A, int B, bool Core)>();
        for (var x = x0; x <= x1;)
        {
            if (ink[x] < bar) { x++; continue; }
            int a = x;
            while (x <= x1 && ink[x] >= bar) x++;
            var b = x - 1;
            if (a <= x0 || b >= x1 || ink[a - 1] >= bar || ink[b + 1] >= bar || b - a + 1 > MaxBarWidth * h) continue;
            var attached = ink[a - 2] >= faint || ink[b + 2] >= faint; // two columns out: a bar's own anti-aliased flank is not an arc
            shaped.Add((a, b, !attached && a >= x0 + StartGuard * h && b <= x1 - Margin * h));
        }

        // The numeral is the chain of core bars nearest the middle of the gap.
        var chains = new List<List<(int A, int B)>>();
        foreach (var r in shaped.Where(r => r.Core))
            if (chains.Count > 0 && r.A - chains[^1][^1].B <= ChainGap * h) chains[^1].Add((r.A, r.B));
            else chains.Add([(r.A, r.B)]);
        if (chains.Count == 0) return null;

        var middle = (x0 + x1) / 2.0;
        var chain = chains.MinBy(c => Math.Abs((c[0].A + c[^1].B) / 2.0 - middle))!;
        if (chain.Count > 3) return null;

        // A numeral stands clear of both digit groups.
        var centre = (chain[0].A + chain[^1].B) / 2.0;
        if (centre - x0 < Edge * h || x1 - centre < Edge * h) return null;

        // A bar-shaped mark right beside the numeral that was not counted could be one of its bars (the last one of a III
        // close to the next digit) or a stem: either way the count is not certain.
        foreach (var r in shaped)
        {
            if (chain.Contains((r.A, r.B))) continue; // only the chain's own runs; anything else inside its span is a mark that is not counted
            var distance = r.A > chain[^1].B ? r.A - chain[^1].B : chain[0].A - r.B;
            if (distance <= ChainGap * h) return null;
        }

        // Nothing else may be dark inside the gap: no V, blob, faded bar or stray mark beside or between the bars. Ink running
        // on from either end of the gap is the neighbouring digit's own and is skipped, but only as far as the frame error
        // measured on real scans (see the zones above): ink joined to the digit beyond that is a smear or a V touching it.
        int from = x0, to = x1;
        while (from <= x0 + (int)(StartGuard * h) && ink[from] >= faint) from++;
        while (to >= x1 - (int)(Margin * h) && ink[to] >= faint) to--;
        if (from > to) return null;

        // Only the bars themselves and their one-column flanks may be dark between the skips.
        for (var x = from; x <= to; x++)
            if (ink[x] >= faint && !chain.Any(r => x >= r.A - 1 && x <= r.B + 1)) return null;

        return chain.Count;
    }

    /// <summary>True for V, v, the Roman numerals Ⅳ–Ⅷ and ⅳ–ⅷ, Greek Ν and ν, √, ✓, ✔ and ☑: the characters in rec_dict.txt that are a V or are read for one. Nothing else.</summary>
    public static bool HasV(string text) => text.Any(c => c is 'V' or 'v' or (>= '\u2163' and <= '\u2167') or (>= '\u2173' and <= '\u2177') or '\u039D' or '\u03BD' or '\u221A' or '\u2713' or '\u2714' or '\u2611');

    /// <summary>The columns between the first 4-digit group and the 4-digit group before the dash.</summary>
    private static bool FindGap(IReadOnlyList<CharSpan> spans, out int x0, out int x1)
    {
        x0 = x1 = 0;
        static bool IsDigit(CharSpan s) => s.Ch.Length == 1 && ThaiDigits.IsDigit(s.Ch[0]);
        bool Digits(int from) => from >= 0 && from + 3 < spans.Count && Enumerable.Range(from, 4).All(i => IsDigit(spans[i]));

        var first = Enumerable.Range(0, spans.Count).FirstOrDefault(Digits, -1);
        // any dash the recogniser can emit (rec_dict.txt has several, and the minus sign U+2212, which is a math symbol)
        static bool IsDash(string ch) => ch.Length == 1 && (char.GetUnicodeCategory(ch[0]) == UnicodeCategory.DashPunctuation || ch[0] == '\u2212');
        var dash = first < 0 ? -1 : spans.ToList().FindIndex(first + 4, s => IsDash(s.Ch));
        if (dash < 0 || !Digits(dash - 4) || dash - 4 < first + 4) return false;

        // an IV is read with its V; whatever else the recogniser saw between the groups, a V means do not count
        for (var i = first + 4; i < dash - 4; i++)
            if (HasV(spans[i].Ch)) return false;

        x0 = spans[first + 3].X1;
        x1 = spans[dash - 4].X0;
        return true;
    }
}
