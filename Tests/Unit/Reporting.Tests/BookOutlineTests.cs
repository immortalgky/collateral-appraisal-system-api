using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PdfSharp.Pdf;
using Reporting.Application.CustomSections;
using Reporting.Application.Models;
using Reporting.Application.Models.Sections;
using Reporting.Application.Services;
using Reporting.Infrastructure.PdfAssembly;
using Reporting.Infrastructure.Rendering;
using Shared.Configurations;

namespace Reporting.Tests;

/// <summary>The book outline (parts in print order with page numbers), the values the editor can insert, and the one-section preview page.</summary>
public class BookOutlineTests
{
    private static readonly ScribanTemplateRenderer Renderer = new(NullLogger<ScribanTemplateRenderer>.Instance);
    private static readonly string Page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "appraisal-book.html"));

    /// <summary>"pages=N" renders N blank pages (one when absent); the overlay renders one page per .ov block.</summary>
    private sealed class FakeRenderer : IPdfRenderer
    {
        public Task<byte[]> RenderAsync(string html, CancellationToken cancellationToken)
        {
            var overlay = System.Text.RegularExpressions.Regex.Matches(html, "class=\"ov").Count;
            var m = System.Text.RegularExpressions.Regex.Match(html, @"pages=(\d+)");
            using var doc = new PdfDocument();
            for (var i = 0; i < (overlay > 0 ? overlay : m.Success ? int.Parse(m.Groups[1].Value) : 1); i++)
                doc.AddPage();
            using var ms = new MemoryStream();
            doc.Save(ms);
            return Task.FromResult(ms.ToArray());
        }
    }

    private sealed class NoAttachments : IReportAttachmentSource
    {
        public Task<string?> GetFilePathAsync(Guid documentId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    private static PdfSharpAssembler Assembler() =>
        new(new FakeRenderer(), new NoAttachments(), Options.Create(new FileStorageConfiguration()), NullLogger<PdfSharpAssembler>.Instance);

    private static CustomSection Section(string title, string anchor, string? replaces = null, int order = 0, bool newPage = true) => new()
    {
        Id = Guid.NewGuid(), Title = title, AnchorKey = anchor, ReplacesKey = replaces, SortOrder = order, StartNewPage = newPage, Html = new RawHtml("<p class=\"cs-p\">x</p>"),
    };

    private static AppraisalSummaryModel Book(params CustomSection[] sections)
    {
        var m = BookShortFormFixtures.LandBuildingBook();
        m.LawRecords = [new LawRecord { Topic = "ผังเมือง" }];
        m.EmitPartKeys = true;
        m.CustomSections = sections;
        return m;
    }

    private static async Task<AssembledBook> AssembleAsync(AppraisalSummaryModel m)
    {
        var segments = await Renderer.RenderAsync(Page, m, CancellationToken.None);
        return await Assembler().AssembleWithLayoutAsync(segments, CancellationToken.None);
    }

    // ── pages from the assembler ─────────────────────────────────────────────────────

    [Fact]
    public async Task The_assembler_reports_the_label_the_page_and_the_count_of_every_keyed_part()
    {
        var segments = new List<RenderSegment>
        {
            new HtmlSegment("pages=2", new BookPart(BookPartKind.Raw, null)),
            new HtmlSegment("pages=1 [[PAGE:cbb]]", new BookPart(BookPartKind.Front, "toc")),
            new HtmlSegment("pages=2", new BookPart(BookPartKind.Body, "s1", Meta: new BookPartMeta("intro", 1, "วัตถุประสงค์", false, null, "s1"))),
            // a section continued on the page of the part before it: asked for by its own id, reported on the host's first page, flagged approximate
            new HtmlSegment("pages=3", new BookPart(BookPartKind.Body, "s2",
                Meta: new BookPartMeta("location", 2, "ทำเล", false, null, "s2"),
                Merged: [new BookPartMeta("custom:bb", 3, "ต่อท้าย", true, null, "cbb")])),
        };

        var book = await Assembler().AssembleWithLayoutAsync(segments, CancellationToken.None);

        book.TotalPages.Should().Be(2 + 1 + 2 + 3);
        book.Parts.Select(p => (p.Meta.Key, p.PageLabel, p.StartPage, p.PageCount, p.PageApproximate)).Should().Equal(
            ("intro", "1", 4, 2, false), ("location", "3", 6, 3, false), ("custom:bb", "3", 6, 3, true));
    }

    [Fact]
    public async Task A_report_that_is_not_a_book_has_no_parts()
    {
        var book = await Assembler().AssembleWithLayoutAsync([new HtmlSegment("pages=2")], CancellationToken.None);

        book.Parts.Should().BeEmpty();
        book.TotalPages.Should().Be(2);
    }

    // ── the outline ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_outline_of_a_book_with_a_custom_section_and_a_replacement_lists_every_part_with_its_pages()
    {
        var added = Section("ข้อสังเกต", "location");
        var instead = Section("เอกสารสิทธิ์ของผู้ประเมิน", "title", replaces: "title");
        var m = Book(added, instead);

        var book = await AssembleAsync(m);
        var outline = BookOutlineBuilder.Build(book.Parts, m.BodyType, m.BookFormat, m.CustomSections, book.TotalPages);

        outline.Items.Where(i => i.Key is not ("cover" or "summary")).Select(i => (i.Key, i.Kind, i.Number, i.Status)).Should().Equal(
            ("intro", "system", 1, "printed"),
            ("location", "system", 2, "printed"),
            ($"custom:{added.Id}", "custom", 3, "printed"),
            ("title", "system", 4, "replaced"),
            ($"custom:{instead.Id}", "custom", 4, "printed"),
            ("property", "system", 5, "printed"),
            ("law", "system", 6, "printed"),
            ("analysis", "system", 7, "printed"),
            ("valuation", "system", 8, "printed"),
            ("conclusion", "system", 9, "printed"),
            ("comparison", "system", null, "skipped"),
            ("appendix", "system", null, "skipped"));
        outline.Items.Single(i => i.Key == "title").ReplacedBySectionId.Should().Be(instead.Id);
        // every printed body part has its page (one page each in this fake), the pages follow the print order
        var printed = outline.Items.Where(i => i.Status == "printed" && i.Key is not ("cover" or "summary")).ToList();
        printed.Should().OnlyContain(i => i.PageLabel != null && i.StartPage != null && i.PageCount == 1);
        printed.Select(i => i.PageLabel).Should().Equal("1", "2", "3", "4", "5", "6", "7", "8", "9");
        outline.Items.Where(i => i.Status != "printed").Should().OnlyContain(i => i.PageLabel == null && i.StartPage == null);
        outline.TotalPages.Should().Be(book.TotalPages);
        outline.Format.Should().Be("Full");
    }

    [Theory]
    [InlineData(false, "ปก")]
    [InlineData(true, "ปกและหนังสือนำส่ง")]
    public async Task The_cover_and_the_summary_form_head_the_outline_with_their_pages_and_nothing_can_be_inserted_there(bool external, string coverTitle)
    {
        var m = Book();
        m.IsExternal = external;
        m.CollateralValue = 1m;
        var book = await AssembleAsync(m);
        var outline = BookOutlineBuilder.Build(book.Parts, m.BodyType, m.BookFormat, m.CustomSections, book.TotalPages);

        outline.Items.Take(3).Select(i => i.Key).Should().Equal("cover", "summary", "intro");
        var cover = outline.Items[0];
        var summary = outline.Items[1];
        cover.Title.Should().Be(coverTitle);
        summary.Title.Should().Be(external ? "สรุปผลการประเมินมูลค่าทรัพย์สิน" : "สรุปรายงานการประเมินราคาทรัพย์สิน");
        foreach (var i in new[] { cover, summary })
            (i.Kind, i.Status, i.Number, i.Replaceable, i.Insertable, i.StartPage is not null, i.PageCount is not null).Should().Be(("system", "printed", (int?)null, true, false, true, true));   // replaceable, but nothing can be inserted into it
        cover.StartPage.Should().Be(1);
        cover.PageLabel.Should().BeNull();   // the cover is not numbered
        summary.PageLabel.Should().NotBeNull();
    }

    [Fact]
    public async Task An_appendix_that_prints_nothing_is_listed_as_skipped_before_the_attachments_and_in_every_book_type_that_has_one()
    {
        var m = Book();   // a land + building book with no appendix groups
        var parts = BookOutlineBuilder.PlacementsOf(await Renderer.RenderAsync(Page, m, CancellationToken.None));

        var outline = BookOutlineBuilder.Build(parts, "standard", null, []);
        var appendix = outline.Items.Single(i => i.Key == "appendix");

        (appendix.Kind, appendix.Status, appendix.Number, appendix.StartPage, appendix.Replaceable, appendix.Insertable).Should().Be(("system", "skipped", (int?)null, (int?)null, true, false));
        outline.Items.Last().Key.Should().Be("appendix");

        // with the attachments listed (hidden here) it comes right before them
        BookOutlineBuilder.Build(parts, "standard", null, [], hiddenParts: ["attach"]).Items.Select(i => i.Key).TakeLast(2).Should().Equal("appendix", "attach");

        // the other kinds with an appendix list it too (not replaceable: they ignore replacements); a legacy layout prints none and lists none
        foreach (var kind in new[] { "construction", "block" })
        {
            var item = BookOutlineBuilder.Build([], kind, null, []).Items.Single(i => i.Key == "appendix");
            (item.Status, item.Replaceable).Should().Be(("skipped", false));
        }
        BookOutlineBuilder.Build([], null, null, []).Items.Should().NotContain(i => i.Key == "appendix");
    }

    [Fact]
    public async Task The_appendix_is_not_listed_twice_when_it_prints_is_hidden_or_is_replaced()
    {
        var m = Book();
        m.AppendixSection = new AppendixSection { Groups = [new() { TypeNameThai = "แผนที่", AppendixId = Guid.NewGuid(), SlotName = "appendix-0", Images = [new() { ImgSrc = "file:///x/a.png" }] }] };
        var printed = BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(await Renderer.RenderAsync(Page, m, CancellationToken.None)), "standard", null, []);
        printed.Items.Where(i => i.Key == "appendix").Select(i => i.Status).Should().Equal("printed");

        var hiddenModel = Book();
        hiddenModel.HiddenPartKeys = ["appendix"];
        BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(await Renderer.RenderAsync(Page, hiddenModel, CancellationToken.None)), "standard", null, [], hiddenParts: ["appendix"])
            .Items.Where(i => i.Key == "appendix").Select(i => i.Status).Should().Equal("hidden");

        var replacing = Section("แทนภาคผนวก", "appendix", replaces: "appendix");
        var replacedModel = Book(replacing);
        replacedModel.AppendixSection = m.AppendixSection;
        BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(await Renderer.RenderAsync(Page, replacedModel, CancellationToken.None)), "standard", null, [replacing])
            .Items.Where(i => i.Key == "appendix").Select(i => i.Status).Should().Equal("replaced");
    }

    [Fact]
    public async Task What_can_be_replaced_or_followed_is_flagged_on_the_items()
    {
        var m = Book();
        var book = await AssembleAsync(m);
        var outline = BookOutlineBuilder.Build(book.Parts, m.BodyType, m.BookFormat, m.CustomSections);

        // every part that is in the book can be replaced: the cover, the summary and the numbered sections (this book has no appendix)
        outline.Items.Where(i => i.Replaceable).Select(i => i.Key).Should().Equal(
            "cover", "summary", "intro", "location", "title", "property", "law", "analysis", "valuation", "conclusion", "appendix");   // an empty appendix is listed, and can be replaced
        outline.Items.Single(i => i.Key == "analysis").Replaceable.Should().BeTrue();
        outline.Items.Single(i => i.Key == "analysis").Insertable.Should().BeTrue();
        outline.Items.Single(i => i.Key == "comparison").Insertable.Should().BeFalse();   // skipped: nothing to anchor to
    }

    [Fact]
    public async Task A_part_the_book_does_not_have_is_listed_as_skipped_in_its_place()
    {
        var m = BookShortFormFixtures.LandBuildingBook();   // no law records, no comparison
        m.EmitPartKeys = true;
        var segments = await Renderer.RenderAsync(Page, m, CancellationToken.None);

        var outline = BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(segments), m.BodyType, "short", []);

        outline.Items.Where(i => i.Key is not ("cover" or "summary")).Select(i => (i.Key, i.Status)).Should().Equal(
            ("intro", "printed"), ("location", "printed"), ("title", "printed"), ("property", "printed"), ("law", "skipped"),
            ("analysis", "printed"), ("valuation", "printed"), ("conclusion", "printed"), ("comparison", "skipped"), ("appendix", "skipped"));
        outline.Items.Should().OnlyContain(i => i.PageLabel == null && i.StartPage == null && i.PageCount == null);   // no preview: structure only
        outline.Format.Should().Be("Short");
    }

    [Fact]
    public async Task A_construction_book_prints_inserted_sections_before_the_appendix_and_lists_a_replacement_as_skipped()
    {
        var inserted = Section("เพิ่มเติม", "intro");
        var replacing = Section("แทน", "location", replaces: "location", order: 1);
        var m = new AppraisalSummaryModel { BodyType = "construction", ConstructionSection = new ConstructionSection { CurrentInspectionRound = "2" }, EmitPartKeys = true, CustomSections = [inserted, replacing] };
        var segments = await Renderer.RenderAsync(Page, m, CancellationToken.None);

        var outline = BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(segments), m.BodyType, null, m.CustomSections);

        outline.Items.Single(i => i.SectionId == inserted.Id).Status.Should().Be("printed");
        outline.Items.Single(i => i.SectionId == inserted.Id).Number.Should().Be(7);
        outline.Items.Single(i => i.SectionId == replacing.Id).Status.Should().Be("skipped");
        outline.Items.Should().OnlyContain(i => !i.Replaceable);
        outline.Items.Select(i => i.Key).Should().NotContain("law").And.NotContain("analysis");
    }

    // ── review fixes: placement of a skipped part, insertable flags, stored pages ────

    private static BookPartPlacement Placed(string key, int? number = null, string? replaces = null, IReadOnlyList<string>? blanks = null) =>
        new(new BookPartMeta(key, number, key, false, replaces, null, blanks), null, null, null, false);

    [Fact]
    public void A_skipped_part_is_listed_after_the_sections_that_print_right_after_the_part_before_it()
    {
        // no law part: the section anchored at "property" (and the one replacing "title") print before where law would have been
        var afterProperty = Section("หลัง property", "property");
        var afterProperty2 = Section("หลัง property 2", "property", order: 1);
        var parts = new[]
        {
            Placed("intro", 1), Placed("location", 2), Placed("title", 3), Placed("property", 4), Placed(afterProperty.Key, 5), Placed(afterProperty2.Key, 6), Placed("analysis", 7),
        };

        var keys = BookOutlineBuilder.Build(parts, "standard", null, [afterProperty, afterProperty2]).Items.Select(i => i.Key).ToList();

        keys.Should().ContainInOrder("property", afterProperty.Key, afterProperty2.Key, "law", "analysis");
    }

    [Fact]
    public void A_hidden_part_follows_the_replacement_and_the_sections_anchored_at_the_part_before_it()
    {
        var replacing = Section("แทนที่ตั้ง", "location", replaces: "location");
        var after = Section("หลังที่ตั้ง", "location", order: 1);
        var parts = new[] { Placed("intro", 1), Placed(replacing.Key, 2, replaces: "location"), Placed(after.Key, 3), Placed("property", 4) };

        var keys = BookOutlineBuilder.Build(parts, "standard", null, [replacing, after], hiddenParts: ["title"]).Items.Select(i => i.Key).ToList();

        keys.Should().ContainInOrder("location", replacing.Key, after.Key, "title", "property");
        keys.Should().ContainInOrder("location", replacing.Key);   // the replaced row stays right before its section
    }

    [Fact]
    public void A_skipped_or_hidden_intro_is_listed_after_the_front_matter_not_above_it()
    {
        var parts = new[] { Placed("cover"), Placed("summary"), Placed("location", 1) };

        BookOutlineBuilder.Build(parts, "standard", null, []).Items.Select(i => i.Key).Should().ContainInOrder("cover", "summary", "intro", "location");
        var hidden = BookOutlineBuilder.Build(parts, "standard", null, [], hiddenParts: ["intro"]).Items;
        hidden.Select(i => i.Key).Should().ContainInOrder("cover", "summary", "intro", "location");
        hidden.Single(i => i.Key == "intro").Status.Should().Be("hidden");
    }

    [Fact]
    public void Only_a_numbered_part_of_a_numbered_book_can_be_followed_by_an_inserted_section()
    {
        // a replaced cover / summary / appendix is no anchor either; a replaced numbered part is
        var cover = Section("ปกใหม่", "cover", replaces: "cover");
        var law = Section("กฎหมายใหม่", "law", replaces: "law");
        var parts = new[] { Placed(cover.Key, replaces: "cover"), Placed("summary"), Placed(law.Key, 1, replaces: "law") };

        var items = BookOutlineBuilder.Build(parts, "standard", null, [cover, law]).Items;

        items.Single(i => i.Key == "cover").Insertable.Should().BeFalse();
        items.Single(i => i.Key == "law").Insertable.Should().BeTrue();

        // the other books print inserted sections at the end: nothing in them is an insertion point
        foreach (var kind in new[] { "block", "construction" })
            BookOutlineBuilder.Build([Placed("intro", 1), Placed("location", 2)], kind, null, []).Items.Should().OnlyContain(i => !i.Insertable && !i.Replaceable);
    }

    [Fact]
    public void A_stored_outline_lends_its_pages_but_not_its_blanks_and_only_to_the_same_parts()
    {
        BookOutline Outline(string title, IReadOnlyList<string> blanks, int? start, params string[] keys) => new(
            new DateTime(2026, 12, 5), "Full", start is null ? null : 9, false,
            [.. keys.Select(k => new BookOutlineItem(k, "system", null, k, 1, start is null ? null : "3", start, start is null ? null : 2, "printed", null, true, true, false) { Blanks = blanks })]);
        var stored = Outline("old", ["เลขที่ดิน"], 3, "intro", "location");
        var fresh = Outline("new", ["ถนน"], null, "intro", "location");

        var merged = BookOutlineBuilder.WithPagesOf(fresh, stored)!;

        merged.Items.Should().OnlyContain(i => i.StartPage == 3 && i.PageLabel == "3" && i.PageCount == 2);
        merged.Items.Should().OnlyContain(i => i.Blanks!.SequenceEqual(new[] { "ถนน" }));
        (merged.TotalPages, merged.GeneratedAt, merged.PagesStale).Should().Be((9, new DateTime(2026, 12, 5), false));

        BookOutlineBuilder.WithPagesOf(Outline("new", [], null, "intro"), stored).Should().BeNull();                    // a part came or went
        BookOutlineBuilder.WithPagesOf(Outline("new", [], null, "location", "intro"), stored).Should().BeNull();         // a different order
        var skipped = fresh with { Items = [.. fresh.Items.Select(i => i with { Status = "skipped" })] };
        BookOutlineBuilder.WithPagesOf(skipped, stored).Should().BeNull();                                               // a part changed state
    }

    // ── the stored outline ───────────────────────────────────────────────────────────

    [Fact]
    public void The_preview_job_is_the_newest_one_whose_pdf_still_exists()
    {
        var newest = Guid.NewGuid(); var older = Guid.NewGuid(); var oldest = Guid.NewGuid();
        (Guid, string?)[] jobs = [(newest, "/gone/a.pdf"), (older, "/here/b.pdf"), (oldest, "/here/c.pdf")];

        BookOutlineStore.LatestExisting(jobs, p => p.StartsWith("/here")).Should().Be((older, "/here/b.pdf"));
        BookOutlineStore.LatestExisting(jobs, _ => true).Should().Be((newest, "/gone/a.pdf"));
        BookOutlineStore.LatestExisting(jobs, _ => false).Should().BeNull();
        BookOutlineStore.LatestExisting([(newest, null), (older, "")], _ => true).Should().BeNull();
        BookOutlineStore.LatestExisting([], _ => true).Should().BeNull();
        new BookOutline(null, "Full", null, false, []).PreviewJobId.Should().BeNull();
    }

    [Theory]
    [InlineData("appraisal-book", "U1", "U1", true)]
    [InlineData("appraisal-book", "U1", "U2", true)]    // a colleague's preview of the book
    [InlineData("appraisal-summary", "U1", "U1", true)]
    [InlineData("appraisal-summary", "U1", "U2", false)] // every other report stays owner-only
    public void Only_the_owner_reads_a_job_except_for_appraisal_book_previews(string key, string owner, string caller, bool allowed)
    {
        Reporting.Application.Features.ReportJobs.DownloadReportJobEndpoint.CanRead(key, owner, caller).Should().Be(allowed);
    }

    [Fact]
    public void The_fingerprint_follows_what_decides_the_structure()
    {
        var s = Section("หัวข้อ", "title", order: 1);
        var same = new CustomSection { Id = s.Id, Title = "หัวข้อ", AnchorKey = "title", SortOrder = 1, Html = new RawHtml("<p>เปลี่ยนเนื้อหา</p>") };
        var moved = new CustomSection { Id = s.Id, Title = "หัวข้อ", AnchorKey = "law", SortOrder = 1 };
        var renamed = new CustomSection { Id = s.Id, Title = "หัวข้อใหม่", AnchorKey = "title", SortOrder = 1 };

        var f = BookOutlineBuilder.Fingerprint("Full", [s]);
        BookOutlineBuilder.Fingerprint("full", [same]).Should().Be(f);   // the text of the section is not part of it
        BookOutlineBuilder.Fingerprint("Full", [moved]).Should().NotBe(f);
        BookOutlineBuilder.Fingerprint("Full", [renamed]).Should().NotBe(f);
        BookOutlineBuilder.Fingerprint("Short", [s]).Should().NotBe(f);
        BookOutlineBuilder.Fingerprint("Full", []).Should().NotBe(f);
    }

    [Fact]
    public async Task The_outline_is_stored_next_to_the_pdf_and_an_unreadable_file_counts_as_none()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var pdf = Path.Combine(dir, $"{Guid.NewGuid()}.pdf");
            var stored = new StoredBookOutline("abc", new BookOutline(new DateTime(2026, 12, 2, 10, 30, 0), "Short", 12, false,
                [new BookOutlineItem("intro", "system", null, "วัตถุประสงค์", 1, "1", 3, 1, "printed", null, false, true, false)]));

            (await BookOutlineStore.TryReadAsync(pdf, CancellationToken.None)).Should().BeNull();
            await BookOutlineStore.WriteAsync(pdf, stored, CancellationToken.None);

            BookOutlineStore.PathFor(pdf).Should().EndWith(".outline.json").And.NotBe(pdf);
            (await BookOutlineStore.TryReadAsync(pdf, CancellationToken.None)).Should().BeEquivalentTo(stored);

            await File.WriteAllTextAsync(BookOutlineStore.PathFor(pdf), "{ broken");
            (await BookOutlineStore.TryReadAsync(pdf, CancellationToken.None)).Should().BeNull();
            (await BookOutlineStore.TryReadAsync(null, CancellationToken.None)).Should().BeNull();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ── the loader's order ───────────────────────────────────────────────────────────

    [Fact]
    public void Sections_come_out_in_print_order_and_only_a_loaded_body_is_rendered()
    {
        var photo = Guid.NewGuid();
        var json = "{\"type\":\"doc\",\"content\":[{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"ข้อความ\"}]}]}";
        var a = Guid.CreateVersion7(); var b = Guid.CreateVersion7(); var c = Guid.CreateVersion7(); var d = Guid.CreateVersion7();

        var sections = CustomSectionLoader.Build(
            [(a, "ท้าย", json, "conclusion", null, true, "Portrait", 0), (b, "ที่สอง", json, "intro", null, true, "Portrait", 1),
             (c, "ที่หนึ่ง", json, "intro", null, true, "Landscape", 0), (d, "ไม่รู้จัก", json, "zzz", null, false, "Portrait", 0)],
            withBody: true, new Dictionary<Guid, string> { [photo] = "file:///x.jpg" });

        sections.Select(s => s.Title).Should().Equal("ที่หนึ่ง", "ที่สอง", "ท้าย", "ไม่รู้จัก");
        sections[0].IsLandscape.Should().BeTrue();
        sections[0].Html!.Value.Should().Be("<p class=\"cs-p\">ข้อความ</p>");

        CustomSectionLoader.Build([(a, "x", json, "intro", null, true, "Portrait", 0)], withBody: false, new Dictionary<Guid, string>())
            .Single().Html.Should().BeNull();
    }

    // ── the value picker ─────────────────────────────────────────────────────────────

    [Fact]
    public void The_values_come_from_what_the_book_prints_and_several_titles_share_one_comma_line()
    {
        var land = BookShortFormFixtures.Land();
        var m = new AppraisalSummaryModel
        {
            BodyType = "standard", AppraisalBookNumber = "6700012", CustomerName = "นายลูกค้า ตัวอย่าง", AppraisalDate = new DateTime(2026, 10, 28),
            CollateralAddress = "88 ถนนสุขสวัสดิ์", TotalAppraisalValue = 3_500_000m, ForcedSaleValue = 2_450_000m, Appraiser = "บริษัท ประเมิน จำกัด",
            PropertyGroups = [new PropertyGroupDetail { GroupNumber = 1, Lands = [land, land] }],
        };

        var values = BookValues.From(m).ToDictionary(v => v.Key, v => v.Value);

        values["reportNumber"].Should().Be("6700012");
        values["customerName"].Should().Be("นายลูกค้า ตัวอย่าง");
        values["appraisalDate"].Should().Be("28 ตุลาคม 2569");
        values["collateralAddress"].Should().Be("88 ถนนสุขสวัสดิ์");
        values["titleNumbers"].Should().Be("48215, 48216");   // each number once, one line
        values["totalAppraisalValue"].Should().Be("3,500,000");
        values["totalAppraisalValueText"].Should().Be("สามล้านห้าแสนบาทถ้วน");
        values["forcedSaleValue"].Should().Be("2,450,000");
        BookValues.From(new AppraisalSummaryModel()).Should().BeEmpty();   // a value the book has no data for is not offered
    }

    [Fact]
    public void A_title_with_no_number_is_left_out_of_the_title_line_and_none_usable_leaves_the_value_out()
    {
        LandSection Land(params string?[] numbers) => new() { Titles = numbers.Select(n => new LandTitleRow { TitleNumber = n }).ToList() };
        string? Titles(AppraisalSummaryModel m) => BookValues.From(m).SingleOrDefault(v => v.Key == "titleNumbers")?.Value;
        AppraisalSummaryModel Book(params LandSection[] lands) => new() { PropertyGroups = [new PropertyGroupDetail { GroupNumber = 1, Lands = lands }] };

        Titles(Book(Land("-", "1"), Land("1", "-", " ", null, "2"))).Should().Be("1, 2");
        Titles(Book(Land("-"), Land((string?)null))).Should().BeNull();   // not "-": the picker offers no value that prints nothing
        Titles(new AppraisalSummaryModel()).Should().BeNull();
    }

    [Fact]
    public void An_external_book_offers_the_collateral_value_and_an_internal_one_the_sum_of_its_forms()
    {
        var external = BookValues.From(new AppraisalSummaryModel { IsExternal = true, CollateralValue = 1_000_000m, TotalAppraisalValue = 5m });
        var internalBook = BookValues.From(new AppraisalSummaryModel { TotalAppraisalValue = 1_000_000m, ExtraSummaryForms = [new AppraisalSummaryModel { TotalAppraisalValue = 500_000m }] });

        external.Single(v => v.Key == "totalAppraisalValue").Value.Should().Be("1,000,000");
        internalBook.Single(v => v.Key == "totalAppraisalValue").Value.Should().Be("1,500,000");
    }
}
