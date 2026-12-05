using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PdfSharp.Pdf;
using Reporting.Application.CustomSections;
using Reporting.Application.Models;
using Reporting.Application.Models.Sections;
using Reporting.Application.Providers.Sections;
using Reporting.Tests.Infrastructure;
using Reporting.Application.Services;
using Reporting.Infrastructure.PdfAssembly;
using Reporting.Infrastructure.Rendering;
using Shared.Configurations;

namespace Reporting.Tests;

/// <summary>The outline's per-group page ranges of the appendix and the attachments (appendixGroups): images plus merged PDF pages, PDF-only groups, nothing leaks into the items.</summary>
public class BookAppendixGroupRangeTests
{
    private static readonly ScribanTemplateRenderer Renderer = new(NullLogger<ScribanTemplateRenderer>.Instance);
    private static readonly string Page = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Templates", "appraisal-book.html"));

    // every html part is one page, an attached PDF is as long as it was made
    private sealed class OnePageRenderer : IPdfRenderer
    {
        public Task<byte[]> RenderAsync(string html, CancellationToken cancellationToken)
        {
            var overlay = Regex.Matches(html, "class=\"ov").Count;
            return Task.FromResult(BlankPdf(overlay > 0 ? overlay : 1));
        }
    }

    private sealed class Files(Dictionary<Guid, string> paths) : IReportAttachmentSource
    {
        public Task<string?> GetFilePathAsync(Guid documentId, CancellationToken cancellationToken) => Task.FromResult(paths.GetValueOrDefault(documentId));
    }

    private static byte[] BlankPdf(int pages)
    {
        using var doc = new PdfDocument();
        for (var i = 0; i < pages; i++)
            doc.AddPage();
        using var ms = new MemoryStream();
        doc.Save(ms);
        return ms.ToArray();
    }

    private static readonly Guid MapId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid PdfOnlyId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid CopyId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid TopicId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    /// <summary>
    /// ภาคผนวก: a map (1 image page + a 2-page PDF), a Photos-tab topic (1 image page, no appendix row), a PDF-only group (1 page).
    /// เอกสารแนบท้าย: a copy of a register (1 image page + a 1-page PDF).
    /// </summary>
    private static (AppraisalSummaryModel Model, Dictionary<Guid, string> Paths) BookWithAppendix()
    {
        var paths = new Dictionary<Guid, string>();
        Guid Pdf(int pages)
        {
            var path = Path.GetTempFileName();
            File.WriteAllBytes(path, BlankPdf(pages));
            var id = Guid.NewGuid();
            paths[id] = path;
            return id;
        }

        var m = BookShortFormFixtures.LandBuildingBook();
        m.EmitPartKeys = true;
        m.AppendixSection = new AppendixSection
        {
            Groups =
            [
                new() { TypeNameThai = "แผนที่สังเขป", AppendixId = MapId, SlotName = "appendix-0", Images = [new() { ImgSrc = "a.jpg" }] },
                new() { TypeNameThai = "ภาพถ่ายทรัพย์สิน", PhotoTopicId = TopicId, SlotName = "appendix-1", Images = [new() { ImgSrc = "b.jpg" }] },
                new() { TypeNameThai = "ผังเมือง", AppendixId = PdfOnlyId, SlotName = "appendix-2" },
                new() { TypeNameThai = "สารบัญจดทะเบียน", AppendixId = CopyId, IsAttachment = true, SlotName = "appendix-3", Images = [new() { ImgSrc = "c.jpg" }] },
            ]
        };
        m.AttachmentsBySlot = new Dictionary<string, IReadOnlyList<Guid>>
        {
            ["appendix-0"] = [Pdf(2)],
            ["appendix-2"] = [Pdf(1)],
            ["appendix-3"] = [Pdf(1)],
        };
        return (m, paths);
    }

    private static async Task<AssembledBook> AssembleAsync(AppraisalSummaryModel m, Dictionary<Guid, string> paths)
    {
        var segments = await Renderer.RenderAsync(Page, m, CancellationToken.None);
        var assembler = new PdfSharpAssembler(new OnePageRenderer(), new Files(paths), Options.Create(new FileStorageConfiguration()), NullLogger<PdfSharpAssembler>.Instance);
        return await assembler.AssembleWithLayoutAsync(segments, CancellationToken.None);
    }

    [Fact]
    public async Task A_group_spans_its_image_pages_and_its_merged_pdf_pages_and_a_pdf_only_group_has_a_range_too()
    {
        var (m, paths) = BookWithAppendix();
        try
        {
            var book = await AssembleAsync(m, paths);
            var outline = BookOutlineBuilder.Build(book.Parts, m.BodyType, m.BookFormat, m.CustomSections, book.TotalPages);

            var appendix = outline.Items.Single(i => i.Key == "appendix");
            var attach = outline.Items.Single(i => i.Key == "attach");
            var s = appendix.StartPage!.Value;
            var l = int.Parse(appendix.PageLabel!);

            // the divider page, then the map (image + 2 PDF pages), the photo topic (1), the PDF-only group (1)
            // and, after the attachments' divider, the register copy (image + 1 PDF page)
            var a = int.Parse(attach.PageLabel!);
            outline.AppendixGroups.Should().Equal(
                new BookAppendixGroup("appendix", MapId, null, "แผนที่สังเขป", s + 1, 3, $"{l + 1}", $"{l + 3}"),
                new BookAppendixGroup("photoTopic", null, TopicId, "ภาพถ่ายทรัพย์สิน", s + 4, 1, $"{l + 4}", $"{l + 4}"),
                new BookAppendixGroup("appendix", PdfOnlyId, null, "ผังเมือง", s + 5, 1, $"{l + 5}", $"{l + 5}"),
                new BookAppendixGroup("appendix", CopyId, null, "สารบัญจดทะเบียน", attach.StartPage + 1, 2, $"{a + 1}", $"{a + 2}"));
            attach.StartPage.Should().Be(s + 6);
            book.TotalPages.Should().Be(attach.StartPage + 3 - 1);
        }
        finally
        {
            foreach (var file in paths.Values) File.Delete(file);
        }
    }

    [Fact]
    public async Task The_group_keys_are_not_outline_items_and_do_not_change_the_numbering()
    {
        var (m, paths) = BookWithAppendix();
        try
        {
            var book = await AssembleAsync(m, paths);
            var outline = BookOutlineBuilder.Build(book.Parts, m.BodyType, m.BookFormat, m.CustomSections, book.TotalPages);

            outline.Items.Select(i => i.Key).Should().NotContain(k => k.StartsWith("appendix-group:") || k.StartsWith("photo-topic:"));

            // the same book with no appendix: the numbered flow reads the same
            var bare = BookShortFormFixtures.LandBuildingBook();
            bare.EmitPartKeys = true;
            var bareParts = (await Renderer.RenderAsync(Page, bare, CancellationToken.None));
            var bareOutline = BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(bareParts), bare.BodyType, bare.BookFormat, []);
            outline.Items.Where(i => i.Key is not ("appendix" or "attach")).Select(i => (i.Key, i.Number, i.Title))
                .Should().Equal(bareOutline.Items.Where(i => i.Key is not ("appendix" or "attach")).Select(i => (i.Key, i.Number, i.Title)));
        }
        finally
        {
            foreach (var file in paths.Values) File.Delete(file);
        }
    }

    [Fact]
    public async Task Without_a_preview_the_groups_are_listed_with_no_pages_and_the_json_has_the_contract_shape()
    {
        var (m, paths) = BookWithAppendix();
        try
        {
            var segments = await Renderer.RenderAsync(Page, m, CancellationToken.None);
            var outline = BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(segments), m.BodyType, m.BookFormat, []);

            outline.AppendixGroups.Select(g => g.AppendixId ?? g.TopicId).Should().Equal(MapId, TopicId, PdfOnlyId, CopyId);
            outline.AppendixGroups.Should().OnlyContain(g => g.StartPage == null && g.PageCount == null && g.PageLabel == null && g.EndPageLabel == null);

            // the contract's property names (STJ escapes the Thai title, so the two groups are read back instead of compared as text)
            var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            JsonSerializer.SerializeToElement(outline.AppendixGroups[0], web).EnumerateObject().Select(p => p.Name)
                .Should().Equal("kind", "appendixId", "topicId", "title", "startPage", "pageCount", "pageLabel", "endPageLabel");
            JsonSerializer.Deserialize<BookAppendixGroup>(JsonSerializer.Serialize(outline.AppendixGroups[1], web), web)
                .Should().Be(outline.AppendixGroups[1]);
            outline.AppendixGroups[1].Should().Be(new BookAppendixGroup("photoTopic", null, TopicId, "ภาพถ่ายทรัพย์สิน", null, null, null, null));
        }
        finally
        {
            foreach (var file in paths.Values) File.Delete(file);
        }
    }

    [Fact]
    public async Task Asking_for_the_keys_only_adds_comments_when_the_book_has_appendix_groups()
    {
        var (m, paths) = BookWithAppendix();
        try
        {
            m.EmitPartKeys = false;
            var plain = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);
            m.EmitPartKeys = true;
            var withKeys = await Renderer.RenderRawAsync(Page, m, CancellationToken.None);

            Regex.Replace(withKeys, "<!-- (KEY|BLANK): [^\n]*? -->", "").Should().Be(plain);
            withKeys.Should().Contain($"<!-- KEY: appendix-group:{MapId}|||").And.Contain($"<!-- KEY: appendix-group:{PdfOnlyId}|||").And.Contain($"<!-- KEY: photo-topic:{TopicId}|||");
            plain.Should().NotContain("appendix-group:").And.NotContain("photo-topic:");
        }
        finally
        {
            foreach (var file in paths.Values) File.Delete(file);
        }
    }

    [Fact]
    public void An_outline_stored_before_the_groups_existed_reads_as_no_groups()
    {
        var old = "{\"fingerprint\":\"abc\",\"outline\":{\"generatedAt\":null,\"format\":\"Full\",\"totalPages\":3,\"pagesStale\":false,\"items\":[],\"previewJobId\":null}}";

        var stored = JsonSerializer.Deserialize<StoredBookOutline>(old, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        stored!.Outline.AppendixGroups.Should().NotBeNull().And.BeEmpty();
    }

    // ── the stored pages go stale when the appendix changes ──────────────────────────

    private static readonly Guid MapDoc = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid PhotoDoc = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid TopicPhoto = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");
    private static readonly Guid Appendix = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid Topic = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    /// <summary>The appendix state hash of one map (two photos per row by default, one image and one PDF) and one Photos-tab topic.</summary>
    private static async Task<string?> StateOf(int layoutColumns = 2, int displayColumns = 3, Guid? mapDoc = null, bool extraTopicPhoto = false)
    {
        var appendix = new System.Data.DataTable();
        foreach (var (n, t) in new[] { ("AppendixId", typeof(Guid)), ("AppendixTypeCode", typeof(string)), ("AppendixTypeName", typeof(string)), ("SortOrder", typeof(int)), ("LayoutColumns", typeof(int)),
                                       ("DisplaySequence", typeof(int)), ("DocumentId", typeof(Guid)), ("FilePath", typeof(string)), ("MimeType", typeof(string)), ("Caption", typeof(string)) })
            appendix.Columns.Add(n, t);
        appendix.Rows.Add(Appendix, "BRIEF_MAP", "Brief map", 1, layoutColumns, 1, mapDoc ?? MapDoc, "/f/map.jpg", "image/jpeg", DBNull.Value);
        appendix.Rows.Add(Appendix, "BRIEF_MAP", "Brief map", 1, layoutColumns, 2, PhotoDoc, "/f/map.pdf", "application/pdf", DBNull.Value);

        var topics = new System.Data.DataTable();
        foreach (var (n, t) in new[] { ("TopicId", typeof(Guid)), ("TopicName", typeof(string)), ("SortOrder", typeof(int)), ("DisplayColumns", typeof(int)),
                                       ("DocumentId", typeof(Guid)), ("PhotoNumber", typeof(int)), ("Caption", typeof(string)), ("FilePath", typeof(string)), ("MimeType", typeof(string)) })
            topics.Columns.Add(n, t);
        topics.Rows.Add(Topic, "รูปถ่ายหลักประกัน", 1, displayColumns, TopicPhoto, 1, DBNull.Value, "/f/p1.jpg", "image/jpeg");
        if (extraTopicPhoto)
            topics.Rows.Add(Topic, "รูปถ่ายหลักประกัน", 1, displayColumns, Guid.NewGuid(), 2, DBNull.Value, "/f/p2.jpg", "image/jpeg");

        var f = new FakeSqlConnectionFactory();
        f.EnqueueResult(appendix);
        f.EnqueueResult(topics);
        return (await AppendixSectionLoader.LoadAsync(f.GetOpenConnection(), Guid.NewGuid())).Section?.StateHash;
    }

    [Fact]
    public async Task The_appendix_state_changes_with_the_photos_per_row_and_with_the_files_a_group_prints_and_not_otherwise()
    {
        var same = await StateOf();

        same.Should().NotBeNullOrEmpty().And.Be(await StateOf());
        (await StateOf(layoutColumns: 1)).Should().NotBe(same);          // a formal group's photos per row
        (await StateOf(displayColumns: 2)).Should().NotBe(same);         // a Photos-tab topic's photos per row
        (await StateOf(mapDoc: Guid.NewGuid())).Should().NotBe(same);    // a file replaced
        (await StateOf(extraTopicPhoto: true)).Should().NotBe(same);     // a photo added to a topic
    }

    [Fact]
    public async Task A_stored_outline_is_stale_when_the_appendix_state_differs_and_a_book_without_an_appendix_keeps_its_old_fingerprint()
    {
        var state = await StateOf();
        var f = BookOutlineBuilder.Fingerprint("Full", [], state);

        BookOutlineBuilder.Fingerprint("Full", [], await StateOf()).Should().Be(f);                        // same state: not stale
        BookOutlineBuilder.Fingerprint("Full", [], await StateOf(layoutColumns: 1)).Should().NotBe(f);     // layout change: stale
        BookOutlineBuilder.Fingerprint("Full", [], null).Should().Be(BookOutlineBuilder.Fingerprint("Full", []));
    }
}
