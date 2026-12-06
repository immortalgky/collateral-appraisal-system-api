using Appraisal.Application.Features.Appraisals.GetReportBook;
using Appraisal.Application.Features.Appraisals.ReportSections;
using Appraisal.Application.Features.Appraisals.UpdateReportFormat;
using Appraisal.Domain.Appraisals;
using Appraisal.Domain.Appraisals.Exceptions;
using Appraisal.Infrastructure;
using Appraisal.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Shared.Data.Interceptors;
using Shared.Exceptions;
using Shared.Identity;
using Shared.Time;
using AppraisalAggregate = Appraisal.Domain.Appraisals.Appraisal;

namespace Appraisal.Tests.Application.Features;

public class ReportSectionTests
{
    private const string Doc = """{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"hello"}]}]}""";

    private readonly AppraisalDbContext _db;
    private AppraisalReportBookRepository Books => new(_db);

    public ReportSectionTests()
    {
        var clock = Substitute.For<IDateTimeProvider>();
        clock.ApplicationNow.Returns(new DateTime(2026, 12, 2, 10, 0, 0));
        var user = Substitute.For<ICurrentUserService>();
        user.UserCode.Returns("EMP042");
        _db = new AppraisalDbContext(new DbContextOptionsBuilder<AppraisalDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new AuditableEntityInterceptor(clock, user))
            .Options);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> GivenAppraisalAsync()
    {
        var appraisal = AppraisalAggregate.Create(Guid.NewGuid(), "New", "Normal", new DateTime(2026, 1, 1));
        _db.Appraisals.Add(appraisal);
        await _db.SaveChangesAsync(Ct);
        return appraisal.Id;
    }

    private Task<Guid> AddAsync(Guid id, string? anchor = "intro", string? replaces = null, string title = "T", string json = Doc) =>
        new AddReportSectionCommandHandler(Books).Handle(
            new AddReportSectionCommand(id, new ReportSectionRequest(title, json, anchor, replaces)), Ct);

    private async Task<GetReportBookResult> GetAsync(Guid id) =>
        await new GetReportBookQueryHandler(_db).Handle(new GetReportBookQuery(id), Ct);

    // ---- aggregate rules ------------------------------------------------------------------------------

    [Fact]
    public void Replacement_anchor_is_implied_and_must_equal_the_replaced_part()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        var s = book.AddSection("t", Doc, null, "law");
        Assert.Equal("law", s.AnchorPartKey);
        Assert.Equal("law", s.ReplacesPartKey);

        Assert.Throws<DomainException>(() => book.AddSection("t", Doc, "intro", "title"));
    }

    [Theory]
    [InlineData("Location")]    // keys are exact and known
    [InlineData("conclusions")]
    [InlineData("custom:abc")]
    [InlineData("")]
    public void An_unknown_key_cannot_be_replaced(string part) =>
        Assert.Throws<DomainException>(() => AppraisalReportBook.Create(Guid.NewGuid()).AddSection("t", Doc, null, part));

    [Theory]
    [InlineData("intro")]
    [InlineData("location")]
    [InlineData("title")]
    [InlineData("property")]
    [InlineData("law")]
    [InlineData("analysis")]
    [InlineData("valuation")]
    [InlineData("conclusion")]
    [InlineData("comparison")]
    [InlineData("cover")]
    [InlineData("summary")]
    [InlineData("appendix")]
    [InlineData("attach")]
    public void Every_part_of_the_book_can_be_replaced(string part)
    {
        var s = AppraisalReportBook.Create(Guid.NewGuid()).AddSection("t", Doc, null, part);

        Assert.Equal((part, part), (s.ReplacesPartKey, s.AnchorPartKey));
    }

    [Theory]
    [InlineData("summary")]     // front matter: nothing prints after it
    [InlineData("cover")]
    [InlineData("appendix")]
    [InlineData("attach")]
    [InlineData("end")]
    [InlineData("locaton")]     // a typo would silently print at the end of the book
    [InlineData("")]
    public void An_inserted_section_can_only_be_anchored_after_a_numbered_part(string anchor)
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        Assert.Throws<DomainException>(() => book.AddSection("t", Doc, anchor, null));

        var s = book.AddSection("t", Doc, "comparison", null);
        Assert.Throws<DomainException>(() => book.UpdateSection(s.Id, "t", Doc, anchor, null, true, "Portrait"));
        Assert.Throws<DomainException>(() => book.ReorderSections([(s.Id, anchor, 0)]));
    }

    [Theory]
    [InlineData("a\nb", "a b")]            // a heading line break (Shift+Enter) arrives as "\n"
    [InlineData("a\r\nb", "a b")]
    [InlineData("a\tb", "a b")]
    [InlineData("a\u0000b", "a b")]
    [InlineData("  a \n\n  b  ", "a b")]
    [InlineData("\n", "")]
    public void A_title_is_one_line_control_characters_and_blank_runs_become_a_single_space(string title, string expected)
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());

        Assert.Equal(expected, book.AddSection(title, Doc, "intro", null).Title);
        Assert.Equal(expected, book.AddSection(title, Doc, null, "cover").Title);   // an untitled replacement of an unnumbered part is allowed
    }

    [Fact]
    public void A_title_that_is_too_long_only_after_trimming_is_checked_after_the_normalizing()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        Assert.Equal(200, book.AddSection(new string('a', 200) + "\n \n", Doc, "intro", null).Title.Length);
        Assert.Throws<DomainException>(() => book.AddSection(new string('a', 201), Doc, "intro", null));
    }

    [Fact]
    public void Moving_a_replacement_without_its_part_says_it_must_stay_on_the_part_it_replaces()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        var s = book.AddSection("t", Doc, null, "law");

        var ex = Assert.Throws<DomainException>(() => book.ReorderSections([(s.Id, null!, 0)]));
        Assert.Contains("part it replaces", ex.Message);
    }

    [Fact]
    public void A_book_holds_at_most_50_sections_and_the_51st_is_refused_with_TOO_MANY_SECTIONS()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        for (var i = 0; i < AppraisalReportBook.MaxSections; i++)
            book.AddSection($"s{i}", Doc, "intro", null);
        Assert.Equal(50, book.Sections.Count);

        var ex = Assert.Throws<ConflictException>(() => book.AddSection("one more", Doc, "law", null));
        Assert.Equal("TOO_MANY_SECTIONS", ex.Code);
        Assert.Throws<ConflictException>(() => book.AddSection("replacement", Doc, null, "law"));   // a replacement counts too

        book.RemoveSection(book.Sections[0].Id);
        book.AddSection("room again", Doc, "intro", null);
        Assert.Equal(50, book.Sections.Count);
    }

    [Fact]
    public void At_the_cap_a_body_that_can_never_be_saved_is_refused_for_its_own_reason_first()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        book.AddSection("law", Doc, null, "law");
        for (var i = 1; i < AppraisalReportBook.MaxSections; i++)
            book.AddSection($"s{i}", Doc, "intro", null);
        book.HidePart("title");

        Assert.Throws<DomainException>(() => book.AddSection("t", Doc, "summary", null));
        Assert.Equal("DUPLICATE_REPLACEMENT", Assert.Throws<ConflictException>(() => book.AddSection("t", Doc, null, "law")).Code);
        Assert.Equal("PART_HIDDEN", Assert.Throws<ConflictException>(() => book.AddSection("t", Doc, null, "title")).Code);
        Assert.Equal("TOO_MANY_SECTIONS", Assert.Throws<ConflictException>(() => book.AddSection("t", Doc, "intro", null)).Code);
    }

    // ---- hiding a part ---------------------------------------------------------------------------------

    [Fact]
    public void A_part_is_hidden_and_shown_again_in_print_order_and_hiding_twice_is_fine()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());

        book.HidePart("attach");
        book.HidePart("location");
        book.HidePart("location");
        Assert.Equal(["location", "attach"], book.HiddenParts);   // the order of the parts, not of the clicks
        Assert.Equal("location,attach", book.HiddenPartKeys);

        book.ShowPart("location");
        book.ShowPart("title");   // not hidden: nothing happens
        Assert.Equal(["attach"], book.HiddenParts);
        book.ShowPart("attach");
        Assert.Empty(book.HiddenParts);
        Assert.Null(book.HiddenPartKeys);
    }

    [Theory]
    [InlineData("intro")]
    [InlineData("comparison")]
    [InlineData("cover")]
    [InlineData("summary")]
    [InlineData("appendix")]
    [InlineData("attach")]
    public void Every_part_a_section_can_replace_can_be_hidden(string key)
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());

        book.HidePart(key);

        Assert.Equal([key], book.HiddenParts);
    }

    [Theory]
    [InlineData("custom:abc")]
    [InlineData("Location")]
    [InlineData("appendix-group:x")]
    [InlineData("")]
    public void An_unknown_key_cannot_be_hidden_or_shown(string key)
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());

        Assert.Throws<DomainException>(() => book.HidePart(key));
        Assert.Throws<DomainException>(() => book.ShowPart(key));
    }

    [Fact]
    public void A_part_with_a_replacement_cannot_be_hidden_and_a_hidden_part_cannot_be_replaced()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        var replacement = book.AddSection("t", Doc, null, "title");

        var ex = Assert.Throws<ConflictException>(() => book.HidePart("title"));
        Assert.Equal("PART_HAS_REPLACEMENT", ex.Code);

        book.HidePart("law");
        Assert.Equal("PART_HIDDEN", Assert.Throws<ConflictException>(() => book.AddSection("t", Doc, null, "law")).Code);
        Assert.Equal("PART_HIDDEN", Assert.Throws<ConflictException>(() => book.UpdateSection(replacement.Id, "t", Doc, null, "law", true, "Portrait")).Code);
        book.AddSection("after", Doc, "law", null);   // a section may still be anchored after a hidden part

        book.ShowPart("law");
        book.AddSection("now", Doc, null, "law");
    }

    [Fact]
    public async Task Hidden_parts_are_stored_and_read_back_through_the_handlers()
    {
        var id = await GivenAppraisalAsync();

        await new HideReportPartCommandHandler(Books).Handle(new HideReportPartCommand(id, "attach", true), Ct);
        await new HideReportPartCommandHandler(Books).Handle(new HideReportPartCommand(id, "location", true), Ct);
        Assert.Equal(["location", "attach"], (await GetAsync(id)).HiddenPartKeys);

        await new HideReportPartCommandHandler(Books).Handle(new HideReportPartCommand(id, "location", false), Ct);
        Assert.Equal(["attach"], (await GetAsync(id)).HiddenPartKeys);

        // showing on an appraisal with no book is fine, an unknown key and an unknown appraisal are not
        var other = await GivenAppraisalAsync();
        await new HideReportPartCommandHandler(Books).Handle(new HideReportPartCommand(other, "attach", false), Ct);
        await Assert.ThrowsAsync<DomainException>(() => new HideReportPartCommandHandler(Books).Handle(new HideReportPartCommand(other, "nope", false), Ct));
        await Assert.ThrowsAsync<AppraisalNotFoundException>(() => new HideReportPartCommandHandler(Books).Handle(new HideReportPartCommand(Guid.NewGuid(), "attach", true), Ct));

    }

    [Fact]
    public void One_replacement_per_part_is_a_409_with_a_code_and_an_update_may_keep_its_own()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        var first = book.AddSection("a", Doc, null, "title");
        var ex = Assert.Throws<ConflictException>(() => book.AddSection("b", Doc, null, "title"));
        Assert.Equal("DUPLICATE_REPLACEMENT", ex.Code);

        book.UpdateSection(first.Id, "a2", Doc, null, "title", true, "Landscape");   // itself: fine
        var other = book.AddSection("c", Doc, "intro", null);
        Assert.Throws<ConflictException>(() => book.UpdateSection(other.Id, "c", Doc, null, "title", true, "Portrait"));
    }

    [Theory]
    [InlineData("Intro")]
    [InlineData("has space")]
    [InlineData("")]
    [InlineData("0123456789012345678901234567890123456789x")]   // 41
    public void Anchor_key_must_match_the_format(string anchor) =>
        Assert.Throws<DomainException>(() => AppraisalReportBook.Create(Guid.NewGuid()).AddSection("t", Doc, anchor, null));

    [Theory]
    [InlineData("ok", "Sideways")]
    [InlineData("ok", "")]
    public void Orientation_is_Portrait_or_Landscape(string title, string orientation) =>
        Assert.Throws<DomainException>(() => AppraisalReportBook.Create(Guid.NewGuid()).AddSection(title, Doc, "intro", null, true, orientation));

    // ---- untitled sections: an empty title is a page with no heading and no number --------------------

    [Theory]
    [InlineData("", null)]          // an insertion
    [InlineData("   ", null)]       // blanks count as empty
    [InlineData("", "cover")]       // a replacement of a part that has no number
    [InlineData("", "summary")]
    [InlineData("", "appendix")]
    [InlineData("", "attach")]
    public void A_section_may_be_untitled_when_it_is_an_insertion_or_replaces_an_unnumbered_part(string title, string? replaces)
    {
        var s = AppraisalReportBook.Create(Guid.NewGuid()).AddSection(title, Doc, replaces is null ? "intro" : null, replaces);

        Assert.Equal(string.Empty, s.Title);
    }

    [Theory]
    [InlineData("intro")]
    [InlineData("location")]
    [InlineData("title")]
    [InlineData("property")]
    [InlineData("law")]
    [InlineData("analysis")]
    [InlineData("valuation")]
    [InlineData("conclusion")]
    [InlineData("comparison")]
    public void A_replacement_of_a_numbered_part_still_needs_a_title(string replaces)
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());

        Assert.Throws<DomainException>(() => book.AddSection("", Doc, null, replaces));
        Assert.Throws<DomainException>(() => book.AddSection("   ", Doc, null, replaces));

        var titled = book.AddSection("t", Doc, null, replaces);
        Assert.Throws<DomainException>(() => book.UpdateSection(titled.Id, "", Doc, null, replaces, true, "Portrait"));   // an update cannot take the heading away either
    }

    [Fact]
    public void An_untitled_section_is_still_capped_and_can_be_titled_later()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        var s = book.AddSection("", Doc, "intro", null);

        book.UpdateSection(s.Id, "now titled", Doc, "intro", null, true, "Portrait");
        Assert.Equal("now titled", s.Title);
        book.UpdateSection(s.Id, "", Doc, "intro", null, true, "Portrait");
        Assert.Equal(string.Empty, s.Title);
        Assert.Throws<DomainException>(() => book.AddSection(new string('ก', 201), Doc, "intro", null));
    }

    [Fact]
    public void Title_is_capped_at_200()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        book.AddSection(new string('ก', 200), Doc, "intro", null);
        Assert.Throws<DomainException>(() => book.AddSection(new string('ก', 201), Doc, "intro", null));
    }

    [Fact]
    public void Sort_order_counts_per_anchor_and_reorder_moves_between_anchors()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        var a = book.AddSection("a", Doc, "intro", null);
        var b = book.AddSection("b", Doc, "intro", null);
        var c = book.AddSection("c", Doc, "law", null);
        Assert.Equal([0, 1, 0], [a.SortOrder, b.SortOrder, c.SortOrder]);

        book.ReorderSections([(b.Id, "intro", 0), (a.Id, "law", 5)]);
        Assert.Equal(("law", 5), (a.AnchorPartKey, a.SortOrder));
        Assert.Equal(("intro", 0), (b.AnchorPartKey, b.SortOrder));

        Assert.Throws<DomainException>(() => book.ReorderSections([(a.Id, "intro", 0), (a.Id, "intro", 1)]));
        Assert.Throws<NotFoundException>(() => book.ReorderSections([(Guid.NewGuid(), "intro", 0)]));
    }

    [Fact]
    public void A_replacement_cannot_be_moved_off_the_part_it_replaces()
    {
        var book = AppraisalReportBook.Create(Guid.NewGuid());
        var r = book.AddSection("r", Doc, null, "property");
        Assert.Throws<DomainException>(() => book.ReorderSections([(r.Id, "intro", 0)]));
        book.ReorderSections([(r.Id, "property", 3)]);   // same anchor, new position: fine
        Assert.Equal(3, r.SortOrder);
    }

    // ---- content validator ----------------------------------------------------------------------------

    private static void Rejects(string json, string? messagePart = null)
    {
        var ex = Assert.Throws<DomainException>(() => ReportSectionContent.Validate(json));
        if (messagePart is not null) Assert.Contains(messagePart, ex.Message);
    }

    [Fact]
    public void A_script_tag_inside_text_is_data_and_is_allowed() =>
        ReportSectionContent.Validate("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"<script>alert(1)</script>"}]}]}""");

    [Fact]
    public void Every_whitelisted_node_mark_and_attr_is_accepted()
    {
        var id = Guid.NewGuid();
        ReportSectionContent.Validate($$$"""
        {"type":"doc","content":[
          {"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"H","marks":[{"type":"bold"},{"type":"italic"},{"type":"underline"}]}]},
          {"type":"paragraph","content":[{"type":"text","text":"a"},{"type":"hardBreak"},{"type":"text","text":"b"}]},
          {"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph"}]}]},
          {"type":"orderedList","attrs":{"start":1},"content":[{"type":"listItem","content":[{"type":"paragraph"}]}]},
          {"type":"table","content":[{"type":"tableRow","content":[
             {"type":"tableHeader","attrs":{"colspan":10,"rowspan":1,"colwidth":null},"content":[{"type":"paragraph"}]},
             {"type":"tableCell","attrs":{"colspan":1,"rowspan":10},"content":[{"type":"paragraph"}]}]}]},
          {"type":"pageBreak"},
          {"type":"imageRow","attrs":{"columns":3},"content":[
             {"type":"galleryImage","attrs":{"photoId":"{{{id}}}","caption":"c"}},
             {"type":"galleryImage","attrs":{"photoId":"{{{id}}}","caption":null}}]}]}
        """);
    }

    [Fact]
    public void Any_6_digit_hex_colour_and_every_point_size_is_accepted_and_em_sizes_are_not()
    {
        string[] colours = ["#000000", "#ffc000", "#00B0F0", "#FFFFFF", "#7e22ce", "#0a0B0c"];
        // every 0.5pt step from 6pt to 36pt, written without trailing zeros: 6pt, 6.5pt, 7pt ... 36pt
        var sizes = Enumerable.Range(12, 61).Select(h => (h / 2.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "pt").ToArray();
        Assert.Equal(61, sizes.Length); Assert.Equal(["6pt", "6.5pt", "7pt"], sizes[..3]); Assert.Equal("36pt", sizes[^1]);
        static string Doc1(string key, string value) =>
            """{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"textStyle","attrs":{"%K":"%V"}}]}]}]}"""
                .Replace("%K", key).Replace("%V", value);
        foreach (var c in colours) { ReportSectionContent.Validate(Doc1("color", c)); ReportSectionContent.Validate(Doc1("color", c.ToUpperInvariant())); }
        foreach (var z in sizes) ReportSectionContent.Validate(Doc1("fontSize", z));
        foreach (var z in new[] { "0.875em", "1.25em", "1.5em", "12pt;x:y", "12PT", "12", "12px", "5.5pt", "5pt", "36.5pt", "37pt", "6.0pt", "06pt", "+6pt", "6.25pt", "12.3pt", "1e1pt", " 12pt", "12pt ", "pt", ".5pt", "6.50pt", "0x10pt", "12 pt" })
            Rejects(Doc1("fontSize", z));
        foreach (var c in new[] { "#000000;x", "#000", "#fff", "red", "black", "rgb(0,0,0)", "#00000g", "#0000000", "000000", "#ffc000\\n", " #ffc000", "#ffc000 ", "#ffc00", "#ffc000;background:url(x)", "" })
            Rejects(Doc1("color", c));
    }

    [Theory]
    [InlineData("[0]")] [InlineData("[0,0]")] [InlineData("[24,0]")] [InlineData("[0,1200]")]
    public void A_zero_colwidth_entry_means_unset_and_is_accepted(string colwidth) =>
        ReportSectionContent.Validate("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"colspan":%S,"colwidth":%W}}]}]}]}"""
            .Replace("%S", colwidth.Count(c => c == ',') + 1 + "").Replace("%W", colwidth));

    [Fact]
    public void Editor_upgrade_attrs_are_accepted()
    {
        ReportSectionContent.Validate("""
        {"type":"doc","content":[
          {"type":"heading","attrs":{"level":1,"textAlign":"center"},"content":[{"type":"text","text":"H"}]},
          {"type":"paragraph","attrs":{"textAlign":"justify","indent":4},"content":[
            {"type":"text","text":"a","marks":[{"type":"textStyle","attrs":{"color":"#B91C1C","fontSize":"36pt"}}]},
            {"type":"text","text":"b","marks":[{"type":"bold"},{"type":"textStyle","attrs":{"color":null,"fontSize":null}}]},
            {"type":"text","text":"c","marks":[{"type":"textStyle"}]}]},
          {"type":"paragraph","attrs":{"textAlign":null,"indent":null}},
          {"type":"paragraph","attrs":{"indent":0,"textAlign":"left"}},
          {"type":"table","content":[{"type":"tableRow","content":[
            {"type":"tableCell","attrs":{"colspan":2,"rowspan":1,"colwidth":[0,1200]},"content":[{"type":"paragraph"}]},
            {"type":"tableHeader","attrs":{"colspan":1,"rowspan":1,"colwidth":[150]},"content":[{"type":"paragraph"}]}]}]}]}
        """);
    }

    [Fact]
    public void An_empty_doc_is_accepted() => ReportSectionContent.Validate("""{"type":"doc"}""");

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"type":"paragraph"}""")]                                    // root must be doc
    [InlineData("""{"type":"doc","content":[{"type":"script"}]}""")]            // unknown node
    [InlineData("""{"type":"doc","content":[{"type":"codeBlock"}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"doc"}]}""")]               // nested doc
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"link","attrs":{"href":"javascript:1"}}]}]}]}""")] // unknown mark
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"bold","attrs":{"x":1}}]}]}]}""")] // mark attrs
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","attrs":{"onclick":"x"}}]}""")]   // unknown attr
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","onclick":"x"}]}""")]             // unknown node property
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":3}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"heading"}]}""")]                             // level required
    [InlineData("""{"type":"doc","content":[{"type":"imageRow","attrs":{"columns":4}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"imageRow","attrs":{"columns":0}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"colspan":11}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"rowspan":0}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"colwidth":[100,100]}}]}]}]}""")]            // length != colspan
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"colspan":2,"colwidth":[100]}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"colwidth":[23]}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"colwidth":[1]}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"colwidth":[-1]}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"colspan":2,"colwidth":[0,-5]}}]}]}]}""")]             // below 24
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"colwidth":[1201]}}]}]}]}""")]           // above 1200
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"colwidth":["100"]}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"colwidth":100}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","attrs":{"textAlign":"start"}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","attrs":{"textAlign":"center;background:url(x)"}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1,"textAlign":"x\" onclick=\"y"}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","attrs":{"textAlign":1}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","attrs":{"indent":5}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","attrs":{"indent":-1}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","attrs":{"indent":"1"}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1,"indent":1}}]}""")]                                                                      // headings have no indent
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"textStyle","attrs":{"color":"red;background:url(x)"}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"textStyle","attrs":{"fontSize":"1em;position:fixed"}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"textStyle","attrs":{"fontSize":"5.5pt"}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"textStyle","attrs":{"fontFamily":"x"}}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"textStyle","extra":1}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"imageRow","attrs":{"columns":1},"content":[{"type":"galleryImage","attrs":{"photoId":"not-a-guid"}}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"imageRow","attrs":{"columns":1},"content":[{"type":"galleryImage","attrs":{"caption":"no photo"}}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"imageRow","attrs":{"columns":1},"content":[{"type":"paragraph"}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"galleryImage","attrs":{"photoId":"6b29fc40-ca47-1067-b31d-00dd010662da"}}]}""")] // outside an imageRow
    [InlineData("""{"type":"doc","content":[{"type":"text"}]}""")]                                // text node without text
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","text":"x"}]}""")]                // text on a non-text node
    public void Rejects_anything_outside_the_whitelist(string json) => Rejects(json);

    [Theory]
    [InlineData("null")] [InlineData("10")] [InlineData("55")] [InlineData("100")]
    public void A_gallery_image_width_of_null_or_10_to_100_is_accepted(string width) => ReportSectionContent.Validate(ImgWidth(width));

    [Theory]
    [InlineData("0")] [InlineData("9")] [InlineData("101")] [InlineData("-1")] [InlineData("50.5")] [InlineData("\"50%\"")] [InlineData("\"50;x\"")] [InlineData("\"50\"")] [InlineData("true")]
    public void A_gallery_image_width_outside_10_to_100_or_not_an_integer_is_rejected(string width) => Rejects(ImgWidth(width), "width");

    private static string ImgWidth(string width) =>
        $$$"""{"type":"doc","content":[{"type":"imageRow","attrs":{"columns":2},"content":[{"type":"galleryImage","attrs":{"photoId":"{{{Guid.NewGuid()}}}","width":{{{width}}}}}]}]}""";

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow"}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","attrs":{"borderless":true},"content":[{"type":"tableRow"}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","attrs":{"borderless":null},"content":[{"type":"tableRow"}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","attrs":{},"content":[{"type":"tableRow"}]}]}""")]
    public void A_table_may_be_borderless_true_or_null_or_absent(string json) => ReportSectionContent.Validate(json);

    [Theory]
    [InlineData("false")] [InlineData("\"true\"")] [InlineData("1")] [InlineData("0")] [InlineData("[]")] [InlineData("{}")] [InlineData("\"x\"")]
    public void A_table_borderless_value_other_than_true_or_null_is_rejected(string value) =>
        Rejects($$$"""{"type":"doc","content":[{"type":"table","attrs":{"borderless":{{{value}}}},"content":[{"type":"tableRow"}]}]}""", "borderless");

    [Fact]
    public void An_unknown_table_attribute_is_still_rejected() =>
        Rejects("""{"type":"doc","content":[{"type":"table","attrs":{"class":"x"},"content":[{"type":"tableRow"}]}]}""");

    [Fact]
    public void Checkbox_dotted_and_heading_bar_are_accepted()
    {
        ReportSectionContent.Validate("""
        {"type":"doc","content":[
          {"type":"heading","attrs":{"level":2,"bar":true},"content":[{"type":"checkbox","attrs":{"checked":false}},{"type":"text","text":"H"}]},
          {"type":"heading","attrs":{"level":1,"bar":null},"content":[{"type":"text","text":"T"}]},
          {"type":"paragraph","content":[{"type":"checkbox","attrs":{"checked":true}},{"type":"text","text":"\u00A0\u00A0","marks":[{"type":"dotted"},{"type":"bold"}]}]},
          {"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"paragraph","content":[{"type":"checkbox","attrs":{"checked":false}}]}]}]}]}]}
        """);
    }

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"checkbox","attrs":{"checked":"true"}}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"checkbox","attrs":{"checked":1}}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"checkbox","attrs":{"checked":null}}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"checkbox"}]}]}""")]                                          // checked is required
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"checkbox","attrs":{"checked":true,"class":"x"}}]}]}""")]   // unknown attr
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"checkbox","attrs":{"checked":true},"content":[{"type":"text","text":"x"}]}]}]}""")] // no content
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"checkbox","attrs":{"checked":true},"marks":[{"type":"bold"}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"checkbox","attrs":{"checked":true}}]}""")]                                                  // not at the top level
    [InlineData("""{"type":"doc","content":[{"type":"bulletList","content":[{"type":"checkbox","attrs":{"checked":true}}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"dotted","attrs":{"style":"x"}}]}]}]}""")]  // dotted takes no attrs
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"dashed"}]}]}]}""")]            // unknown mark
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1,"bar":false}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1,"bar":"true"}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1,"bar":1}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","attrs":{"bar":true}}]}""")]                                                       // bar is a heading attr only
    public void Checkbox_dotted_and_bar_reject_bad_values(string json) => Rejects(json);

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"imageRow","attrs":{"columns":1},"content":[{"type":"galleryImage","attrs":{"photoId":"6b29fc40-ca47-1067-b31d-00dd010662da"}}]}]}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"imageRow","attrs":{"columns":1}}]}]}]}""")]
    public void An_image_row_inside_a_table_cell_or_list_is_rejected_because_it_would_not_print(string json) => Rejects(json, "not allowed inside");

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"table","content":[{"type":"tableRow"}]}]}]}]}]}""")]       // table in a cell
    [InlineData("""{"type":"doc","content":[{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"table","content":[{"type":"tableRow"}]}]}]}]}""")]                    // table in a list item
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"pageBreak"}]}]}]}]}""")]                  // page break in a cell
    [InlineData("""{"type":"doc","content":[{"type":"orderedList","content":[{"type":"listItem","content":[{"type":"pageBreak"}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableHeader","content":[{"type":"heading","attrs":{"level":1}}]}]}]}]}""")] // heading in a header cell
    [InlineData("""{"type":"doc","content":[{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"heading","attrs":{"level":2}}]}]}]}""")]                              // heading in a list item
    public void Table_page_break_and_heading_are_rejected_below_the_top_level_because_they_would_not_print(string json) => Rejects(json, "not allowed inside");

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"text","text":"x"}]}""", "'text' is not allowed inside 'doc'")]
    [InlineData("""{"type":"doc","content":[{"type":"hardBreak"}]}""", "'hardBreak' is not allowed inside 'doc'")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"paragraph"}]}]}""", "'paragraph' is not allowed inside 'paragraph'")]
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1},"content":[{"type":"paragraph"}]}]}""", "'paragraph' is not allowed inside 'heading'")]
    [InlineData("""{"type":"doc","content":[{"type":"listItem","content":[{"type":"paragraph"}]}]}""", "'listItem' is not allowed inside 'doc'")]
    [InlineData("""{"type":"doc","content":[{"type":"bulletList","content":[{"type":"paragraph"}]}]}""", "'paragraph' is not allowed inside 'bulletList'")]
    [InlineData("""{"type":"doc","content":[{"type":"bulletList","content":[{"type":"bulletList"}]}]}""", "'bulletList' is not allowed inside 'bulletList'")]
    [InlineData("""{"type":"doc","content":[{"type":"tableRow"}]}""", "'tableRow' is not allowed inside 'doc'")]
    [InlineData("""{"type":"doc","content":[{"type":"tableCell"}]}""", "'tableCell' is not allowed inside 'doc'")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableCell"}]}]}""", "'tableCell' is not allowed inside 'table'")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"paragraph"}]}]}]}""", "'paragraph' is not allowed inside 'tableRow'")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"text","text":"x"}]}]}]}]}""", "'text' is not allowed inside 'tableCell'")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"checkbox","attrs":{"checked":true}},{"type":"bulletList"}]}]}""", "'bulletList' is not allowed inside 'paragraph'")]
    [InlineData("""{"type":"doc","content":[{"type":"imageRow","attrs":{"columns":1},"content":[{"type":"paragraph"}]}]}""", "'paragraph' is not allowed inside 'imageRow'")]
    [InlineData("""{"type":"doc","content":[{"type":"galleryImage","attrs":{"photoId":"6b29fc40-ca47-1067-b31d-00dd010662da"}}]}""", "'galleryImage' is not allowed inside 'doc'")]
    [InlineData("""{"type":"doc","content":[{"type":"doc"}]}""", "'doc' is not allowed inside 'doc'")]
    public void A_node_the_renderer_would_not_print_in_that_place_is_rejected(string json, string message) => Rejects(json, message);

    [Fact]
    public void Every_allowed_parent_child_pair_is_accepted()
    {
        var id = Guid.NewGuid();
        ReportSectionContent.Validate($$$"""
        {"type":"doc","content":[
          {"type":"heading","attrs":{"level":1},"content":[{"type":"text","text":"h"},{"type":"hardBreak"},{"type":"checkbox","attrs":{"checked":true}}]},
          {"type":"paragraph","content":[{"type":"text","text":"p"},{"type":"hardBreak"},{"type":"checkbox","attrs":{"checked":false}}]},
          {"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph"},{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph"}]}]},{"type":"orderedList","content":[{"type":"listItem"}]}]}]},
          {"type":"orderedList","content":[{"type":"listItem","content":[{"type":"paragraph"}]}]},
          {"type":"table","content":[{"type":"tableRow","content":[
            {"type":"tableHeader","content":[{"type":"paragraph"},{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph"}]}]}]},
            {"type":"tableCell","content":[{"type":"orderedList","content":[{"type":"listItem","content":[{"type":"paragraph"}]}]}]}]}]},
          {"type":"pageBreak"},
          {"type":"imageRow","attrs":{"columns":2},"content":[{"type":"galleryImage","attrs":{"photoId":"{{{id}}}"}}]}]}
        """);
    }

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1,"hideTitle":true},"content":[{"type":"text","text":"T"}]},{"type":"paragraph"}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1,"hideTitle":null},"content":[{"type":"text","text":"T"}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1},"content":[{"type":"text","text":"T"}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1,"hideTitle":true,"textAlign":"center","bar":true},"content":[{"type":"text","text":"T"}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph"},{"type":"heading","attrs":{"level":2,"hideTitle":null}}]}""")]   // null = absent, so a schema that writes it on every heading still saves
    public void hideTitle_true_or_null_is_accepted_on_the_first_level_1_heading(string json) => ReportSectionContent.Validate(json);

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph"},{"type":"heading","attrs":{"level":1,"hideTitle":true}}]}""")]                      // not the first node
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1},"content":[{"type":"text","text":"a"}]},{"type":"heading","attrs":{"level":1,"hideTitle":true}}]}""")] // a later H1
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":2,"hideTitle":true}}]}""")]                                           // first, but level 2
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","attrs":{"hideTitle":true}}]}""")]                                                  // not a heading
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1,"hideTitle":false}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1,"hideTitle":"true"}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"heading","attrs":{"level":1,"hideTitle":1}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","attrs":{"hideTitle":true},"content":[{"type":"tableRow"}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"paragraph","attrs":{"hideTitle":true}}]}]}]}]}""")]
    public void hideTitle_is_rejected_anywhere_but_the_first_level_1_heading_or_with_a_bad_value(string json) => Rejects(json);

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"pageBreak"}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"pageBreak","attrs":{}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"pageBreak","attrs":{"orientation":null}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"pageBreak","attrs":{"orientation":"landscape"}},{"type":"pageBreak","attrs":{"orientation":"portrait"}}]}""")]
    public void A_page_break_may_name_landscape_or_portrait_or_nothing(string json) => ReportSectionContent.Validate(json);

    [Theory]
    [InlineData("\"Landscape\"")] [InlineData("\"PORTRAIT\"")] [InlineData("\"sideways\"")] [InlineData("\"\"")] [InlineData("\"landscape;x\"")]
    [InlineData("1")] [InlineData("true")] [InlineData("[]")] [InlineData("{}")]
    public void A_page_break_orientation_other_than_landscape_portrait_or_null_is_rejected(string value) =>
        Rejects($$$"""{"type":"doc","content":[{"type":"pageBreak","attrs":{"orientation":{{{value}}}}}]}""", "orientation");

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"pageBreak","attrs":{"label":"x"}}]}""")]                                                                                   // still no other attr
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","attrs":{"orientation":"landscape"}}]}""")]                                                                    // pageBreak only
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"pageBreak","attrs":{"orientation":"landscape"}}]}]}]}]}""")] // and top level only
    [InlineData("""{"type":"doc","content":[{"type":"pageBreak","attrs":{"orientation":"landscape"},"content":[{"type":"paragraph"}]}]}""")]                                   // a leaf
    public void A_page_break_orientation_is_not_allowed_elsewhere(string json) => Rejects(json);

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"table","attrs":{"compact":true},"content":[{"type":"tableRow"}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","attrs":{"compact":null,"borderless":true},"content":[{"type":"tableRow"}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","attrs":{"compact":true,"borderless":true},"content":[{"type":"tableRow"}]}]}""")]
    public void A_table_may_be_compact(string json) => ReportSectionContent.Validate(json);

    [Theory]
    [InlineData("false")] [InlineData("\"true\"")] [InlineData("1")] [InlineData("0")] [InlineData("[]")] [InlineData("{}")]
    public void A_table_compact_value_other_than_true_or_null_is_rejected(string value) =>
        Rejects($$$"""{"type":"doc","content":[{"type":"table","attrs":{"compact":{{{value}}}},"content":[{"type":"tableRow"}]}]}""", "compact");

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","attrs":{"compact":true}}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","attrs":{"compact":true}}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","attrs":{"compact":true}}]}]}]}""")]
    public void Compact_is_a_table_attribute_only(string json) => Rejects(json);

    [Fact]
    public void A_cell_may_hold_gallery_images_alongside_paragraphs_and_lists()
    {
        var id = Guid.NewGuid();
        ReportSectionContent.Validate($$$"""
        {"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[
          {"type":"tableCell","content":[{"type":"paragraph"},{"type":"galleryImage","attrs":{"photoId":"{{{id}}}","width":50,"caption":"c"}},{"type":"galleryImage","attrs":{"photoId":"{{{id}}}","width":null}},{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph"}]}]}]},
          {"type":"tableHeader","content":[{"type":"galleryImage","attrs":{"photoId":"{{{id}}}"}}]}]}]}]}
        """);
    }

    [Theory]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"galleryImage","attrs":{"photoId":"not-a-guid"}}]}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"galleryImage","attrs":{"photoId":"6b29fc40-ca47-1067-b31d-00dd010662da","width":101}}]}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"galleryImage","attrs":{"photoId":"6b29fc40-ca47-1067-b31d-00dd010662da","src":"http://x/y.png"}}]}]}]}]}""")]  // never a src
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"galleryImage","attrs":{"photoId":"6b29fc40-ca47-1067-b31d-00dd010662da"},"content":[{"type":"paragraph"}]}]}]}]}]}""")]
    [InlineData("""{"type":"doc","content":[{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"galleryImage","attrs":{"photoId":"6b29fc40-ca47-1067-b31d-00dd010662da"}}]}]}]}""")]   // not in a list item
    [InlineData("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"galleryImage","attrs":{"photoId":"6b29fc40-ca47-1067-b31d-00dd010662da"}}]}]}""")]                         // not inline
    [InlineData("""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"imageRow","attrs":{"columns":1}}]}]}]}]}""")]   // still no imageRow in a cell
    public void A_cell_image_is_checked_like_any_other_and_only_cells_and_image_rows_may_hold_one(string json) => Rejects(json);

    [Theory]
    [InlineData("null")] [InlineData("\"left\"")] [InlineData("\"center\"")] [InlineData("\"right\"")]
    public void A_gallery_image_align_of_left_center_right_or_null_is_accepted_in_an_image_row_and_in_a_cell(string align)
    {
        var id = Guid.NewGuid();
        ReportSectionContent.Validate($$$"""{"type":"doc","content":[{"type":"imageRow","attrs":{"columns":2},"content":[{"type":"galleryImage","attrs":{"photoId":"{{{id}}}","width":50,"align":{{{align}}}}}]}]}""");
        ReportSectionContent.Validate($$$"""{"type":"doc","content":[{"type":"table","content":[{"type":"tableRow","content":[{"type":"tableCell","content":[{"type":"galleryImage","attrs":{"photoId":"{{{id}}}","align":{{{align}}}}}]}]}]}]}""");
    }

    [Theory]
    [InlineData("\"Left\"")] [InlineData("\"LEFT\"")] [InlineData("\"start\"")] [InlineData("\"justify\"")] [InlineData("\"\"")] [InlineData("\"left;float:right\"")] [InlineData("1")] [InlineData("true")] [InlineData("[]")] [InlineData("{}")]
    public void A_gallery_image_align_outside_left_center_right_or_null_is_rejected(string align) =>
        Rejects($$$"""{"type":"doc","content":[{"type":"imageRow","attrs":{"columns":1},"content":[{"type":"galleryImage","attrs":{"photoId":"{{{Guid.NewGuid()}}}","align":{{{align}}}}}]}]}""", "align");

    [Fact]
    public void The_caption_is_capped_at_200()
    {
        string Img(int n) => $$$"""{"type":"doc","content":[{"type":"imageRow","attrs":{"columns":1},"content":[{"type":"galleryImage","attrs":{"photoId":"{{{Guid.NewGuid()}}}","caption":"{{{new string('c', n)}}}"}}]}]}""";
        ReportSectionContent.Validate(Img(200));
        Rejects(Img(201), "caption");
    }

    [Fact]
    public void Depth_is_capped_at_20_nodes_counting_the_doc()
    {
        static string Nest(int lists)   // doc > (bulletList > listItem) x lists > paragraph: 2 + 2*lists levels
        {
            var inner = """{"type":"paragraph"}""";
            for (var i = 0; i < lists; i++) inner = """{"type":"bulletList","content":[{"type":"listItem","content":[""" + inner + "]}]}";
            return """{"type":"doc","content":[""" + inner + "]}";
        }
        ReportSectionContent.Validate(Nest(9));    // 20 levels
        Rejects(Nest(10), "deeper");                // 22 levels
    }

    [Fact]
    public void Pathologically_deep_json_is_rejected_not_crashed()
    {
        var json = string.Concat(Enumerable.Repeat("""{"type":"bulletList","content":[""", 200)) + string.Concat(Enumerable.Repeat("]}", 200));
        Rejects("""{"type":"doc","content":[""" + json + "]}");
    }

    [Fact]
    public void Size_is_capped_at_512_KB()
    {
        string WithText(int bytes) => $$$"""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"{{{new string('a', bytes)}}}"}]}]}""";
        ReportSectionContent.Validate(WithText(500 * 1024));
        Rejects(WithText(512 * 1024), "KB");
    }

    // ---- handlers -------------------------------------------------------------------------------------

    [Fact]
    public async Task First_add_creates_the_book_row_and_get_returns_sections_in_order()
    {
        var id = await GivenAppraisalAsync();
        Assert.Empty(_db.AppraisalReportBooks);

        await AddAsync(id, "law", title: "one");
        await AddAsync(id, "intro", title: "two");
        var s3 = await AddAsync(id, "law", title: "three");

        Assert.Equal(1, await _db.AppraisalReportBooks.CountAsync(b => b.AppraisalId == id, Ct));
        var read = await GetAsync(id);
        Assert.Equal("Full", read.ReportFormat);
        // Grouped by anchor (intro < law), then SortOrder within it: "one" got 0 and "three" got 1 on law.
        Assert.Equal(["two", "one", "three"], read.Sections.Select(s => s.Title));
        Assert.Equal(s3, read.Sections[^1].Id);
        Assert.All(read.Sections, s => Assert.Equal(("Portrait", true), (s.Orientation, s.StartNewPage)));
    }

    [Fact]
    public async Task Two_adds_on_the_same_anchor_get_consecutive_sort_orders_and_read_back_in_add_order()
    {
        var id = await GivenAppraisalAsync();
        var first = await AddAsync(id, "intro", title: "first");
        var second = await AddAsync(id, "intro", title: "second");
        var third = await AddAsync(id, "intro", title: "third");

        var read = await GetAsync(id);
        Assert.Equal([first, second, third], read.Sections.Select(s => s.Id));
        Assert.Equal([0, 1, 2], read.Sections.Select(s => s.SortOrder));
    }

    [Fact]
    public async Task Sections_share_the_row_created_by_the_format_and_survive_a_format_save()
    {
        var id = await GivenAppraisalAsync();
        await new UpdateReportFormatCommandHandler(Books).Handle(new UpdateReportFormatCommand(id, "Short"), Ct);
        await AddAsync(id);
        await new UpdateReportFormatCommandHandler(Books).Handle(new UpdateReportFormatCommand(id, "Full"), Ct);

        Assert.Equal(1, await _db.AppraisalReportBooks.CountAsync(b => b.AppraisalId == id, Ct));
        var read = await GetAsync(id);
        Assert.Single(read.Sections);
        Assert.Equal("Full", read.ReportFormat);
    }

    [Fact]
    public async Task Update_remove_and_duplicate_replacement_through_the_handlers()
    {
        var id = await GivenAppraisalAsync();
        var law = await AddAsync(id, null, "law");
        await Assert.ThrowsAsync<ConflictException>(() => AddAsync(id, null, "law"));

        await new UpdateReportSectionCommandHandler(Books).Handle(
            new UpdateReportSectionCommand(id, law, new ReportSectionRequest("new title", Doc, null, "law", false, "Landscape")), Ct);
        var s = Assert.Single((await GetAsync(id)).Sections);
        Assert.Equal(("new title", false, "Landscape"), (s.Title, s.StartNewPage, s.Orientation));

        await new RemoveReportSectionCommandHandler(Books).Handle(new RemoveReportSectionCommand(id, law), Ct);
        Assert.Empty((await GetAsync(id)).Sections);
        await AddAsync(id, null, "law");   // the slot is free again
    }

    [Fact]
    public async Task Unknown_ids_are_404()
    {
        var id = await GivenAppraisalAsync();
        var ghost = Guid.NewGuid();
        var req = new ReportSectionRequest("t", Doc, "intro");

        await Assert.ThrowsAsync<NotFoundException>(() =>   // no book row yet
            new UpdateReportSectionCommandHandler(Books).Handle(new UpdateReportSectionCommand(id, ghost, req), Ct));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            new RemoveReportSectionCommandHandler(Books).Handle(new RemoveReportSectionCommand(id, ghost), Ct));
        await Assert.ThrowsAsync<NotFoundException>(() =>
            new ReorderReportSectionsCommandHandler(Books).Handle(
                new ReorderReportSectionsCommand(id, [new ReportSectionOrderItem(ghost, "intro", 0)]), Ct));
        await AddAsync(id);
        await Assert.ThrowsAsync<NotFoundException>(() =>   // book exists, section does not
            new RemoveReportSectionCommandHandler(Books).Handle(new RemoveReportSectionCommand(id, ghost), Ct));
        await Assert.ThrowsAsync<AppraisalNotFoundException>(() => AddAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Reorder_persists_anchor_and_position()
    {
        var id = await GivenAppraisalAsync();
        var a = await AddAsync(id, "intro");
        var b = await AddAsync(id, "intro");

        await new ReorderReportSectionsCommandHandler(Books).Handle(
            new ReorderReportSectionsCommand(id, [new(a, "law", 7), new(b, "intro", 0)]), Ct);

        var read = await GetAsync(id);
        Assert.Equal(("law", 7), (read.Sections.Single(s => s.Id == a).AnchorPartKey, read.Sections.Single(s => s.Id == a).SortOrder));
        Assert.Equal(b, read.Sections[0].Id);   // SortOrder 0 sorts before 7
    }

    [Fact]
    public async Task A_bad_content_is_rejected_by_the_handler_and_nothing_is_stored()
    {
        var id = await GivenAppraisalAsync();
        await Assert.ThrowsAsync<DomainException>(() => AddAsync(id, json: """{"type":"doc","content":[{"type":"script"}]}"""));
        Assert.Empty((await GetAsync(id)).Sections);
    }
}
