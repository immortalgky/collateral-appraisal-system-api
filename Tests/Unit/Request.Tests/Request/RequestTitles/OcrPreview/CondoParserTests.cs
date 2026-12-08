using System.Numerics;
using Request.Application.Features.RequestTitles.OcrPreview;
using Request.Infrastructure.Ocr;

namespace Request.Tests.Request.RequestTitles.OcrPreview;

/// <summary>The condo title reader and the page classification, on FABRICATED text laid out like a condo title.</summary>
public class CondoParserTests
{
    private const double PageWidth = 2480;

    private static OcrLine Line(int row, float x, string text, float y = 0) =>
        new(text, 0.9f, [new Vector2(x, y), new Vector2(x + 20 * text.Length, y), new Vector2(x + 20 * text.Length, y + 40), new Vector2(x, y + 40)], row);

    // A condo title front, garbled the way the scan garbles it. Left column: land. Right column: the unit.
    private static List<OcrLine> Front() =>
    [
        Line(4, 1532, "ที่ตั้งหทัองชุต", 436),
        Line(5, 470, "ตำแหน่งที่ดิน", 475),
        Line(6, 684, "๑๑๑๑๑, ๒๒๒๒๒, ๓๓๓๓๓", 524),
        Line(7, 460, "โฉนดที่ตินเลขัที่", 568), Line(7, 676, "๔๔๔๔๔, ๕๕๕๕๕", 565), Line(7, 1528, "ห้องฟุกเหที่ ๑๒๓/๔๕", 532),
        Line(9, 467, "ตำบส บ้านสมมติ", 642), Line(9, 1540, "ช้ที่", 613), Line(9, 1700, ".๔๑", 614),
        Line(10, 470, "จำเภอ เมืองจำลอง", 703), Line(10, 1531, "อาารเพรที่", 679),
        Line(11, 479, "จังหว์ค จำลองใหม่", 759), Line(11, 1532, "ชื่ออารุดบ้านตัวอย่างเรสซิเดนซ์", 730),
        Line(13, 1532, "ทะนียนอาคารชุดเลข์ที่ ๗/๒๕๖๔", 803),
        Line(14, 620, "ลสกโดยลาศัยอำนาอตามพระราชบัญญัติอาศารฐุต พ.ศ. ๒๕๒๒", 876),
        Line(17, 426, "ให้แก่ บริษัทตัวอย่าง จำกัด", 1014), Line(17, 1146, "สัญชาติ ไทย", 1000),
        Line(18, 1593, "อาคารตัวอย่างทาวเวอร์ ๑ ชั้น ๑๘", 1070),
        Line(19, 952, "ตำบล / แขวง บางสมมติ อำเภอ /เขต บางจำลอง จังหวัด เมืองอื่น", 1126),
        Line(12, 473, "เนื้อที่ ๕ ไร่ ๒ งาน ๓๓.๔ ตารางวา", 809), // the LAND's area: never the unit's
        Line(29, 1185, "พื้นที่ห้อง", 1669), Line(31, 1120, "32.92 ตารางเมตร", 1725), Line(33, 1593, "พื้นที่ระเบียง", 1801), Line(34, 1570, "217 ตารางเมตร", 1854),
        Line(43, 826, "เนื่อที่ประมาณ ๓๕.๐๙ ตารางเมตร สุง ๒.๕๕ เมตร", 2435),
    ];

    private static ParsedDeed Parse(IReadOnlyList<OcrLine>? lines = null) => DeedParser.ParseCondo(lines ?? Front(), PageWidth);

    [Fact]
    public void Each_value_comes_from_the_text_after_its_own_label()
    {
        var f = Parse().Fields;
        // values as read, but never Read for these three until more condo titles are checked
        Assert.Equal(("123/45", OcrFieldStatus.Uncertain), (f["roomNumber"].Value, f["roomNumber"].Status));
        Assert.Equal(("41", OcrFieldStatus.Uncertain), (f["floorNumber"].Value, f["floorNumber"].Status));
        Assert.Equal(("7/2564", OcrFieldStatus.Uncertain), (f["condoRegistrationNumber"].Value, f["condoRegistrationNumber"].Status));
        Assert.Equal(("35.09", OcrFieldStatus.Read), (f["usableArea"].Value, f["usableArea"].Status)); // not 32.92 (room) or 2.17 (balcony)
        Assert.Equal(OcrFieldStatus.Uncertain, f["condoName"].Status);
        Assert.Equal("บ้านตัวอย่างเรสซิเดนซ์", f["condoName"].Value);
        Assert.Equal(("DEED", OcrFieldStatus.Read), (f["titleType"].Value, f["titleType"].Status));
    }

    [Fact]
    public void A_label_with_nothing_after_it_leaves_the_field_empty()
    {
        var f = Parse().Fields;
        Assert.Equal(OcrFieldStatus.NotFound, f["buildingNumber"].Status);
        Assert.Null(f["buildingNumber"].Value);
    }

    [Fact]
    public void A_blank_building_number_does_not_take_the_next_label_even_on_the_same_row()
    {
        var lines = Front().Where(l => !l.Text.StartsWith("อาารเพรที่") && !l.Text.StartsWith("ชื่ออารุด"))
            .Concat([Line(10, 1531, "อาคารเลขที่", 679), Line(10, 1800, "ชื่ออาคารชุด บ้านตัวอย่าง", 680)]).ToList();
        var f = Parse(lines).Fields;
        Assert.Equal(OcrFieldStatus.NotFound, f["buildingNumber"].Status);
        Assert.Equal("บ้านตัวอย่าง", f["condoName"].Value);
    }

    [Fact]
    public void Land_deed_numbers_are_a_list_that_runs_over_the_line_above_the_label()
    {
        var t = Parse().Fields["titleNumber"];
        Assert.Equal("11111, 22222, 33333, 44444, 55555", t.Value);
        Assert.Equal(OcrFieldStatus.Uncertain, t.Status); // one source, nothing to cross-check it with
        Assert.Equal(3, t.Source!.Count);
    }

    [Fact]
    public void The_owner_is_a_suggestion_and_the_address_is_the_lands_not_the_owners()
    {
        var deed = Parse();
        Assert.Equal(OcrFieldStatus.Uncertain, deed.Fields["ownerName"].Status);
        Assert.Equal("บริษัทตัวอย่าง จำกัด", deed.Fields["ownerName"].Value);
        Assert.Equal(("บ้านสมมติ", "เมืองจำลอง", "จำลองใหม่"), (deed.SubDistrictName, deed.DistrictName, deed.ProvinceName));
    }

    [Fact]
    public void A_value_with_an_unexpected_shape_is_kept_as_a_suggestion_not_dropped()
    {
        var lines = Front().Where(l => !l.Text.StartsWith("ห้องฟุก")).Append(Line(7, 1528, "ห้องชุดเลขที่ A-๑๒ บ", 532)).ToList();
        var room = Parse(lines).Fields["roomNumber"];
        Assert.Equal(("A-12 บ", OcrFieldStatus.Uncertain), (room.Value, room.Status)); // the whole tail as read, not just the first word
    }

    [Fact]
    public void An_area_without_its_unit_is_a_suggestion()
    {
        var lines = Front().Where(l => !l.Text.StartsWith("เนื่อที่")).Append(Line(43, 826, "เนื่อที่ประมาณ ๓๕.๐๙", 2435)).ToList();
        Assert.Equal(("35.09", OcrFieldStatus.Uncertain), (Parse(lines).Fields["usableArea"].Value, Parse(lines).Fields["usableArea"].Status));
    }

    // ── Classification ────────────────────────────────────────────────────────

    [Fact]
    public void A_condo_front_is_recognised_and_a_deed_front_is_not_taken_for_one()
    {
        Assert.Equal(PageKind.CondoFront, DeedParser.Classify(Front()));

        OcrLine[] deed =
        [
            Line(0, 800, "เป็นหนังสือสำคัญแสดงกรรมสิทธิ์"), Line(1, 460, "ระวาง"), Line(2, 460, "เลขที่ดิน ๑๒๗"), Line(3, 460, "หน้าสำรวจ ๑๑๑"),
        ];
        Assert.Equal(PageKind.DeedFront, DeedParser.Classify(deed));
    }

    [Fact]
    public void A_page_that_looks_like_both_is_neither()
    {
        var both = Front().Concat([Line(0, 800, "เป็นหนังสือสำคัญแสดงกรรมสิทธิ์"), Line(1, 460, "ระวาง")]).ToList();
        Assert.Equal(PageKind.NotADeed, DeedParser.Classify(both));
    }

    [Fact]
    public void Condo_labels_without_the_titles_own_sentence_are_not_a_condo_title()
    {
        // a valuation report about a condominium repeats the labels but is not the title
        Assert.Equal(PageKind.NotADeed, DeedParser.Classify(
            [Line(0, 100, "ชื่ออาคารชุด ตัวอย่าง"), Line(1, 100, "ทะเบียนอาคารชุดเลขที่ ๑/๒๕๖๐"), Line(2, 100, "ห้องชุดเลขที่ ๑๒๓/๔๕")]));
    }

    [Fact]
    public void A_back_page_that_mentions_a_unit_is_a_condo_back_and_one_that_does_not_is_a_deed_back()
    {
        Assert.Equal(PageKind.CondoBack, DeedParser.Classify([Line(0, 800, "สารบัญจดทะเบียน"), Line(1, 800, "ห้องชุด")]));
        Assert.Equal(PageKind.DeedBack, DeedParser.Classify([Line(0, 800, "สารบัญจดทะเบียน"), Line(1, 800, "หองขุดนี้รับภาระหนี้")])); // only the exact word counts
        Assert.Equal(PageKind.DeedBack, DeedParser.Classify([Line(0, 800, "สารบัญจดทะเบียน"), Line(1, 800, "จำนอง ธนาคารตัวอย่าง")]));
    }
}
