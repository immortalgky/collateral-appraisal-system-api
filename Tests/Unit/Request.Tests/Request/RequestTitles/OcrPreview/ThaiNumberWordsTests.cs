using Request.Application.Features.RequestTitles.OcrPreview;

namespace Request.Tests.Request.RequestTitles.OcrPreview;

/// <summary>The deed's area is read from the line spelled out in Thai words, because the printed numbers misread.</summary>
public class ThaiNumberWordsTests
{
    [Theory]
    [InlineData("สิบ", 10)]
    [InlineData("สิบเอ็ด", 11)]
    [InlineData("ยี่สิบ", 20)]
    [InlineData("ยี่สิบสอง", 22)]
    [InlineData("สามสิบห้า", 35)]
    [InlineData("หนึ่งร้อยสี่สิบเจ็ด", 147)]
    [InlineData("ห้าพันหนึ่งร้อย", 5100)]
    [InlineData("สองหมื่นสามพัน", 23000)]
    [InlineData("ศูนย์", 0)]
    public void Integers_in_words(string words, int expected) =>
        Assert.Equal(expected, ThaiNumberWords.ParseInteger(words));

    [Theory]
    [InlineData("")]
    [InlineData("สิบสิบ")] // a multiplier cannot repeat
    [InlineData("สองสาม")] // two digits in a row
    [InlineData("สิบแปดx")] // not a number word
    [InlineData("ร้อยสิบพัน")] // multipliers must fall
    public void Anything_not_fully_a_number_is_null(string words) =>
        Assert.Null(ThaiNumberWords.ParseInteger(words));

    [Fact]
    public void Square_wa_with_a_tenths_fraction()
    {
        var area = ThaiNumberWords.ParseArea("(สามสิบเจ็ดเศษสองส่วนสิบตารางวา)");
        Assert.Equal((0, 0, 37.2m), area);
    }

    [Fact]
    public void Rai_ngan_and_wa()
    {
        var area = ThaiNumberWords.ParseArea("(สิบสี่ไร่หนึ่งงานหกสิบเศษแปดส่วนสิบตารางวา)");
        Assert.Equal((14, 1, 60.8m), area);
    }

    [Fact]
    public void Whole_wa_hundredths_and_a_fraction_only()
    {
        Assert.Equal((0, 0, 100m), ThaiNumberWords.ParseArea("หนึ่งร้อยตารางวา"));
        Assert.Equal((0, 0, 12.05m), ThaiNumberWords.ParseArea("สิบสองเศษห้าส่วนร้อยตารางวา"));
        Assert.Equal((0, 0, 0.5m), ThaiNumberWords.ParseArea("เศษห้าส่วนสิบตารางวา"));
    }

    [Fact]
    public void Rai_only_has_zero_ngan_and_wa()
    {
        Assert.Equal((3, 0, 0m), ThaiNumberWords.ParseArea("(สามไร่)"));
    }

    [Theory]
    [InlineData("(สามสิบเจ็ดเศษสองส่วนสิบตารางว)")] // one letter garbled: not read, never guessed
    [InlineData("(สามสิบเจ็ดเศษสองส่วนสิบ)")] // no unit
    [InlineData("(หนึ่งไร่สี่งานตารางวา)")] // ngan above 3
    [InlineData("(สี่ร้อยตารางวา)")] // wa of 400 or more is a rai
    [InlineData("(สิบเศษสิบส่วนสิบตารางวา)")] // numerator not below the denominator
    [InlineData("ที่ดินแปลงนี้มีเนื้อที่ประมาณ ๓๗๒ ตารางวา")] // the printed numbers are not words
    public void Unreadable_or_impossible_areas_are_null(string text) =>
        Assert.Null(ThaiNumberWords.ParseArea(text));

    [Fact]
    public void Format_has_no_trailing_zeros()
    {
        Assert.Equal("37.2", ThaiNumberWords.Format(37.20m));
        Assert.Equal("40", ThaiNumberWords.Format(40m));
        Assert.Equal("0.5", ThaiNumberWords.Format(0.5m));
    }
}
