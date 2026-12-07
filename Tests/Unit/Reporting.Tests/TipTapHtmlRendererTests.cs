using FluentAssertions;
using Reporting.Application.CustomSections;

namespace Reporting.Tests;

/// <summary>The custom-section renderer is a whitelist: only known nodes, encoded text, no raw attributes, images only from this appraisal's gallery.</summary>
public class TipTapHtmlRendererTests
{
    private static readonly IReadOnlyDictionary<Guid, string> NoPhotos = new Dictionary<Guid, string>();

    private static string Doc(params string[] blocks) => "{\"type\":\"doc\",\"content\":[" + string.Join(",", blocks) + "]}";
    private static string P(string text, string marks = "") => $"{{\"type\":\"paragraph\",\"content\":[{{\"type\":\"text\",\"text\":{System.Text.Json.JsonSerializer.Serialize(text)}{marks}}}]}}";
    private static string Render(string json, IReadOnlyDictionary<Guid, string>? photos = null, string? title = "ชื่อหัวข้อ", bool landscape = false) => TipTapHtmlRenderer.Render(json, title, landscape, photos ?? NoPhotos);

    [Fact]
    public void Paragraphs_headings_lists_and_marks_render_in_the_books_styles()
    {
        var html = Render(Doc(
            H(1, "ชื่อหัวข้อ"),   // the leading title heading is skipped
            "{\"type\":\"heading\",\"attrs\":{\"level\":1},\"content\":[{\"type\":\"text\",\"text\":\"หัวข้อใหญ่\"}]}",
            "{\"type\":\"heading\",\"attrs\":{\"level\":2},\"content\":[{\"type\":\"text\",\"text\":\"หัวข้อรอง\"}]}",
            P("ตัวหนา", ",\"marks\":[{\"type\":\"bold\"},{\"type\":\"italic\"},{\"type\":\"underline\"}]"),
            "{\"type\":\"bulletList\",\"content\":[{\"type\":\"listItem\",\"content\":[" + P("ข้อ 1") + "]}]}",
            "{\"type\":\"orderedList\",\"content\":[{\"type\":\"listItem\",\"content\":[" + P("ข้อ 2") + "]}]}"));

        html.Should().Contain("<div class=\"bk-h2 cs-h\"><span>หัวข้อใหญ่</span></div>")
            .And.Contain("<div class=\"bk-h2 sub cs-h cs-h2\"><span>หัวข้อรอง</span></div>")
            .And.Contain("<p class=\"cs-p\"><strong><em><u>ตัวหนา</u></em></strong></p>")
            .And.Contain("<ul class=\"cs-l\"><li><p class=\"cs-p\">ข้อ 1</p></li></ul>")
            .And.Contain("<ol class=\"cs-l\"><li><p class=\"cs-p\">ข้อ 2</p></li></ol>");
    }

    [Fact]
    public void Tables_keep_their_borders_class_and_bounded_spans_and_a_page_break_is_a_forced_break()
    {
        var html = Render(Doc(
            "{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[" +
            "{\"type\":\"tableHeader\",\"attrs\":{\"colspan\":2,\"rowspan\":1},\"content\":[" + P("หัวตาราง") + "]}," +
            "{\"type\":\"tableCell\",\"attrs\":{\"colspan\":999,\"rowspan\":\"3\"},\"content\":[" + P("เซลล์") + "]}]}]}",
            "{\"type\":\"pageBreak\"}",
            P("หลังตัดหน้า")));

        html.Should().Contain("<table class=\"vt cs-t\"><tbody><tr><th colspan=\"2\">")
            .And.Contain("<td colspan=\"10\" rowspan=\"3\">")
            .And.Contain("<div class=\"cs-pb\"></div>");
    }

    [Fact]
    public void An_ordered_list_start_is_written_as_an_integer_and_a_null_colwidth_is_ignored()
    {
        var html = Render(Doc(
            "{\"type\":\"orderedList\",\"attrs\":{\"start\":5},\"content\":[{\"type\":\"listItem\",\"content\":[" + P("ข้อ") + "]}]}",
            "{\"type\":\"orderedList\",\"attrs\":{\"start\":\"3\\\" onclick=\\\"x\"},\"content\":[]}",
            "{\"type\":\"orderedList\",\"attrs\":{\"start\":1},\"content\":[]}",
            "{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[{\"type\":\"tableCell\",\"attrs\":{\"colwidth\":null},\"content\":[" + P("เซลล์") + "]}]}]}"));

        html.Should().Contain("<ol class=\"cs-l\" start=\"5\">").And.NotContain("onclick").And.NotContain("colwidth");
        html.Split("start=").Length.Should().Be(2);
    }

    [Fact]
    public void A_page_break_at_the_very_end_is_dropped_so_it_cannot_leave_a_blank_page()
    {
        Render(Doc(P("ท้าย"), "{\"type\":\"pageBreak\"}", "{\"type\":\"pageBreak\"}")).Should().NotContain("cs-pb");
    }

    [Fact]
    public void Image_rows_resolve_photos_of_this_appraisal_only_and_drop_the_rest()
    {
        var mine = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var json = Doc("{\"type\":\"imageRow\",\"attrs\":{\"columns\":2},\"content\":[" +
                       $"{{\"type\":\"galleryImage\",\"attrs\":{{\"photoId\":\"{mine}\",\"caption\":\"ภาพ \\\"หน้าบ้าน\\\" <b>\"}}}}," +
                       $"{{\"type\":\"galleryImage\",\"attrs\":{{\"photoId\":\"{foreign}\",\"caption\":\"ของคนอื่น\"}}}}]}}");

        var html = Render(json, new Dictionary<Guid, string> { [mine] = "file:///data/a b.jpg" });

        html.Should().Contain("<div class=\"cs-img c2\"><figure class=\"cs-fig\"><img alt=\"\" src=\"file:///data/a b.jpg\"/>")
            .And.Contain("<figcaption>ภาพ &quot;หน้าบ้าน&quot; &lt;b&gt;</figcaption>")
            .And.NotContain("ของคนอื่น");
        // a row whose photos are all unknown prints nothing
        Render(Doc("{\"type\":\"imageRow\",\"attrs\":{\"columns\":3},\"content\":[" + $"{{\"type\":\"galleryImage\",\"attrs\":{{\"photoId\":\"{foreign}\"}}}}]}}"))
            .Should().NotContain("cs-img");
        TipTapHtmlRenderer.CollectPhotoIds(json).Should().BeEquivalentTo([mine, foreign]);
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("\"><svg/onload=alert(1)>")]
    [InlineData("<!-- pdf-margin-x:0mm -->")]
    [InlineData("--> <!-- PART: raw -->")]
    public void Text_is_html_encoded_whatever_it_holds(string text)
    {
        var html = Render(Doc(P(text)));

        html.Should().NotContain("<script").And.NotContain("<img").And.NotContain("<svg").And.NotContain("<!--").And.NotContain("-->");
        (html.Contains("&lt;") || html.Contains("&gt;") || html.Contains("&quot;")).Should().BeTrue();
    }

    [Fact]
    public void A_typed_contents_token_cannot_be_taken_for_the_assemblers_page_token()
    {
        Render(Doc(P("[[PAGE:s1]]"))).Should().NotContain("[[PAGE:").And.Contain("&#91;&#91;PAGE:s1]]");
    }

    [Fact]
    public void Attributes_are_never_copied_from_the_json()
    {
        var html = Render(Doc(
            "{\"type\":\"paragraph\",\"attrs\":{\"onclick\":\"alert(1)\",\"style\":\"x\",\"class\":\"evil\"},\"content\":[{\"type\":\"text\",\"text\":\"ข้อความ\",\"marks\":[" +
            "{\"type\":\"link\",\"attrs\":{\"href\":\"javascript:alert(1)\"}},{\"type\":\"bold\",\"attrs\":{\"style\":\"x\"}}]}]}",
            "{\"type\":\"heading\",\"attrs\":{\"level\":2,\"id\":\"javascript:alert(1)\"},\"content\":[{\"type\":\"text\",\"text\":\"หัวข้อ\"}]}",
            "{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[{\"type\":\"tableCell\",\"attrs\":{\"colspan\":\"2\\\" onclick=\\\"x\",\"style\":\"y\"},\"content\":[" + P("เซลล์") + "]}]}]}"));

        html.Should().NotContain("javascript").And.NotContain("onclick").And.NotContain("evil").And.NotContain("style=").And.NotContain("href").And.NotContain("id=");
        html.Should().Contain("<strong>ข้อความ</strong>");
    }

    [Fact]
    public void Unknown_nodes_and_nodes_in_the_wrong_place_are_dropped_with_their_content()
    {
        var html = Render(Doc(
            "{\"type\":\"iframe\",\"attrs\":{\"src\":\"https://evil.example\"},\"content\":[{\"type\":\"text\",\"text\":\"ซ่อน\"}]}",
            "{\"type\":\"html\",\"content\":[{\"type\":\"text\",\"text\":\"<b>x</b>\"}]}",
            "{\"type\":\"text\",\"text\":\"ข้อความเปล่า\"}",
            "{\"type\":\"bulletList\",\"content\":[{\"type\":\"listItem\",\"content\":[{\"type\":\"table\",\"content\":[]},{\"type\":\"heading\",\"attrs\":{\"level\":1},\"content\":[{\"type\":\"text\",\"text\":\"หัวในรายการ\"}]}," + P("เก็บไว้") + "]}]}",
            "{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[{\"type\":\"tableCell\",\"content\":[{\"type\":\"table\",\"content\":[]}," + P("ในเซลล์") + "]}]}]}",
            P("ปกติ")));

        html.Should().NotContain("iframe").And.NotContain("ซ่อน").And.NotContain("evil").And.NotContain("<b>").And.NotContain("ข้อความเปล่า").And.NotContain("หัวในรายการ");
        html.Should().Contain("เก็บไว้").And.Contain("ในเซลล์").And.Contain("ปกติ");
        // the nested table inside the cell is gone: exactly one table
        html.Split("<table").Length.Should().Be(2);
    }

    [Fact]
    public void An_empty_paragraph_keeps_its_line_and_a_hard_break_is_a_br()
    {
        Render(Doc("{\"type\":\"paragraph\"}")).Should().Be("<p class=\"cs-p\">&nbsp;</p>");
        Render(Doc("{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"a\"},{\"type\":\"hardBreak\"},{\"type\":\"text\",\"text\":\"b\"}]}"))
            .Should().Be("<p class=\"cs-p\">a<br/>b</p>");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"type\":\"paragraph\"}")]
    [InlineData("{\"type\":\"doc\"}")]
    public void Anything_that_is_not_a_document_renders_nothing(string? json)
    {
        Render(json!).Should().BeEmpty();
        TipTapHtmlRenderer.CollectPhotoIds(json).Should().BeEmpty();
    }

    [Fact]
    public void An_oversized_or_too_deep_document_renders_nothing_or_stops_at_the_limit()
    {
        Render(Doc(P(new string('ก', TipTapHtmlRenderer.MaxJsonChars)))).Should().BeEmpty();

        // lists nested far beyond the limit: the deepest levels are not written, and the renderer does not blow the stack
        var nested = P("ลึกสุด");
        for (var i = 0; i < 40; i++)
            nested = "{\"type\":\"bulletList\",\"content\":[{\"type\":\"listItem\",\"content\":[" + nested + "]}]}";
        var html = Render(Doc(nested));
        html.Should().NotContain("ลึกสุด");
        html.Split("<ul").Length.Should().BeLessThan(25);
    }

    [Fact]
    public void Images_and_captions_are_centred_in_their_cells_with_a_height_cap_per_column_count()
    {
        var css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "partials", "book-custom-styles.html"));

        css.Should().Contain(".cs .cs-fig { margin:0; min-width:0; display:flex; flex-direction:column; align-items:center; text-align:center; }")
            .And.Contain("display:block; margin:0 auto; max-width:100%; width:auto; height:auto; object-fit:contain;")
            .And.Contain(".cs .cs-fig figcaption { align-self:stretch; text-align:center;")
            .And.Contain(".cs .cs-img { display:grid; gap:8px; margin:6px 0 8px; align-items:start;")
            .And.Contain(".cs-img.c2 .cs-fig img { max-height:300px; }").And.Contain(".cs-img.c3 .cs-fig img { max-height:210px; }");
    }

    [Fact]
    public void A_long_caption_is_cut_to_200_characters()
    {
        var id = Guid.NewGuid();
        var html = Render(Doc($"{{\"type\":\"imageRow\",\"attrs\":{{\"columns\":1}},\"content\":[{{\"type\":\"galleryImage\",\"attrs\":{{\"photoId\":\"{id}\",\"caption\":\"{new string('ก', 500)}\"}}}}]}}"),
            new Dictionary<Guid, string> { [id] = "file:///a.jpg" });

        html.Should().Contain("<figcaption>" + new string('ก', 200) + "</figcaption>");
    }

    // ---- editor upgrade: alignment, indent, textStyle, column widths ----------------------------------

    private static string Para(string attrs, string text = "x", string marks = "") =>
        $"{{\"type\":\"paragraph\",\"attrs\":{attrs},\"content\":[{{\"type\":\"text\",\"text\":\"{text}\"{marks}}}]}}";

    [Fact]
    public void Alignment_indent_colour_size_and_column_widths_render_from_closed_sets()
    {
        var html = Render(Doc(
            H(1, "ชื่อหัวข้อ"),   // the leading title heading is skipped
            "{\"type\":\"heading\",\"attrs\":{\"level\":1,\"textAlign\":\"center\"},\"content\":[{\"type\":\"text\",\"text\":\"H\"}]}",
            Para("{\"textAlign\":\"right\",\"indent\":2}", "a", ",\"marks\":[{\"type\":\"textStyle\",\"attrs\":{\"color\":\"#B91C1C\",\"fontSize\":\"18pt\"}}]"),
            Para("{\"textAlign\":null,\"indent\":0}", "b", ",\"marks\":[{\"type\":\"textStyle\",\"attrs\":{\"color\":null,\"fontSize\":null}}]"),
            Para("{\"textAlign\":\"justify\"}", "c", ",\"marks\":[{\"type\":\"textStyle\",\"attrs\":{\"fontSize\":\"9pt\"}}]"),
            "{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[" +
            "{\"type\":\"tableCell\",\"attrs\":{\"colspan\":2,\"colwidth\":[100,100]},\"content\":[" + P("t") + "]}," +
            "{\"type\":\"tableCell\",\"attrs\":{\"colwidth\":null},\"content\":[" + P("u") + "]}]}," +
            "{\"type\":\"tableRow\",\"content\":[{\"type\":\"tableCell\",\"attrs\":{\"colwidth\":[999]},\"content\":[" + P("v") + "]}]}]}"));

        html.Should().Contain("<div class=\"bk-h2 cs-h cs-a-center\"><span>H</span></div>")
            .And.Contain("<p class=\"cs-p cs-a-right cs-in2\"><span style=\"color:#b91c1c;font-size:18pt\">a</span></p>")
            .And.Contain("<p class=\"cs-p\">b</p>")
            .And.Contain("<p class=\"cs-p cs-a-justify\"><span style=\"font-size:9pt\">c</span></p>")
            // 100,100 + a column with no width: it takes the rest of the 680px portrait content width; px never emitted
            .And.Contain("<table class=\"vt cs-t cs-fixed\"><colgroup><col style=\"width:14.7%\"/><col style=\"width:14.7%\"/><col style=\"width:70.6%\"/></colgroup><tbody>")
            .And.NotContain("px").And.NotContain("999");
    }

    [Fact]
    public void Colwidth_of_the_wrong_shape_is_ignored_and_the_table_keeps_auto_layout()
    {
        var html = Render(Doc("{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[" +
            "{\"type\":\"tableCell\",\"attrs\":{\"colwidth\":[5]},\"content\":[" + P("a") + "]}," +          // below 24
            "{\"type\":\"tableCell\",\"attrs\":{\"colwidth\":[100,100]},\"content\":[" + P("b") + "]}," +    // length != colspan
            "{\"type\":\"tableCell\",\"attrs\":{\"colwidth\":\"100;x\"},\"content\":[" + P("c") + "]}]}]}"));

        html.Should().Contain("<table class=\"vt cs-t\"><tbody>").And.NotContain("colgroup").And.NotContain("cs-fixed");
    }

    [Theory]
    [InlineData("{\"textAlign\":\"center;background:url(x)\",\"indent\":9}")]
    [InlineData("{\"textAlign\":\"x\\\" onclick=\\\"y\",\"indent\":\"1\\\" onclick=\\\"y\"}")]
    [InlineData("{\"textAlign\":7,\"indent\":-3}")]
    public void A_bad_alignment_or_indent_is_dropped_and_the_text_still_renders(string attrs)
    {
        var html = Render(Doc(Para(attrs, "keep")));

        html.Should().Contain("<p class=\"cs-p\">keep</p>").And.NotContain("onclick").And.NotContain("background").And.NotContain("style=");
    }

    [Theory]
    [InlineData("red;background:url(x)", "1em;position:fixed")]
    [InlineData("#ff000", "2em")]
    [InlineData("#000000;x", "12pt;x:y")]
    [InlineData("#000", "1.25em")]
    [InlineData("#11182", "5.5pt")]
    [InlineData("rgb(0,0,0)", "12pt;x:y")]
    [InlineData("#fff", "8pt;x")]
    [InlineData("\\\"><script>x</script>", "\\\" onclick=\\\"y")]
    public void A_bad_text_style_is_dropped_and_the_text_still_renders(string color, string size)
    {
        var html = Render(Doc(Para("{}", "keep", $",\"marks\":[{{\"type\":\"textStyle\",\"attrs\":{{\"color\":\"{color}\",\"fontSize\":\"{size}\"}}}}]")));

        html.Should().Contain("<p class=\"cs-p\">keep</p>").And.NotContain("style=").And.NotContain("<script").And.NotContain("onclick").And.NotContain("position");
    }

    [Fact]
    public void A_text_style_with_one_good_and_one_bad_value_keeps_only_the_good_one()
    {
        var html = Render(Doc(Para("{}", "x", ",\"marks\":[{\"type\":\"textStyle\",\"attrs\":{\"color\":\"#1D4ED8\",\"fontSize\":\"1em;position:fixed\"}}]")));

        html.Should().Contain("<span style=\"color:#1d4ed8\">x</span>").And.NotContain("position");
    }

    // ---- the leading title heading is printed by the template, not by the body ------------------------

    private static string H(int level, string text) =>
        $"{{\"type\":\"heading\",\"attrs\":{{\"level\":{level}}},\"content\":[{{\"type\":\"text\",\"text\":\"{text}\"}}]}}";

    [Fact]
    public void A_leading_level_1_heading_is_the_title_and_is_skipped()
    {
        var html = Render(Doc(H(1, "ชื่อหัวข้อ"), P("เนื้อหา")));

        html.Should().Be("<p class=\"cs-p\">เนื้อหา</p>");
    }

    [Fact]
    public void A_leading_level_1_heading_is_skipped_even_when_it_differs_from_the_stored_title()
    {
        // the renderer is not given Title on purpose: the FE derives it from this heading, so any difference is stale data
        var html = Render(Doc(H(1, "ข้อความอื่น"), H(1, "หัวข้อที่สอง"), P("เนื้อหา")));

        html.Should().NotContain("ข้อความอื่น").And.Contain("<div class=\"bk-h2 cs-h\"><span>หัวข้อที่สอง</span></div>");
    }

    [Fact]
    public void Older_docs_that_do_not_start_with_a_level_1_heading_render_unchanged()
    {
        var html = Render(Doc(P("ย่อหน้าแรก"), H(1, "หัวข้อกลาง"), H(2, "หัวข้อรอง")));

        html.Should().Contain("ย่อหน้าแรก").And.Contain("หัวข้อกลาง").And.Contain("หัวข้อรอง");
        Render(Doc(H(2, "หัวข้อรองก่อน"), P("x"))).Should().Contain("หัวข้อรองก่อน");
    }

    [Fact]
    public void An_untitled_page_keeps_a_level_1_heading_typed_at_the_top()
    {
        foreach (var title in new string?[] { "", "  ", null })
            Render(Doc(H(1, "หัวข้อที่พิมพ์เอง"), P("เนื้อหา")), title: title)
                .Should().Contain("<div class=\"bk-h2 cs-h\"><span>หัวข้อที่พิมพ์เอง</span></div>").And.Contain("เนื้อหา");

        // titled: still skipped
        Render(Doc(H(1, "หัวข้อที่พิมพ์เอง"), P("เนื้อหา")), title: "ชื่อหัวข้อ").Should().Be("<p class=\"cs-p\">เนื้อหา</p>");
    }

    [Fact]
    public void The_book_and_preview_paths_pass_the_title_so_an_untitled_section_keeps_its_heading()
    {
        var json = Doc(H(1, "หัวข้อที่พิมพ์เอง"), P("เนื้อหา"));
        var sections = CustomSectionLoader.Build(
            [(Guid.NewGuid(), "", json, "intro", null, true, "Portrait", 0), (Guid.NewGuid(), "ชื่อ", json, "intro", null, true, "Portrait", 1)], withBody: true, NoPhotos);

        sections[0].Html!.Value.Should().Contain("หัวข้อที่พิมพ์เอง");
        sections[1].Html!.Value.Should().NotContain("หัวข้อที่พิมพ์เอง");
    }

    [Fact]
    public void A_doc_that_is_only_the_title_renders_empty_and_the_section_loader_path_skips_it_too()
    {
        Render(Doc(H(1, "เฉพาะชื่อ"))).Should().BeEmpty();

        // CustomSectionLoader.Build is the book path; the preview endpoint calls the same TipTapHtmlRenderer.Render
        var sections = CustomSectionLoader.Build(
            [(Guid.NewGuid(), "ชื่อหัวข้อ", Doc(H(1, "ชื่อหัวข้อ"), P("เนื้อหา")), "intro", null, true, "Portrait", 0)], withBody: true, NoPhotos);

        sections.Single().Html!.Value.Should().Be("<p class=\"cs-p\">เนื้อหา</p>");
    }

    [Theory]
    [InlineData("#ffc000")] [InlineData("#00B0F0")] [InlineData("#FFFFFF")] [InlineData("#0a0B0c")]
    public void Any_6_digit_hex_colour_renders_in_lowercase(string color) =>
        Render(Doc(Para("{}", "x", $",\"marks\":[{{\"type\":\"textStyle\",\"attrs\":{{\"color\":\"{color}\"}}}}]")))
            .Should().Contain($"<span style=\"color:{color.ToLowerInvariant()}\">x</span>");

    [Theory]
    [InlineData("#fff")] [InlineData("red")] [InlineData("rgb(0,0,0)")] [InlineData("#000000;x")] [InlineData("#00000g")] [InlineData("#0000000")]
    [InlineData("000000")] [InlineData(" #ffc000")] [InlineData("#ffc000 ")] [InlineData("#ffc000\\n")] [InlineData("#ffc000;background:url(x)")] [InlineData("")]
    public void A_colour_that_is_not_exactly_hash_plus_6_hex_digits_is_dropped(string color) =>
        Render(Doc(Para("{}", "x", $",\"marks\":[{{\"type\":\"textStyle\",\"attrs\":{{\"color\":\"{color}\"}}}}]")))
            .Should().Be("<p class=\"cs-p\">x</p>");

    [Theory]
    [InlineData("6pt")] [InlineData("6.5pt")] [InlineData("8pt")] [InlineData("12pt")] [InlineData("13pt")] [InlineData("35.5pt")] [InlineData("36pt")]
    public void Point_sizes_render_and_anything_else_is_dropped(string size)
    {
        string Html(string z) => Render(Doc(Para("{}", "x", $",\"marks\":[{{\"type\":\"textStyle\",\"attrs\":{{\"fontSize\":\"{z}\"}}}}]")));

        Html(size).Should().Contain($"<span style=\"font-size:{size}\">x</span>");
        foreach (var bad in new[] { "1.25em", "12pt;x:y", "12PT", "5.5pt", "5pt", "36.5pt", "37pt", "6.0pt", "06pt", "+6pt", "6.25pt", "6.50pt", "12 pt", "1e1pt", "pt" })
            Html(bad).Should().Be("<p class=\"cs-p\">x</p>");
    }

    [Fact]
    public void A_zero_colwidth_entry_is_unset_and_shares_the_rest_like_a_null_width()
    {
        // columns: 100, unset (0), 300 -> unset takes the rest of 680.3px (280.3)
        var html = Render(Doc("{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[" +
            "{\"type\":\"tableCell\",\"attrs\":{\"colspan\":2,\"colwidth\":[100,0]},\"content\":[" + P("a") + "]}," +
            "{\"type\":\"tableCell\",\"attrs\":{\"colwidth\":[300]},\"content\":[" + P("b") + "]}]}]}"));

        html.Should().Contain("<colgroup><col style=\"width:14.7%\"/><col style=\"width:41.2%\"/><col style=\"width:44.1%\"/></colgroup>");

        // only zeros: nothing is known, so no colgroup; negative / 1..23 still invalidate the cell's widths
        Render(Doc("{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[{\"type\":\"tableCell\",\"attrs\":{\"colwidth\":[0]},\"content\":[" + P("a") + "]}]}]}"))
            .Should().NotContain("colgroup");
        Render(Doc("{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[{\"type\":\"tableCell\",\"attrs\":{\"colwidth\":[-1]},\"content\":[" + P("a") + "]}]}]}"))
            .Should().NotContain("colgroup");
    }

    // ---- gallery image width (percent of its cell) ----------------------------------------------------

    [Theory]
    [InlineData("10", "width:10%")] [InlineData("50", "width:50%")] [InlineData("100", "width:100%")]
    public void A_gallery_image_width_in_range_renders_as_a_fixed_percent_style(string width, string expected)
    {
        var id = Guid.NewGuid();
        var html = Render(Doc(ImageRow(id, width)), new Dictionary<Guid, string> { [id] = "file:///a.jpg" });

        html.Should().Contain($"<figure class=\"cs-fig cs-fig-w\" style=\"{expected}\"><img alt=\"\" src=\"file:///a.jpg\"/>");
    }

    [Theory]
    [InlineData("null")] [InlineData("0")] [InlineData("9")] [InlineData("101")] [InlineData("-5")] [InlineData("50.5")]
    [InlineData("\"50%\"")] [InlineData("\"50;x\"")] [InlineData("\"50\"")] [InlineData("true")] [InlineData("[50]")]
    public void A_missing_or_bad_gallery_image_width_is_dropped_and_the_image_keeps_its_full_width(string width)
    {
        var id = Guid.NewGuid();
        var html = Render(Doc(ImageRow(id, width)), new Dictionary<Guid, string> { [id] = "file:///a.jpg" });

        html.Should().Contain("<figure class=\"cs-fig\"><img alt=\"\" src=\"file:///a.jpg\"/>").And.NotContain("style=").And.NotContain("cs-fig-w");
    }

    private static string ImageRow(Guid id, string width) =>
        $"{{\"type\":\"imageRow\",\"attrs\":{{\"columns\":2}},\"content\":[{{\"type\":\"galleryImage\",\"attrs\":{{\"photoId\":\"{id}\",\"width\":{width}}}}}]}}";

    private static string TwoRowTable(params string[] widths) =>
        Doc("{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[" +
            string.Join(",", widths.Select(w => "{\"type\":\"tableCell\",\"attrs\":{\"colwidth\":" + w + "},\"content\":[" + P("c") + "]}")) + "]}]}");

    private static string Cols(string html) =>
        string.Concat(System.Text.RegularExpressions.Regex.Matches(html, "width:([0-9.]+)%").Select(m => m.Groups[1].Value + ";"));

    [Fact]
    public void One_set_column_leaves_the_rest_of_the_content_width_to_the_unset_ones_like_the_editor()
    {
        // 288px set, two unset: (680.3 - 288) / 2 = 196.2 each -> 42.33 / 28.83 / 28.83 (not equal thirds)
        Cols(Render(TwoRowTable("[288]", "null", "[0]"))).Should().Be("42.33;28.83;28.83;");
        // the defect's case: 118 and 288 set around one unset
        Cols(Render(TwoRowTable("[118]", "null", "[288]"))).Should().Be("17.34;40.32;42.33;");
    }

    [Fact]
    public void A_landscape_section_uses_the_wider_content_width()
    {
        // 297mm - 2 x 10mm = 1046.9px: (1046.9 - 288) / 2 each
        Cols(Render(TwoRowTable("[288]", "null", "null"), landscape: true)).Should().Be("27.51;36.25;36.25;");
    }

    [Fact]
    public void Known_widths_over_the_content_width_give_the_unset_columns_a_24px_floor_and_everything_is_normalised()
    {
        // 1000 + 400 > 680: the unset column gets 24px; total 1424
        Cols(Render(TwoRowTable("[1000]", "[400]", "null"))).Should().Be("70.22;28.09;1.69;");
    }

    [Fact]
    public void A_first_line_indent_is_a_class_on_the_paragraph_also_inside_list_items_and_table_cells_and_the_css_is_text_indent()
    {
        var indented = Para("{\"indent\":3}", "i");
        var html = Render(Doc(
            "{\"type\":\"bulletList\",\"content\":[{\"type\":\"listItem\",\"content\":[" + indented + "]}]}",
            "{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[{\"type\":\"tableCell\",\"content\":[" + indented + "]}]}]}"));

        html.Should().Contain("<li><p class=\"cs-p cs-in3\">").And.Contain("<td><p class=\"cs-p cs-in3\">");

        var css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "partials", "book-custom-styles.html"));
        foreach (var (level, cm) in new[] { (1, "1.25"), (2, "2.5"), (3, "3.75"), (4, "5") })
            css.Should().Contain($".cs .cs-in{level} {{ text-indent:{cm}cm; }}");
        css.Should().NotContain("margin-left:1.25cm");
    }

    private static string TableWith(string attrs) =>
        Doc("{\"type\":\"table\"" + attrs + ",\"content\":[{\"type\":\"tableRow\",\"content\":[{\"type\":\"tableCell\",\"attrs\":{\"colwidth\":[100]},\"content\":[" + P("c") + "]}]}]}");

    [Fact]
    public void A_borderless_table_gets_the_plain_class_and_keeps_its_column_widths()
    {
        Render(TableWith(",\"attrs\":{\"borderless\":true}")).Should().Contain("<table class=\"vt cs-t cs-t-plain cs-fixed\"><colgroup><col style=\"width:100%\"/>");
        Render(TableWith("")).Should().Contain("<table class=\"vt cs-t cs-fixed\">").And.NotContain("cs-t-plain");   // default stays bordered
        Render(TableWith(",\"attrs\":{\"borderless\":null}")).Should().NotContain("cs-t-plain");
        Render(TableWith(",\"attrs\":{\"borderless\":false}")).Should().NotContain("cs-t-plain");

        var css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "partials", "book-custom-styles.html"));
        css.Should().Contain(".cs table.cs-t.cs-t-plain { font-size:10.5pt; line-height:1.75; }").And.Contain("border:0; background:none;");
    }

    [Theory]
    [InlineData("\"true\"")] [InlineData("1")] [InlineData("0")] [InlineData("[true]")] [InlineData("\"x\\\" onclick=\\\"y\"")] [InlineData("{}")]
    public void A_borderless_value_other_than_true_is_dropped(string value) =>
        Render(TableWith($",\"attrs\":{{\"borderless\":{value}}}")).Should().Contain("<table class=\"vt cs-t cs-fixed\">").And.NotContain("cs-t-plain").And.NotContain("onclick");

    // ---- short-form pieces: checkbox, dotted mark, heading bar ----------------------------------------

    private static string Cb(string checkedValue) => "{\"type\":\"checkbox\",\"attrs\":{\"checked\":" + checkedValue + "}}";
    private static string Mixed(params string[] inline) => "{\"type\":\"paragraph\",\"content\":[" + string.Join(",", inline) + "]}";
    private static string Txt(string text, string marks = "") => $"{{\"type\":\"text\",\"text\":\"{text}\"{marks}}}";

    [Fact]
    public void A_checkbox_renders_the_short_forms_box_markup_inline()
    {
        var html = Render(Doc(
            Mixed(Cb("true"), Txt(" ใช่ "), Cb("false"), Txt(" ไม่ใช่")),
            "{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[{\"type\":\"tableCell\",\"content\":[" + Mixed(Cb("true")) + "]}]}]}",
            H(2, "หัวข้อ").Replace("\"content\":[", "\"content\":[" + Cb("false") + ",")));

        html.Should().Contain("<p class=\"cs-p\"><i class=\"bx on\"></i> ใช่ <i class=\"bx\"></i> ไม่ใช่</p>")
            .And.Contain("<td><p class=\"cs-p\"><i class=\"bx on\"></i></p></td>")
            .And.Contain("<span><i class=\"bx\"></i>หัวข้อ</span>");

        var css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "partials", "book-custom-styles.html"));
        css.Should().Contain(".cs .bx {").And.Contain(".cs .bx.on {").And.Contain(".cs .cs-dot { border-bottom:1px dotted #000; }")
            .And.Contain(".cs .cs-h.cs-bar { background:#e4e4e4;");
    }

    [Theory]
    [InlineData("\"true\"")] [InlineData("1")] [InlineData("null")] [InlineData("[]")] [InlineData("\"x\\\" onclick=\\\"y\"")]
    public void A_checkbox_whose_checked_is_not_a_boolean_is_dropped(string value)
    {
        var html = Render(Doc(Mixed(Txt("a"), Cb(value), Txt("b"))));

        html.Should().Be("<p class=\"cs-p\">ab</p>");
        Render(Doc(Mixed("{\"type\":\"checkbox\"}", Txt("x")))).Should().Be("<p class=\"cs-p\">x</p>");   // no attrs at all
    }

    [Fact]
    public void A_checkbox_outside_a_paragraph_or_heading_is_dropped()
    {
        Render(Doc(Cb("true"), P("x"))).Should().Be("<p class=\"cs-p\">x</p>");
    }

    [Fact]
    public void The_dotted_mark_wraps_the_text_in_a_fixed_class_span_and_nbsp_only_text_keeps_its_width()
    {
        var nbsp = "\u00A0\u00A0\u00A0\u00A0\u00A0\u00A0";
        var html = Render(Doc(
            Mixed(Txt("ชื่อ ", ""), Txt(nbsp, ",\"marks\":[{\"type\":\"dotted\"}]")),
            Mixed(Txt("ค่า", ",\"marks\":[{\"type\":\"bold\"},{\"type\":\"dotted\"},{\"type\":\"textStyle\",\"attrs\":{\"fontSize\":\"12pt\"}}]"))));

        // the six NBSPs are still there (HtmlEncode writes U+00A0 as &#160;), inside the dotted span: not collapsed, not trimmed
        System.Text.RegularExpressions.Regex.Match(html, "<span class=\"cs-dot\">((?:&#160;|\u00A0|&nbsp;){6})</span>").Success.Should().BeTrue();
        html.Should().Contain("<strong><span class=\"cs-dot\"><span style=\"font-size:12pt\">ค่า</span></span></strong>");
    }

    [Fact]
    public void A_heading_bar_adds_the_bar_class_only_for_true()
    {
        string Bar(string v) => Render(Doc(H(1, "ชื่อ"), "{\"type\":\"heading\",\"attrs\":{\"level\":2,\"bar\":" + v + "},\"content\":[{\"type\":\"text\",\"text\":\"แถบ\"}]}"));

        Bar("true").Should().Contain("<div class=\"bk-h2 sub cs-h cs-h2 cs-bar\"><span>แถบ</span></div>");
        foreach (var bad in new[] { "false", "null", "\"true\"", "1", "\"x\\\" onclick=\\\"y\"" })
            Bar(bad).Should().Contain("<div class=\"bk-h2 sub cs-h cs-h2\"><span>แถบ</span></div>").And.NotContain("cs-bar").And.NotContain("onclick");
    }

    [Fact]
    public void A_dotted_checkbox_and_bar_sample_renders_this_exact_html()
    {
        var html = Render(Doc(H(1, "ชื่อหัวข้อ"),
            "{\"type\":\"heading\",\"attrs\":{\"level\":2,\"bar\":true},\"content\":[{\"type\":\"text\",\"text\":\"ส่วนที่ 1\"}]}",
            Mixed(Cb("true"), Txt(" มี  "), Txt("\u00A0\u00A0\u00A0", ",\"marks\":[{\"type\":\"dotted\"}]"), Cb("false"))));

        html.Should().Be("<div class=\"bk-h2 sub cs-h cs-h2 cs-bar\"><span>ส่วนที่ 1</span></div>" +
                         "<p class=\"cs-p\"><i class=\"bx on\"></i> มี  <span class=\"cs-dot\">&#160;&#160;&#160;</span><i class=\"bx\"></i></p>");
    }

    [Fact]
    public void An_explicit_left_align_is_emitted_so_it_beats_the_centred_table_header_default()
    {
        var html = Render(Doc("{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[" +
            "{\"type\":\"tableHeader\",\"content\":[" + Para("{\"textAlign\":\"left\"}", "ซ้าย") + "]}," +
            "{\"type\":\"tableHeader\",\"content\":[" + Para("{\"textAlign\":null}", "กลาง") + "]}]}]}"));

        html.Should().Contain("<th><p class=\"cs-p cs-a-left\">ซ้าย</p></th>").And.Contain("<th><p class=\"cs-p\">กลาง</p></th>");

        // the p carries its own text-align, which wins over the th's inherited centring (".cs table.cs-t th { text-align:center }" and "table.vt th" set it on the th itself)
        var css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "partials", "book-custom-styles.html"));
        css.Should().Contain(".cs .cs-a-left { text-align:left; }").And.Contain(".cs table.cs-t th { text-align:center; }");
    }

    // ---- mixed orientation: pageBreak.orientation -------------------------------------------------------

    private static string Brk(string? orientation = null) =>
        orientation is null ? "{\"type\":\"pageBreak\"}" : "{\"type\":\"pageBreak\",\"attrs\":{\"orientation\":" + orientation + "}}";
    private const string Land = "<div class=\"landscape-page\">";
    private const string Port = "<div class=\"portrait-page\" data-orientation=\"portrait\">";

    [Fact]
    public void Portrait_then_a_landscape_run_then_portrait_wraps_exactly_the_landscape_blocks_and_adds_no_blank_page()
    {
        var html = Render(Doc(P("a"), Brk("\"landscape\""), P("b"), P("b2"), Brk("\"portrait\""), P("c")));

        html.Should().Be("<p class=\"cs-p\">a</p>" + Land + "<p class=\"cs-p\">b</p><p class=\"cs-p\">b2</p></div>" + Port + "<p class=\"cs-p\">c</p></div>");
        html.Split("landscape-page").Length.Should().Be(2);   // exactly one landscape wrapper
        html.Should().NotContain("cs-pb");                    // the wrappers carry the page breaks: no plain break next to them
    }

    [Fact]
    public void A_landscape_section_wraps_its_portrait_runs_and_starts_the_next_landscape_run_in_its_own_wrapper()
    {
        var html = Render(Doc(P("a"), Brk("\"portrait\""), P("b"), Brk("\"landscape\""), P("c")), landscape: true);

        html.Should().Be("<p class=\"cs-p\">a</p>" + Port + "<p class=\"cs-p\">b</p></div>" + Land + "<p class=\"cs-p\">c</p></div>");
    }

    [Fact]
    public void A_plain_break_is_unchanged_and_a_break_naming_the_orientation_already_in_force_is_a_plain_break()
    {
        Render(Doc(P("a"), Brk(), P("b"))).Should().Be("<p class=\"cs-p\">a</p><div class=\"cs-pb\"></div><p class=\"cs-p\">b</p>");
        Render(Doc(P("a"), Brk("null"), P("b"))).Should().Be("<p class=\"cs-p\">a</p><div class=\"cs-pb\"></div><p class=\"cs-p\">b</p>");
        Render(Doc(P("a"), Brk("\"portrait\""), P("b"))).Should().Be("<p class=\"cs-p\">a</p><div class=\"cs-pb\"></div><p class=\"cs-p\">b</p>");
        Render(Doc(P("a"), Brk("\"landscape\""), P("b")), landscape: true).Should().Be("<p class=\"cs-p\">a</p><div class=\"cs-pb\"></div><p class=\"cs-p\">b</p>");
    }

    [Fact]
    public void Breaks_in_a_row_collapse_and_a_trailing_break_prints_nothing()
    {
        // an orientation break followed by a plain one: one page start, no blank page
        Render(Doc(P("a"), Brk("\"landscape\""), Brk(), P("b"))).Should().Be("<p class=\"cs-p\">a</p>" + Land + "<p class=\"cs-p\">b</p></div>");
        // landscape then straight back to portrait with nothing between: the empty run prints no page, and the break that is left is a plain one
        Render(Doc(P("a"), Brk("\"landscape\""), Brk("\"portrait\""), P("b"))).Should().Be("<p class=\"cs-p\">a</p><div class=\"cs-pb\"></div><p class=\"cs-p\">b</p>");
        // at the end: nothing, not even an empty landscape page
        Render(Doc(P("a"), Brk("\"landscape\""))).Should().Be("<p class=\"cs-p\">a</p>");
        Render(Doc(P("a"), Brk("\"landscape\""), P("b"), Brk("\"portrait\""))).Should().Be("<p class=\"cs-p\">a</p>" + Land + "<p class=\"cs-p\">b</p></div>");
    }

    [Theory]
    [InlineData("\"sideways\"")] [InlineData("\"Landscape\"")] [InlineData("\"LANDSCAPE\"")] [InlineData("1")] [InlineData("true")] [InlineData("\"landscape;x\"")] [InlineData("\"\"")]
    public void A_bad_orientation_is_dropped_and_the_break_is_a_plain_one(string value) =>
        Render(Doc(P("a"), Brk(value), P("b"))).Should().Be("<p class=\"cs-p\">a</p><div class=\"cs-pb\"></div><p class=\"cs-p\">b</p>");

    [Fact]
    public void A_table_in_a_landscape_run_uses_the_landscape_content_width_for_its_column_widths()
    {
        var table = TwoRowTable("[288]", "null", "null");
        var inner = table[table.IndexOf("{\"type\":\"table\"", StringComparison.Ordinal)..^2];   // the table node out of its doc
        var html = Render(Doc(P("a"), Brk("\"landscape\""), inner));

        html.Should().Contain(Land);
        Cols(html).Should().Be("27.51;36.25;36.25;");   // 1046.9px, not the portrait 680.3px (42.33;28.83;28.83)
    }

    [Fact]
    public void A_plain_paragraph_is_a_plain_p_never_a_heading_or_bold_and_no_stylesheet_rule_makes_it_bold()
    {
        // before and after the orientation / hideTitle work the body of a plain paragraph is exactly this
        var html = Render(Doc(H(1, "ชื่อหัวข้อ"), P("ย่อหน้าธรรมดา"), Brk("\"landscape\""), P("หน้าแนวนอน"), Brk("\"portrait\""), P("กลับมาแนวตั้ง")));

        html.Should().Be("<p class=\"cs-p\">ย่อหน้าธรรมดา</p>" + Land + "<p class=\"cs-p\">หน้าแนวนอน</p></div>" + Port + "<p class=\"cs-p\">กลับมาแนวตั้ง</p></div>");
        html.Should().NotContain("<strong").And.NotContain("<b>").And.NotContain("bk-h").And.NotContain("<h1").And.NotContain("font-weight");

        // no rule of the custom stylesheet gives .cs-p (or any .cs p) a weight
        var css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "partials", "book-custom-styles.html"));
        foreach (var rule in System.Text.RegularExpressions.Regex.Matches(css, @"(?<sel>[^{}/]+)\{(?<body>[^}]*)\}").Where(m => m.Groups["sel"].Value.Contains("cs-p") || m.Groups["sel"].Value.Contains(" p")))
            rule.Groups["body"].Value.Should().NotContain("font-weight", $"rule '{rule.Groups["sel"].Value.Trim()}'");
    }

    [Fact]
    public void A_compact_table_gets_the_compact_class_alone_or_with_the_plain_one_and_only_for_true()
    {
        Render(TableWith(",\"attrs\":{\"compact\":true}")).Should().Contain("<table class=\"vt cs-t cs-compact cs-fixed\">");
        Render(TableWith(",\"attrs\":{\"compact\":true,\"borderless\":true}")).Should().Contain("<table class=\"vt cs-t cs-t-plain cs-compact cs-fixed\">");
        foreach (var bad in new[] { "false", "null", "\"true\"", "1", "{}" })
            Render(TableWith($",\"attrs\":{{\"compact\":{bad}}}")).Should().Contain("<table class=\"vt cs-t cs-fixed\">").And.NotContain("cs-compact");

        var css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "partials", "book-custom-styles.html"));
        css.Should().Contain(".cs table.cs-t.cs-compact { font-size:8pt; line-height:1.3; }").And.Contain("padding:2px 3px;");
    }

    // ---- a single image in a table cell ----------------------------------------------------------------

    private static string CellWithImages(params string[] images) =>
        Doc("{\"type\":\"table\",\"content\":[{\"type\":\"tableRow\",\"content\":[{\"type\":\"tableCell\",\"content\":[" + string.Join(",", images) + "]}]}]}");

    private static string Img(Guid id, string attrs = "") => "{\"type\":\"galleryImage\",\"attrs\":{\"photoId\":\"" + id + "\"" + attrs + "}}";

    [Fact]
    public void An_image_in_a_cell_renders_as_a_figure_of_the_cell_with_a_width_percent_and_no_px()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var photos = new Dictionary<Guid, string> { [a] = "file:///a.jpg", [b] = "file:///b.jpg" };

        var html = Render(CellWithImages(P("ก่อน"), Img(a, ",\"width\":50,\"caption\":\"คำอธิบาย <b>\""), Img(b)), photos);

        html.Should().Contain("<td><p class=\"cs-p\">ก่อน</p>" +
                              "<figure class=\"cs-fig cs-fig-cell cs-fig-w\" style=\"width:50%\"><img alt=\"\" src=\"file:///a.jpg\"/><figcaption>คำอธิบาย &lt;b&gt;</figcaption></figure>" +
                              "<figure class=\"cs-fig cs-fig-cell\"><img alt=\"\" src=\"file:///b.jpg\"/></figure></td>");
        html.Should().NotContain("px").And.NotContain("overflow");

        var css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "partials", "book-custom-styles.html"));
        css.Should().Contain(".cs table.cs-t td img, .cs table.cs-t th img { max-width:100%; height:auto; }")
            .And.Contain(".cs table.cs-t .cs-fig-cell { margin:2px auto; max-width:100%; break-inside:avoid; }")
            .And.Contain(".cs table.cs-t tr { break-inside:avoid; }");
    }

    [Theory]
    [InlineData(",\"width\":9")] [InlineData(",\"width\":101")] [InlineData(",\"width\":\"50%\"")] [InlineData(",\"width\":\"50;x\"")] [InlineData(",\"width\":null")]
    public void A_bad_width_on_a_cell_image_is_dropped_and_the_image_keeps_the_cells_width(string width)
    {
        var id = Guid.NewGuid();

        Render(CellWithImages(Img(id, width)), new Dictionary<Guid, string> { [id] = "file:///a.jpg" })
            .Should().Contain("<td><figure class=\"cs-fig cs-fig-cell\"><img alt=\"\" src=\"file:///a.jpg\"/></figure></td>");
    }

    [Fact]
    public void A_cell_image_that_is_not_one_of_this_appraisals_photos_is_dropped_and_its_id_is_still_collected_for_the_lookup()
    {
        var mine = Guid.NewGuid();
        var other = Guid.NewGuid();
        var json = CellWithImages(Img(other), P("نص"));

        Render(json, new Dictionary<Guid, string> { [mine] = "file:///a.jpg" }).Should().NotContain("<img").And.NotContain("file:///");
        TipTapHtmlRenderer.CollectPhotoIds(CellWithImages(Img(mine), Img(other))).Should().BeEquivalentTo([mine, other]);
    }

    [Fact]
    public void Only_cells_print_a_lone_gallery_image_a_list_item_or_a_top_level_one_is_dropped()
    {
        var id = Guid.NewGuid();
        var photos = new Dictionary<Guid, string> { [id] = "file:///a.jpg" };

        Render(Doc(Img(id)), photos).Should().BeEmpty();
        Render(Doc("{\"type\":\"bulletList\",\"content\":[{\"type\":\"listItem\",\"content\":[" + Img(id) + "]}]}"), photos).Should().NotContain("<img");
    }

    // ---- picture alignment inside its frame: galleryImage.align ------------------------------------------

    [Theory]
    [InlineData("\"left\"", " cs-fig-l")] [InlineData("\"right\"", " cs-fig-r")] [InlineData("\"center\"", "")] [InlineData("null", "")]
    public void An_image_row_figure_gets_a_fixed_alignment_class_only_for_left_and_right(string align, string cls)
    {
        var id = Guid.NewGuid();
        var html = Render(Doc(ImageRow(id, "50").Replace("\"width\":50", "\"width\":50,\"align\":" + align)), new Dictionary<Guid, string> { [id] = "file:///a.jpg" });

        html.Should().Contain($"<figure class=\"cs-fig{cls} cs-fig-w\" style=\"width:50%\"><img");
    }

    [Fact]
    public void A_cell_figure_aligns_too_and_the_class_sits_next_to_the_cell_and_width_classes()
    {
        var id = Guid.NewGuid();
        var photos = new Dictionary<Guid, string> { [id] = "file:///a.jpg" };

        Render(CellWithImages(Img(id, ",\"align\":\"right\"")), photos)
            .Should().Contain("<td><figure class=\"cs-fig cs-fig-cell cs-fig-r\"><img");
        Render(CellWithImages(Img(id, ",\"align\":\"left\",\"width\":40")), photos)
            .Should().Contain("<figure class=\"cs-fig cs-fig-cell cs-fig-l cs-fig-w\" style=\"width:40%\">");
        Render(CellWithImages(Img(id)), photos).Should().Contain("<figure class=\"cs-fig cs-fig-cell\">");
    }

    [Theory]
    [InlineData("\"LEFT\"")] [InlineData("\"start\"")] [InlineData("\"left;float:right\"")] [InlineData("\"left\\\" onclick=\\\"x\"")] [InlineData("1")] [InlineData("true")] [InlineData("[]")]
    public void A_bad_image_alignment_is_dropped_and_the_figure_stays_centred(string align)
    {
        var id = Guid.NewGuid();
        var html = Render(CellWithImages(Img(id, ",\"align\":" + align)), new Dictionary<Guid, string> { [id] = "file:///a.jpg" });

        html.Should().Contain("<td><figure class=\"cs-fig cs-fig-cell\"><img").And.NotContain("cs-fig-l").And.NotContain("cs-fig-r").And.NotContain("onclick").And.NotContain("float");
    }

    [Fact]
    public void The_alignment_classes_are_styled_with_the_caption_following_the_picture()
    {
        var css = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "partials", "book-custom-styles.html"));

        css.Should().Contain(".cs .cs-fig.cs-fig-l { align-items:flex-start; justify-self:start; text-align:left; }")
            .And.Contain(".cs .cs-fig.cs-fig-r { align-items:flex-end; justify-self:end; text-align:right; }")
            .And.Contain(".cs .cs-fig.cs-fig-l figcaption { text-align:left; }").And.Contain(".cs .cs-fig.cs-fig-r figcaption { text-align:right; }")
            .And.Contain(".cs table.cs-t .cs-fig-cell.cs-fig-l { margin:2px auto 2px 0; }").And.Contain(".cs table.cs-t .cs-fig-cell.cs-fig-r { margin:2px 0 2px auto; }");
    }
}
