using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PdfSharp.Pdf;
using Reporting.Application.Models;
using Reporting.Application.Services;
using Reporting.Infrastructure.PdfAssembly;
using Reporting.Infrastructure.Rendering;
using Shared.Configurations;

namespace Reporting.Tests;

/// <summary>The internal book's appraisal-summary form(s) are a numbered front part (II, III …) listed first in the สารบัญ; the body still starts at 1.</summary>
public class BookSummaryFrontPartTests
{
    private static Task<IReadOnlyList<RenderSegment>> SegmentsAsync(AppraisalSummaryModel model) =>
        new ScribanTemplateRenderer(NullLogger<ScribanTemplateRenderer>.Instance).RenderAsync("{{ include 'appraisal-book' }}", model, CancellationToken.None);

    // The body flows of each type read their own section, so a bare section stands in for it.
    private static AppraisalSummaryModel Model(string body, bool external = false, string? reportTitle = null,
        DateTime? date = null, string? appraiser = null, Reporting.Application.Models.Sections.ReportIntroSection? intro = null) =>
        new()
        {
            BodyType = body, IsExternal = external, ReportTitle = reportTitle, AppraisalBookNumber = "A-1",
            AppraisalDate = date, Appraiser = appraiser, ReportIntro = intro ?? new(),
            BlockSection = body == "block" ? new Reporting.Application.Models.Sections.BlockBookSection() : null,
            MachineSection = body == "machine" ? new Reporting.Application.Models.Sections.MachineSection() : null,
            CondoSection = body == "condo" ? new Reporting.Application.Models.Sections.CondoSection() : null
        };

    private static IEnumerable<BookPart> Parts(IEnumerable<RenderSegment> segments) => segments.OfType<HtmlSegment>().Select(s => s.Part!);

    [Theory]
    [InlineData("standard", "สรุปรายงานการประเมินราคาทรัพย์สิน")]
    [InlineData("condo", "สรุปรายงานการประเมินราคาทรัพย์สิน")]
    [InlineData("machine", "สรุปรายงานการประเมินราคาทรัพย์สิน")]
    [InlineData("block", "สรุปรายงานการประเมินราคาทรัพย์สิน")]
    [InlineData("construction", "สรุปรายงานการตรวจงานก่อสร้าง")]
    public async Task An_internal_book_has_the_summary_as_a_front_part_after_the_contents_and_lists_it_first(string body, string title)
    {
        var segments = await SegmentsAsync(Model(body));

        var parts = Parts(segments).Select(p => (p.Kind, p.Id)).ToList();
        var toc = parts.IndexOf((BookPartKind.Front, "toc"));
        var summary = parts.IndexOf((BookPartKind.Front, "summary"));
        var firstBody = parts.FindIndex(p => p.Kind == BookPartKind.Body);
        toc.Should().BeGreaterThanOrEqualTo(0);
        summary.Should().Be(toc + 1);
        (firstBody < 0 || summary < firstBody).Should().BeTrue();
        parts.Should().NotContain(p => p.Kind == BookPartKind.Raw && p.Id == "summary");

        var tocHtml = segments.OfType<HtmlSegment>().First(s => s.Part is { Kind: BookPartKind.Front, Id: "toc" }).Html;
        tocHtml.Should().Contain($"<span>{title}</span><i></i><span>[[PAGE:summary]]</span>");
        tocHtml.IndexOf("[[PAGE:summary]]", StringComparison.Ordinal).Should().BeLessThan(tocHtml.IndexOf("[[PAGE:s1]]", StringComparison.Ordinal) is var s1 and >= 0 ? s1 : int.MaxValue);
    }

    [Fact]
    public async Task The_standard_summary_line_uses_the_report_title_when_there_is_one()
    {
        var segments = await SegmentsAsync(Model("standard", reportTitle: "สรุปรายงานการประเมินราคาทรัพย์สิน (ฉบับแก้ไข)"));

        segments.OfType<HtmlSegment>().First(s => s.Part is { Id: "toc" }).Html.Should().Contain("<span>สรุปรายงานการประเมินราคาทรัพย์สิน (ฉบับแก้ไข)</span><i></i><span>[[PAGE:summary]]</span>");
    }

    [Theory]
    [InlineData("standard")]
    [InlineData("construction")]
    public async Task An_external_book_has_no_summary_part_and_no_line(string body)
    {
        var segments = await SegmentsAsync(Model(body, external: true));

        Parts(segments).Should().NotContain(p => p.Id == "summary");
        segments.OfType<HtmlSegment>().Should().NotContain(s => s.Html.Contains("[[PAGE:summary]]"));
    }

    [Fact]
    public async Task A_body_type_without_a_summary_form_gets_neither_the_part_nor_the_line()
    {
        var segments = await SegmentsAsync(Model("lease"));

        Parts(segments).Should().NotContain(p => p.Id == "summary").And.NotContain(p => p.Id == "intro");
        segments.OfType<HtmlSegment>().Should().NotContain(s => s.Html.Contains("[[PAGE:summary]]") || s.Html.Contains("[[PAGE:intro]]"));
    }

    private sealed class PagesRenderer(string summaryHtml) : IPdfRenderer
    {
        public List<string> Htmls { get; } = [];

        public Task<byte[]> RenderAsync(string html, CancellationToken cancellationToken)
        {
            lock (Htmls) Htmls.Add(html);
            // the overlay: one page per numbered page; the summary part: 2 pages; everything else 1
            var pages = Regex.Matches(html, "class=\"ov").Count is var ov and > 0 ? ov : html == summaryHtml ? 2 : 1;
            using var doc = new PdfDocument();
            for (var i = 0; i < pages; i++) doc.AddPage();
            using var ms = new MemoryStream();
            doc.Save(ms);
            return Task.FromResult(ms.ToArray());
        }
    }

    [Fact]
    public async Task The_summary_pages_are_numbered_II_and_III_the_contents_says_so_and_the_body_still_starts_at_1()
    {
        var segments = await SegmentsAsync(Model("standard"));
        var renderer = new PagesRenderer(segments.OfType<HtmlSegment>().First(x => x.Part is { Id: "summary" }).Html);
        var assembler = new PdfSharpAssembler(renderer, null!, Options.Create(new FileStorageConfiguration()), NullLogger<PdfSharpAssembler>.Instance);

        await assembler.AssembleAsync(segments.ToList(), CancellationToken.None);

        var toc = renderer.Htmls.Last(h => h.Contains("สารบัญ"));
        toc.Should().Contain("<span>สรุปรายงานการประเมินราคาทรัพย์สิน</span><i></i><span>II</span>").And.NotContain("[[PAGE:");
        toc.Should().Contain("<span>1. วัตถุประสงค์</span><i></i><span>1</span>");   // the intro is section 1, the first BODY page (the summary pages are front: II, III)
        var overlay = renderer.Htmls.Single(h => h.Contains("class=\"ov"));
        overlay.Should().Contain("- I -").And.Contain("- II -").And.Contain("- III -").And.NotContain("- IV -").And.Contain("- 1 -");
    }

    [Theory]
    [InlineData("standard", false)]
    [InlineData("condo", false)]
    [InlineData("machine", false)]
    [InlineData("block", false)]
    [InlineData("construction", false)]
    [InlineData("standard", true)]
    [InlineData("condo", true)]
    [InlineData("machine", true)]
    [InlineData("block", true)]
    [InlineData("construction", true)]
    public async Task Every_numbered_book_has_the_intro_as_section_1_a_body_part_right_after_the_summary_and_the_contents_lists_it(string body, bool external)
    {
        var segments = await SegmentsAsync(Model(body, external));

        var parts = Parts(segments).Select(p => (p.Kind, p.Id)).ToList();
        var summary = parts.IndexOf((BookPartKind.Front, external ? "extsummary" : "summary"));
        var firstBody = parts.FindIndex(p => p.Kind == BookPartKind.Body);
        parts.Count(p => p.Id == "s1").Should().Be(1);       // only the intro is section 1
        parts[firstBody].Should().Be((BookPartKind.Body, "s1"));   // the first body part, an ordinary numbered one
        firstBody.Should().Be(summary + 1);                  // directly after the summary page(s)
        parts.Should().NotContain(p => p.Id == "intro");

        var toc = segments.OfType<HtmlSegment>().First(s => s.Part is { Id: "toc" }).Html;
        toc.Should().Contain("<span>1. วัตถุประสงค์</span><i></i><span>[[PAGE:s1]]</span>");
        var tocIntro = toc.IndexOf("[[PAGE:s1]]", StringComparison.Ordinal);
        tocIntro.Should().BeGreaterThan(toc.IndexOf(external ? "[[PAGE:extsummary]]" : "[[PAGE:summary]]", StringComparison.Ordinal));
        if (toc.IndexOf("[[PAGE:s2]]", StringComparison.Ordinal) is >= 0 and var s2) tocIntro.Should().BeLessThan(s2);   // the next section starts at 2
    }

    [Fact]
    public async Task The_intro_prints_the_three_saved_texts_with_the_generated_dates_and_dashes_for_what_was_never_saved()
    {
        var model = Model("standard", date: new DateTime(2026, 4, 2),
            intro: new Reporting.Application.Models.Sections.ReportIntroSection
            {
                Assignment = "ตามที่ ได้รับการว่าจ้าง\nบรรทัดสอง", PropertyCharacteristics = "ลักษณะ",
                SurveyAppraiser = "ฝ่ายประเมินราคาทรัพย์สิน ธนาคารตัวอย่าง"
            });

        var html = (await SegmentsAsync(model)).OfType<HtmlSegment>().Single(s => s.Part is { Kind: BookPartKind.Body, Id: "s1" }).Html;

        html.Should().Contain("<div class=\"bk-h1\"><span>1.</span><span>วัตถุประสงค์</span></div>")
            .And.Contain("ตามที่ ได้รับการว่าจ้าง\nบรรทัดสอง")   // line breaks kept (pre-line)
            .And.Contain("ลักษณะ")
            // one sentence for the survey and the valuation, no line break inside it
            .And.Contain("<p class=\"bk-p\">ฝ่ายประเมินราคาทรัพย์สิน ธนาคารตัวอย่าง ได้ทำการสำรวจและประเมินมูลค่าทรัพย์สิน เมื่อวันที่ 2 เมษายน 2569</p>")
            .And.NotContain("<br/>ประเมินมูลค่าทรัพย์สิน เมื่อวันที่");

        // the four sub-sections are numbered 1.1 to 1.4 in this order: assignment, purpose, date, characteristics
        string[] headings =
        [
            "<div class=\"bk-h2\"><span>1.1</span><span>การมอบหมาย</span></div>", "<div class=\"bk-h2\"><span>1.2</span><span>วัตถุประสงค์ในการประเมินมูลค่าทรัพย์สิน</span></div>",
            "<div class=\"bk-h2\"><span>1.3</span><span>วันที่สำรวจและประเมินมูลค่าทรัพย์สิน</span></div>", "<div class=\"bk-h2\"><span>1.4</span><span>ลักษณะทรัพย์สินที่ประเมินมูลค่า</span></div>"
        ];
        headings.Select(h => html.IndexOf(h, StringComparison.Ordinal)).Should().BeInAscendingOrder().And.NotContain(-1);
        // the assignment (1.1) prints what was saved; the purpose (1.2) was never saved: a dash
        html.Should().MatchRegex(@"1\.1</span><span>การมอบหมาย</span></div>\s*<p class=""bk-p"">ตามที่ ได้รับการว่าจ้าง")
            .And.MatchRegex(@"1\.2</span><span>วัตถุประสงค์ในการประเมินมูลค่าทรัพย์สิน</span></div>\s*<p class=""bk-p"">-</p>");
    }

    [Fact]
    public async Task Without_an_appraisal_date_the_date_sentence_is_a_dash_and_without_an_appraiser_it_loses_only_the_prefix()
    {
        var noDate = (await SegmentsAsync(Model("condo"))).OfType<HtmlSegment>().Single(s => s.Part is { Kind: BookPartKind.Body, Id: "s1" }).Html;
        var noAppraiser = (await SegmentsAsync(Model("condo", date: new DateTime(2026, 4, 2)))).OfType<HtmlSegment>().Single(s => s.Part is { Kind: BookPartKind.Body, Id: "s1" }).Html;

        noDate.Should().MatchRegex(@"1\.3</span><span>วันที่สำรวจและประเมินมูลค่าทรัพย์สิน</span></div>\s*<p class=""bk-p"">-</p>");
        noAppraiser.Should().Contain("<p class=\"bk-p\">ได้ทำการสำรวจและประเมินมูลค่าทรัพย์สิน เมื่อวันที่ 2 เมษายน 2569</p>");
    }

    [Fact]
    public void The_survey_line_starts_with_the_department_and_the_bank_in_an_internal_book_and_with_the_company_in_an_external_one()
    {
        const string bank = "ธนาคารแลนด์ แอนด์ เฮ้าส์ จำกัด (มหาชน)";

        // the same words as the assignment suggestion (ReportIntroTemplates.InternalDepartment + BankName in the Appraisal module)
        Reporting.Application.Providers.Sections.ReportIntroLoader.SurveyAppraiser(false, bank).Should().Be("ฝ่ายประเมินราคาทรัพย์สิน " + bank);
        Reporting.Application.Providers.Sections.ReportIntroLoader.SurveyAppraiser(true, "บริษัท โปรสเปค แอพเพรซัล จำกัด").Should().Be("บริษัท โปรสเปค แอพเพรซัล จำกัด");
        Reporting.Application.Providers.Sections.ReportIntroLoader.SurveyAppraiser(false, null).Should().BeNull();
        Reporting.Application.Providers.Sections.ReportIntroLoader.SurveyAppraiser(true, "  ").Should().BeNull();
    }

    [Fact]
    public async Task A_book_with_nothing_saved_still_prints_the_section_with_dashes()
    {
        var html = (await SegmentsAsync(Model("condo"))).OfType<HtmlSegment>().Single(s => s.Part is { Kind: BookPartKind.Body, Id: "s1" }).Html;
        html = html[html.IndexOf("<div class=\"bk-h1\"><span>1.</span><span>วัตถุประสงค์", StringComparison.Ordinal)..];   // the part's own markup, not the document head with the styles

        Regex.Matches(html, @"<p class=""bk-p"">-</p>").Count.Should().Be(4);   // the four parts (the date one has no date)
        html.Should().Contain("<span>1.</span><span>วัตถุประสงค์</span>");   // section 1, not an unnumbered page
    }
}
