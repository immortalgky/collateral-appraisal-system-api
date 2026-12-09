using System.Numerics;
using Request.Application.Features.RequestTitles.OcrPreview;
using Request.Infrastructure.Ocr;

namespace Request.Tests.Request.RequestTitles.OcrPreview;

/// <summary>A rawang value that the reading order put on another row than its label (FABRICATED text and positions).</summary>
public class RawangBesideLabelTests
{
    private const double PageWidth = 2480;

    private static OcrLine Line(int row, float x, float y, string text, string? drop = null) =>
        new(text, 0.9f, [new Vector2(x, y), new Vector2(x + 20 * text.Length, y), new Vector2(x + 20 * text.Length, y + 40), new Vector2(x, y + 40)], row, drop);

    [Fact]
    public void A_value_on_the_row_above_the_label_but_at_its_height_is_still_the_value()
    {
        // the value (row 6, y 459-499) overlaps the label (row 7, y 470-510) and stands right of it
        var rawang = DeedParser.Parse([Line(6, 437, 459, "7421 IV 3366"), Line(7, 337, 470, "ระวาง")], PageWidth).Fields["rawang"];
        Assert.Equal("7421 IV 3366", rawang.Value);
        Assert.Equal(OcrFieldStatus.Uncertain, rawang.Status); // no sub-sheet: not a full rawang shape, so a suggestion
        Assert.Equal(2, rawang.Source!.Count);                 // label and value, so the crop shows both
    }

    [Fact]
    public void A_line_below_the_label_or_left_of_it_is_not_its_value()
    {
        var below = DeedParser.Parse([Line(7, 337, 470, "ระวาง"), Line(8, 437, 600, "7421 IV 3366")], PageWidth).Fields["rawang"];
        Assert.Equal(OcrFieldStatus.NotFound, below.Status);
        var left = DeedParser.Parse([Line(6, 100, 459, "7421 IV 3366"), Line(7, 700, 470, "ระวาง")], PageWidth).Fields["rawang"];
        Assert.Equal(OcrFieldStatus.NotFound, left.Status);
    }

    [Fact]
    public void A_faint_line_beside_the_label_is_never_a_value()
    {
        var rawang = DeedParser.Parse([Line(6, 437, 459, "7421 IV 3366", "low_confidence"), Line(7, 337, 470, "ระวาง")], PageWidth).Fields["rawang"];
        Assert.Equal(OcrFieldStatus.NotFound, rawang.Status);
    }

    [Fact]
    public void The_value_on_the_labels_own_row_still_wins()
    {
        var rawang = DeedParser.Parse([Line(6, 437, 459, "1111 I 2222-3"), Line(7, 337, 470, "ระวาง"), Line(7, 437, 470, "7421 I 3366-2")], PageWidth).Fields["rawang"];
        Assert.Equal("7421 I 3366-2", rawang.Value);
        Assert.Equal(OcrFieldStatus.Read, rawang.Status);
    }

    [Fact]
    public void A_look_alike_label_with_a_value_beside_it_never_out_ranks_the_real_labels_own_tail()
    {
        // "ระหว่าง" is one slip from "ระวาง" and has a long digit line on another row at its height; the real row's tail is odd-shaped
        var parsed = DeedParser.Parse(
            [Line(0, 500, 90, "1111 2222 3333 4444"), Line(1, 337, 100, "ระหว่าง"),
             Line(3, 337, 300, "ระวาง"), Line(3, 500, 300, "7421.1 3366-27,4")], PageWidth);
        Assert.Equal("7421.1 3366-27,4", parsed.Fields["rawang"].Value);
        Assert.Equal(OcrFieldStatus.Uncertain, parsed.Fields["rawang"].Status);
    }
}
