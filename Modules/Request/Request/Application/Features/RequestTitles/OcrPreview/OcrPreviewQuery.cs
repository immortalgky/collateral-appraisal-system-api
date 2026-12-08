using System.Diagnostics;
using Parameter.Contracts.Parameters;
using Request.Infrastructure.Ocr;

namespace Request.Application.Features.RequestTitles.OcrPreview;

/// <param name="Open">Opens the upload's content. Called once to inspect the file (its buffer is not kept) and again, after the request has its turn at the OCR engine, to read it. While a request waits for its turn only ASP.NET's own form buffer holds the bytes.</param>
public record OcrUploadFile(string FileName, Func<Stream> Open);

/// <summary>
/// Reads title deeds from uploaded images / PDFs and returns a preview. A query, not a command: nothing is
/// saved. The browser shows what was read next to a crop of where it was read, the user corrects it, and
/// the rows join the request's title list exactly like the Excel import's rows do.
/// </summary>
public record OcrPreviewQuery(IReadOnlyList<OcrUploadFile> Files) : IQuery<OcrPreviewResponse>;

public static class OcrPreviewLimits
{
    public const int MaxFiles = 10;
    public const long MaxFileBytes = 100L * 1024 * 1024;

    /// <summary>
    /// The whole upload. Production IIS must allow at least 102 MB (maxAllowedContentLength 106954752) for this route:
    /// the multipart envelope comes on top of this figure.
    /// </summary>
    public const long MaxTotalBytes = 100L * 1024 * 1024;
    public const int MaxPages = 50;
}

/// <param name="FileIndex">Position of the file in the request, so adjacency is only ever within one file.</param>
internal sealed record PageEntry(int FileIndex, string FileName, int PageNumber, PageReading Reading);

internal class OcrPreviewQueryHandler(
    OcrEngine engine,
    OcrGate gate,
    IAddressLookupService addressLookup,
    ILogger<OcrPreviewQueryHandler> logger) : IQueryHandler<OcrPreviewQuery, OcrPreviewResponse>
{
    internal DeedPageReader Reader { get; init; } = new(engine);

    public async Task<OcrPreviewResponse> Handle(OcrPreviewQuery query, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();

        // Everything that reads the uploaded bytes (the validation pass, the copy, rendering, OCR) runs inside the gate, so
        // a queued request holds nothing but ASP.NET's own form buffer. A validation error is thrown from inside the try
        // and still releases the slot.
        // ponytail: runs on the request thread, one page after another, behind a gate that lets a few requests
        // run at once (Ocr:MaxConcurrent). Next step for unlimited pages: Hangfire / a background job.
        var entries = new List<PageEntry>();
        var fileCount = 0;
        await gate.EnterAsync(cancellationToken);
        try
        {
            var inspected = Inspect(query.Files);
            fileCount = inspected.Count;

            // Pass 1: read every page of every file. A deed's number can need its back page, which may be in
            // another file, so nothing is settled until all pages have been read.
            var contents = inspected.Select(i => ReadAll(i.File)).ToList();
            for (var f = 0; f < inspected.Count; f++)
            {
                var (file, kind, pages) = inspected[f];
                for (var i = 0; i < pages; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var image = OcrUploadReader.ReadPage(contents[f], kind, i, file.FileName);
                    entries.Add(new PageEntry(f, file.FileName, i + 1, Reader.Read(image, cancellationToken)));
                }
            }
        }
        finally
        {
            gate.Release();
        }

        return await Settle(entries, fileCount, clock, cancellationToken);
    }

    // Pass 2: pair backs with fronts, settle the deed numbers, build the answer in page order.
    internal async Task<OcrPreviewResponse> Settle(IReadOnlyList<PageEntry> entries, int fileCount, Stopwatch clock, CancellationToken cancellationToken)
    {
        var pairs = FrontBackPairing.Pair(entries);
        var usedBacks = pairs.Values.ToHashSet();
        var cards = new List<(OcrDeedDto Deed, (string, string, string, string)? Key, bool HasBack)>();
        var skipped = new List<OcrSkippedPageDto>();

        for (var e = 0; e < entries.Count; e++)
        {
            var entry = entries[e];
            var reading = entry.Reading;
            switch (reading.Kind)
            {
                case null:
                    skipped.Add(new(entry.FileName, entry.PageNumber, "Unreadable"));
                    continue;
                case PageKind.DeedBack:
                    skipped.Add(new(entry.FileName, entry.PageNumber, usedBacks.Contains(e) ? "DeedBackUsed" : "DeedBack"));
                    continue;
                case PageKind.CondoBack:
                    skipped.Add(new(entry.FileName, entry.PageNumber, "CondoBack"));
                    continue;
                case PageKind.CondoFront:
                    // every condo field comes from the page itself: no margin, box or back page to settle it with
                    cards.Add((new OcrDeedDto(new OcrDeedSourceDto(entry.FileName, entry.PageNumber), reading.Fields!,
                        await ResolveAddressAsync(reading.Deed!, cancellationToken), "Condo", CondoPages(entries, e)), null, false));
                    continue;
                case PageKind.NotADeed:
                    skipped.Add(new(entry.FileName, entry.PageNumber, "NotADeed"));
                    continue;
            }

            var evidence = reading.Evidence!;
            var back = pairs.TryGetValue(e, out var backIndex) ? entries[backIndex].Reading.BackHeader : null;
            var titleNumber = TitleNumberResolver.Resolve(evidence.Margin, evidence.MarginConflict, evidence.Box, back, evidence.MarginOthers);
            var fields = reading.Fields!.ToDictionary(kv => kv.Key, kv => kv.Value);
            fields["titleNumber"] = titleNumber;
            fields = TitleNumberResolver.DistrustNumbersIfNoDeedNumber(fields);

            var address = await ResolveAddressAsync(reading.Deed!, cancellationToken);
            var deed = new OcrDeedDto(new OcrDeedSourceDto(entry.FileName, entry.PageNumber), fields, address, Pages: DeedPages(entries, e, pairs));

            // Only a card with its title number, book, page AND province all read can be a duplicate of another: anything
            // less could be a different deed.
            (string, string, string, string)? key = titleNumber.Value is { } t && fields.GetValueOrDefault("bookNumber")?.Value is { } bk
                && fields.GetValueOrDefault("pageNumber")?.Value is { } pg && address.ProvinceName is { Length: > 0 } province
                ? (t, bk, pg, province)
                : null;
            cards.Add((deed, key, pairs.ContainsKey(e)));
        }

        // The same deed scanned twice is one row. Of the scans, the one with a paired back is kept (so the card keeps the
        // back header reading and the back pages), else the first. A dropped scan is still reported, so nothing vanishes
        // without a card or a skippedPages entry.
        var winners = cards.Where(c => c.Key is not null).GroupBy(c => c.Key!.Value)
            .ToDictionary(g => g.Key, g => g.FirstOrDefault(c => c.HasBack).Deed ?? g.First().Deed);
        var deeds = new List<OcrDeedDto>();
        foreach (var (deed, key, _) in cards)
        {
            if (key is { } k && !ReferenceEquals(winners[k], deed))
                skipped.Add(new(deed.Source.FileName, deed.Source.PageNumber, "DuplicateDeed"));
            else deeds.Add(deed);
        }

        // Counts and timing only: what was read is customer data and stays out of the logs.
        logger.LogInformation("Deed OCR preview: {Files} file(s), {Pages} page(s), {Deeds} deed(s), {Skipped} skipped, {Ms} ms",
            fileCount, entries.Count, deeds.Count, skipped.Count, clock.ElapsedMilliseconds);
        return new OcrPreviewResponse(deeds, skipped);
    }

    // A deed front, every deed-back page that directly follows it in the same file (up to the next front, a page of any
    // other kind, or a back that is paired with another deed), then its paired back if that lies elsewhere. Used only to
    // say which pages to attach; pairing and the deed number are not affected.
    private static List<int> DeedPages(IReadOnlyList<PageEntry> entries, int front, Dictionary<int, int> pairs)
    {
        var pages = new List<int> { entries[front].PageNumber };
        for (var b = front + 1; b < entries.Count && entries[b].Reading.Kind == PageKind.DeedBack
                                && entries[b].FileIndex == entries[front].FileIndex && entries[b].PageNumber == pages[^1] + 1
                                && !pairs.Any(kv => kv.Value == b && kv.Key != front); b++)
            pages.Add(entries[b].PageNumber);

        // (a paired back in another file has no page number in this one: it cannot be attached with it)
        if (pairs.TryGetValue(front, out var paired) && entries[paired].FileIndex == entries[front].FileIndex && !pages.Contains(entries[paired].PageNumber)) pages.Add(entries[paired].PageNumber);
        return pages;
    }

    // A condo front and the CondoBack pages that directly follow it in the same file.
    private static List<int> CondoPages(IReadOnlyList<PageEntry> entries, int front)
    {
        var pages = new List<int> { entries[front].PageNumber };
        for (var b = front + 1; b < entries.Count && entries[b].Reading.Kind == PageKind.CondoBack
                                && entries[b].FileIndex == entries[front].FileIndex && entries[b].PageNumber == pages[^1] + 1; b++)
            pages.Add(entries[b].PageNumber);
        return pages;
    }

    // Type from magic bytes, PDF page count from the PDF itself, then the caps: the whole upload is
    // refused before any page is rendered or read.
    private static List<(OcrUploadFile File, UploadKind Kind, int Pages)> Inspect(IReadOnlyList<OcrUploadFile> files)
    {
        if (files.Count == 0) throw new BadRequestException("Upload at least one JPG, PNG or PDF file.");
        if (files.Count > OcrPreviewLimits.MaxFiles)
            throw new BadRequestException($"At most {OcrPreviewLimits.MaxFiles} files can be read at once.");

        var result = new List<(OcrUploadFile, UploadKind, int)>();
        var totalPages = 0;
        long totalBytes = 0;
        foreach (var file in files)
        {
            var content = ReadAll(file);
            totalBytes += content.Length;
            if (totalBytes > OcrPreviewLimits.MaxTotalBytes)
                throw new BadRequestException($"The files add up to more than {OcrPreviewLimits.MaxTotalBytes / (1024 * 1024)} MB.");
            var kind = OcrUploadReader.Sniff(content.AsSpan(0, Math.Min(content.Length, 16)))
                       ?? throw new BadRequestException($"'{file.FileName}' is not a PDF, PNG or JPEG file.");
            var pages = OcrUploadReader.CountPages(content, kind, file.FileName);
            if (pages == 0) throw new BadRequestException($"'{file.FileName}' has no pages.");

            totalPages += pages;
            if (totalPages > OcrPreviewLimits.MaxPages)
                throw new BadRequestException($"At most {OcrPreviewLimits.MaxPages} pages can be read at once.");
            result.Add((file, kind, pages));
        }

        return result;
    }

    // Bounded read: the declared length is not trusted.
    private static byte[] ReadAll(OcrUploadFile file)
    {
        using var stream = file.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            buffer.Write(chunk, 0, n);
            if (buffer.Length > OcrPreviewLimits.MaxFileBytes)
                throw new BadRequestException($"'{file.FileName}' is larger than {OcrPreviewLimits.MaxFileBytes / (1024 * 1024)} MB.");
        }

        return buffer.ToArray();
    }

    internal async Task<OcrTitleAddressDto> ResolveAddressAsync(ParsedDeed deed, CancellationToken cancellationToken)
    {
        var raw = new OcrTitleAddressDto(null, null, null, null, deed.SubDistrictName, deed.DistrictName, deed.ProvinceName, "NotFound");
        if (deed.SubDistrictName is null && deed.DistrictName is null && deed.ProvinceName is null) return raw;

        // The same lookup the Excel import uses; names that do not match the master exactly are not guessed at.
        var resolution = await addressLookup.ResolveTitleAsync(deed.ProvinceName, deed.DistrictName, deed.SubDistrictName, cancellationToken);
        return resolution.Status switch
        {
            AddressResolutionStatus.Ok when resolution.Matched is { } m => new OcrTitleAddressDto(
                m.SubDistrictCode, m.DistrictCode, m.ProvinceCode, m.Postcode, m.SubDistrictName, m.DistrictName, m.ProvinceName, "Resolved"),
            AddressResolutionStatus.Ambiguous => raw with { Status = "Ambiguous", Candidates = CandidatesOf(resolution) },
            _ => raw with { Candidates = CandidatesOf(resolution) },
        };
    }

    // Title master only, as the lookup above; null when it offered none.
    private static IReadOnlyList<OcrAddressCandidateDto>? CandidatesOf(AddressResolution resolution) =>
        resolution.Candidates is { Count: > 0 } c
            ? [.. c.Select(m => new OcrAddressCandidateDto(m.SubDistrictCode, m.DistrictCode, m.ProvinceCode, m.Postcode, m.SubDistrictName, m.DistrictName, m.ProvinceName))]
            : null;
}
