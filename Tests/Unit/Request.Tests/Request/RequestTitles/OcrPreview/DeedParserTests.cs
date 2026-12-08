using System.Numerics;
using Request.Application.Features.RequestTitles.OcrPreview;
using Request.Infrastructure.Ocr;

namespace Request.Tests.Request.RequestTitles.OcrPreview;

/// <summary>
/// The deed parser on FABRICATED OCR text: made-up names and numbers, garbled the way the model garbles
/// labels. No real deed content belongs in this repository.
/// </summary>
public class DeedParserTests
{
    private const double PageWidth = 2480;

    private static OcrLine Line(int row, float x, string text, float y = 0) =>
        new(text, 0.9f, [new Vector2(x, y), new Vector2(x + 20 * text.Length, y), new Vector2(x + 20 * text.Length, y + 40), new Vector2(x, y + 40)], row);

    // One deed front, as the engine reads it: a label and its value are often separate lines of the same row.
    private static List<OcrLine> Front() =>
    [
        Line(0, 500, "กระทรวงมหาดไทย กรมที่ดิน กระทรวงมหาดไทย"),
        Line(0, 100, "ดใหบ กรบที่คิน"), // header text that a one-letter-slip match takes for "ให้แก่"
        Line(1, 460, "ระวาง"), Line(1, 570, "7421 I 3366-2"),
        Line(2, 460, "เลขทตน๔๕๖"),
        Line(3, 1635, "เล่ม ๘๘๑๒ หนา ๓๔"),
        Line(4, 460, "หน่าสำารวจ ๗๗๘๘"), Line(4, 1640, "อำเภอ เมืองจำลอง"),
        Line(4, 2200, "หน้าสำรวจ ๑๑๑"), // sidebar: the PARENT deed's survey number
        Line(5, 460, "ตำบล"), Line(5, 570, "บ้านสมมติ"), Line(5, 950, "เป็นหนังสือสำคัญแสดงกรรมสิทธิ์"), Line(5, 1640, "จังหวัด จำลองใหม่"),
        Line(6, 940, "ออกโดยอาศัยอำนาจตามประมวลกฎหมายที่ดิน"),
        Line(7, 460, "ให้แก่ นายตัวอย่าง ทดสอบ สัญชาติ ไทย"),
        Line(8, 460, "ตำบล ใต้ลาย อำเภอ ทดลอง จังหวัด อื่นๆ"), // the OWNER's address, below the owner line
        Line(9, 1100, "(สามสิบเจ็ดเศษสองส่วนสิบตารางวา)"),
    ];

    [Fact]
    public void Fields_are_read_from_their_labels()
    {
        var deed = DeedParser.Parse(Front(), PageWidth);
        string? V(string key) => deed.Fields[key].Value;

        Assert.Equal("DEED", V("titleType"));
        Assert.Equal("7421 I 3366-2", V("rawang")); // the quadrant stays a Roman numeral
        Assert.Equal("456", V("landParcelNumber"));
        Assert.Equal("7788", V("surveyNumber")); // the sidebar's 111 is ignored
        Assert.Equal("8812", V("bookNumber"));
        Assert.Equal("34", V("pageNumber"));
        Assert.Equal(("0", "0", "37.2"), (V("areaRai"), V("areaNgan"), V("areaSquareWa")));
        Assert.Equal(OcrFieldStatus.Read, deed.Fields["areaSquareWa"].Status);
    }

    [Fact]
    public void The_parent_deed_sidebar_is_ignored_but_the_right_hand_column_is_not()
    {
        // pageWidth 2480: the sidebar starts at 84 % (2083), the right-hand column at 66 % (1635)
        var lines = new List<OcrLine>
        {
            Line(3, 1635, "เล่ม ๘๘๑๒ หนา ๓๔"),
            Line(4, 1640, "อำเภอ เมืองจำลอง"),
            Line(4, 460, "หน้าสำรวจ ๗๗๘๘"),
            Line(4, 2083, "หน้าสำรวจ ๑๑๑"), // sidebar (parent deed), reading order puts it after
            Line(3, 2083, "เล่ม ๕"),
            Line(5, 1640, "จังหวัด จำลองใหม่"),
            Line(6, 940, "ออกโดยอาศัยอำนาจตามประมวลกฎหมายที่ดิน"),
        };
        var deed = DeedParser.Parse(lines, PageWidth);
        Assert.Equal("7788", deed.Fields["surveyNumber"].Value);
        Assert.Equal(("8812", "34"), (deed.Fields["bookNumber"].Value, deed.Fields["pageNumber"].Value));
        Assert.Equal("เมืองจำลอง", deed.DistrictName);
        Assert.Equal("จำลองใหม่", deed.ProvinceName);
    }

    [Fact]
    public void Owner_is_a_suggestion_only_and_stops_at_nationality()
    {
        var owner = DeedParser.Parse(Front(), PageWidth).Fields["ownerName"];
        Assert.Equal("นายตัวอย่าง ทดสอบ", owner.Value);
        Assert.Equal(OcrFieldStatus.Uncertain, owner.Status);
    }

    [Fact]
    public void Title_address_comes_from_the_block_above_the_owner()
    {
        var deed = DeedParser.Parse(Front(), PageWidth);
        Assert.Equal("บ้านสมมติ", deed.SubDistrictName);
        Assert.Equal("เมืองจำลอง", deed.DistrictName);
        Assert.Equal("จำลองใหม่", deed.ProvinceName); // not "อื่นๆ", the owner's province
    }

    [Fact]
    public void Without_the_dividing_clause_the_address_is_left_empty()
    {
        var lines = Front().Where(l => !l.Text.StartsWith("ออกโดย") && !l.Text.StartsWith("ให้แก่")).ToList();
        var deed = DeedParser.Parse(lines, PageWidth);
        Assert.Null(deed.SubDistrictName);
        Assert.Null(deed.DistrictName);
        Assert.Null(deed.ProvinceName);
    }

    [Fact]
    public void Thai_digits_become_arabic_and_odd_rawang_is_only_a_suggestion()
    {
        var lines = new List<OcrLine>
        {
            Line(1, 460, "ระวาง ๗๔๒๑ I ๓๓๖๖-๒"),
            Line(2, 460, "เลขทตน๔๕๖"),
        };
        var plain = DeedParser.Parse(lines, PageWidth);
        Assert.Equal("7421 I 3366-2", plain.Fields["rawang"].Value);
        Assert.Equal(OcrFieldStatus.Read, plain.Fields["rawang"].Status);

        var odd = DeedParser.Parse([Line(1, 460, "ระวาง 7421.1 3366-27,4")], PageWidth).Fields["rawang"];
        Assert.Equal(OcrFieldStatus.Uncertain, odd.Status);
        Assert.Equal("7421.1 3366-27,4", odd.Value); // not a rawang shape: the text as it was read
    }

    [Theory]
    [InlineData("7421 I 3366-2", "7421 I 3366-2")]
    [InlineData("7421 1 3366-2", "7421 I 3366-2")]
    [InlineData("7421 l 3366-2", "7421 I 3366-2")]
    [InlineData("7421 | 3366-2", "7421 I 3366-2")]
    [InlineData("7421 ! 3366-2", "7421 I 3366-2")]
    [InlineData("7421 II 3366-2", "7421 II 3366-2")]
    [InlineData("7421 11 3366-2", "7421 II 3366-2")]
    [InlineData("7421 ll 3366-2", "7421 II 3366-2")]
    [InlineData("7421 111 3366-2", "7421 III 3366-2")]
    [InlineData("7421 III 3366-2", "7421 III 3366-2")]
    [InlineData("7421 IV 3366-2", "7421 IV 3366-2")]
    [InlineData("7421 1V 3366-2", "7421 IV 3366-2")]
    [InlineData("7421 lV 3366-2", "7421 IV 3366-2")]
    [InlineData("742111 3366-2", "7421 II 3366-2")] // spaces lost by OCR
    public void Rawang_quadrant_is_a_roman_numeral(string ocr, string expected)
    {
        var field = DeedParser.Parse([Line(1, 460, "ระวาง " + ocr)], PageWidth).Fields["rawang"];
        Assert.Equal(expected, field.Value);
        Assert.Equal(OcrFieldStatus.Read, field.Status);
    }

    [Theory]
    [InlineData("7421 X 3366-2")] // not a quadrant
    [InlineData("7421 1111 3366-2")] // not a valid numeral
    [InlineData("7421 I 33662")] // no dash
    public void Rawang_with_an_unrecognisable_quadrant_or_shape_is_only_a_suggestion(string ocr)
    {
        var field = DeedParser.Parse([Line(1, 460, "ระวาง " + ocr)], PageWidth).Fields["rawang"];
        Assert.Equal(OcrFieldStatus.Uncertain, field.Status);
        Assert.NotNull(field.Value);
    }

    // The rawang's value is the text after its own label, up to the next label or the left column's edge.

    [Theory]
    [InlineData("ฟิจที ๒๒๗๐๐")] // the deed-number box, drawn into the rawang's row by skew
    [InlineData("๕๙๐๔๐")]
    public void Rawang_never_takes_the_line_the_deed_number_box_is_read_from(string box)
    {
        var parsed = DeedParser.Parse(
            [Line(4, 359, "ระวาง", 550), Line(4, 1518, box, 540), Line(5, 1521, "เส่ม ๒๗", 610)], PageWidth);
        Assert.Equal(OcrFieldStatus.NotFound, parsed.Fields["rawang"].Status);
    }

    [Fact]
    public void Rawang_stops_at_the_next_label()
    {
        var rawang = DeedParser.Parse([Line(1, 359, "ระวาง"), Line(1, 600, "เลขที่"), Line(1, 800, "22700")], PageWidth).Fields["rawang"];
        Assert.Equal(OcrFieldStatus.NotFound, rawang.Status);

        var own = DeedParser.Parse([Line(1, 359, "ระวาง"), Line(1, 600, "7421 I 3366-2"), Line(1, 1000, "เล่ม ๒๗")], PageWidth).Fields["rawang"];
        Assert.Equal("7421 I 3366-2", own.Value); // the value before the label is kept
    }

    [Fact]
    public void A_line_another_field_took_is_not_also_the_rawang()
    {
        // เส่ม is one slip from เล่ม, so the book field reads "27" from this line; it cannot also be the rawang
        var parsed = DeedParser.Parse([Line(1, 359, "ระวาง"), Line(1, 800, "เส่ม ๒๗ หนา ๑๒")], PageWidth);
        Assert.Equal("27", parsed.Fields["bookNumber"].Value);
        Assert.Equal(OcrFieldStatus.NotFound, parsed.Fields["rawang"].Status);
    }

    [Fact]
    public void An_unfamiliar_sheet_format_in_the_rawangs_own_place_is_kept_as_a_suggestion()
    {
        var rawang = DeedParser.Parse([Line(1, 359, "ระวาง"), Line(1, 600, "๕๐๓๖ ก ๖๐๒๘")], PageWidth).Fields["rawang"];
        Assert.Equal(OcrFieldStatus.Uncertain, rawang.Status);
        Assert.Equal("5036 ก 6028", rawang.Value); // as read, not tidied
    }

    [Fact]
    public void A_stray_comma_in_the_rawang_is_dropped_but_a_comma_between_digits_stays()
    {
        Assert.Equal("5036 I 6028-3", DeedParser.Parse([Line(1, 460, "ระวาง"), Line(1, 600, "5036 I, 6028-3,")], PageWidth).Fields["rawang"].Value);
        Assert.Equal("5036 1 6028-37,4", DeedParser.Parse([Line(1, 460, "ระวาง"), Line(1, 600, "5036 1 6028-37,4")], PageWidth).Fields["rawang"].Value);
    }

    private static OcrLine Dropped(int row, float x, string text, string reason, float conf = 0.8f) =>
        Line(row, x, text) with { Confidence = conf, DropReason = reason };

    [Fact]
    public void A_parcel_label_and_value_on_a_line_dropped_as_garbled_thai_is_read_as_a_suggestion()
    {
        var parsed = DeedParser.Parse([Line(1, 460, "ระวาง"), Line(1, 600, "7421 I 3366-2")], PageWidth,
            [Dropped(2, 460, "เลจทีิ่น ๑๒๗", "invalid_thai")]);
        Assert.Equal("127", parsed.Fields["landParcelNumber"].Value);
        Assert.Equal(OcrFieldStatus.Uncertain, parsed.Fields["landParcelNumber"].Status); // not sure the digits are clean
        Assert.NotNull(parsed.Fields["landParcelNumber"].Source);

        // only the engine's garbled-Thai drop counts: a line dropped for low confidence or being too short gives no value
        var faint = DeedParser.Parse([Line(1, 460, "ระวาง")], PageWidth, [Dropped(2, 460, "เลขทตน ๑๒๗", "low_confidence", 0.5f)]);
        Assert.Equal(OcrFieldStatus.NotFound, faint.Fields["landParcelNumber"].Status);
    }

    [Fact]
    public void A_parcel_value_taken_from_a_kept_line_next_to_a_garbled_label_is_still_read()
    {
        var parsed = DeedParser.Parse([Line(2, 460, "เลขทตน"), Line(2, 700, "๑๒๗")], PageWidth);
        Assert.Equal(("127", OcrFieldStatus.Read), (parsed.Fields["landParcelNumber"].Value, parsed.Fields["landParcelNumber"].Status));
    }

    [Fact]
    public void The_owner_is_read_from_a_line_below_the_confidence_cut_as_a_suggestion()
    {
        var lines = new List<OcrLine> { Line(6, 940, "ออกโดยอาศัยอำนาจตามประมวลกฎหมายที่ดิน") };
        var parsed = DeedParser.Parse(lines, PageWidth, [Dropped(7, 460, "ให้เก่ บรัทตัวอย่าง จำกัดสัญศาติ", "low_confidence", 0.74f)]);
        Assert.Equal(OcrFieldStatus.Uncertain, parsed.Fields["ownerName"].Status);
        Assert.StartsWith("บรัทตัวอย่าง", parsed.Fields["ownerName"].Value);
        Assert.NotNull(parsed.Fields["ownerName"].Source); // a crop to correct it from
    }

    // ── Book, page and owner when label and value are separate lines ───────────────

    [Fact]
    public void The_book_is_not_taken_from_the_parcel_label_that_a_skewed_scan_put_on_the_same_row()
    {
        // one reading row holds the parcel (left) and เล่ม/หน้า (right); the faint parcel label starts with "เล" like เล่ม
        var parsed = DeedParser.Parse(
            [Line(10, 520, "๗๓๐"), Line(10, 1605, "เล่ม"), Line(10, 1702, "๑๘๐๙ี"), Line(10, 1849, "หน่า"), Line(10, 1946, "๓๔")], PageWidth,
            [Dropped(10, 364, "เลขท่ติน", "low_confidence", 0.79f)]);
        Assert.Equal("1809", parsed.Fields["bookNumber"].Value);
        Assert.Equal("34", parsed.Fields["pageNumber"].Value);
        Assert.Equal("730", parsed.Fields["landParcelNumber"].Value);
    }

    [Fact]
    public void A_garbled_deed_number_label_is_not_the_book_label()
    {
        var parsed = DeedParser.Parse([Line(10, 1596, "เลซท", 448), Line(10, 1772, "๑๘๐๗๖๕", 445), Line(12, 1592, "เส่ม ๑๘๐๘ หน้า ๖๙", 509)], PageWidth);
        Assert.Equal(("1808", "69"), (parsed.Fields["bookNumber"].Value, parsed.Fields["pageNumber"].Value));
    }

    [Fact]
    public void The_page_number_is_found_by_position_when_its_label_sits_on_another_reading_row()
    {
        var parsed = DeedParser.Parse([Line(10, 1619, "เล่ม ๒๐๔๙", 560), Line(10, 1969, "๖๗", 560), Line(11, 1863, "หนา", 570)], PageWidth);
        Assert.Equal(("2049", "67"), (parsed.Fields["bookNumber"].Value, parsed.Fields["pageNumber"].Value));
    }

    [Fact]
    public void A_page_number_at_the_edge_of_the_column_is_read_when_the_label_ends_the_book_line()
    {
        // "เล่ม ๒๐๐๓ หนา" then the number as its own line at 80 % of the page width (past the sidebar cut)
        var parsed = DeedParser.Parse([Line(9, 1619, "เล่ม ๒๐๐๓ หนา", 562), Line(9, 1984, "๔๒", 562)], PageWidth);
        Assert.Equal(("2003", "42"), (parsed.Fields["bookNumber"].Value, parsed.Fields["pageNumber"].Value));
    }

    [Fact]
    public void A_page_label_with_no_number_next_to_it_leaves_the_page_empty()
    {
        var parsed = DeedParser.Parse([Line(9, 1619, "เล่ม ๒๐๐๓ หนา", 562), Line(12, 1984, "๔๒", 900)], PageWidth); // the number is on another line of the form
        Assert.Equal("2003", parsed.Fields["bookNumber"].Value);
        Assert.Equal(OcrFieldStatus.NotFound, parsed.Fields["pageNumber"].Status);
    }

    [Fact]
    public void The_survey_label_on_the_left_is_never_the_page_label()
    {
        var parsed = DeedParser.Parse([Line(10, 1619, "เล่ม ๒๐๔๙", 560), Line(11, 460, "หน้าสำรวจ ๗๗๘๘", 570)], PageWidth);
        Assert.Equal("2049", parsed.Fields["bookNumber"].Value);
        Assert.Equal(OcrFieldStatus.NotFound, parsed.Fields["pageNumber"].Status);
        Assert.Equal("7788", parsed.Fields["surveyNumber"].Value);
    }

    [Fact]
    public void An_owner_name_on_its_own_line_next_to_the_label_is_read_up_to_the_nationality()
    {
        var parsed = DeedParser.Parse(
        [
            Line(17, 905, "ออกโดยอาศัยอำนาจตามประมวลกฎหมายที่ดิน"),
            Line(18, 425, "ห้แก"), Line(18, 523, "บริษัทตัวอย่าง จำกัด"), Line(18, 1149, "สัญชาติ ไทย"), Line(18, 1539, "อยู่บ้านเลขที่ ๑๒๓"),
        ], PageWidth);
        var owner = parsed.Fields["ownerName"];
        Assert.Equal(("บริษัทตัวอย่าง จำกัด", OcrFieldStatus.Uncertain), (owner.Value, owner.Status));
        Assert.Equal(2, owner.Source!.Count); // the label and the name: the crop covers both
    }

    [Fact]
    public void An_owner_label_with_no_name_after_it_leaves_the_owner_empty()
    {
        var parsed = DeedParser.Parse([Line(17, 905, "ออกโดยอาศัยอำนาจตามประมวลกฎหมายที่ดิน"), Line(18, 425, "ให้แก่"), Line(18, 1149, "สัญชาติ ไทย")], PageWidth);
        Assert.Equal(OcrFieldStatus.NotFound, parsed.Fields["ownerName"].Status);
    }

    // ── District under เล่ม ──────────────────────────────────────────────────

    private static ParsedDeed Address(params OcrLine[] around) => DeedParser.Parse(
        [Line(6, 940, "ออกโดยอาศัยอำนาจตามประมวลกฎหมายที่ดิน", 700), Line(1, 460, "ตำบล บ้านสมมติ", 440), .. around], PageWidth);

    [Fact]
    public void A_district_whose_label_is_unreadable_is_taken_from_the_line_under_the_book_line()
    {
        var deed = Address(Line(2, 1648, "เล่ม ๒๑๓๗ หน้า ๙๗", 400), Line(3, 1648, "ำเกจ เมืองตัวอย่าง", 450), Line(4, 1644, "จังหวัดจำลอง", 500));
        Assert.Equal("เมืองตัวอย่าง", deed.DistrictName);
        Assert.Equal("บ้านสมมติ", deed.SubDistrictName);
        Assert.Equal("จำลอง", deed.ProvinceName);
    }

    [Theory]
    [InlineData("จังหวัดจำลอง")] // the line under is the province, not a district: nothing is taken
    [InlineData("เมืองตัวอย่าง")] // no label-like first word
    [InlineData("กขคงจฉชซฌ เมืองตัวอย่าง")] // first word too long to be a label
    public void The_line_under_the_book_line_is_not_a_district_unless_it_looks_like_one(string below)
    {
        var deed = Address(Line(2, 1648, "เล่ม ๒๑๓๗ หน้า ๙๗", 400), Line(3, 1648, below, 450));
        Assert.Null(deed.DistrictName);
    }

    [Fact]
    public void A_garbled_subdistrict_label_before_an_exact_province_label_is_not_skipped()
    {
        var lines = new List<OcrLine>
        {
            Line(6, 940, "ออกโดยอาศัยอำนาจตามประมวลกฎหมายที่ดิน", 700),
            Line(2, 424, "ตำยล", 696), Line(2, 587, "ราชาเทวะ", 709), Line(2, 1628, "จังหวัด", 715), Line(2, 1772, "สมุทรปราการ", 712),
        };
        var deed = DeedParser.Parse(lines, PageWidth);
        Assert.Equal(("ราชาเทวะ", "สมุทรปราการ"), (deed.SubDistrictName, deed.ProvinceName));
    }

    [Fact]
    public void A_district_found_by_its_label_wins_over_the_position_rule()
    {
        var deed = Address(Line(2, 1648, "เล่ม ๒๑๓๗ หน้า ๙๗", 400), Line(3, 1648, "ำเกจ เมืองผิด", 450), Line(5, 460, "อำเภอ เมืองถูก", 470));
        Assert.Equal("เมืองถูก", deed.DistrictName);
    }

    [Fact]
    public void A_label_without_a_number_leaves_the_field_empty()
    {
        var deed = DeedParser.Parse([Line(1, 460, "เลขทตน"), Line(1, 570, "ตำบล"), Line(2, 460, "หน้าสำรวจ")], PageWidth);
        Assert.Null(deed.Fields["landParcelNumber"].Value);
        Assert.Equal(OcrFieldStatus.NotFound, deed.Fields["landParcelNumber"].Status);
        Assert.Null(deed.Fields["surveyNumber"].Value);
    }

    [Fact]
    public void A_faint_label_can_anchor_a_value_read_from_a_kept_line()
    {
        var faint = new OcrLine("เลๆทดิน", 0.7f, Line(2, 460, "เลๆทดิน").Box, 2, "low_confidence");
        var deed = DeedParser.Parse([Line(2, 620, "๓๙๔")], PageWidth, [faint]);
        Assert.Equal("394", deed.Fields["landParcelNumber"].Value);

        // ... but a faint line never supplies the value itself, and without a kept value there is nothing
        var faintValue = new OcrLine("เลขทดิน ๓๙๔", 0.7f, Line(2, 460, "เลขทดิน ๓๙๔").Box, 2, "low_confidence");
        Assert.Null(DeedParser.Parse([], PageWidth, [faintValue]).Fields["landParcelNumber"].Value);
    }

    [Fact]
    public void The_deed_number_box_is_not_mistaken_for_book_or_parcel()
    {
        // "เลขที่ ๗๓๑๙๔๒" is the deed's own number, not เล่ม and not เลขที่ดิน.
        var deed = DeedParser.Parse([Line(3, 1635, "เลขที่ ๗๓๑๙๔๒")], PageWidth);
        Assert.Null(deed.Fields["bookNumber"].Value);
        Assert.Null(deed.Fields["landParcelNumber"].Value);
    }

    [Fact]
    public void Book_loses_its_first_letter_but_still_reads()
    {
        var deed = DeedParser.Parse([Line(3, 1635, "ล่ม ๖๖๐๔ หน้า ๑๙")], PageWidth);
        Assert.Equal("6604", deed.Fields["bookNumber"].Value);
        Assert.Equal("19", deed.Fields["pageNumber"].Value);
    }

    [Fact]
    public void Area_numbers_without_words_are_only_a_suggestion_kept_as_read()
    {
        var guess = DeedParser.Parse([Line(9, 800, "ที่ดินแปลงนี้มีเนื้อที่ประมาณ ๒ งาน ๑๔๐ ตารางวา")], PageWidth);
        Assert.Equal("2", guess.Fields["areaNgan"].Value);
        Assert.Equal("140", guess.Fields["areaSquareWa"].Value);
        Assert.Equal(OcrFieldStatus.Uncertain, guess.Fields["areaSquareWa"].Status);
        Assert.Equal(OcrFieldStatus.NotFound, guess.Fields["areaRai"].Status);

        // no range check and no reformatting: a figure over 400 or with a trailing zero comes back as it was read
        var odd = DeedParser.Parse([Line(9, 800, "เนื้อที่ ๔๐๕๐ ตารางวา")], PageWidth).Fields["areaSquareWa"];
        Assert.Equal(("4050", OcrFieldStatus.Uncertain), (odd.Value, odd.Status));
        Assert.Equal("18.90", DeedParser.Parse([Line(9, 800, "เนื้อที่ ๑๘.๙๐ ตารางวา")], PageWidth).Fields["areaSquareWa"].Value);
    }

    [Fact]
    public void An_area_sentence_cut_into_two_lines_is_joined_and_a_half_sentence_is_never_read()
    {
        var joined = DeedParser.Parse([Line(9, 300, "(สองไร่สามงาน"), Line(9, 900, "สิบแปดตารางวา)")], PageWidth);
        Assert.Equal(("2", "3", "18"), (joined.Fields["areaRai"].Value, joined.Fields["areaNgan"].Value, joined.Fields["areaSquareWa"].Value));
        Assert.Equal(OcrFieldStatus.Read, joined.Fields["areaSquareWa"].Status);

        // only the first half is there: the parts that are missing count as 0, so it can only be a suggestion
        var half = DeedParser.Parse([Line(9, 300, "(สองไร่สามงาน")], PageWidth);
        Assert.Equal(OcrFieldStatus.Uncertain, half.Fields["areaRai"].Status);
        Assert.Equal(OcrFieldStatus.Uncertain, half.Fields["areaSquareWa"].Status);
    }

    [Fact]
    public void An_area_tail_on_its_own_or_a_square_wa_before_the_bracket_is_never_read()
    {
        // the second half alone: the missing rai and ngan would count as 0
        var tail = DeedParser.Parse([Line(9, 900, "สิบแปดตารางวา)")], PageWidth);
        Assert.NotEqual(OcrFieldStatus.Read, tail.Fields["areaSquareWa"].Status);
        Assert.NotEqual(OcrFieldStatus.Read, tail.Fields["areaRai"].Status);

        // "ตารางวา" in the numerals line before the "(" must not make the truncated words part complete, and the printed
        // "๑๘ ตารางวา" must not be lost to the half sentence's 0: the numerals line is the suggestion
        var early = DeedParser.Parse([Line(9, 300, "เนื้อที่ประมาณ ๒ ไร่ ๓ งาน ๑๘ ตารางวา (สองไร่สามงาน")], PageWidth);
        Assert.Equal(("2", "3", "18"), (early.Fields["areaRai"].Value, early.Fields["areaNgan"].Value, early.Fields["areaSquareWa"].Value));
        Assert.NotEqual(OcrFieldStatus.Read, early.Fields["areaSquareWa"].Status);
    }

    [Fact]
    public void A_half_words_sentence_split_over_a_row_never_overrides_the_printed_numerals_with_0()
    {
        var lines = new List<OcrLine> { Line(9, 300, "(สองไร่สามงาน"), Line(9, 700, "ลายมือ"), Line(9, 1100, "สิบแปดตารางวา)"), Line(10, 300, "เนื้อที่ประมาณ ๑๘ ตารางวา") };
        var area = DeedParser.Parse(lines, PageWidth);
        Assert.Equal("18", area.Fields["areaSquareWa"].Value);
        Assert.Equal(OcrFieldStatus.Uncertain, area.Fields["areaSquareWa"].Status);
    }

    [Theory]
    [InlineData("สองไร่สามงานสิบแปดตารางวา) (ลงชื่อ)", "Uncertain")] // no "(" before the sentence: text before the first "(" is a segment that can only be a suggestion
    [InlineData("สองไร่สามงานสิบแปดตารางวn)", "Uncertain")] // no "(" at all, a garbled end
    [InlineData("(สองไร่สามงานสิบแปดารางวา)", "Read")] // a dropped "ต": the cut that parses wins
    public void The_words_are_cut_at_the_label_whether_or_not_there_is_a_bracket_before_them(string text, string status)
    {
        var area = DeedParser.Parse([Line(9, 300, text)], PageWidth);
        Assert.Equal(("2", "3", "18"), (area.Fields["areaRai"].Value, area.Fields["areaNgan"].Value, area.Fields["areaSquareWa"].Value));
        Assert.Equal(status, area.Fields["areaSquareWa"].Status);
    }

    [Theory]
    [InlineData("(ยี่สิบสี่ารางวา)", "0", "0", "24")] // a dropped "ต": the earlier cut would swallow the "ส" of สี่ and read 20
    [InlineData("(สิบสี่ารางวา)", "0", "0", "14")]
    [InlineData("(หนึ่งไร่สิบสี่ารางวา)", "1", "0", "14")]
    [InlineData("(สิบสี่ ารางวา)", "0", "0", "14")]
    [InlineData("(สองไร่สามงานสิบแปดารางวา)", "2", "3", "18")]
    [InlineData("(สิบสี่ัารางวา)", "0", "0", "14")] // the garbled "ต" leaves a stacked mark: a cut point between the starts drops it
    [InlineData("(ยี่สิบสี่่ารางวา)", "0", "0", "24")]
    [InlineData("(หนึ่งร้อยสี่้ารางวา)", "0", "0", "104")]
    public void A_dropped_ต_keeps_the_word_before_it(string text, string rai, string ngan, string wa)
    {
        var area = DeedParser.Parse([Line(9, 300, text)], PageWidth);
        Assert.Equal((rai, ngan, wa), (area.Fields["areaRai"].Value, area.Fields["areaNgan"].Value, area.Fields["areaSquareWa"].Value));
    }

    [Fact]
    public void The_rawang_is_the_first_row_that_has_its_shape_not_the_first_label_look_alike()
    {
        var lines = new List<OcrLine> { Line(1, 359, "ระหว่าง", 100), Line(1, 600, "บางแห่ง ๓ แปลง", 100), Line(5, 359, "ระวาง", 400), Line(5, 600, "7421 I 3366-2", 400) };
        var rawang = DeedParser.Parse(lines, PageWidth).Fields["rawang"];
        Assert.Equal(("7421 I 3366-2", OcrFieldStatus.Read), (rawang.Value, rawang.Status));

        // with no row that has the shape, the first hit's text is the suggestion
        var none = DeedParser.Parse([Line(1, 359, "ระหว่าง", 100), Line(1, 600, "บางแห่ง", 100), Line(5, 359, "ระวาง", 400), Line(5, 600, "๕๐๓๖ ก ๖๐๒๘", 400)], PageWidth).Fields["rawang"];
        Assert.Equal(("5036 ก 6028", OcrFieldStatus.Uncertain), (none.Value, none.Status)); // the tail with digits ranks above the words-only row
    }

    [Fact]
    public void A_stray_bracket_or_a_later_bracket_on_the_row_does_not_cut_the_area_sentence()
    {
        // a later "(ลงชื่อ)" on the same row
        var later = DeedParser.Parse([Line(9, 300, "(สองไร่สามงานสิบแปดตารางวา) (ลงชื่อ)")], PageWidth);
        Assert.Equal(("2", "3", "18"), (later.Fields["areaRai"].Value, later.Fields["areaNgan"].Value, later.Fields["areaSquareWa"].Value));

        // a stray "(" inside the sentence: 2-3-18, or only a suggestion, but never 0-3-18 as Read
        var stray = DeedParser.Parse([Line(9, 300, "(สองไร่(สามงานสิบแปดตารางวา)")], PageWidth);
        var parsed = (stray.Fields["areaRai"], stray.Fields["areaNgan"], stray.Fields["areaSquareWa"]);
        if (parsed.Item1.Value == "2" && parsed.Item2.Value == "3" && parsed.Item3.Value == "18") return;
        Assert.All([parsed.Item1, parsed.Item2, parsed.Item3], f => Assert.NotEqual(OcrFieldStatus.Read, f.Status));
    }

    [Theory]
    [InlineData("เนื้อที่ประมาณ ๒ ไร่ ๓ งาน ๑๘ ตารางวา (สองไร่สามงานสิบแปดตารางวา)")] // the first ตารางวา has no "(" before it
    [InlineData("(ลงชื่อ) (สองไร่สามงานสิบแปดตารางวา)")] // a bracket before the sentence
    [InlineData("(สองไร่สามงานสิบแปดตารางวา (ลงชื่อ)")] // the closing bracket is missing
    [InlineData("(สองไร่สามงานสิบแปดตารางวา) (ลงชื่อ)")] // a later bracket on the row
    public void The_area_sentence_is_found_from_a_bracket_to_its_ตารางวา_wherever_the_other_brackets_are(string text)
    {
        var area = DeedParser.Parse([Line(9, 300, text)], PageWidth);
        Assert.Equal(("2", "3", "18"), (area.Fields["areaRai"].Value, area.Fields["areaNgan"].Value, area.Fields["areaSquareWa"].Value));
        Assert.Equal(OcrFieldStatus.Read, area.Fields["areaSquareWa"].Status);
    }

    [Fact]
    public void A_segment_with_area_words_that_does_not_parse_ends_the_search_for_a_read()
    {
        // "ไs่" is garbled: the first segment has area words but fails, so the later "(สามงาน…)" must not turn it into 0-3-18 Read
        var area = DeedParser.Parse([Line(9, 300, "(สองไs่ (สามงานสิบแปดตารางวา)")], PageWidth);
        Assert.All([area.Fields["areaRai"], area.Fields["areaNgan"], area.Fields["areaSquareWa"]], f => Assert.NotEqual(OcrFieldStatus.Read, f.Status));
    }

    [Theory]
    [InlineData("(สองไร่สามงาน (ลงชื่อ)")] // the half sentence is cut at the next "("
    [InlineData("(ลงชื่อ) (สองไร่สามงาน")] // a leading "(ลงชื่อ)" has no area word and is skipped
    public void A_half_sentence_is_a_suggestion_cut_at_its_own_end(string text)
    {
        var area = DeedParser.Parse([Line(9, 300, text)], PageWidth);
        Assert.Equal(("2", "3"), (area.Fields["areaRai"].Value, area.Fields["areaNgan"].Value));
        Assert.Equal(OcrFieldStatus.Uncertain, area.Fields["areaRai"].Status);
        Assert.Equal(OcrFieldStatus.Uncertain, area.Fields["areaSquareWa"].Status);
    }

    [Fact]
    public void A_garbled_end_of_the_sentence_is_the_end_not_an_exact_ตารางวา_further_on()
    {
        var area = DeedParser.Parse([Line(9, 300, "(สองไร่สามงานสิบแปดตารางวn) ที่ดินแปลงนี้ ตารางวา")], PageWidth);
        Assert.Equal(("2", "3", "18"), (area.Fields["areaRai"].Value, area.Fields["areaNgan"].Value, area.Fields["areaSquareWa"].Value));
    }

    [Fact]
    public void A_non_digit_look_alike_row_and_a_row_with_few_digits_rank_below_the_row_with_most()
    {
        var lines = new List<OcrLine> { Line(1, 359, "ระหว่าง", 100), Line(1, 600, "บางแห่ง ๓ แปลง", 100), Line(5, 359, "ระวาง", 400), Line(5, 600, "๕๐๓๖ ก ๖๐๒๘", 400) };
        var rawang = DeedParser.Parse(lines, PageWidth).Fields["rawang"];
        Assert.Equal(("5036 ก 6028", OcrFieldStatus.Uncertain), (rawang.Value, rawang.Status));
    }

    [Fact]
    public void A_words_only_look_alike_row_does_not_outrank_a_real_row_with_a_misread_quadrant()
    {
        var lines = new List<OcrLine> { Line(1, 359, "ระหว่าง", 100), Line(1, 600, "ที่ดินแปลงนี้", 100), Line(5, 359, "ระวาง", 400), Line(5, 600, "7421 W 3366-2", 400) };
        var rawang = DeedParser.Parse(lines, PageWidth).Fields["rawang"];
        Assert.Equal(("7421 W 3366-2", OcrFieldStatus.Uncertain), (rawang.Value, rawang.Status)); // as read, not Read: W is no quadrant

        // when no tail has digits, the first one is still the suggestion
        var none = DeedParser.Parse([Line(1, 359, "ระหว่าง", 100), Line(1, 600, "ที่ดินแปลงนี้", 100), Line(5, 359, "ระวาง", 400), Line(5, 600, "บางแห่ง", 400)], PageWidth).Fields["rawang"];
        Assert.Equal("ที่ดินแปลงนี้", none.Value);
    }

    [Fact]
    public void An_owner_name_of_any_length_is_kept()
    {
        var clause = Line(6, 940, "ออกโดยอาศัยอำนาจตามประมวลกฎหมายที่ดิน");
        Assert.Equal("ก", DeedParser.Parse([clause, Line(7, 460, "ให้แก่ ก สัญชาติ ไทย")], PageWidth).Fields["ownerName"].Value);
        var long_ = new string('ก', 130);
        Assert.Equal(long_, DeedParser.Parse([clause, Line(7, 460, "ให้แก่ " + long_)], PageWidth).Fields["ownerName"].Value);
    }

    // ── Classification ────────────────────────────────────────────────────────

    [Fact]
    public void Front_is_recognised()
    {
        Assert.Equal(PageKind.DeedFront, DeedParser.Classify(Front()));
    }

    [Fact]
    public void Front_with_garbled_labels_is_still_a_front()
    {
        var lines = new[]
        {
            Line(1, 460, "ระวาง"), Line(2, 460, "เลๆทดิน"), Line(3, 460, "หน้าสารวจ"),
            Line(4, 950, "เป็นหนังสื้อสำลัญแสสงกรรมสีหธื้"),
        };
        Assert.Equal(PageKind.DeedFront, DeedParser.Classify(lines));
    }

    [Fact]
    public void Back_page_is_recognised_even_with_a_garbled_heading()
    {
        Assert.Equal(PageKind.DeedBack, DeedParser.Classify([Line(0, 800, "สารบัญจดทะเปียน"), Line(1, 800, "โฉนดที่ดินเลขที่ ๗๓๑๙๔๒")]));
        Assert.Equal(PageKind.DeedBack, DeedParser.Classify([Line(0, 800, "สาวบัญจดทะเปียน (ใบต่อ น.ส. ๔ จ.)")]));
    }

    [Fact]
    public void Keywords_read_from_tall_boxes_do_not_make_a_front()
    {
        // the same lines as a front, but each box is taller than wide: the page is lying on its side
        var sideways = Front().Select(l => l with { Box = [new(0, 0), new(30, 0), new(30, 400), new(0, 400)] }).ToList();
        Assert.Equal(PageKind.NotADeed, DeedParser.Classify(sideways));
    }

    [Fact]
    public void A_contract_quoting_the_deed_is_not_a_deed()
    {
        // contracts repeat "โฉนดที่ดิน", "เลขที่ดิน" and "หน้าสำรวจ", but not the deed's own sentence
        var lines = new[]
        {
            Line(0, 800, "โฉนดที่ดิน เลขที่ 12345"), Line(1, 800, "เลขที่ดิน 99 หน้าสำรวจ 1234"),
            Line(2, 800, "ตำบล ตัวอย่าง อำเภอ ทดสอบ จังหวัด จำลอง"),
        };
        Assert.Equal(PageKind.NotADeed, DeedParser.Classify(lines));
        Assert.Equal(PageKind.NotADeed, DeedParser.Classify([]));
    }

    // ── Deed number ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("7-3-1 9-4-2", "731942")]
    [InlineData("7 31 94-2", "731942")]
    [InlineData("๔๖๘๒๐๕", "468205")]
    [InlineData("4า6 8 205", "468205")] // one stray mark among the digits
    [InlineData("1234567", "1234567")]
    public void Plausible_deed_numbers(string text, string expected) =>
        Assert.Equal(expected, DeedParser.ExtractTitleNumber(text));

    [Theory]
    [InlineData("1234")] // too short
    [InlineData("12345678")] // too long
    [InlineData("ประจำปี ๒๕๖๗ ๑๒")] // a date, mostly words
    [InlineData("")]
    public void Not_a_deed_number(string text) => Assert.Null(DeedParser.ExtractTitleNumber(text));

    [Theory]
    [InlineData("โฉนดที่ดินเลขที่ ๗๓๑๙๔๒", "731942")]
    [InlineData("โฉนดที่ดินเลข์ที่ ๗๓๑๙๔๒", "731942")] // a stray mark inside the label
    [InlineData("โฉนตทิ่ดิน เลขที่ 731942", "731942")]
    public void Back_header_number(string text, string expected)
    {
        var found = DeedParser.ParseBackNumber([new OcrLine(text, 0.9f, [], 0)]);
        Assert.Equal(expected, found?.Digits);
    }

    [Theory]
    [InlineData("โฉนดที่ดินเลขที่ ๑๘๔๓", "1843")] // short numbers count once anchored to the header label
    [InlineData("โฉนดเลขที่ 1875 อำเภอตัวอย่าง", "1875")] // the leading digit run, the rest ignored
    [InlineData("โฉนดที่ดินเลขที่ 7", "7")]
    [InlineData("ใบทอโฉนดทีดินเลขที 1875 อำเภอตัวอย่าง", "1875")] // a continuation sheet: "ใบต่อ" before the label
    [InlineData("โฉนดที่ดินเลขที่ 12345 อำเภอตัวอย่าง", "12345")]
    public void Back_header_number_of_any_length_up_to_seven(string text, string expected) =>
        Assert.Equal(expected, DeedParser.ParseBackNumber([new OcrLine(text, 0.9f, [], 0)])?.Digits);

    [Fact]
    public void Back_header_short_number_on_its_own_line_of_the_row()
    {
        var found = DeedParser.ParseBackNumber([Line(2, 100, "โฉนดที่ดินเลขที่"), Line(2, 600, "1843")]);
        Assert.Equal("1843", found?.Digits);
    }

    [Fact]
    public void Back_header_short_number_is_found_when_a_later_line_of_the_row_also_has_digits()
    {
        var found = DeedParser.ParseBackNumber([Line(2, 100, "โฉนดที่ดินเลขที่"), Line(2, 600, "1875"), Line(2, 900, "หน้า 3")]);
        Assert.Equal("1875", found?.Digits);
    }

    [Fact]
    public void Back_header_on_a_skewed_scan_the_number_sits_a_reading_row_higher_than_a_partial_label()
    {
        var found = DeedParser.ParseBackNumber([Line(2, 870, "๒๑๕๖๙๗", 300), Line(3, 490, "ที่ดินเลข", 338), Line(2, 1340, "อำเภอ", 233)]);
        Assert.Equal("215697", found?.Digits);
        Assert.Null(DeedParser.ParseBackNumber([Line(2, 870, "๒๑๕๖๙๗", 300)])); // no label: nothing
        Assert.Null(DeedParser.ParseBackNumber([Line(3, 490, "ที่ดินเลข", 338), Line(2, 870, "๒๑๕๖๙๗", 100)])); // far above the label
    }

    [Fact]
    public void Back_header_label_and_number_can_be_separate_lines_of_one_row()
    {
        var found = DeedParser.ParseBackNumber([Line(2, 100, "โฉนดที่ดินเลขที่"), Line(2, 600, "๗๓๑๙๔๒"), Line(2, 900, "เมืองตัวอย่าง")]);
        Assert.Equal("731942", found?.Digits);
        Assert.Equal(2, found?.Lines.Count); // the label and the number, not the place name
    }

    [Theory]
    [InlineData("สารบัญจดทะเบียน")]
    [InlineData("โฉนดที่ดินเลขที่")] // label, no number
    [InlineData("ที่ดินแปลงนี้ เลขที่ ๗๓๑๙๔๒")] // not the header
    [InlineData("เลขที่ดิน ๑๒๓")] // the land parcel number
    [InlineData("อยู่บ้านเลขที่ ๑๒๓")] // a house number
    [InlineData("ระวาง ๗๔๒๑ I ๓๓๖๖-๒")] // the rawang line
    [InlineData("โฉนดที่ดินเลขที่ ๑๒ อำเภอ ๕๖")] // digits that are not one number
    [InlineData("โฉนดที่ดินเลขที่ กขคงจฉชซฌญฎฏ ๑")] // letters, one stray digit
    public void No_back_header_number(string text) =>
        Assert.Null(DeedParser.ParseBackNumber([new OcrLine(text, 0.9f, [], 0)]));

    [Theory]
    [InlineData("59040", true, "59040")] // the number line right of a lone label
    [InlineData("4", true, "4")] // short, anchored by the label
    [InlineData("ฟิที 22700", false, "22700")] // garbled label fragment stripped before the noise check
    [InlineData("เลขที่ 1843", false, "1843")]
    [InlineData("เลขท๕๙๐๓๙", false, "59039")] // five digits tolerate nothing but the label fragment
    [InlineData("731942", false, "731942")] // bare, 5-7 digits as before
    public void Box_number(string text, bool labelled, string expected) =>
        Assert.Equal(expected, DeedParser.ExtractBoxNumber(text, labelled));

    [Theory]
    [InlineData("1234", false)] // bare and short: no label, no number
    [InlineData("๕๙๐m๙", true)] // a stray mark may hide a digit: a short number tolerates none
    [InlineData("กขคงจฉชซ ๓๕", false)] // mostly letters with stray digits
    [InlineData("กขคงจฉชซ ๓๕", true)]
    [InlineData("ฟิที 22700 กขคงจฉชซฌ", false)] // garbage trailing the number
    [InlineData("เลขทตน ๖๑๖", false)] // the land parcel label
    [InlineData("เลขทดิน ๖๑๖", true)]
    [InlineData("อยู่บ้านเลขที่ ๑๒", false)] // a house number
    [InlineData("หน้า ๑๒", false)]
    [InlineData("เล่ม ๑๒", false)]
    [InlineData("ระวาง ๑๒", false)] // rawang line
    [InlineData("", true)]
    public void Not_a_box_number(string text, bool labelled) => Assert.Null(DeedParser.ExtractBoxNumber(text, labelled));

    // ── Box line selection ────────────────────────────────────────────────────

    private static OcrLine At(int row, float x, float y, string text, float width = 0) =>
        new(text, 0.9f, [new Vector2(x, y), new Vector2(x + (width > 0 ? width : 20 * text.Length), y), new Vector2(x + (width > 0 ? width : 20 * text.Length), y + 40), new Vector2(x, y + 40)], row);

    [Fact]
    public void Box_number_is_the_line_right_of_the_label_not_the_label()
    {
        var book = At(3, 1700, 200, "เล่ม", 80);
        var label = At(1, 1690, 100, "เลขท", 100);
        var number = At(1, 1850, 100, "59040", 160);
        var sidebar = At(1, 2150, 100, "99", 40); // parent deed, right of the number
        var pick = DeedPageReader.PickBoxLine([book, label, number, sidebar], book, 2480)!.Value;
        Assert.Same(number, pick.Candidate);
        Assert.Equal("59040", pick.Text);
        Assert.True(pick.Labelled);
        Assert.Equal(1790f, pick.LabelRight);
    }

    [Fact]
    public void Box_label_alone_leaves_the_label_as_the_line_for_the_crop_and_no_text()
    {
        var book = At(3, 1700, 200, "เล่ม", 80);
        var label = At(1, 1690, 100, "เลขที่", 100);
        var sidebar = At(1, 2150, 100, "99", 40);
        var pick = DeedPageReader.PickBoxLine([book, label, sidebar], book, 2480)!.Value;
        Assert.Same(label, pick.Candidate);
        Assert.Equal("", pick.Text);
        Assert.Null(DeedParser.ExtractBoxNumber(pick.Text, pick.Labelled));
    }

    [Fact]
    public void Box_number_in_the_label_line_itself_is_read_after_the_label()
    {
        var book = At(3, 1700, 200, "เล่ม", 80);
        var box = At(1, 1690, 100, "เลขที่ 59040", 300);
        var pick = DeedPageReader.PickBoxLine([book, box], book, 2480)!.Value;
        Assert.Equal(" 59040", pick.Text);
        Assert.True(pick.Labelled);
    }

    [Fact]
    public void A_parcel_label_above_the_book_line_is_not_the_deed_number_label()
    {
        var book = At(3, 1700, 200, "เล่ม", 80);
        var parcel = At(1, 1690, 100, "เลขทตน", 200);
        var number = At(1, 1900, 100, "616", 60);
        var pick = DeedPageReader.PickBoxLine([book, parcel, number], book, 2480)!.Value;
        Assert.False(pick.Labelled);
        Assert.Null(DeedParser.ExtractBoxNumber(pick.Text, pick.Labelled)); // "เลขทตน" has no digits: nothing taken
    }

    [Fact]
    public void A_line_lower_than_the_label_row_is_not_the_number()
    {
        var book = At(3, 1700, 230, "เล่ม", 80);
        var label = At(1, 1690, 100, "เลขที่", 100);
        var lower = At(2, 1850, 125, "59040", 160); // mostly below the label's row
        var pick = DeedPageReader.PickBoxLine([book, label, lower], book, 2480)!.Value;
        Assert.Equal("", pick.Text);
    }

    [Fact]
    public void Labels_are_found_fuzzily_and_the_value_is_never()
    {
        Assert.NotNull(FuzzyText.Find("เลขทตน๓๙๔", "เลขที่ดิน", 1, 1));
        Assert.Null(FuzzyText.Find("กรมที่ดิน", "เลขที่ดิน", 1, 1));
        Assert.Equal("394", FuzzyText.DigitsAfter("เลขทตน๓๙๔", FuzzyText.Find("เลขทตน๓๙๔", "เลขที่ดิน", 1, 1)!.Value.End));
        Assert.Null(FuzzyText.DigitsAfter("เลขที่ดิน abc 12", 9)); // letters in between: no value
    }
}

/// <summary>A page that is not upright is turned a quarter each way, and only a turn that finds the deed keywords is used.</summary>
public class DeedPageOrientationTests
{
    private static OcrLine Line(string text) =>
        new(text, 0.9f, [new Vector2(0, 0), new Vector2(400, 0), new Vector2(400, 40), new Vector2(0, 40)], 0);

    private static OcrPage Page(params string[] lines) =>
        new(new Raster(10, 10, 3), lines.Select(Line).ToList(), [], 0);

    private static readonly string[] FrontText =
        ["ระวาง", "เลขทตน๔๕๖", "หน่าสำารวจ ๗๗๘๘", "เป็นหนังสือสำคัญแสดงกรรมสิทธิ์"];

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public void The_turn_that_shows_the_front_is_the_one_used(int frontAt)
    {
        var asked = new List<int>();
        var (page, kind, turn) = DeedPageReader.Orient(turn =>
        {
            asked.Add(turn);
            return turn == frontAt ? Page(FrontText) : Page("ข้อความทั่วไป ที่ไม่ใช่โฉนด");
        });

        Assert.Equal(PageKind.DeedFront, kind);
        Assert.Equal(frontAt, turn);
        Assert.Equal(FrontText.Length, page.Lines.Count);
        Assert.Equal(frontAt == 0 ? [0] : frontAt == 1 ? [0, 1] : [0, 1, -1], asked);
    }

    [Fact]
    public void No_turn_with_a_front_means_not_a_deed_and_is_never_parsed()
    {
        var (_, kind, _) = DeedPageReader.Orient(_ => Page("ข้อความทั่วไป"));
        Assert.Equal(PageKind.NotADeed, kind);
    }

    [Fact]
    public void A_back_page_is_kept_as_it_is_found_and_a_blank_page_is_not_turned()
    {
        var (_, back, _) = DeedPageReader.Orient(_ => Page("สารบัญจดทะเบียน"));
        Assert.Equal(PageKind.DeedBack, back);

        var asked = 0;
        DeedPageReader.Orient(_ => { asked++; return Page(); });
        Assert.Equal(1, asked);
    }
}
