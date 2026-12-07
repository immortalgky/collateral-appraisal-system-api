using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Application.Models;
using Reporting.Infrastructure.Rendering;

namespace Reporting.Tests;

/// <summary>pdf-margin-top sets only the top margin; the bottom keeps pdf-margin-y. The book's summary part uses it to start near the top while leaving the footer's room.</summary>
public class PdfMarginDirectiveTests
{
    [Fact]
    public void A_top_directive_overrides_only_the_top()
    {
        const string html = "<!-- PART: front summary --><!-- pdf-margin-y:24mm --><!-- pdf-margin-top:5mm -->";

        PuppeteerPdfRenderer.ResolveTopMargin(html).Should().Be("5mm");
        PuppeteerPdfRenderer.ResolveBottomMargin(html).Should().Be("24mm");
    }

    [Fact]
    public void Without_a_top_directive_the_top_follows_pdf_margin_y_and_then_the_default()
    {
        PuppeteerPdfRenderer.ResolveTopMargin("<!-- pdf-margin-y:24mm -->").Should().Be("24mm");
        PuppeteerPdfRenderer.ResolveTopMargin("<p>no directives</p>").Should().Be("15mm");
        PuppeteerPdfRenderer.ResolveBottomMargin("<p>no directives</p>").Should().Be("15mm");
    }

    [Fact]
    public void Report_data_cannot_emit_a_directive()
    {
        // a data field is HTML-encoded, so "-->" arrives as "--&gt;" and the directive does not match
        PuppeteerPdfRenderer.ResolveTopMargin("<p>pdf-margin-top:1mm --&gt;</p>").Should().Be("15mm");
    }

    private static Task<string> RenderPartAsync(string id) =>
        new ScribanTemplateRenderer(NullLogger<ScribanTemplateRenderer>.Instance)
            .RenderRawAsync("{{ part_kind = 'front'; part_id = '" + id + "'; include 'partials/book-part' }}", new AppraisalSummaryModel(), CancellationToken.None);

    [Fact]
    public async Task Only_the_summary_part_asks_for_the_small_top_margin()
    {
        var summary = await RenderPartAsync("summary");
        var toc = await RenderPartAsync("toc");

        summary.Should().Contain("<!-- pdf-margin-y:24mm -->").And.Contain("<!-- pdf-margin-top:5mm -->");
        toc.Should().Contain("<!-- pdf-margin-y:24mm -->").And.NotContain("pdf-margin-top");
        PuppeteerPdfRenderer.ResolveTopMargin(summary).Should().Be("5mm");
        PuppeteerPdfRenderer.ResolveBottomMargin(summary).Should().Be("24mm");
    }
}
