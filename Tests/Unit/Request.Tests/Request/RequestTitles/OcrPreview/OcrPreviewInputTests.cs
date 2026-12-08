using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Parameter.Contracts.Parameters;
using Parameter.Contracts.Parameters.Dtos;
using Request.Application.Features.RequestTitles.OcrPreview;
using Request.Infrastructure.Ocr;
using Shared.Exceptions;
using SkiaSharp;

namespace Request.Tests.Request.RequestTitles.OcrPreview;

/// <summary>
/// Uploads are a trust boundary: type from magic bytes, size and page caps, damaged PDFs, address mapping.
/// None of these tests read a real document.
/// </summary>
public class OcrPreviewInputTests : IDisposable
{
    private readonly OcrEngine _engine = new();
    private readonly IAddressLookupService _addresses = Substitute.For<IAddressLookupService>();

    private OcrPreviewQueryHandler Handler(OcrGate? gate = null) => new(_engine, gate ?? new OcrGate(), _addresses, NullLogger<OcrPreviewQueryHandler>.Instance);

    public void Dispose() => _engine.Dispose();

    private static OcrUploadFile File(string name, byte[] bytes) => new(name, () => new MemoryStream(bytes));

    // A valid PDF with N blank pages, hand-written (no xref table: PDFium rebuilds it).
    private static byte[] Pdf(int pages, int mediaBox = 200)
    {
        var sb = new StringBuilder("%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n");
        sb.Append($"2 0 obj<</Type/Pages/Count {pages}/Kids[{string.Join(" ", Enumerable.Range(0, pages).Select(i => $"{3 + i} 0 R"))}]>>endobj\n");
        for (var i = 0; i < pages; i++)
            sb.Append($"{3 + i} 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 {mediaBox} {mediaBox}]>>endobj\n");
        sb.Append($"trailer<</Root 1 0 R/Size {3 + pages}>>\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static byte[] BlankPng(int w = 300, int h = 200)
    {
        using var bmp = new SKBitmap(w, h);
        bmp.Erase(SKColors.White);
        using var image = SKImage.FromBitmap(bmp);
        return image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    // ── Magic bytes ───────────────────────────────────────────────────────────

    [Fact]
    public void Type_is_read_from_the_first_bytes()
    {
        Assert.Equal(UploadKind.Pdf, OcrUploadReader.Sniff("%PDF-1.7"u8));
        Assert.Equal(UploadKind.Png, OcrUploadReader.Sniff(BlankPng().AsSpan(0, 16)));
        Assert.Equal(UploadKind.Jpeg, OcrUploadReader.Sniff(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0 }));
        Assert.Null(OcrUploadReader.Sniff("MZ\x90\0"u8)); // an executable
        Assert.Null(OcrUploadReader.Sniff("GIF89a"u8));
        Assert.Null(OcrUploadReader.Sniff([]));
    }

    [Fact]
    public async Task A_file_named_pdf_that_is_not_one_is_refused()
    {
        var ex = await Assert.ThrowsAsync<BadRequestException>(() =>
            Handler().Handle(new OcrPreviewQuery([File("deed.pdf", "MZ this is a program"u8.ToArray())]), TestContext.Current.CancellationToken));
        Assert.Contains("not a PDF, PNG or JPEG", ex.Message);
    }

    // ── Caps ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task No_files_and_too_many_files_are_refused()
    {
        await Assert.ThrowsAsync<BadRequestException>(() => Handler().Handle(new OcrPreviewQuery([]), TestContext.Current.CancellationToken));

        var eleven = Enumerable.Range(0, 11).Select(i => File($"{i}.png", BlankPng())).ToList();
        var ex = await Assert.ThrowsAsync<BadRequestException>(() => Handler().Handle(new OcrPreviewQuery(eleven), TestContext.Current.CancellationToken));
        Assert.Contains("10", ex.Message);
    }

    [Fact]
    public async Task A_file_over_100_MB_is_refused_even_if_it_claims_nothing()
    {
        var big = new byte[OcrPreviewLimits.MaxFileBytes + 1];
        "%PDF-1.4"u8.CopyTo(big);
        var ex = await Assert.ThrowsAsync<BadRequestException>(() =>
            Handler().Handle(new OcrPreviewQuery([File("big.pdf", big)]), TestContext.Current.CancellationToken));
        Assert.Contains("100 MB", ex.Message);
    }

    [Fact]
    public void The_limits_fit_under_the_102_MB_iis_request_cap_with_room_for_the_multipart_envelope()
    {
        Assert.Equal(100L * 1024 * 1024, OcrPreviewLimits.MaxFileBytes);
        Assert.Equal(100L * 1024 * 1024, OcrPreviewLimits.MaxTotalBytes);
        Assert.True(OcrPreviewLimits.MaxTotalBytes + 1024 * 1024 < 106954752); // IIS maxAllowedContentLength (102 MB)
    }

    [Fact]
    public async Task More_than_50_pages_in_total_is_refused_before_anything_is_read()
    {
        await Assert.ThrowsAsync<BadRequestException>(() =>
            Handler().Handle(new OcrPreviewQuery([File("long.pdf", Pdf(51))]), TestContext.Current.CancellationToken));

        // 26 + 26 across two files, and PNGs count as a page each
        await Assert.ThrowsAsync<BadRequestException>(() =>
            Handler().Handle(new OcrPreviewQuery([File("a.pdf", Pdf(26)), File("b.pdf", Pdf(26))]), TestContext.Current.CancellationToken));
        Assert.Equal(50, OcrPreviewLimits.MaxPages);
    }

    [Fact]
    public void Page_count_comes_from_the_pdf_itself()
    {
        Assert.Equal(3, OcrUploadReader.CountPages(Pdf(3), UploadKind.Pdf, "x.pdf"));
        Assert.Equal(1, OcrUploadReader.CountPages(BlankPng(), UploadKind.Png, "x.png"));
    }

    [Fact]
    public async Task A_damaged_pdf_is_a_clear_400()
    {
        var damaged = Encoding.ASCII.GetBytes("%PDF-1.4\nthis is not really a pdf\n%%EOF");
        var ex = await Assert.ThrowsAsync<BadRequestException>(() =>
            Handler().Handle(new OcrPreviewQuery([File("broken.pdf", damaged)]), TestContext.Current.CancellationToken));
        Assert.Contains("encrypted or damaged", ex.Message);
    }

    // ── Rendering caps ────────────────────────────────────────────────────────

    [Fact]
    public void A_large_pdf_page_is_rendered_no_larger_than_3600_px_on_its_long_side()
    {
        // 3000 pt square would be 12,500 px at 300 DPI
        var page = OcrUploadReader.ReadPage(Pdf(1, 3000), UploadKind.Pdf, 0, "huge.pdf");
        Assert.True(Math.Max(page.Width, page.Height) <= OcrUploadReader.MaxLongSidePixels);
        Assert.True(Math.Max(page.Width, page.Height) > 3000);
    }

    [Fact]
    public void An_a4_pdf_page_is_rendered_at_300_dpi()
    {
        var page = OcrUploadReader.ReadPage(Pdf(1, 595), UploadKind.Pdf, 0, "a4.pdf"); // 595 pt = 8.26 in
        Assert.InRange(page.Width, 2400, 2500);
    }

    [Fact]
    public void An_image_with_an_absurd_pixel_count_is_refused_before_it_is_decoded()
    {
        // a PNG whose header says 20,000 x 20,000 (400 MP) but carries no pixel data
        var png = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        byte[] ihdr = [0, 0, 0x4E, 0x20, 0, 0, 0x4E, 0x20, 8, 0, 0, 0, 0]; // 20000 x 20000, 8-bit grey
        void Chunk(string type, byte[] data)
        {
            png.AddRange(BitConverter.GetBytes(data.Length).Reverse());
            var body = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            png.AddRange(body);
            png.AddRange(BitConverter.GetBytes(Crc32(body)).Reverse());
        }

        Chunk("IHDR", ihdr);
        Chunk("IDAT", [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);
        Chunk("IEND", []);

        var ex = Assert.Throws<BadRequestException>(() => OcrUploadReader.ReadPage(png.ToArray(), UploadKind.Png, 0, "bomb.png"));
        Assert.Contains("too large", ex.Message);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return ~crc;
    }

    // ── Whole path on blank pages ─────────────────────────────────────────────

    [Fact]
    public async Task A_blank_png_and_a_blank_pdf_page_come_back_as_unreadable_not_as_a_deed()
    {
        var result = await Handler().Handle(
            new OcrPreviewQuery([File("blank.png", BlankPng(800, 600)), File("blank.pdf", Pdf(1, 300))]), TestContext.Current.CancellationToken);

        Assert.Empty(result.Deeds);
        Assert.Equal(
            [("blank.png", 1, "Unreadable"), ("blank.pdf", 1, "Unreadable")],
            result.SkippedPages.Select(p => (p.FileName, p.PageNumber, p.Reason)));
    }

    // ── Address mapping ───────────────────────────────────────────────────────

    private static ParsedDeed DeedWithNames(string? sub, string? district, string? province) =>
        new(new Dictionary<string, ParsedField>(), sub, district, province, null);

    [Fact]
    public async Task Names_the_master_matches_come_back_as_codes_and_master_names()
    {
        var master = new AddressDto("99", "จังหวัดจำลอง", "Mockprovince", "9901", "อำเภอจำลอง", "Mockdistrict", "990101", "ตำบลจำลอง", "Mocksub", "99000");
        _addresses.ResolveTitleAsync("จังหวัดตัวอย่าง", "อำเภอตัวอย่าง", "ตำบลตัวอย่าง", Arg.Any<CancellationToken>())
            .Returns(AddressResolution.Found(master));

        var address = await Handler().ResolveAddressAsync(DeedWithNames("ตำบลตัวอย่าง", "อำเภอตัวอย่าง", "จังหวัดตัวอย่าง"), TestContext.Current.CancellationToken);

        Assert.Equal("Resolved", address.Status);
        Assert.Equal(("990101", "9901", "99", "99000"), (address.SubDistrict, address.District, address.Province, address.Postcode));
        Assert.Equal("ตำบลจำลอง", address.SubDistrictName);
    }

    [Theory]
    [InlineData(AddressResolutionStatus.NotFound, "NotFound")]
    [InlineData(AddressResolutionStatus.Ambiguous, "Ambiguous")]
    public async Task Names_that_do_not_resolve_keep_what_was_read_and_no_codes(AddressResolutionStatus status, string expected)
    {
        _addresses.ResolveTitleAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AddressResolution(status, null, []));

        var address = await Handler().ResolveAddressAsync(DeedWithNames("บางสมมติ", "เมืองจำลอง", "จำลองใหม่"), TestContext.Current.CancellationToken);

        Assert.Equal(expected, address.Status);
        Assert.Null(address.SubDistrict);
        Assert.Equal("บางสมมติ", address.SubDistrictName);
    }

    private static AddressDto Master(string sub, string subName) =>
        new("99", "จังหวัดจำลอง", "Mockprovince", "9901", "อำเภอจำลอง", "Mockdistrict", sub, subName, "Mocksub", "99000");

    [Theory]
    [InlineData(AddressResolutionStatus.Ambiguous, "Ambiguous")]
    [InlineData(AddressResolutionStatus.NotFound, "NotFound")]
    public async Task Candidates_the_master_offers_come_back_with_codes_and_names(AddressResolutionStatus status, string expected)
    {
        _addresses.ResolveTitleAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AddressResolution(status, null, [Master("990101", "ตำบลหนึ่ง"), Master("990102", "ตำบลสอง")]));

        var address = await Handler().ResolveAddressAsync(DeedWithNames("บางสมมติ", null, "จำลองใหม่"), TestContext.Current.CancellationToken);

        Assert.Equal(expected, address.Status);
        Assert.Null(address.SubDistrict); // nothing is chosen for the user
        Assert.Equal(["990101", "990102"], address.Candidates!.Select(c => c.SubDistrict));
        Assert.Equal(("9901", "99", "99000", "ตำบลสอง", "อำเภอจำลอง", "จังหวัดจำลอง"),
            (address.Candidates![1].District, address.Candidates[1].Province, address.Candidates[1].Postcode,
                address.Candidates[1].SubDistrictName, address.Candidates[1].DistrictName, address.Candidates[1].ProvinceName));
    }

    [Fact]
    public async Task No_candidates_means_none_in_the_answer_or_the_json()
    {
        var master = Master("990101", "ตำบลหนึ่ง");
        _addresses.ResolveTitleAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(AddressResolution.Found(master), AddressResolution.NotFound());

        var resolved = await Handler().ResolveAddressAsync(DeedWithNames("ก", "ข", "ค"), TestContext.Current.CancellationToken);
        var notFound = await Handler().ResolveAddressAsync(DeedWithNames("ก", "ข", "ค"), TestContext.Current.CancellationToken);

        Assert.Null(resolved.Candidates);
        Assert.Null(notFound.Candidates);
        Assert.DoesNotContain("andidates", System.Text.Json.JsonSerializer.Serialize(notFound));
    }

    // ── Concurrency gate ──────────────────────────────────────────────────────

    [Fact]
    public async Task A_second_request_gets_its_turn_after_the_first_finishes_so_the_gate_is_released()
    {
        var gate = new OcrGate(1, TimeSpan.FromSeconds(30));
        var query = new OcrPreviewQuery([File("blank.png", BlankPng(800, 600))]);
        await Handler(gate).Handle(query, TestContext.Current.CancellationToken);
        await Handler(gate).Handle(query, TestContext.Current.CancellationToken); // would wait 30 s and fail if the slot were still held
    }

    [Fact]
    public async Task The_gate_is_released_when_reading_a_page_fails()
    {
        var gate = new OcrGate(1, TimeSpan.FromMilliseconds(300));
        var corrupt = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Count 1/Kids[3 0 R]>>endobj\n3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 -5 -5]>>endobj\ntrailer<</Root 1 0 R/Size 4>>\n%%EOF\n");
        try { await Handler(gate).Handle(new OcrPreviewQuery([File("bad.pdf", corrupt)]), TestContext.Current.CancellationToken); }
        catch (Exception) { /* either outcome: what matters is that the slot is free again */ }

        await gate.EnterAsync(TestContext.Current.CancellationToken);
        gate.Release();
    }

    [Fact]
    public void The_engine_and_the_page_reader_stop_at_once_for_a_cancelled_token_without_reading_anything()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var page = new Raster(300, 300, 3);
        Assert.Throws<OperationCanceledException>(() => _engine.ReadPage(page, cancellationToken: cts.Token));
        Assert.Throws<OperationCanceledException>(() => new DeedPageReader(_engine).Read(page, cts.Token));
    }

    [Fact]
    public async Task A_cancelled_request_stops_and_frees_its_slot_so_the_waiting_one_goes_ahead()
    {
        var gate = new OcrGate(1, TimeSpan.FromSeconds(60));
        using var cts = new CancellationTokenSource();
        var cancelled = Task.Run(() => Handler(gate).Handle(new OcrPreviewQuery([File("long.pdf", Pdf(50, 400))]), cts.Token), TestContext.Current.CancellationToken);

        // 50 pages take seconds: give the first request time to take the only slot, then queue a real request behind it
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(cancelled.IsCompleted);
        var waiting = Task.Run(() => Handler(gate).Handle(new OcrPreviewQuery([File("blank.png", BlankPng(300, 200))]), TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted); // it is queued, not running

        await cts.CancelAsync(); // the user closes the dialog
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        var result = await waiting.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Single(result.SkippedPages); // the queued request was served
    }

    [Fact]
    public async Task A_request_that_waits_too_long_for_the_engine_gets_a_busy_error()
    {
        var gate = new OcrGate(1, TimeSpan.FromMilliseconds(50));
        await gate.EnterAsync(TestContext.Current.CancellationToken); // another user's request holds the only slot
        await Assert.ThrowsAsync<OcrBusyException>(() =>
            Handler(gate).Handle(new OcrPreviewQuery([File("blank.png", BlankPng(800, 600))]), TestContext.Current.CancellationToken));
        gate.Release();
    }

    [Fact]
    public void The_busy_text_is_the_thai_line_the_spa_shows()
        => Assert.Equal("ระบบกำลังอ่านเอกสารของผู้ใช้อื่นอยู่ กรุณาลองใหม่อีกครั้ง", OcrPreviewEndpoints.BusyDetail);

    [Fact]
    public async Task A_condo_front_is_a_condo_row_with_its_own_fields_and_the_back_is_skipped_as_a_condo_back()
    {
        var fields = new Dictionary<string, OcrFieldDto>
        {
            ["titleNumber"] = new("11111, 22222", OcrFieldStatus.Uncertain, "c"),
            ["roomNumber"] = new("123/45", OcrFieldStatus.Read, "c"),
        };
        var entries = new[]
        {
            new PageEntry(0, "condo.pdf", 1, new PageReading(PageKind.CondoFront, DeedWithNames(null, null, null), fields)),
            new PageEntry(0, "condo.pdf", 2, new PageReading(PageKind.CondoBack, null, null)),
        };

        var result = await Handler().Settle(entries, 1, System.Diagnostics.Stopwatch.StartNew(), TestContext.Current.CancellationToken);

        var deed = Assert.Single(result.Deeds);
        Assert.Equal("Condo", deed.Kind);
        Assert.Equal(("11111, 22222", OcrFieldStatus.Uncertain), (deed.Fields["titleNumber"].Value, deed.Fields["titleNumber"].Status)); // not settled by the deed-number resolver
        Assert.Equal(("condo.pdf", 2, "CondoBack"), result.SkippedPages.Select(x => (x.FileName, x.PageNumber, x.Reason)).Single());
        Assert.Contains("\"Kind\":\"Condo\"", System.Text.Json.JsonSerializer.Serialize(deed));
    }

    // ── Pages that belong to each deed ───────────────────────────────────────

    private static PageEntry DeedFrontPage(int file, int page, string margin, string? book = null, string? pageNo = null, string? province = null)
    {
        var fields = new Dictionary<string, OcrFieldDto>();
        if (book is not null) fields["bookNumber"] = new(book, OcrFieldStatus.Read, null);
        if (pageNo is not null) fields["pageNumber"] = new(pageNo, OcrFieldStatus.Read, null);
        return new(file, $"f{file}.pdf", page, new PageReading(PageKind.DeedFront, DeedWithNames(null, null, province),
            fields, new TitleNumberEvidence(new NumberEvidence(margin, "c"), false, null)));
    }

    private static PageEntry DeedBackPage(int file, int page, string? header) =>
        new(file, $"f{file}.pdf", page, new PageReading(PageKind.DeedBack, null, null, null, header is null ? null : new NumberEvidence(header, "c")));

    private static PageEntry CondoPage(int file, int page, PageKind kind) =>
        new(file, $"f{file}.pdf", page, new PageReading(kind, kind == PageKind.CondoFront ? DeedWithNames(null, null, null) : null,
            kind == PageKind.CondoFront ? new Dictionary<string, OcrFieldDto> { ["titleNumber"] = new("1", OcrFieldStatus.Uncertain, null) } : null));

    private Task<OcrPreviewResponse> SettleOf(params PageEntry[] entries) =>
        Handler().Settle(entries, entries.Max(e => e.FileIndex) + 1, System.Diagnostics.Stopwatch.StartNew(), TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_front_alone_lists_only_its_own_page()
    {
        var result = await SettleOf(DeedFrontPage(0, 1, "731942"));
        Assert.Equal([1], Assert.Single(result.Deeds).Pages);
    }

    [Fact]
    public async Task A_front_lists_its_paired_back_after_it_and_that_back_is_reported_used()
    {
        var result = await SettleOf(DeedFrontPage(0, 3, "731942"), DeedBackPage(0, 4, "731942"));
        Assert.Equal([3, 4], Assert.Single(result.Deeds).Pages);
        Assert.Equal(("f0.pdf", 4, "DeedBackUsed"), result.SkippedPages.Select(p => (p.FileName, p.PageNumber, p.Reason)).Single());
    }

    [Fact]
    public async Task Every_back_sheet_right_after_the_front_is_listed_though_only_one_is_paired()
    {
        // pairing is unchanged: one back per front, the sheet with the header number; the other sheets stay plain DeedBack
        var result = await SettleOf(DeedFrontPage(0, 1, "731942"), DeedBackPage(0, 2, null), DeedBackPage(0, 3, "731942"), DeedBackPage(0, 4, null));
        Assert.Equal([1, 2, 3, 4], Assert.Single(result.Deeds).Pages);
        Assert.Equal(["DeedBack", "DeedBackUsed", "DeedBack"], result.SkippedPages.Select(p => p.Reason));
    }

    [Fact]
    public async Task The_run_of_back_sheets_stops_at_the_next_front_a_page_of_another_kind_or_a_file_end()
    {
        var other = new PageEntry(0, "f0.pdf", 4, new PageReading(PageKind.NotADeed, null, null));
        var result = await SettleOf(DeedFrontPage(0, 1, "731942"), DeedBackPage(0, 2, null), DeedBackPage(0, 3, null), other, DeedBackPage(0, 5, null),
            DeedFrontPage(0, 6, "468205"), DeedBackPage(0, 7, null));
        Assert.Equal([[1, 2, 3], [6, 7]], result.Deeds.Select(d => d.Pages));
    }

    [Fact]
    public async Task The_run_stops_before_a_back_that_is_paired_with_another_deed()
    {
        // back 3 carries the other deed's number, so it is that deed's; deed A keeps the sheets before it
        var result = await SettleOf(DeedFrontPage(0, 1, "731942"), DeedBackPage(0, 2, null), DeedBackPage(0, 3, "468205"), DeedFrontPage(0, 4, "468205"));
        Assert.Equal([[1, 2], [4, 3]], result.Deeds.Select(d => d.Pages)); // B's own paired back, listed after its front
    }

    [Fact]
    public async Task A_paired_back_further_down_the_same_file_is_added_after_the_run_but_one_in_another_file_cannot_be()
    {
        var other = new PageEntry(0, "f0.pdf", 3, new PageReading(PageKind.NotADeed, null, null));
        var sameFile = await SettleOf(DeedFrontPage(0, 1, "731942"), DeedBackPage(0, 2, null), other, DeedBackPage(0, 4, "731942"));
        Assert.Equal([1, 2, 4], Assert.Single(sameFile.Deeds).Pages);

        var otherFile = await SettleOf(DeedFrontPage(0, 1, "731942"), DeedBackPage(0, 2, null), DeedBackPage(1, 1, "731942"));
        Assert.Equal([1, 2], Assert.Single(otherFile.Deeds).Pages);
    }

    [Fact]
    public async Task A_condo_lists_the_condo_back_pages_that_follow_it_and_stops_at_the_next_other_page()
    {
        var result = await SettleOf(CondoPage(0, 1, PageKind.CondoFront), CondoPage(0, 2, PageKind.CondoBack), CondoPage(0, 3, PageKind.CondoBack),
            DeedBackPage(0, 4, null), CondoPage(0, 5, PageKind.CondoBack));
        Assert.Equal([1, 2, 3], Assert.Single(result.Deeds).Pages);
        Assert.Equal(["CondoBack", "CondoBack", "DeedBack", "CondoBack"], result.SkippedPages.Select(p => p.Reason)); // skipped semantics unchanged
    }

    [Fact]
    public async Task A_condo_back_in_another_file_does_not_belong_to_the_condo()
    {
        var result = await SettleOf(CondoPage(0, 1, PageKind.CondoFront), CondoPage(1, 2, PageKind.CondoBack));
        Assert.Equal([1], Assert.Single(result.Deeds).Pages);
    }

    private void ProvinceNotInTheMaster() =>
        _addresses.ResolveTitleAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(AddressResolution.NotFound());

    [Fact]
    public async Task Two_scans_of_one_deed_make_one_row_whose_pages_come_from_the_scan_that_was_kept()
    {
        // scan A has the back; scan B (another file) is the same deed again: dropped, the back stays with A
        ProvinceNotInTheMaster();
        var result = await SettleOf(DeedFrontPage(0, 1, "731942", "12", "34", "จังหวัดตัวอย่าง"), DeedBackPage(0, 2, "731942"), DeedFrontPage(1, 1, "731942", "12", "34", "จังหวัดตัวอย่าง"));
        var deed = Assert.Single(result.Deeds);
        Assert.Equal(("f0.pdf", 1), (deed.Source.FileName, deed.Source.PageNumber));
        Assert.Equal([1, 2], deed.Pages);
        var dropped = result.SkippedPages.Single(p => p.Reason == "DuplicateDeed");
        Assert.Equal(("f1.pdf", 1), (dropped.FileName, dropped.PageNumber)); // reported, not silently dropped
    }

    [Fact]
    public async Task Of_two_scans_the_one_with_a_paired_back_is_kept_even_when_it_comes_second()
    {
        ProvinceNotInTheMaster();
        var result = await SettleOf(DeedFrontPage(0, 1, "731942", "12", "34", "จังหวัดตัวอย่าง"), DeedFrontPage(1, 1, "731942", "12", "34", "จังหวัดตัวอย่าง"), DeedBackPage(1, 2, "468205"));
        // (the back's header differs, so it is not matched by number: it is paired with the front it follows)
        var deed = Assert.Single(result.Deeds);
        Assert.Equal(("f1.pdf", 1), (deed.Source.FileName, deed.Source.PageNumber)); // the scan with the back
        Assert.Equal([1, 2], deed.Pages);
        Assert.Equal(("f0.pdf", 1), result.SkippedPages.Where(p => p.Reason == "DuplicateDeed").Select(p => (p.FileName, p.PageNumber)).Single());
    }

    [Theory]
    [InlineData("12", "35", "จังหวัดตัวอย่าง")] // another page of the same book
    [InlineData("13", "34", "จังหวัดตัวอย่าง")] // another book
    [InlineData("12", "34", "จังหวัดอื่น")] // the same numbers in another province: a different deed
    [InlineData("12", "34", null)] // province not read: nothing proves it is the same deed
    [InlineData(null, null, "จังหวัดตัวอย่าง")] // book and page not read
    public async Task Fronts_with_the_same_title_number_but_anything_else_different_or_unread_are_both_kept(string? book, string? page, string? province)
    {
        ProvinceNotInTheMaster();
        var result = await SettleOf(DeedFrontPage(0, 1, "731942", "12", "34", "จังหวัดตัวอย่าง"), DeedFrontPage(0, 2, "731942", book, page, province));
        Assert.Equal(2, result.Deeds.Count);
        Assert.DoesNotContain(result.SkippedPages, p => p.Reason == "DuplicateDeed");
    }

    [Fact]
    public async Task A_validation_error_inside_the_gate_still_releases_the_slot()
    {
        var gate = new OcrGate(1, TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAsync<BadRequestException>(() => Handler(gate).Handle(new OcrPreviewQuery([]), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BadRequestException>(() => Handler(gate).Handle(new OcrPreviewQuery([File("x.txt", [1, 2, 3])]), TestContext.Current.CancellationToken));
        await gate.EnterAsync(TestContext.Current.CancellationToken); // not held by either failed request
        gate.Release();
    }

    [Fact]
    public async Task Validation_waits_for_its_turn_so_a_busy_gate_is_reported_before_a_bad_file()
    {
        var gate = new OcrGate(1, TimeSpan.FromMilliseconds(50));
        await gate.EnterAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<OcrBusyException>(() => Handler(gate).Handle(new OcrPreviewQuery([File("x.txt", [1, 2, 3])]), TestContext.Current.CancellationToken));
        gate.Release();
    }

    [Fact]
    public async Task A_back_that_is_not_paired_belongs_to_no_deed()
    {
        var result = await SettleOf(DeedFrontPage(0, 1, "731942"), DeedBackPage(1, 1, "468205"));
        Assert.Equal([1], Assert.Single(result.Deeds).Pages);
        Assert.Equal("DeedBack", Assert.Single(result.SkippedPages).Reason);
    }

    [Fact]
    public void A_land_deed_row_carries_no_kind()
    {
        var deed = new OcrDeedDto(new OcrDeedSourceDto("f", 1), new Dictionary<string, OcrFieldDto>(), new OcrTitleAddressDto(null, null, null, null, null, null, null, "NotFound"));
        Assert.DoesNotContain("Kind", System.Text.Json.JsonSerializer.Serialize(deed));
    }

    [Fact]
    public async Task No_names_means_no_lookup_at_all()
    {
        var address = await Handler().ResolveAddressAsync(DeedWithNames(null, null, null), TestContext.Current.CancellationToken);
        Assert.Equal("NotFound", address.Status);
        await _addresses.DidNotReceiveWithAnyArgs().ResolveTitleAsync(default, default, default, TestContext.Current.CancellationToken);
    }
}
