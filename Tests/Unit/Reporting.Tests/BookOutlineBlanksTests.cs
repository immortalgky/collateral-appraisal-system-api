using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reporting.Application.CustomSections;
using Reporting.Application.Models;
using Reporting.Application.Services;
using Reporting.Infrastructure.Rendering;

namespace Reporting.Tests;

/// <summary>The labels of the fields a part prints as "-" (the outline's blanks).</summary>
public class BookOutlineBlanksTests
{
    private static readonly ScribanTemplateRenderer Renderer = new(NullLogger<ScribanTemplateRenderer>.Instance);

    // a front part (the contents, 1 page) and the location: 3 pages, 4 sub-headings of the full book's kind (+ a short form bar), 2 empty labelled fields (one twice), 1 filled
    private const string Template = """
        {{ include 'partials/book-funcs' }}{{ part_kind = 'front'; part_id = 'toc'; include 'partials/book-part' }}contents
        {{ part_kind = 'body'; part_id = 's2'; include 'partials/book-part' }}{{ pkey 'location' 2 'ทำเล' }}pages=3
        <div class="bk-h1"><span>2.</span><span>ทำเล</span></div>
        <div class="bk-h2"><span>2.1</span><span>ที่ตั้ง</span></div>
        <div class="vk">{{ vk 'เลขที่ดิน' null }}{{ vk 'เลขที่ดิน' '' }}{{ vk 'ถนน' 'สุขุมวิท' }}{{ vk 'ซอย' (nz null) }}{{ vkm 'ระยะทาง' }}</div>
        <div class="bk-h2"><span>2.2</span><span>สภาพ &amp; แวดล้อม</span></div>
        <p class="bk-p">{{ nz null }}</p><p class="bk-p">{{ nz 'มีข้อความ' }}</p>
        <table><tr><th>ราคาประเมิน</th><td class="tv">-</td></tr><tr><td>- พื้นที่ใช้สอย</td><td class="num">-</td><td class="num">-</td></tr><tr><td>-</td></tr></table>
        {{ sf_row 'ถนนหน้าแปลง' (sf_fill null) }}{{ sf_row 'ผู้ถือกรรมสิทธิ์' (sf_fill 'ก') }}{{ sf_row 'ติดถนนสาธารณะ' (sf_yn 'ใช่' false 'ไม่' false) }}{{ sf_row 'มีรั้ว' (sf_yn 'ใช่' true 'ไม่' false) }}
        <div class="bk-h2 sub"><span>2.3</span><span>การคมนาคม</span></div>
        <div class="bar">แถบสั้น</div>
        <div class="bk-h2"><span>2.4</span><span>ไม่อยู่ใน PDF~</span></div>
        """;

    private static AppraisalSummaryModel Model(bool keys) => new() { EmitPartKeys = keys };

    private static async Task<BookOutline> OutlineAsync()
    {
        var segments = await Renderer.RenderAsync(Template, Model(true), CancellationToken.None);
        return BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(segments), "standard", null, []);
    }

    [Fact]
    public async Task An_empty_labelled_field_is_listed_a_filled_one_is_not_and_repeats_collapse()
    {
        var outline = await OutlineAsync();

        // the labelled helpers: เลขที่ดิน twice (null and ""), ซอย through nz, ระยะทาง a field the system does not store; ถนน is filled.
        // A bare nz is named by the sub-heading above it, a table cell by its row's first cell or th (a lone cell, and the filled ones, are not listed),
        // a short-form row by its label when no box is ticked and every line is empty
        outline.Items.Single(i => i.Key == "location").Blanks.Should().Equal(
            "เลขที่ดิน", "ซอย", "ระยะทาง", "2.2 สภาพ & แวดล้อม", "ราคาประเมิน", "พื้นที่ใช้สอย", "ถนนหน้าแปลง", "ติดถนนสาธารณะ");
    }

    [Fact]
    public async Task Without_the_keys_the_page_is_the_same_apart_from_the_comments()
    {
        var plain = await Renderer.RenderRawAsync(Template, Model(false), CancellationToken.None);
        var keyed = await Renderer.RenderRawAsync(Template, Model(true), CancellationToken.None);

        Regex.Replace(keyed, "<!-- (KEY|BLANK): [^\n]*? -->", "").Should().Be(plain);
        plain.Should().NotContain("<!-- BLANK:");
        keyed.Should().Contain("<!-- BLANK: เลขที่ดิน -->");
    }

    [Fact]
    public void An_outline_stored_before_blanks_existed_reads_with_none_and_a_stray_subs_field_is_ignored()
    {
        var old = "{\"fingerprint\":\"x\",\"outline\":{\"format\":\"Full\",\"pagesStale\":false,\"items\":[{\"key\":\"location\",\"kind\":\"system\",\"title\":\"ทำเล\",\"status\":\"printed\",\"replaceable\":true,\"insertable\":true,\"pageApproximate\":false,\"subs\":[{\"title\":\"2.1 ที่ตั้ง\",\"pageLabel\":\"2\",\"startPage\":5}]}]}}";

        var item = JsonSerializer.Deserialize<StoredBookOutline>(old, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Outline.Items.Single();

        item.Blanks.Should().BeNull();
    }

    [Fact]
    public async Task A_short_form_row_that_answers_an_earlier_no_is_not_a_blank_but_the_same_row_after_a_yes_is()
    {
        string T(string applies) => "{{ include 'partials/book-funcs' }}{{ part_kind = 'body'; part_id = 's2'; include 'partials/book-part' }}{{ pkey 'location' 2 'ทำเล' }}"
            + "{{ sf_row 'ปัญหาด้านมลพิษ' (sf_yn 'ไม่มี' true 'มี' false) }}{{ sf_row 'ประเภทมลพิษ' (sf_yn 'ก' false 'ข' false) '' " + applies + " }}";

        BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(await Renderer.RenderAsync(T("false"), Model(true), CancellationToken.None)), "standard", null, [])
            .Items.Single(i => i.Key == "location").Blanks.Should().BeEmpty();   // "ไม่มี" is ticked: the type is empty on purpose
        BookOutlineBuilder.Build(BookOutlineBuilder.PlacementsOf(await Renderer.RenderAsync(T("true"), Model(true), CancellationToken.None)), "standard", null, [])
            .Items.Single(i => i.Key == "location").Blanks.Should().Equal("ประเภทมลพิษ");   // after a yes it is a gap; the ticked row never is
    }
}
