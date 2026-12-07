using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Application.CustomSections;
using Reporting.Application.Models;
using Reporting.Application.Models.Sections;
using Reporting.Application.Services;
using Reporting.Infrastructure.Rendering;

namespace Reporting.Tests;

/// <summary>Custom sections in the book's flow: placement, replacement, numbering, the contents page, the stable part keys, and "no sections = nothing changes".</summary>
public class BookCustomSectionsTests
{
    private static readonly ScribanTemplateRenderer Renderer = new(NullLogger<ScribanTemplateRenderer>.Instance);
    private static readonly string Page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "appraisal-book.html"));

    private static CustomSection Section(string title, string anchor, string? replaces = null, int order = 0, bool newPage = true, string orientation = "Portrait", bool hideHeading = false) => new()
    {
        Id = Guid.NewGuid(), Title = title, AnchorKey = anchor, ReplacesKey = replaces, SortOrder = order, StartNewPage = newPage, Orientation = orientation, HideHeading = hideHeading,
        Html = new RawHtml($"<p class=\"cs-p\">เนื้อหา {title}</p>"),
    };

    private static AppraisalSummaryModel WithLaw(AppraisalSummaryModel m)
    {
        m.LawRecords = [new LawRecord { Topic = "ผังเมือง", Remark = "ข้อความจำลอง" }];
        return m;
    }

    private static async Task<IReadOnlyList<BookPart>> PartsAsync(AppraisalSummaryModel m, params CustomSection[] sections)
    {
        m.EmitPartKeys = true;
        m.CustomSections = sections;
        var segments = await Renderer.RenderAsync(Page, m, CancellationToken.None);
        return segments.OfType<HtmlSegment>().Select(s => s.Part!).ToList();
    }

    /// <summary>(key, number) of every keyed part, in print order.</summary>
    private static List<(string Key, int? Number)> Keyed(IEnumerable<BookPart> parts) =>
        parts.Where(p => p.Meta is not null && p.Meta.Key is not ("cover" or "summary")).Select(p => (p.Meta!.Key, p.Meta.Number)).ToList();

    [Fact]
    public async Task Without_sections_the_numbering_is_the_books_own_and_every_system_part_has_its_key()
    {
        var parts = await PartsAsync(WithLaw(BookShortFormFixtures.LandBuildingBook()));

        Keyed(parts).Should().Equal(
            ("intro", 1), ("location", 2), ("title", 3), ("property", 4), ("law", 5), ("analysis", 6), ("valuation", 7), ("conclusion", 8));
    }

    [Fact]
    public async Task A_section_is_inserted_after_its_anchor_takes_the_next_number_and_shifts_the_later_ones()
    {
        var mine = Section("ข้อสังเกตของผู้ประเมิน", "title");
        var parts = await PartsAsync(WithLaw(BookShortFormFixtures.LandBuildingBook()), mine);

        Keyed(parts).Should().Equal(
            ("intro", 1), ("location", 2), ("title", 3), ($"custom:{mine.Id}", 4), ("property", 5), ("law", 6), ("analysis", 7), ("valuation", 8), ("conclusion", 9));
        parts.Single(p => p.Meta?.Key == $"custom:{mine.Id}").Id.Should().Be(mine.PartId);
    }

    [Fact]
    public async Task Sections_on_the_same_anchor_follow_their_sort_order_and_the_contents_page_lists_them_in_print_order()
    {
        var first = Section("หนึ่ง", "intro", order: 0);
        var second = Section("สอง", "intro", order: 1);
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        m.EmitPartKeys = true;
        m.CustomSections = [first, second];

        var html = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);

        Keyed(await PartsAsync(WithLaw(BookShortFormFixtures.LandBuildingBook()), first, second)).Take(4).Should().Equal(
            ("intro", 1), ($"custom:{first.Id}", 2), ($"custom:{second.Id}", 3), ("location", 4));
        var toc = html[html.IndexOf("สารบัญ", StringComparison.Ordinal)..];
        string[] lines = ["1. วัตถุประสงค์", "2. หนึ่ง", "3. สอง", "4. ทำเลที่ตั้งทรัพย์สิน", "5. เอกสารสิทธิ์"];
        lines.Select(l => toc.IndexOf(l, StringComparison.Ordinal)).Should().BeInAscendingOrder().And.NotContain(-1);
        toc.Should().Contain($"[[PAGE:{first.PartId}]]").And.Contain("[[PAGE:s4]]");
    }

    [Fact]
    public async Task Sections_after_the_tail_parts_shift_the_valuation_conclusion_and_their_headings_and_contents_lines()
    {
        var afterAnalysis = Section("หลังวิเคราะห์", "analysis");
        var afterConclusion = Section("หลังสรุป", "conclusion");
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        var parts = await PartsAsync(m, afterAnalysis, afterConclusion);
        var html = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);

        Keyed(parts).Skip(5).Should().Equal(
            ("analysis", 6), ($"custom:{afterAnalysis.Id}", 7), ("valuation", 8), ("conclusion", 9), ($"custom:{afterConclusion.Id}", 10));
        // the headings, the sub-numbers of the valuation chapter and the contents lines follow
        html.Should().Contain("<span>8.</span><span>การประเมินมูลค่าทรัพย์สิน</span>").And.Contain("<span>9.</span><span>สรุปการประเมินมูลค่าทรัพย์สิน</span>")
            .And.Contain("<span>7.</span><span>หลังวิเคราะห์</span>").And.Contain("<span>10.</span><span>หลังสรุป</span>");
        var toc = html[html.IndexOf("สารบัญ", StringComparison.Ordinal)..html.IndexOf("<!-- PART: front summary", StringComparison.Ordinal)];
        toc.Should().Contain("8. การประเมินมูลค่าทรัพย์สิน").And.Contain("[[PAGE:s8]]").And.Contain("9. สรุปการประเมินมูลค่าทรัพย์สิน").And.Contain("10. หลังสรุป");
    }

    [Fact]
    public async Task A_replacement_skips_the_system_part_and_keeps_its_number()
    {
        var mine = Section("เอกสารสิทธิ์ (ฉบับผู้ประเมิน)", "title", replaces: "title");
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        var parts = await PartsAsync(m, mine);
        var html = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);

        Keyed(parts).Should().Equal(("intro", 1), ("location", 2), ($"custom:{mine.Id}", 3), ("property", 4), ("law", 5), ("analysis", 6), ("valuation", 7), ("conclusion", 8));
        parts.Single(p => p.Meta?.Key == $"custom:{mine.Id}").Meta!.Replaces.Should().Be("title");
        html.Should().NotContain("<span>3.</span><span>เอกสารสิทธิ์</span>").And.Contain("<span>3.</span><span>เอกสารสิทธิ์ (ฉบับผู้ประเมิน)</span>");
        // the contents list the replacement once, under the replaced number
        Regex.Matches(html, @"3\. เอกสาร").Count.Should().Be(1);
    }

    /// <summary>Replacing a later numbered section skips the system part, prints the custom one under the same number and leaves every other number alone.</summary>
    [Theory]
    [InlineData("intro", 1, "<span>1.</span><span>วัตถุประสงค์</span>")]
    [InlineData("analysis", 6, "<span>6.</span><span>การวิเคราะห์ทรัพย์สินที่ประเมินมูลค่า</span>")]
    [InlineData("valuation", 7, "<span>7.</span><span>การประเมินมูลค่าทรัพย์สิน</span>")]
    [InlineData("conclusion", 8, "<span>8.</span><span>สรุปการประเมินมูลค่าทรัพย์สิน</span>")]
    [InlineData("comparison", 9, "<span>9.</span><span>ข้อมูลตลาดเปรียบเทียบ</span>")]
    public async Task A_replacement_of_any_numbered_section_skips_it_and_keeps_its_number(string key, int number, string heading)
    {
        var mine = Section("ฉบับผู้ประเมิน " + key, key, replaces: key);
        Func<AppraisalSummaryModel> build = () =>
        {
            var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
            m.ComparisonSections = [new ComparisonSection { Tables = [] }];
            return m;
        };

        var baseline = await PartsAsync(build());
        var m = build();
        var parts = await PartsAsync(m, mine);
        var html = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);

        // the same keys in the same order, the replaced one standing as the custom section, every number unchanged
        Keyed(parts).Should().Equal(Keyed(baseline).Select(k => k.Key == key ? ($"custom:{mine.Id}", k.Number) : k));
        Keyed(parts).Single(k => k.Key == $"custom:{mine.Id}").Number.Should().Be(number);
        parts.Single(p => p.Meta?.Key == $"custom:{mine.Id}").Meta!.Replaces.Should().Be(key);
        html.Should().NotContain(heading).And.Contain($"<span>{number}.</span><span>ฉบับผู้ประเมิน {key}</span>");
        // the contents list the replacement once, under the replaced number, and never the replaced title
        Regex.Matches(html, $@"{number}\. ฉบับผู้ประเมิน {key}").Count.Should().Be(1);
        Regex.Matches(html, $@"{number}\. (วัตถุประสงค์|การวิเคราะห์ทรัพย์สิน|การประเมินมูลค่าทรัพย์สิน|สรุปการประเมินมูลค่า|ข้อมูลตลาดเปรียบเทียบ)").Count.Should().Be(0);
        // each page-number token of the contents names a part that is printed
        var ids = parts.Where(p => p.Id is not null).Select(p => p.Id).ToHashSet();
        Regex.Matches(html, @"\[\[PAGE:(?<id>[A-Za-z0-9_-]+)\]\]").Select(x => x.Groups["id"].Value).Should().OnlyContain(id => ids.Contains(id));
    }

    private static AppendixSection Groups(bool withAttachment) => new()
    {
        Groups =
        [
            new() { TypeNameThai = "แผนที่สังเขป", AppendixId = Guid.NewGuid(), SlotName = "appendix-0", Images = [new() { ImgSrc = "file:///x/a.png" }] },
            .. withAttachment ? new[] { new AppendixGroup { TypeNameThai = "สารบัญจดทะเบียน", AppendixId = Guid.NewGuid(), IsAttachment = true, SlotName = "appendix-1", Images = [new() { ImgSrc = "file:///x/b.png" }] } } : [],
        ]
    };

    /// <summary>The cover (with the external letter), the summary form(s), the appendix and the attachments can be replaced too: the part is gone, the section stands in its place with no number and the label kind of the part.</summary>
    [Theory]
    [InlineData("cover", false)]
    [InlineData("cover", true)]
    [InlineData("summary", false)]
    [InlineData("summary", true)]
    [InlineData("appendix", false)]
    [InlineData("attach", false)]
    public async Task A_replacement_of_the_cover_the_summary_the_appendix_or_the_attachments_takes_its_place_with_no_number(string key, bool external)
    {
        Func<AppraisalSummaryModel> build = () =>
        {
            var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
            m.AppendixSection = Groups(withAttachment: key != "appendix");
            m.IsExternal = external;
            m.CollateralValue = 1m;
            return m;
        };
        var mine = Section("ฉบับผู้ประเมิน " + key, key, replaces: key);
        var custom = $"custom:{mine.Id}";

        var baseline = await PartsAsync(build());
        var m = build();
        var parts = await PartsAsync(m, mine);
        var html = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);
        var segments = await Renderer.RenderAsync(Page, m, CancellationToken.None);

        // the same keyed parts in the same order, the replaced one standing as the section (the groups of a skipped appendix / attachments go with it)
        List<string> KeysOf(IEnumerable<BookPart> ps) => ps.Where(p => p.Meta is not null).Select(p => p.Meta!.Key).Where(k => !k.StartsWith("appendix-group:")).ToList();
        KeysOf(parts).Should().Equal(KeysOf(baseline).Select(k => k == key ? custom : k));
        var section = parts.Single(p => p.Meta?.Key == custom);
        (section.Meta!.Number, section.Meta.Replaces, section.Kind).Should().Be(((int?)null, key, key switch { "cover" => BookPartKind.Raw, "summary" => BookPartKind.Front, _ => BookPartKind.Body }));   // a replaced cover is raw like the cover: no label, nothing shifts
        Keyed(parts).Where(k => k.Number is not null).Should().Equal(Keyed(baseline).Where(k => k.Number is not null));   // every number is unchanged

        html.Should().Contain($"<div class=\"bk-h1\"><span>ฉบับผู้ประเมิน {key}</span></div>");   // no number in the heading
        switch (key)
        {
            case "cover": html.Should().NotContain("<div class=\"cover\">").And.NotContain("<div class=\"letter\">"); break;
            case "summary": parts.Select(p => p.Id).Should().NotContain(external ? "extsummary" : "summary"); break;
            case "appendix": html.Should().NotContain("<div class=\"bk-divider\">ภาคผนวก</div>"); break;
            case "attach": html.Should().NotContain("<div class=\"bk-divider\">เอกสารแนบท้าย</div>"); break;
        }

        // every contents token names a printed part; the summary, the appendix and the attachments are listed under the section
        var ids = parts.Where(p => p.Id is not null).Select(p => p.Id).ToHashSet();
        Regex.Matches(html, @"\[\[PAGE:(?<id>[A-Za-z0-9_-]+)\]\]").Select(x => x.Groups["id"].Value).Should().OnlyContain(id => ids.Contains(id));
        if (key != "cover")
            html.Should().Contain($"[[PAGE:{mine.PartId}]]");

        // the outline: the part is listed as replaced, and a skipped appendix has no groups
        var outline = BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(segments), m.BodyType, null, m.CustomSections);
        var replaced = outline.Items.Single(i => i.Key == key && i.Status == "replaced");
        replaced.ReplacedBySectionId.Should().Be(mine.Id);
        (outline.Items.Single(i => i.SectionId == mine.Id).Number).Should().BeNull();
        var unchanged = build();
        unchanged.EmitPartKeys = true;
        var plain = BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(await Renderer.RenderAsync(Page, unchanged, CancellationToken.None)), m.BodyType, null, []);
        plain.Items.Single(i => i.Key == key).Replaceable.Should().BeTrue();
        outline.AppendixGroups.Select(g => g.Title).Should().Equal(key switch { "appendix" => [], "attach" => ["แผนที่สังเขป"], _ => ["แผนที่สังเขป", "สารบัญจดทะเบียน"] });
    }

    // ── untitled sections (an empty title: a page with no heading and no number) ─────────────────

    [Fact]
    public async Task An_untitled_insertion_takes_no_number_prints_no_heading_and_is_not_in_the_contents()
    {
        var plain = Section("", "location");
        var titled = Section("มีหัวข้อ", "title");
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        var parts = await PartsAsync(m, plain, titled);
        var html = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);

        // the untitled one sits after the location with no number; the titled one after the title takes 4 and shifts the rest by one, as before
        Keyed(parts).Should().Equal(
            ("intro", 1), ("location", 2), ($"custom:{plain.Id}", null), ("title", 3), ($"custom:{titled.Id}", 4), ("property", 5), ("law", 6), ("analysis", 7), ("valuation", 8), ("conclusion", 9));
        var meta = parts.Single(p => p.Meta?.Key == $"custom:{plain.Id}").Meta!;
        (meta.Title, meta.Number).Should().Be((string.Empty, (int?)null));

        html.Should().Contain("<p class=\"cs-p\">เนื้อหา </p>");   // the untitled section's body is printed ...
        html.Should().NotContain("<span>.</span>");   // ... with no number span
        html.Should().NotContain($"[[PAGE:{plain.PartId}]]");   // no contents line
        html.Should().Contain($"[[PAGE:{titled.PartId}]]");
    }

    [Fact]
    public async Task An_untitled_section_has_no_heading_block_at_all()
    {
        var plain = Section("", "location");
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        await PartsAsync(m, plain);
        var html = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);

        // nothing between the section's opening block and its body: no heading block
        Regex.Match(html, @"<div class=""bk cs"">(?<between>[^<]*)<p class=""cs-p"">เนื้อหา </p>").Success.Should().BeTrue();
    }

    [Theory]
    [InlineData("cover")]
    [InlineData("summary")]
    [InlineData("appendix")]
    [InlineData("attach")]
    public async Task An_untitled_replacement_of_an_unnumbered_part_takes_its_place_with_no_heading_and_no_contents_line(string key)
    {
        var mine = Section("", key, replaces: key);
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        m.AppendixSection = Groups(withAttachment: true);
        var parts = await PartsAsync(m, mine);
        var html = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);

        var section = parts.Single(p => p.Meta?.Key == $"custom:{mine.Id}");
        (section.Meta!.Replaces, section.Meta.Number, section.Meta.Title).Should().Be((key, (int?)null, string.Empty));
        parts.Select(p => p.Meta?.Key).Should().NotContain(key);   // the replaced part is gone
        html.Should().NotContain($"[[PAGE:{mine.PartId}]]");
        Keyed(parts).Where(k => k.Number is not null).Select(k => k.Number).Should().Equal(1, 2, 3, 4, 5, 6, 7, 8);   // numbering untouched
    }

    [Fact]
    public async Task An_untitled_section_that_does_not_start_a_new_page_continues_the_part_before_it()
    {
        var plain = Section("", "location", newPage: false);
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        var parts = await PartsAsync(m, plain);

        // one part: the location's pages carry the section as a merged one (flag "merge", no part of its own)
        parts.Should().NotContain(p => p.Meta != null && p.Meta.Key == $"custom:{plain.Id}");
        var host = parts.Single(p => p.Meta?.Key == "location");
        host.Merged!.Single().Should().Match<BookPartMeta>(x => x.Key == $"custom:{plain.Id}" && x.Merge && x.Title == "" && x.Number == null);
    }

    [Fact]
    public async Task In_the_outline_an_untitled_section_has_an_empty_title_and_no_number()
    {
        var plain = Section("", "location");
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        m.EmitPartKeys = true;
        m.CustomSections = [plain];
        var segments = await Renderer.RenderAsync(Page, m, CancellationToken.None);

        var outline = BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(segments), m.BodyType, null, m.CustomSections);

        var item = outline.Items.Single(i => i.SectionId == plain.Id);
        (item.Title, item.Number, item.Status).Should().Be((string.Empty, (int?)null, "printed"));
        outline.Items.Single(i => i.Key == "title").Number.Should().Be(3);   // nothing after it shifted
    }

    [Fact]
    public async Task A_titled_section_with_no_number_is_listed_in_the_contents_without_a_number_prefix()
    {
        var mine = Section("สรุปฉบับผู้ประเมิน", "summary", replaces: "summary");
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        await PartsAsync(m, mine);
        var html = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);

        html.Should().Contain($"<span>สรุปฉบับผู้ประเมิน</span><i></i><span>[[PAGE:{mine.PartId}]]</span>");
        html.Should().NotContain("<span>. ").And.NotContain("<span>null.");
    }

    [Fact]
    public async Task A_replaced_cover_is_a_raw_part_so_the_front_labels_do_not_shift()
    {
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        var withCover = await PartsAsync(m, Section("ปกใหม่", "cover", replaces: "cover"));
        var plain = await PartsAsync(WithLaw(BookShortFormFixtures.LandBuildingBook()));

        // the contents is the first numbered front part, as with the book's own cover: it is I, the summary II
        string[] Front(IEnumerable<BookPart> parts) => parts.Where(p => p.Kind == BookPartKind.Front).Select(p => p.Id ?? "").ToArray();
        Front(withCover).Should().Equal(Front(plain));
        withCover[0].Kind.Should().Be(BookPartKind.Raw);
    }

    [Fact]
    public async Task An_anchor_the_book_does_not_have_falls_back_to_the_nearest_previous_part()
    {
        // no law records: "law" is not in this book, so the section follows "property"; a replacement of a part the book lacks is an insertion there
        var anchored = Section("หลังกฎหมาย", "law");
        var replacing = Section("แทนกฎหมาย", "law", replaces: "law", order: 1);
        var parts = await PartsAsync(BookShortFormFixtures.LandBuildingBook(), anchored, replacing);

        Keyed(parts).Should().Equal(
            ("intro", 1), ("location", 2), ("title", 3), ("property", 4), ($"custom:{anchored.Id}", 5), ($"custom:{replacing.Id}", 6), ("analysis", 7), ("valuation", 8), ("conclusion", 9));
    }

    [Fact]
    public async Task An_unknown_anchor_goes_to_the_end_of_the_body_before_the_appendix()
    {
        var mine = Section("ท้ายเล่ม", "no-such-part");
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        m.AppendixSection = new AppendixSection { Groups = [new AppendixGroup { TypeNameThai = "แผนที่สังเขป", SlotName = "appendix-0", Images = [new AppendixImage { ImgSrc = "file:///x/a.png" }] }] };
        var parts = await PartsAsync(m, mine);

        Keyed(parts).TakeLast(3).Should().Equal(("conclusion", 8), ($"custom:{mine.Id}", 9), ("appendix", null));
    }

    [Fact]
    public async Task A_machinery_book_has_no_title_part_so_a_section_after_it_follows_the_location()
    {
        var mine = Section("หลังเอกสารสิทธิ์", "title");
        var parts = await PartsAsync(new AppraisalSummaryModel { BodyType = "machine", MachineSection = BookShortFormFixtures.LandBuildingMachineBook().MachineSection }, mine);

        Keyed(parts).Take(4).Should().Equal(("intro", 1), ("location", 2), ($"custom:{mine.Id}", 3), ("property", 4));
    }

    [Fact]
    public async Task Block_and_construction_books_print_inserted_sections_before_the_appendix_and_ignore_replacements()
    {
        var inserted = Section("เพิ่มเติม", "intro");
        var replacing = Section("แทน", "location", replaces: "location", order: 1);
        var m = new AppraisalSummaryModel { BodyType = "construction", ConstructionSection = new ConstructionSection { CurrentInspectionRound = "2" } };
        var parts = await PartsAsync(m, inserted, replacing);

        var keyed = Keyed(parts);
        keyed.Should().Contain(($"custom:{inserted.Id}", 7)).And.NotContain(k => k.Key == $"custom:{replacing.Id}");
        keyed.Select(k => k.Key).Should().Contain("location").And.Contain("conclusion");
        keyed.Select(k => k.Key).ToList().IndexOf($"custom:{inserted.Id}").Should().BeGreaterThan(keyed.Select(k => k.Key).ToList().IndexOf("conclusion"));
    }

    [Fact]
    public async Task A_landscape_section_is_wrapped_in_the_landscape_page_and_a_section_that_need_not_start_a_page_continues_the_previous_part()
    {
        var wide = Section("ตารางกว้าง", "property", orientation: "Landscape");
        var onward = Section("ต่อท้าย", "property", order: 1, newPage: false);
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        m.EmitPartKeys = true;
        m.CustomSections = [wide, onward];

        var segments = await Renderer.RenderAsync(Page, m, CancellationToken.None);
        var parts = segments.OfType<HtmlSegment>().ToList();

        parts.Single(s => s.Part!.Meta?.Key == $"custom:{wide.Id}").Html.Should().Contain("<div class=\"landscape-page\">");
        // "onward" follows the landscape part: it may not continue a landscape page, but it is a plain portrait body part ⇒ it merges into the part before it
        var host = parts.Single(s => s.Part!.Merged is { Count: > 0 });
        host.Part!.Meta!.Key.Should().Be($"custom:{wide.Id}");
        host.Part.Merged!.Single().Key.Should().Be($"custom:{onward.Id}");
        host.Html.Should().Contain("เนื้อหา ต่อท้าย");
        parts.Should().NotContain(s => s.Part!.Meta != null && s.Part.Meta.Key == $"custom:{onward.Id}");
    }

    [Fact]
    public async Task The_custom_stylesheet_and_the_key_comments_appear_only_when_asked_for()
    {
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        var plain = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);
        plain.Should().NotContain("<!-- KEY:").And.NotContain(".cs .cs-p");

        m.CustomSections = [Section("หัวข้อ", "intro")];
        (await Renderer.RenderRawAsync(Page, m, CancellationToken.None)).Should().Contain(".cs .cs-p").And.NotContain("<!-- KEY:");

        m.EmitPartKeys = true;
        (await Renderer.RenderRawAsync(Page, m, CancellationToken.None)).Should().Contain("<!-- KEY: intro|1||วัตถุประสงค์ -->");
    }

    public static IEnumerable<object[]> Books() =>
    [
        ["lb", () => WithLaw(BookShortFormFixtures.LandBuildingBook())],
        ["lb-short", () => WithLaw(BookShortFormFixtures.Short(BookShortFormFixtures.LandBuildingBook()))],
        ["condo", () => WithLaw(BookShortFormFixtures.CondoBook())],
        ["lbm", () => WithLaw(BookShortFormFixtures.LandBuildingMachineBook())],
        ["machine", () => new AppraisalSummaryModel { BodyType = "machine", MachineSection = BookShortFormFixtures.LandBuildingMachineBook().MachineSection }],
        ["block", () => new AppraisalSummaryModel { BodyType = "block", BlockSection = new BlockBookSection { Project = new BlockProjectDetail { ProjectName = "โครงการ" } } }],
        ["construction", () => new AppraisalSummaryModel { BodyType = "construction", ConstructionSection = new ConstructionSection { CurrentInspectionRound = "2" } }],
    ];

    /// <summary>Asking for the keys only adds comments: with them removed the page is byte for byte the one rendered without them, for every book type and format.</summary>
    [Theory]
    [MemberData(nameof(Books))]
    public async Task The_key_comments_are_the_only_difference_when_a_book_has_no_custom_sections(string name, Func<AppraisalSummaryModel> build)
    {
        _ = name;
        var plain = await Renderer.RenderRawAsync(Page, build(), CancellationToken.None);
        var keyed = build();
        keyed.EmitPartKeys = true;
        var withKeys = await Renderer.RenderRawAsync(Page, keyed, CancellationToken.None);

        Regex.Replace(withKeys, "<!-- (KEY|BLANK): [^\n]*? -->", "").Should().Be(plain);
        withKeys.Should().Contain("<!-- KEY: ");
        plain.Should().NotContain("<!-- KEY: ");
    }

    [Fact]
    public async Task A_replacement_with_a_hidden_heading_prints_no_heading_but_keeps_its_number_its_contents_line_and_every_other_number()
    {
        var mine = Section("เอกสารสิทธิ์ (ฉบับผู้ประเมิน)", "title", replaces: "title", hideHeading: true);
        var baseline = await PartsAsync(WithLaw(BookShortFormFixtures.LandBuildingBook()));
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        var parts = await PartsAsync(m, mine);
        var html = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);

        // same keys and numbers as the replaced book: it still owns number 3, nothing shifts
        Keyed(parts).Should().Equal(Keyed(baseline).Select(k => k.Key == "title" ? ($"custom:{mine.Id}", k.Number) : k));
        parts.Single(p => p.Meta?.Key == $"custom:{mine.Id}").Meta!.Number.Should().Be(3);
        // no "N. Title" heading in the body ...
        html.Should().NotContain("<span>3.</span><span>เอกสารสิทธิ์ (ฉบับผู้ประเมิน)</span>").And.NotContain("<div class=\"bk-h1\"><span>3.</span>");
        Regex.Match(html, @"<div class=""bk cs"">\s*<p class=""cs-p"">เนื้อหา เอกสารสิทธิ์").Success.Should().BeTrue();
        // ... but the contents still list it, once, under its number, with a page token for a printed part
        Regex.Matches(html, @"3\. เอกสารสิทธิ์ \(ฉบับผู้ประเมิน\)").Count.Should().Be(1);
        html.Should().Contain($"[[PAGE:{mine.PartId}]]");
        // the next sections keep their numbers
        html.Should().Contain("<span>4.</span>").And.Contain("<span>5.</span>");
    }

    [Fact]
    public async Task A_titled_section_that_is_not_hidden_still_prints_its_heading()
    {
        var shown = Section("ฉบับผู้ประเมิน", "title", replaces: "title");
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        await PartsAsync(m, shown);
        var html = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);

        html.Should().Contain("<div class=\"bk-h1\"><span>3.</span><span>ฉบับผู้ประเมิน</span></div>");
    }

    [Fact]
    public void The_loader_reads_the_hidden_flag_from_the_content()
    {
        string Doc(string h1Attrs) => "{\"type\":\"doc\",\"content\":[{\"type\":\"heading\",\"attrs\":{\"level\":1" + h1Attrs + "},\"content\":[{\"type\":\"text\",\"text\":\"ชื่อ\"}]},{\"type\":\"paragraph\"}]}";
        var hidden = Guid.NewGuid();
        var rows = new (Guid, string, string?, string, string?, bool, string, int)[]
        {
            (hidden, "ชื่อ", Doc(",\"hideTitle\":true"), "intro", null, true, "Portrait", 0),
            (Guid.NewGuid(), "ชื่อ", Doc(",\"hideTitle\":null"), "intro", null, true, "Portrait", 1),
            (Guid.NewGuid(), "ชื่อ", Doc(""), "intro", null, true, "Portrait", 2),
            (Guid.NewGuid(), "ชื่อ", Doc(",\"hideTitle\":\"true\""), "intro", null, true, "Portrait", 3),
        };

        CustomSectionLoader.Build(rows, withBody: true, new Dictionary<Guid, string>()).Select(s => s.HideHeading).Should().Equal(true, false, false, false);
        CustomSectionLoader.Build(rows, withBody: false, new Dictionary<Guid, string>()).Should().OnlyContain(s => !s.HideHeading);   // the structure-only path reads no content
        // only the first node counts: a later H1 or an H2 with the flag does not hide anything
        TipTapHtmlRenderer.HidesTitle("{\"type\":\"doc\",\"content\":[{\"type\":\"paragraph\"},{\"type\":\"heading\",\"attrs\":{\"level\":1,\"hideTitle\":true}}]}").Should().BeFalse();
        TipTapHtmlRenderer.HidesTitle("{\"type\":\"doc\",\"content\":[{\"type\":\"heading\",\"attrs\":{\"level\":2,\"hideTitle\":true}}]}").Should().BeFalse();
        TipTapHtmlRenderer.HidesTitle("not json").Should().BeFalse();
        TipTapHtmlRenderer.HidesTitle(null).Should().BeFalse();
    }

    [Fact]
    public async Task A_custom_section_with_a_landscape_run_prints_the_run_on_landscape_pages_in_the_books_layout()
    {
        string P(string t) => "{\"type\":\"paragraph\",\"content\":[{\"type\":\"text\",\"text\":\"" + t + "\"}]}";
        var json = "{\"type\":\"doc\",\"content\":[" + P("พอร์เทรต") + ",{\"type\":\"pageBreak\",\"attrs\":{\"orientation\":\"landscape\"}}," + P("แลนด์สเคป") + ",{\"type\":\"pageBreak\",\"attrs\":{\"orientation\":\"portrait\"}}," + P("พอร์เทรตอีกครั้ง") + "]}";
        var mine = Section("หัวข้อผสม", "location");
        mine = new CustomSection { Id = mine.Id, Title = mine.Title, AnchorKey = "location", Html = new RawHtml(TipTapHtmlRenderer.Render(json, "หัวข้อผสม", false, new Dictionary<Guid, string>())) };
        var m = WithLaw(BookShortFormFixtures.LandBuildingBook());
        m.EmitPartKeys = true;
        m.CustomSections = [mine];
        var segments = await Renderer.RenderAsync(Page, m, CancellationToken.None);
        var html = segments.OfType<HtmlSegment>().Single(s => s.Part?.Meta?.Key == $"custom:{mine.Id}").Html;

        // inside the section's own body div: portrait page, one landscape wrapper around the landscape paragraph, then a portrait wrapper
        Regex.IsMatch(html, @"<div class=""bk cs"">\s*<div class=""bk-h1"">.*?</div>\s*<p class=""cs-p"">พอร์เทรต</p><div class=""landscape-page""><p class=""cs-p"">แลนด์สเคป</p></div><div class=""portrait-page"" data-orientation=""portrait""><p class=""cs-p"">พอร์เทรตอีกครั้ง</p></div>\s*</div>", RegexOptions.Singleline).Should().BeTrue();
        // the styles that make those wrappers print: the book's landscape page, and its portrait mirror
        html.Should().Contain("@page landscape { size:A4 landscape;").And.Contain("@page portrait { size:A4 portrait;").And.Contain(".portrait-page { page:portrait; break-before:page; }")
            .And.Contain(".landscape-page { page: landscape; break-before: page; }");
        // the editor's preview reads the same wrappers: the landscape one is tagged, the portrait one already is
        var preview = BookPartPreview.Extract(segments, $"custom:{mine.Id}")!;
        Regex.IsMatch(preview, @"<div class=""landscape-page[^""]*"" data-orientation=""landscape"">").Should().BeTrue();
        preview.Should().Contain("<div class=\"portrait-page\" data-orientation=\"portrait\">");
    }
}
