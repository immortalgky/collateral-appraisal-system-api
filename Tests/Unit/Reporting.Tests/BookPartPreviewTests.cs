using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Application.CustomSections;
using Reporting.Application.Features.ReportBook;
using Reporting.Application.Models;
using Reporting.Application.Models.Sections;
using Reporting.Application.Services;
using Reporting.Data;
using Reporting.Infrastructure.Rendering;
using Reporting.Tests.Infrastructure;
using SkiaSharp;

namespace Reporting.Tests;

/// <summary>The live preview of one part of the book (GET /appraisals/{id}/report-book/parts/{key}/html).</summary>
public class BookPartPreviewTests
{
    private static readonly ScribanTemplateRenderer Renderer = new(NullLogger<ScribanTemplateRenderer>.Instance);
    private static readonly string Page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "appraisal-book.html"));

    private static AppraisalSummaryModel Book()
    {
        var m = BookShortFormFixtures.LandBuildingBook();
        m.EmitPartKeys = true;
        return m;
    }

    private static async Task<IReadOnlyList<RenderSegment>> SegmentsAsync(AppraisalSummaryModel m) => await Renderer.RenderAsync(Page, m, CancellationToken.None);

    [Fact]
    public async Task Only_the_part_with_that_key_is_returned_as_one_standalone_page_with_the_books_styles()
    {
        var html = BookPartPreview.Extract(await SegmentsAsync(Book()), "location")!;

        html.Should().Contain("<span>2.</span><span>ทำเลที่ตั้งทรัพย์สิน</span>");
        html.Should().NotContain("<span>1.</span><span>วัตถุประสงค์</span>").And.NotContain("<span>3.</span>").And.NotContain("<span>4.</span>");   // not the parts around it
        html.Should().StartWith("<!DOCTYPE html>").And.Contain("</html>").And.Contain("@font-face");   // a whole document with the book's css
        html.Should().Contain("/* live preview only */").And.Contain("width:210mm");   // laid out at A4 width
        html.Should().NotContain("<!-- KEY:").And.NotContain("<!-- BLANK:");
    }

    [Fact]
    public async Task The_fields_printed_as_a_dash_carry_the_blank_class_and_the_pdf_never_does()
    {
        var m = Book();
        var segments = await SegmentsAsync(m);

        var html = BookPartPreview.Extract(segments, "location")!;

        // the location of this book has two empty labelled fields, each printed as "-" in its value span
        System.Text.RegularExpressions.Regex.Matches(html, @"<span class=""v bk-blank"">-</span>").Count.Should().BeGreaterThanOrEqualTo(2);
        html.Should().Contain(".bk-blank {");

        // the book's own html (what the PDF is made from) has neither the class nor the preview's css
        segments.OfType<HtmlSegment>().Select(s => s.Html).Should().OnlyContain(h => !h.Contains("bk-blank") && !h.Contains("live preview only"));
        (await Renderer.RenderRawAsync(Page, m, CancellationToken.None)).Should().NotContain("bk-blank");
    }

    [Fact]
    public async Task A_key_the_book_does_not_print_has_no_page()
    {
        var segments = await SegmentsAsync(Book());   // no law records, no comparison

        BookPartPreview.Extract(segments, "law").Should().BeNull();
        BookPartPreview.Extract(segments, "no-such-part").Should().BeNull();
    }

    [Fact]
    public async Task The_summary_the_cover_and_a_merged_section_are_found_by_their_keys()
    {
        var merged = new CustomSection { Id = Guid.NewGuid(), Title = "ต่อท้าย", AnchorKey = "location", StartNewPage = false, Html = new RawHtml("<p class=\"cs-p\">x</p>") };
        var m = Book();
        m.CustomSections = [merged];
        var segments = await SegmentsAsync(m);

        BookPartPreview.Extract(segments, "cover").Should().NotBeNull();
        BookPartPreview.Extract(segments, "summary").Should().NotBeNull();
        BookPartPreview.Extract(segments, merged.Key)!.Should().Contain("<span>ต่อท้าย</span>");   // through the part it continues
    }

    [Fact]
    public async Task The_appendix_is_the_divider_and_every_group_after_it_and_stops_before_the_attachments()
    {
        var m = Book();
        m.AppendixSection = new AppendixSection
        {
            Groups =
            [
                new() { TypeNameThai = "แผนที่สังเขป", AppendixId = Guid.NewGuid(), SlotName = "appendix-0", Images = [new() { ImgSrc = "file:///nowhere/a.jpg" }] },
                new() { TypeNameThai = "สารบัญจดทะเบียน", AppendixId = Guid.NewGuid(), IsAttachment = true, SlotName = "appendix-1", Images = [new() { ImgSrc = "file:///nowhere/b.jpg" }] },
            ]
        };
        var segments = await SegmentsAsync(m);

        var appendix = BookPartPreview.Extract(segments, "appendix")!;
        appendix.Should().Contain("ภาคผนวก").And.Contain("a.jpg").And.NotContain("b.jpg");
        BookPartPreview.Extract(segments, "attach")!.Should().Contain("b.jpg").And.NotContain("a.jpg");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_cover_preview_shows_its_text_and_is_one_fixed_page_box_that_does_not_grow_with_the_frame(bool external)
    {
        var m = new AppraisalSummaryModel { BodyType = "standard", IsExternal = external, EmitPartKeys = true, AppraisalBookNumber = "6700012", CustomerName = "นายลูกค้า ตัวอย่าง" };

        var html = BookPartPreview.Extract(await SegmentsAsync(m), "cover")!;

        // the text a viewer must see: the customer and the report number (the external cover is followed by the letter, which carries it too)
        html.Should().Contain("นายลูกค้า ตัวอย่าง").And.Contain("(6700012)");
        if (external)
            html.Should().Contain("รายงานเลขที่ 6700012");
        // the cover's own css says min-height:100vh, which never settles in a frame sized to its content: the preview makes it the page's content area (A4 less the 15mm margins)
        html.Should().Contain(".cover { min-height:calc(297mm - 15mm - 15mm); position:relative;");
        html.Should().Contain(".letter { min-height:calc(297mm - 15mm - 15mm);");   // the external cover's letter is the second page box
        html.Should().Contain("html { background:#e5e7eb; height:auto; }").And.Contain("body { height:auto;");
        html.Should().Contain("min-height:100vh");   // the book's own rule is still there: it is the preview's later rule that wins
        html.IndexOf(".cover { min-height:calc(", StringComparison.Ordinal).Should().BeGreaterThan(html.IndexOf("min-height:100vh", StringComparison.Ordinal));
    }

    // ── part breaks: in the PDF every part of the book opens a new page ────────────────

    // the property section and a part it opens inside itself (no key of its own), then the next keyed section
    private const string SubPartTemplate = """
        {{ include 'partials/book-funcs' }}{{ part_kind = 'body'; part_id = 's4'; include 'partials/book-part' }}{{ pkey 'property' 4 'ทรัพย์สิน' }}<div class="bk-h1"><span>4.</span><span>ทรัพย์สิน</span></div><div class="bk-h2"><span>4.1</span><span>ที่ดิน</span></div>
        {{ part_kind = 'body'; part_id = ''; include 'partials/book-part' }}<div class="bk-h2"><span>4.2</span><span>อาคาร</span></div>
        {{ part_kind = 'body'; part_id = ''; include 'partials/book-part' }}<div class="bk-h2"><span>4.3</span><span>อาคารหลังที่สอง</span></div>
        {{ part_kind = 'body'; part_id = 's5'; include 'partials/book-part' }}{{ pkey 'law' 5 'กฎหมาย' }}<div class="bk-h1"><span>5.</span><span>กฎหมาย</span></div>
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_part_opened_inside_a_section_starts_after_a_part_break_in_the_preview_and_in_the_seed(bool seed)
    {
        var segments = await Renderer.RenderAsync(SubPartTemplate, new AppraisalSummaryModel { EmitPartKeys = true }, CancellationToken.None);

        var html = BookPartPreview.Extract(segments, "property", seed)!;

        System.Text.RegularExpressions.Regex.Matches(html, "<div class=\"bk-part-break\" aria-hidden=\"true\"></div>").Count.Should().Be(2);   // before 4.2 and before 4.3, not before the first
        html.IndexOf("4.1", StringComparison.Ordinal).Should().BeLessThan(html.IndexOf(BookPartPreview.PartBreak, StringComparison.Ordinal));
        html.IndexOf(BookPartPreview.PartBreak, StringComparison.Ordinal).Should().BeLessThan(html.IndexOf("<span>4.2</span>", StringComparison.Ordinal));
        html.Should().Contain(".bk-part-break { display:block; height:0;");   // no size of its own
        html.Should().NotContain("<span>5.</span>");   // the next keyed section is not part of it
    }

    [Fact]
    public async Task The_page_break_rules_of_the_book_stay_in_the_preview_for_the_planner_to_read()
    {
        // the land + building book breaks before 4.2 with an inline page-break-before, and its stylesheet keeps its own break rules
        var segments = await SegmentsAsync(Book());

        var html = BookPartPreview.Extract(segments, "property")!;

        html.Should().Contain("page-break-before:always");
        html.Should().Contain("break-after:avoid");
    }

    [Fact]
    public async Task The_appendix_has_a_part_break_before_every_group_and_the_first_part_has_none()
    {
        var m = Book();
        m.AppendixSection = new AppendixSection
        {
            Groups =
            [
                new() { TypeNameThai = "แผนที่", AppendixId = Guid.NewGuid(), SlotName = "appendix-0", Images = [new() { ImgSrc = "file:///nowhere/a.jpg" }] },
                new() { TypeNameThai = "แผนผัง", AppendixId = Guid.NewGuid(), SlotName = "appendix-1", Images = [new() { ImgSrc = "file:///nowhere/b.jpg" }] },
            ]
        };

        var appendix = BookPartPreview.Extract(await SegmentsAsync(m), "appendix")!;

        System.Text.RegularExpressions.Regex.Matches(appendix, "<div class=\"bk-part-break\"").Count.Should().Be(2);   // divider | map | plan
        BookPartPreview.Extract(await SegmentsAsync(m), "location")!.Should().NotContain("<div class=\"bk-part-break\"");
    }

    // ── landscape: the planner lays these out as A4 landscape sheets ──────────────────────

    private const string MixedTemplate = """
        {{ include 'partials/book-funcs' }}{{ part_kind = 'body'; part_id = 's3'; include 'partials/book-part' }}{{ pkey 'property' 3 'ทรัพย์สิน' }}<div class="bk-h1"><span>3.</span><span>ทรัพย์สิน</span></div><p>ก่อน</p>
        <div class="landscape-page"><table><tr><td>(1) เครื่องจักรที่จดทะเบียนกรรมสิทธิ์แล้ว</td></tr></table></div>
        <div class="landscape-page wide" id="x"><p>อีกแผ่น</p></div><p>หลัง</p>
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_the_book_prints_on_landscape_pages_carries_the_orientation_attribute_and_the_rest_does_not(bool seed)
    {
        var segments = await Renderer.RenderAsync(MixedTemplate, new AppraisalSummaryModel { EmitPartKeys = true }, CancellationToken.None);

        var html = BookPartPreview.Extract(segments, "property", seed)!;

        html.Should().Contain("<div class=\"landscape-page\" data-orientation=\"landscape\">");
        html.Should().Contain("<div class=\"landscape-page wide\" id=\"x\" data-orientation=\"landscape\">");   // any element with the class, whatever else it has
        System.Text.RegularExpressions.Regex.Matches(html, "data-orientation=\"landscape\"").Count.Should().Be(2);
        html.Should().Contain("<div class=\"bk-h1\">").And.NotContain("<div class=\"bk-h1\" data-orientation");   // portrait stays unmarked
    }

    // a machinery valuation: the cost tables are a landscape piece inside the method's .vm (inside the section's .bk), where the book's css hides their group bar
    private const string MethodTemplate = """
        {{ include 'partials/book-funcs' }}{{ part_kind = 'body'; part_id = 's6'; include 'partials/book-part' }}{{ pkey 'valuation' 6 'การประเมินมูลค่า' }}<style>{{ include 'partials/book-flow-styles' }}</style>
        <div class="bk"><div class="bk-h1"><span>6.</span><span>การประเมินมูลค่า</span></div>
        <div class="vm"><div class="landscape-page"><div class="section-bar">Group 1</div><table class="grid"><tr><td>(1) เครื่องจักรที่จดทะเบียนกรรมสิทธิ์แล้ว</td></tr></table></div></div>
        <div class="bk cs"><div class="portrait-page" data-orientation="portrait"><p>x</p></div><div class="landscape-page"><p>y</p></div></div></div>
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_landscape_piece_keeps_the_classes_its_css_reaches_it_through_so_the_group_bar_stays_hidden_wherever_it_is_put(bool seed)
    {
        var segments = await Renderer.RenderAsync(MethodTemplate, new AppraisalSummaryModel { EmitPartKeys = true }, CancellationToken.None);

        var html = BookPartPreview.Extract(segments, "valuation", seed)!;

        // the book's own rule is in the page, and the piece is inside .vm as printed ...
        html.Should().Contain(".vm .section-bar, .vm .method-banner { display:none; }");
        html.Should().Contain("<div class=\"vm\"><div class=\"landscape-page bk vm\" data-orientation=\"landscape\"><div class=\"section-bar\">Group 1</div>");
        // ... and carries .bk and .vm itself (the planner may set it on a sheet of its own); inside a custom section it carries .bk and .cs
        html.Should().Contain("<div class=\"landscape-page bk cs\" data-orientation=\"landscape\"><p>y</p>");
        html.Should().Contain("<div class=\"portrait-page\" data-orientation=\"portrait\">");   // the portrait mirror is the book's own and is left alone
        System.Text.RegularExpressions.Regex.Matches(html, "data-orientation=\"landscape\"").Count.Should().Be(2);
    }

    [Fact]
    public async Task A_landscape_custom_section_is_marked_and_a_portrait_only_part_has_no_marker()
    {
        var landscape = new CustomSection { Id = Guid.NewGuid(), Title = "หน้าแนวนอน", AnchorKey = "location", Orientation = "Landscape", Html = new RawHtml("<p class=\"cs-p\">x</p>") };
        var portrait = new CustomSection { Id = Guid.NewGuid(), Title = "หน้าแนวตั้ง", AnchorKey = "title", Html = new RawHtml("<p class=\"cs-p\">y</p>") };
        var m = Book();
        m.CustomSections = [landscape, portrait];
        var segments = await SegmentsAsync(m);

        BookPartPreview.Extract(segments, landscape.Key)!.Should().Contain("<div class=\"landscape-page\" data-orientation=\"landscape\">");
        BookPartPreview.Extract(segments, portrait.Key)!.Should().NotContain("data-orientation");
        BookPartPreview.Extract(segments, "location")!.Should().NotContain("data-orientation");
        // and the book's own html (the PDF's source) never carries the attribute
        segments.OfType<HtmlSegment>().Should().OnlyContain(h => !h.Html.Contains("data-orientation"));
    }

    // ── images ───────────────────────────────────────────────────────────────────────

    private static string ImageFile(string name, int width, int height)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, name);
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.SteelBlue);
            using var paint = new SKPaint { Color = SKColors.Orange };
            canvas.DrawCircle(width / 2f, height / 2f, height / 3f, paint);
        }
        using var data = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    [Fact]
    public void An_image_file_becomes_a_downscaled_data_uri_and_nothing_else_is_read()
    {
        var png = ImageFile("map.png", 3000, 2000);
        var notAnImage = Path.Combine(Path.GetDirectoryName(png)!, "secret.txt");
        File.WriteAllText(notAnImage, "not an image");
        try
        {
            var html = $"<img src=\"{new Uri(png).AbsoluteUri}\"/><img src=\"{new Uri(notAnImage).AbsoluteUri}\"/><img src=\"file:///etc/passwd\"/><img src=\"file:///nowhere/missing.jpg\"/><img src=\"data:image/gif;base64,AAAA\"/>";

            var result = BookPartPreview.InlineImages(html, NullLogger.Instance);

            var images = System.Text.RegularExpressions.Regex.Matches(result, "src=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToList();
            images[0].Should().StartWith("data:image/jpeg;base64,");
            images[1].Should().StartWith("data:image/gif;base64,R0lGOD");   // a text file, /etc/passwd and a missing file are the empty pixel
            images[2].Should().Be(images[1]);
            images[3].Should().Be(images[1]);
            images[4].Should().Be("data:image/gif;base64,AAAA");   // what is not a file:// url is left alone
            result.Should().NotContain("file:");

            using var decoded = SKBitmap.Decode(Convert.FromBase64String(images[0]["data:image/jpeg;base64,".Length..]));
            Math.Max(decoded.Width, decoded.Height).Should().Be(1024);   // 3000x2000 -> 1024 on the long side
            images[0].Length.Should().BeLessThan(200_000);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(png)!, true);
        }
    }

    // ── the endpoint ─────────────────────────────────────────────────────────────────

    private sealed class Provider(AppraisalSummaryModel model) : IReportDataProvider
    {
        public string ReportTypeKey => "appraisal-book";
        public Task<object> GetModelAsync(string entityId, CancellationToken cancellationToken) => Task.FromResult<object>(model);
    }

    private sealed class Registry(IReportDataProvider provider) : IReportRegistry
    {
        public ReportRegistration? TryGet(string reportTypeKey) =>
            new("appraisal-book", "appraisal-book", provider, ReportGenerationMode.Sync, true, "Appraisal");
    }

    private sealed class Templates : ITemplateStore
    {
        public Task<string> GetTemplateAsync(string templateId, CancellationToken cancellationToken) => Task.FromResult(Page);
    }

    private static ReportGenerationService Service(AppraisalSummaryModel model) =>
        new(new Registry(new Provider(model)), null!, new Templates(), Renderer, null!, NullLogger<ReportGenerationService>.Instance);

    private static async Task<IResult> GetAsync(string key, bool appraisalExists = true, bool seed = false, Action<FakeSqlConnectionFactory>? setUp = null)
    {
        var service = Service(Book());
        var connection = new FakeSqlConnectionFactory();
        setUp?.Invoke(connection);
        var found = new System.Data.DataTable();
        found.Columns.Add("Id", typeof(Guid));
        if (appraisalExists)
            found.Rows.Add(Guid.NewGuid());
        connection.EnqueueResult(found);
        return await ReportBookEndpoints.GetPartHtmlAsync(Guid.NewGuid(), key, connection, service, new DefaultHttpContext(), CancellationToken.None, seed);
    }

    [Fact]
    public async Task The_endpoint_returns_the_part_as_html_and_404s_for_a_key_the_book_does_not_print_or_an_unknown_appraisal()
    {
        var ok = (ContentHttpResult)await GetAsync("location");
        ok.ContentType.Should().Be("text/html; charset=utf-8");
        ok.ResponseContent.Should().Contain("<span>2.</span><span>ทำเลที่ตั้งทรัพย์สิน</span>").And.NotContain("<span>3.</span>").And.Contain("data:font/ttf;base64,");   // the fonts are inlined

        foreach (var missing in new[] { await GetAsync("law"), await GetAsync("nope"), await GetAsync("../x"), await GetAsync("location", appraisalExists: false) })
            ((IStatusCodeHttpResult)missing).StatusCode.Should().Be(404);
    }

    // ── ?seed=true: the start of a hand-written section ──────────────────────────────

    [Fact]
    public async Task The_seed_has_no_blank_highlight_no_images_and_keeps_the_structure_of_the_part()
    {
        var m = Book();
        m.AppendixSection = new AppendixSection { Groups = [new() { TypeNameThai = "แผนที่สังเขป", AppendixId = Guid.NewGuid(), SlotName = "appendix-0", Images = [new() { ImgSrc = "file:///nowhere/a.jpg" }] }] };
        var segments = await SegmentsAsync(m);

        var seed = BookPartPreview.Extract(segments, "location", seed: true)!;
        var preview = BookPartPreview.Extract(segments, "location")!;

        preview.Should().Contain("bk-blank");
        seed.Should().NotContain("bk-blank").And.NotContain(".bk-blank {");
        seed.Should().Contain("<div class=\"bk-h1\">").And.Contain("<div class=\"bk-h2\">").And.Contain("<span class=\"l\">");   // headings and kv rows stay as they are
        BookPartPreview.Extract(segments, "appendix")!.Should().Contain("<img");
        BookPartPreview.Extract(segments, "appendix", seed: true)!.Should().NotContain("<img");   // the book's images are left out
    }

    [Fact]
    public async Task The_intro_seed_is_the_system_intro_as_the_book_prints_it_without_a_highlight()
    {
        var m = Book();
        m.ReportIntro = new ReportIntroSection { Assignment = "ตามที่ ฝ่ายประเมินฯ ได้รับมอบหมาย (ข้อความระบบ 1.1)", ValuationPurpose = "ได้ทำการประเมิน (ข้อความระบบ 1.2)" };

        var seed = (await Service(m).RenderBookPartHtmlAsync("a", "intro", CancellationToken.None, seed: true))!;

        seed.Should().Contain("(ข้อความระบบ 1.1)").And.Contain("(ข้อความระบบ 1.2)").And.Contain("<div class=\"bk-h2\">");
        seed.Should().NotContain("bk-blank").And.NotContain("data:font/ttf");   // 1.4 has no text here: it stays a plain "-", not a highlighted blank
    }

    [Theory]
    [InlineData("replaced")]
    [InlineData("hidden")]
    public async Task The_seed_of_a_replaced_or_hidden_part_is_still_the_system_text_while_the_preview_has_no_page_for_it(string how)
    {
        // each request loads its own model, so each gets its own here
        AppraisalSummaryModel Model()
        {
            var m = Book();
            m.ReportIntro = new ReportIntroSection { Assignment = "ตามที่ ฝ่ายประเมินฯ ได้รับมอบหมาย (ข้อความระบบ 1.1)" };
            if (how == "replaced")
                m.CustomSections = [new CustomSection { Id = Guid.NewGuid(), Title = "ฉบับผู้ประเมิน", AnchorKey = "intro", ReplacesKey = "intro", Html = new RawHtml("<p class=\"cs-p\">แก้เอง</p>") }];
            else
                m.HiddenPartKeys = ["intro"];
            return m;
        }

        var seed = await Service(Model()).RenderBookPartHtmlAsync("a", "intro", CancellationToken.None, seed: true);
        var preview = await Service(Model()).RenderBookPartHtmlAsync("a", "intro", CancellationToken.None);

        seed.Should().Contain("(ข้อความระบบ 1.1)").And.Contain("<span>1.</span><span>วัตถุประสงค์</span>").And.NotContain("แก้เอง");
        preview.Should().BeNull();   // not printed: no page (404 from the endpoint)
    }

    private static System.Data.DataTable Table(params (string Name, Type Type)[] columns)
    {
        var t = new System.Data.DataTable();
        foreach (var (name, type) in columns)
            t.Columns.Add(name, type);
        return t;
    }

    [Fact]
    public async Task The_intro_the_book_prints_is_made_from_the_suggestions_and_the_books_own_property_lines_and_reads_nothing_stored()
    {
        var count = Table(("N", typeof(int)));
        count.Rows.Add(1);
        var assignment = Table(("AssignmentType", typeof(string)), ("AssignedAt", typeof(DateTime)), ("CompanyName", typeof(string)));
        assignment.Rows.Add("External", new DateTime(2026, 11, 3), "บริษัท ประเมินตัวอย่าง จำกัด");
        var customers = Table(("Name", typeof(string)));
        customers.Rows.Add("นายลูกค้า ตัวอย่าง");
        var factory = new FakeSqlConnectionFactory();
        factory.SetMultiResult(new System.Data.DataSet { Tables = { count, assignment, customers } });

        var intro = await Reporting.Application.Providers.Sections.ReportIntroLoader.LoadAsync(
            factory.GetOpenConnection(), Guid.NewGuid(), "ที่ดินพร้อมสิ่งปลูกสร้าง จำนวน 1 รายการ", "บริษัท ประเมินตัวอย่าง จำกัด");

        intro.Assignment.Should().Contain("บริษัท ประเมินตัวอย่าง จำกัด").And.Contain("3 พฤศจิกายน 2569");
        intro.ValuationPurpose.Should().Contain("นายลูกค้า ตัวอย่าง");
        (intro.PropertyCharacteristics, intro.SurveyAppraiser).Should().Be(("ที่ดินพร้อมสิ่งปลูกสร้าง จำนวน 1 รายการ", "บริษัท ประเมินตัวอย่าง จำกัด"));
        factory.Commands.Should().OnlyContain(c => !c.Contains("AppraisalReportBooks") && !c.Contains("AppraisalReportIntros"));   // the stored texts are gone
    }

    [Fact]
    public void The_property_characteristics_are_the_cover_lines_without_the_address()
    {
        var m = new AppraisalSummaryModel
        {
            CollateralAddress = "88 ถนนสุขสวัสดิ์ แขวงบางปะกอก",
            CoverLines = ["ที่ดินพร้อมสิ่งปลูกสร้าง จำนวน 1 รายการ บนที่ดิน", "เนื้อที่รวม 100 ตารางวา", "ตั้งอยู่ 88 ถนนสุขสวัสดิ์ แขวงบางปะกอก"],
        };

        Reporting.Application.Providers.CoverNarrative.Characteristics(m).Should().Be("ที่ดินพร้อมสิ่งปลูกสร้าง จำนวน 1 รายการ บนที่ดิน\nเนื้อที่รวม 100 ตารางวา");
        Reporting.Application.Providers.CoverNarrative.Characteristics(new AppraisalSummaryModel()).Should().BeNull();
    }
}
