using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Application.CustomSections;
using Reporting.Application.Models;
using Reporting.Application.Models.Sections;
using Reporting.Application.Services;
using Reporting.Infrastructure.Rendering;

namespace Reporting.Tests;

/// <summary>A hidden part is not printed, takes no number (the later sections count one less), is not in the contents and is listed as hidden in the outline.</summary>
public class BookHiddenPartsTests
{
    private static readonly ScribanTemplateRenderer Renderer = new(NullLogger<ScribanTemplateRenderer>.Instance);
    private static readonly string Page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "appraisal-book.html"));

    private static CustomSection Section(string title, string anchor) => new()
    {
        Id = Guid.NewGuid(), Title = title, AnchorKey = anchor, Html = new RawHtml($"<p class=\"cs-p\">เนื้อหา {title}</p>"),
    };

    private static AppraisalSummaryModel Book(string[] hidden, params CustomSection[] sections)
    {
        var m = BookShortFormFixtures.LandBuildingBook();
        m.LawRecords = [new LawRecord { Topic = "ผังเมือง", Remark = "ข้อความจำลอง" }];
        m.AppendixSection = new AppendixSection
        {
            Groups =
            [
                new() { TypeNameThai = "แผนที่สังเขป", AppendixId = Guid.NewGuid(), SlotName = "appendix-0", Images = [new() { ImgSrc = "file:///x/a.png" }] },
                new() { TypeNameThai = "สารบัญจดทะเบียน", AppendixId = Guid.NewGuid(), IsAttachment = true, SlotName = "appendix-1", Images = [new() { ImgSrc = "file:///x/b.png" }] },
            ]
        };
        m.EmitPartKeys = true;
        m.HiddenPartKeys = hidden;
        m.CustomSections = sections;
        return m;
    }

    private static async Task<IReadOnlyList<RenderSegment>> SegmentsAsync(AppraisalSummaryModel m) => await Renderer.RenderAsync(Page, m, CancellationToken.None);

    private static List<(string Key, int? Number)> Keyed(IReadOnlyList<RenderSegment> segments) =>
        segments.OfType<HtmlSegment>().Where(s => s.Part?.Meta is not null).Select(s => (s.Part!.Meta!.Key, s.Part.Meta.Number)).Where(k => !k.Key.StartsWith("appendix-group:")).ToList();

    [Fact]
    public async Task A_hidden_numbered_section_is_not_printed_takes_no_number_and_the_later_ones_count_one_less()
    {
        var segments = await SegmentsAsync(Book(["title"]));
        var html = await Renderer.RenderRawAsync(Page, Book(["title"]), CancellationToken.None);

        Keyed(segments).Where(k => k.Number is not null).Should().Equal(
            ("intro", 1), ("location", 2), ("property", 3), ("law", 4), ("analysis", 5), ("valuation", 6), ("conclusion", 7));   // 4 -> 3, 5 -> 4 ...
        html.Should().NotContain("<span>เอกสารสิทธิ์</span>");
        Regex.Matches(html, @"\d+\. เอกสารสิทธิ์").Count.Should().Be(0);   // no contents line
        html.Should().Contain("3. ทรัพย์สินที่ประเมินมูลค่า").And.Contain("[[PAGE:s3]]");   // the contents renumbered with it
    }

    [Fact]
    public async Task The_intro_can_be_hidden_too_and_everything_after_it_moves_up()
    {
        var keyed = Keyed(await SegmentsAsync(Book(["intro"])));

        keyed.Where(k => k.Number is not null).Should().Equal(
            ("location", 1), ("title", 2), ("property", 3), ("law", 4), ("analysis", 5), ("valuation", 6), ("conclusion", 7));
    }

    [Fact]
    public async Task A_section_anchored_after_a_hidden_part_still_prints_where_that_part_was_and_takes_the_next_number()
    {
        var mine = Section("หลังเอกสารสิทธิ์", "title");

        var keyed = Keyed(await SegmentsAsync(Book(["title"], mine)));

        keyed.Where(k => k.Number is not null).Should().Equal(
            ("intro", 1), ("location", 2), ($"custom:{mine.Id}", 3), ("property", 4), ("law", 5), ("analysis", 6), ("valuation", 7), ("conclusion", 8));
    }

    [Fact]
    public async Task Hiding_the_appendix_drops_its_groups_and_hiding_the_cover_the_summary_or_the_attachments_prints_none_of_them()
    {
        var withAppendix = await SegmentsAsync(Book(["appendix"]));
        Keyed(withAppendix).Select(k => k.Key).Should().NotContain("appendix").And.Contain("attach");
        BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(withAppendix), "standard", null, [], hiddenParts: ["appendix"])
            .AppendixGroups.Select(g => g.Title).Should().Equal("สารบัญจดทะเบียน");   // only the attachments' group is left

        var all = Keyed(await SegmentsAsync(Book(["cover", "summary", "attach", "appendix"]))).Select(k => k.Key);
        all.Should().NotContain(["cover", "summary", "appendix", "attach"]);
        all.Should().Contain("intro");
    }

    [Fact]
    public async Task The_outline_lists_a_hidden_part_as_hidden_with_no_number_pages_or_actions()
    {
        string[] hidden = ["title", "cover", "attach"];
        var m = Book(hidden);
        var outline = BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(await SegmentsAsync(m)), m.BodyType, null, [], hiddenParts: hidden);

        foreach (var key in hidden)
        {
            var item = outline.Items.Single(i => i.Key == key);
            (item.Status, item.Number, item.PageLabel, item.StartPage, item.PageCount, item.Replaceable, item.Insertable).Should().Be(("hidden", (int?)null, (string?)null, (int?)null, (int?)null, false, false));
        }
        outline.Items[0].Key.Should().Be("cover");                                     // the cover leads the list, the attachments close it
        outline.Items.Last().Key.Should().Be("attach");
        outline.Items.Select(i => i.Key).Should().ContainInOrder("location", "title", "property");   // a hidden numbered part keeps its place in the list
        outline.Items.Single(i => i.Key == "location").Status.Should().Be("printed");
    }

    [Fact]
    public async Task The_preview_of_a_hidden_part_is_not_found()
    {
        var segments = await SegmentsAsync(Book(["property"]));

        BookPartPreview.Extract(segments, "property").Should().BeNull();
        BookPartPreview.Extract(segments, "location").Should().NotBeNull();
    }

    [Fact]
    public void Hiding_or_showing_a_part_makes_the_stored_pages_stale()
    {
        var none = BookOutlineBuilder.Fingerprint("Full", [], null, []);

        BookOutlineBuilder.Fingerprint("Full", [], null, null).Should().Be(none);          // nothing hidden: the fingerprint is the one stored before hiding existed
        BookOutlineBuilder.Fingerprint("Full", [], null, ["title"]).Should().NotBe(none);
        BookOutlineBuilder.Fingerprint("Full", [], null, ["title"]).Should().NotBe(BookOutlineBuilder.Fingerprint("Full", [], null, ["title", "attach"]));
        BookOutlineBuilder.SplitKeys("title, attach").Should().Equal("title", "attach");
        BookOutlineBuilder.SplitKeys(null).Should().BeEmpty();
    }

    [Fact]
    public async Task A_block_book_ignores_a_hidden_part_like_a_replacement()
    {
        var m = new AppraisalSummaryModel { BodyType = "block", BlockSection = new BlockBookSection { Project = new BlockProjectDetail { ProjectName = "โครงการ" } }, EmitPartKeys = true, HiddenPartKeys = ["location"] };
        var segments = await SegmentsAsync(m);

        Keyed(segments).Select(k => k.Key).Should().Contain("location");
        BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(segments), "block", null, [], hiddenParts: ["location"]).Items.Should().NotContain(i => i.Status == "hidden");
    }
}
