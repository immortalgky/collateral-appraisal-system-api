using Request.Infrastructure.Ocr;
using SkiaSharp;

namespace Request.Tests.Request.RequestTitles.OcrPreview;

/// <summary>
/// The rawang quadrant's stroke counter on FABRICATED line images drawn with SkiaSharp: hollow rectangles stand in
/// for digits (like a printed 0 or 8, their interior columns are nearly empty, so their edges look like bars) and
/// filled bars for the I strokes. No scan or deed image belongs in this repository.
/// </summary>
public class QuadrantStrokesTests
{
    private const int W = 440, H = 48;
    private const int Group1 = 10, DefaultGroup2 = 230, Pitch = 30, GlyphW = 22;

    private static SKPaint Fill() => new() { Color = SKColors.Black, IsAntialias = false, Style = SKPaintStyle.Fill };
    private static SKPaint Stroke(float width = 4) => new() { Color = SKColors.Black, IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = width };

    private static CharSpan SpanAt(string ch, int glyphX)
    {
        var x0 = 8 * ((glyphX + GlyphW / 2) / 8); // one 8 px CTC frame at the glyph's middle
        return new CharSpan(ch, x0, x0 + 8);
    }

    /// <summary>
    /// "7426 [quadrant] 3366-1": digits as rings (a 1 as a bare stem), the quadrant drawn by <paramref name="quadrant"/>.
    /// <paramref name="late"/> pushes the second group's first span that many px right, as frames that run late do.
    /// The first group's last span ends at its glyph's right edge, as measured on real scans, moved by <paramref name="leftShift"/>.
    /// </summary>
    private static (Raster Line, List<CharSpan> Spans) Build(
        Action<SKCanvas> quadrant, int group2 = DefaultGroup2, string digits1 = "7426", string digits2 = "3366", int late = 0, int leftShift = 0, params string[] gapChars)
    {
        using var bmp = new SKBitmap(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.White);
        var spans = new List<CharSpan>();
        using var ring = Stroke();
        using var fill = Fill();

        void Digit(string ch, int x)
        {
            if (ch == "1") canvas.DrawRect(new SKRect(x + 9, 8, x + 13, 40), fill);
            else canvas.DrawRect(new SKRect(x + 2, 8, x + GlyphW - 2, 40), ring);
            spans.Add(SpanAt(ch, x));
        }

        foreach (var (c, i) in digits1.Select((c, i) => (c, i))) Digit(c.ToString(), Group1 + i * Pitch);
        spans[^1] = spans[^1] with { X1 = Group1 + 3 * Pitch + GlyphW + leftShift };
        quadrant(canvas);
        foreach (var ch in gapChars) spans.Add(new CharSpan(ch, 150, 158));
        var firstOfGroup2 = spans.Count;
        foreach (var (c, i) in digits2.Select((c, i) => (c, i))) Digit(c.ToString(), group2 + i * Pitch);
        spans[firstOfGroup2] = spans[firstOfGroup2] with { X0 = spans[firstOfGroup2].X0 + late, X1 = spans[firstOfGroup2].X1 + late };
        canvas.DrawRect(new SKRect(group2 + 4 * Pitch, 22, group2 + 4 * Pitch + 12, 26), fill);
        spans.Add(SpanAt("-", group2 + 4 * Pitch));
        Digit("1", group2 + 5 * Pitch);
        return (Raster.FromBitmap(bmp).Gray, spans);
    }

    private static Action<SKCanvas> Bars(params int[] xs) => canvas =>
    {
        using var fill = Fill();
        foreach (var x in xs) canvas.DrawRect(new SKRect(x, 7, x + 4, 41), fill); // 4 px wide, 8 px pitch
    };

    [Theory]
    [InlineData(1, new[] { 170 })]
    [InlineData(2, new[] { 166, 174 })]
    [InlineData(3, new[] { 162, 170, 178 })]
    public void Counts_the_bars_of_I_II_and_III(int expected, int[] bars)
    {
        var (line, spans) = Build(Bars(bars));
        Assert.Equal(expected, QuadrantStrokes.Count(spans, line));
    }

    [Fact]
    public void A_neighbouring_digits_edge_just_inside_the_gap_is_not_a_bar()
    {
        // the second group starts at 222: its first ring's left edge lies inside the gap's last stretch
        var (line, spans) = Build(Bars(150, 158, 166), group2: 222);
        Assert.Equal(3, QuadrantStrokes.Count(spans, line));
    }

    [Fact]
    public void Digit_edges_alone_in_a_wide_gap_are_not_a_numeral()
    {
        var (line, spans) = Build(_ => { });
        Assert.Null(QuadrantStrokes.Count(spans, line));
    }

    [Fact]
    public void An_IV_is_never_counted_down_to_I()
    {
        void IV(SKCanvas canvas)
        {
            Bars(148)(canvas);
            using var path = new SKPath();
            path.MoveTo(162, 8);
            path.LineTo(174, 40);
            path.LineTo(186, 8);
            using var paint = Stroke();
            canvas.DrawPath(path, paint);
        }

        // the V drawn but not read, and the V read but (as the recogniser does) set apart from the bars
        var (drawn, spansA) = Build(IV);
        Assert.Null(QuadrantStrokes.Count(spansA, drawn));
        var (line, spansB) = Build(Bars(170), gapChars: ["I", "V"]);
        Assert.Null(QuadrantStrokes.Count(spansB, line));
    }

    [Fact]
    public void A_smudge_beside_the_bars_makes_the_count_untrustworthy()
    {
        void Smudge(SKCanvas canvas)
        {
            Bars(150, 158, 166)(canvas);
            using var fill = Fill();
            canvas.DrawCircle(205, 24, 9, fill);
        }

        var (line, spans) = Build(Smudge);
        Assert.Null(QuadrantStrokes.Count(spans, line));
    }

    [Fact]
    public void Hatching_across_the_gap_makes_the_count_untrustworthy()
    {
        void Hatch(SKCanvas canvas)
        {
            Bars(162, 170, 178)(canvas);
            using var thin = Stroke(2);
            for (var x = 120; x < 226; x += 7) canvas.DrawLine(x, 0, x + 48, 48, thin);
        }

        var (line, spans) = Build(Hatch);
        Assert.Null(QuadrantStrokes.Count(spans, line));
    }

    [Fact]
    public void More_than_three_bars_is_not_a_quadrant()
    {
        var (line, spans) = Build(Bars(154, 162, 170, 178));
        Assert.Null(QuadrantStrokes.Count(spans, line));
    }

    [Fact]
    public void Without_two_digit_groups_or_with_no_room_between_them_nothing_is_counted()
    {
        var (line, spans) = Build(Bars(170));
        Assert.Null(QuadrantStrokes.Count(spans.Where(s => s.Ch != "-").ToList(), line)); // no dash: the second group is not found
        Assert.Null(QuadrantStrokes.Count([], line));
        var (tight, tightSpans) = Build(Bars(170), group2: 120); // the groups nearly touch
        Assert.Null(QuadrantStrokes.Count(tightSpans, tight));
    }

    [Fact]
    public void A_ones_stem_inside_the_gaps_end_next_to_the_numeral_makes_the_count_uncertain()
    {
        // "4741 II 1234": the second group's 1 is a bare stem 8 px from the II, inside the gap because its frame runs late
        var (line, spans) = Build(Bars(180, 188), group2: 190, digits1: "4741", digits2: "1234", late: 8);
        Assert.Null(QuadrantStrokes.Count(spans, line)); // never III (the stem counted) and never a quiet II (it dropped)
    }

    [Fact]
    public void A_last_bar_of_a_III_crowding_the_next_digit_makes_the_count_uncertain()
    {
        // thin bars 5 px apart; the third ends 15 px before the gap's end, inside the zone where the next digit's ink may
        // begin, so only the two before it are counted bars and the third is a mark right beside them
        void Thin(SKCanvas canvas)
        {
            using var fill = Fill();
            foreach (var x in new[] { 222, 227, 232 }) canvas.DrawRect(new SKRect(x, 7, x + 2, 41), fill);
        }

        var (line, spans) = Build(Thin, group2: 240);
        Assert.Null(QuadrantStrokes.Count(spans, line)); // a quiet 2 would drop the third bar
    }

    [Fact]
    public void A_right_stroke_of_the_first_groups_last_digit_beside_the_numeral_makes_the_count_uncertain()
    {
        // the frame ends mid-glyph: the 6's right edge (118-121) lies inside the gap, 7 px from an I
        var (line, spans) = Build(Bars(128), leftShift: -10); // x0 falls at 112, mid-glyph
        Assert.Null(QuadrantStrokes.Count(spans, line)); // 2 would count the 6's edge, 1 would leave it unexplained
    }

    [Theory]
    [InlineData("\u2013")]
    [InlineData("\u2010")]
    [InlineData("\u2212")]
    public void The_dash_may_be_any_the_recogniser_knows(string dash)
    {
        var (line, spans) = Build(Bars(162, 170, 178));
        var swapped = spans.Select(sp => sp.Ch == "-" ? sp with { Ch = dash } : sp).ToList();
        Assert.Equal(3, QuadrantStrokes.Count(swapped, line));
    }

    [Fact]
    public void A_gap_too_narrow_to_check_for_other_ink_is_not_counted()
    {
        void IWithSmudge(SKCanvas canvas)
        {
            Bars(124)(canvas);
            using var fill = Fill();
            canvas.DrawCircle(136, 24, 6, fill);
        }

        var (line, spans) = Build(IWithSmudge, group2: 137); // gap of 32 px, under 0.7 of the height
        Assert.Null(QuadrantStrokes.Count(spans, line));
    }

    [Fact]
    public void Thai_digit_spans_are_counted_like_arabic_ones()
    {
        var (line, spans) = Build(Bars(162, 170, 178));
        var thai = spans.Select(s => s.Ch.Length == 1 && char.IsAsciiDigit(s.Ch[0]) ? s with { Ch = ((char)('๐' + (s.Ch[0] - '0'))).ToString() } : s).ToList();
        Assert.Equal(3, QuadrantStrokes.Count(thai, line));
    }

    [Fact]
    public void A_V_touching_the_next_digit_is_not_skipped_as_part_of_it()
    {
        // "7426 IV 3366-13" with the V not read and its right arm joined to the 8: the ink runs on from the gap's end for
        // far longer than the frame error, so it is not that digit's alone
        void IV(SKCanvas canvas)
        {
            Bars(190)(canvas);
            using var path = new SKPath();
            path.MoveTo(202, 8);
            path.LineTo(218, 40);
            path.LineTo(234, 8);
            using var paint = Stroke();
            canvas.DrawPath(path, paint);
        }

        var (line, spans) = Build(IV);
        Assert.Null(QuadrantStrokes.Count(spans, line));
    }

    [Fact]
    public void A_mark_between_two_counted_bars_that_is_not_counted_makes_the_count_uncertain()
    {
        // bar, a one-column speck, a thin bar-tall run that the speck marks as attached, bar: the chain is the two outer
        // bars, and the run between them must not be skipped just because it lies inside their span
        void Marked(SKCanvas canvas)
        {
            using var fill = Fill();
            canvas.DrawRect(new SKRect(158, 7, 162, 41), fill);
            canvas.DrawRect(new SKRect(162, 20, 163, 28), fill);
            canvas.DrawRect(new SKRect(164, 7, 166, 41), fill);
            canvas.DrawRect(new SKRect(168, 7, 172, 41), fill);
        }

        var (line, spans) = Build(Marked);
        Assert.Null(QuadrantStrokes.Count(spans, line));
    }

    [Theory]
    [InlineData("V")]
    [InlineData("v")]
    [InlineData("\u2163")] // Ⅳ
    [InlineData("\u2173")] // ⅳ
    [InlineData("\u2164")] // Ⅴ
    [InlineData("\u2174")] // ⅴ
    [InlineData("\u2165")] // Ⅵ
    [InlineData("\u2167")] // Ⅷ
    [InlineData("\u2176")] // ⅶ
    [InlineData("\u039D")] // Ν
    [InlineData("\u03BD")] // ν
    [InlineData("\u221A")] // √
    [InlineData("\u2713")] // ✓
    [InlineData("\u2714")] // ✔
    [InlineData("\u2611")] // ☑
    public void Every_form_of_V_the_recogniser_has_stops_the_count(string v)
    {
        var (line, spans) = Build(Bars(170), gapChars: ["I", v]);
        Assert.Null(QuadrantStrokes.Count(spans, line));
    }

    // A bar drawn shorter than the others: dark enough to be ink (at least 0.2 of the reference), too short to be a bar (0.5).
    private static void Faded(SKCanvas canvas, int x, int width)
    {
        using var fill = Fill();
        canvas.DrawRect(new SKRect(x, 17, x + width, 31), fill);
    }

    [Fact]
    public void A_faded_second_bar_next_to_a_bar_makes_the_count_uncertain()
    {
        void Draw(SKCanvas canvas)
        {
            Bars(162)(canvas);
            Faded(canvas, 168, 2);
        }

        var (line, spans) = Build(Draw);
        Assert.Null(QuadrantStrokes.Count(spans, line)); // a quiet I would lose the faded bar
    }

    [Fact]
    public void A_faded_middle_bar_between_two_counted_bars_makes_the_count_uncertain()
    {
        void Draw(SKCanvas canvas)
        {
            using var fill = Fill();
            canvas.DrawRect(new SKRect(163, 7, 165, 41), fill);
            Faded(canvas, 167, 2);
            canvas.DrawRect(new SKRect(171, 7, 173, 41), fill);
        }

        var (line, spans) = Build(Draw);
        Assert.Null(QuadrantStrokes.Count(spans, line)); // a quiet II would lose the middle bar
    }
}
