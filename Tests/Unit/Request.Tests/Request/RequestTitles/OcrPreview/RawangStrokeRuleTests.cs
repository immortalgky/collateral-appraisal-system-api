using System.Numerics;
using Request.Application.Features.RequestTitles.OcrPreview;
using Request.Infrastructure.Ocr;

namespace Request.Tests.Request.RequestTitles.OcrPreview;

/// <summary>How a stroke count (FABRICATED values) amends a parsed rawang: the value, and when it stays "Read".</summary>
public class RawangStrokeRuleTests
{
    private static readonly OcrLine[] Source =
        [new("7421 I 3366-13", 0.9f, [new Vector2(0, 0), new Vector2(10, 0), new Vector2(10, 10), new Vector2(0, 10)], 1)];

    private static ParsedField Field(string value, string status = OcrFieldStatus.Read) => new(value, status, Source);

    [Theory]
    [InlineData("7421 I 3366-13", 1)]
    [InlineData("7421 II 3366-13", 2)]
    [InlineData("7421 III 3366-13", 3)]
    public void A_count_equal_to_the_ocrs_own_quadrant_changes_nothing(string value, int strokes)
    {
        var result = DeedParser.ApplyQuadrantStrokes(Field(value), strokes);
        Assert.Equal(value, result.Value);
        Assert.Equal(OcrFieldStatus.Read, result.Status);
    }

    [Theory]
    [InlineData("7421 I 3366-13", 3, "7421 III 3366-13")]
    [InlineData("7421 II 3366-13", 3, "7421 III 3366-13")]
    [InlineData("7421 III 3366-13", 2, "7421 II 3366-13")]
    [InlineData("7421 II 3366-13", 1, "7421 I 3366-13")]
    public void A_different_count_replaces_the_quadrant_and_asks_the_user_to_check(string value, int strokes, string expected)
    {
        var result = DeedParser.ApplyQuadrantStrokes(Field(value), strokes);
        Assert.Equal(expected, result.Value);
        Assert.Equal(OcrFieldStatus.Uncertain, result.Status);
        Assert.Same(Source, result.Source);
    }

    [Theory]
    [InlineData("74211I 3366-13,3364-1", "7421 III 3366-13,3364-1")]      // quadrant glued to the first group
    [InlineData("7421 . 3366-13", "7421 III 3366-13")]                    // a dot where the quadrant is
    [InlineData("7421 3366-13", "7421 III 3366-13")]                      // quadrant lost altogether
    [InlineData("7421 lI 3366-13,336'-11", "7421 III 3366-13,336'-11")]   // the rest of the value stays as it was read
    public void A_glued_or_missing_quadrant_is_filled_from_the_count_as_a_suggestion(string value, string expected)
    {
        var result = DeedParser.ApplyQuadrantStrokes(Field(value, OcrFieldStatus.Uncertain), 3);
        Assert.Equal(expected, result.Value);
        Assert.Equal(OcrFieldStatus.Uncertain, result.Status);
    }

    [Fact]
    public void An_uncertain_value_stays_uncertain_even_when_the_count_agrees()
    {
        var result = DeedParser.ApplyQuadrantStrokes(Field("7421 III 3366-13,3364-1", OcrFieldStatus.Uncertain), 3);
        Assert.Equal("7421 III 3366-13,3364-1", result.Value);
        Assert.Equal(OcrFieldStatus.Uncertain, result.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(4)]
    public void An_untrustworthy_count_leaves_the_field_exactly_as_read(int? strokes)
    {
        var field = Field("7421 I 3366-13");
        Assert.Same(field, DeedParser.ApplyQuadrantStrokes(field, strokes));
    }

    [Theory]
    [InlineData("7421 IV 3366-13")]
    [InlineData("7421 V 3366-13")]
    [InlineData("7421 \u2163 3366-13")] // Ⅳ
    [InlineData("7421 \u2173 3366-13")] // ⅳ
    [InlineData("7421 \u2164 3366-13")] // Ⅴ
    [InlineData("7421 \u2174 3366-13")] // ⅴ
    public void An_IV_is_never_turned_into_I(string value)
    {
        var field = Field(value);
        Assert.Same(field, DeedParser.ApplyQuadrantStrokes(field, 1));
    }

    [Theory]
    [InlineData("7421.1 3366x")]
    [InlineData("not a sheet")]
    public void A_value_that_is_not_a_sheet_reference_is_never_touched(string value)
    {
        var field = Field(value, OcrFieldStatus.Uncertain);
        Assert.Same(field, DeedParser.ApplyQuadrantStrokes(field, 2));
    }

    [Fact]
    public void A_field_without_a_value_is_returned_as_it_is()
    {
        Assert.Same(ParsedField.NotFound, DeedParser.ApplyQuadrantStrokes(ParsedField.NotFound, 3));
    }

    private static OcrLine Line(float x, string text) =>
        new(text, 0.9f, [new Vector2(x, 0), new Vector2(x + 20 * text.Length, 0), new Vector2(x + 20 * text.Length, 40), new Vector2(x, 40)], 1);

    [Theory]
    [InlineData("7421 I v 3366-13")]
    [InlineData("7421 I \u2163 3366-13")] // Ⅳ
    [InlineData("7421 I \u2173 3366-13")] // ⅳ
    [InlineData("7421 I \u03BD 3366-13")] // ν
    [InlineData("7421 I \u221A 3366-13")] // √
    [InlineData("7421 I \u2713 3366-13")] // ✓
    [InlineData("7421 I \u2714 3366-13")] // ✔
    [InlineData("7421 I \u2611 3366-13")] // ☑
    public void A_V_the_value_filter_strips_still_stops_the_count_when_the_field_comes_from_Parse(string valueLine)
    {
        // the filter keeps only digits, dashes, I and an ASCII V, so these read as a clean "7421 I 3366-13"; the line says otherwise
        var field = DeedParser.Parse([Line(460, "ระวาง"), Line(570, valueLine)], 2480).Fields["rawang"];
        Assert.Equal("7421 I 3366-13", field.Value);
        Assert.Same(field, DeedParser.ApplyQuadrantStrokes(field, 3));
    }

    [Theory]
    [InlineData("74216 III 3366-13")]    // a digit the first group lost would be dropped by the rewrite
    [InlineData("7421 3 II 3366-13")]
    [InlineData("7421 x 3366-13")]
    [InlineData("74211 III 3366-13")]    // slot "1III": a digit beside the numeral
    [InlineData("7421 III 13366-13")]    // slot "III1"
    public void A_quadrant_slot_holding_anything_but_bars_and_dots_is_left_as_read(string value)
    {
        var field = Field(value, OcrFieldStatus.Uncertain);
        Assert.Same(field, DeedParser.ApplyQuadrantStrokes(field, 3));
    }

    [Fact]
    public void The_glued_quadrant_is_still_rewritten()
    {
        Assert.Equal("7421 III 3366-13", DeedParser.ApplyQuadrantStrokes(Field("74211I 3366-13", OcrFieldStatus.Uncertain), 3).Value);
    }

    [Fact]
    public void A_dot_where_the_quadrant_is_reaches_the_rule_from_Parse_and_is_rewritten()
    {
        // not a full rawang shape, so the field is the text as read, dot included
        var field = DeedParser.Parse([Line(460, "ระวาง"), Line(570, "7421 . 3366-13")], 2480).Fields["rawang"];
        Assert.Equal("7421 . 3366-13", field.Value);
        Assert.Equal("7421 III 3366-13", DeedParser.ApplyQuadrantStrokes(field, 3).Value);
    }
}
