using System.Numerics;
using Request.Infrastructure.Ocr;

namespace Request.Application.Features.RequestTitles.OcrPreview;

/// <summary>The readings of a deed front's own number. They are settled later, together with the back page's header.</summary>
internal sealed record TitleNumberEvidence(NumberEvidence? Margin, bool MarginConflict, NumberEvidence? Box, IReadOnlyList<NumberEvidence>? MarginOthers = null);

/// <summary>
/// What one page turned out to be. For a deed front: the parsed fields (titleNumber still empty) and the
/// number readings. For a back: the deed number in its header, if one was read.
/// </summary>
internal sealed record PageReading(
    PageKind? Kind,
    ParsedDeed? Deed,
    IReadOnlyDictionary<string, OcrFieldDto>? Fields,
    TitleNumberEvidence? Evidence = null,
    NumberEvidence? BackHeader = null)
{
    /// <summary>Quarter turn applied to find the deed keywords (0, 1 or -1), and the engine's own 180-degree turn. For diagnostics.</summary>
    public int Turn { get; init; }

    public int EngineRotation { get; init; }

    /// <summary>Null kind = the page had no readable text at all.</summary>
    public static readonly PageReading Unreadable = new(null, null, null);
}

/// <summary>
/// One page image in, a classified page out: OCR, classify, parse, then the two independent readings of the
/// deed number and an image crop per field. No database access (addresses are resolved by the caller)
/// and nothing is written or logged: the text it handles is customer PII.
/// </summary>
internal sealed class DeedPageReader(OcrEngine engine)
{
    // Right-margin strip widths to try, as the share of the page width where the strip starts.
    private static readonly double[] MarginStarts = [0.88, 0.82, 0.92, 0.85, 0.95];

    /// <summary>Do not read the margin number (to see how a deed without one reads). Not used in production.</summary>
    internal bool SkipMargin { get; init; }

    public PageReading Read(Raster pageImage, CancellationToken cancellationToken = default)
    {
        var (page, kind, turned) = Orient(turn => engine.ReadPage(turn == 0 ? pageImage : pageImage.Rot90(turn), cancellationToken: cancellationToken));
        if (page.Lines.Count + page.Dropped.Count == 0) return PageReading.Unreadable;
        if (kind == PageKind.DeedBack)
        {
            var header = DeedParser.ParseBackNumber(page.Lines);
            return new PageReading(kind, null, null, null,
                header is null ? null : new NumberEvidence(header.Value.Digits, CropOf(page.Image, header.Value.Lines, [])))
            { Turn = turned, EngineRotation = page.Rotation };
        }

        if (kind == PageKind.CondoFront)
        {
            var condo = DeedParser.ParseCondo(page.Lines, page.Image.Width, page.Dropped);
            var condoCrops = new Dictionary<string, string>();
            var condoFields = condo.Fields.ToDictionary(kv => kv.Key,
                kv => new OcrFieldDto(kv.Value.Value, kv.Value.Status, kv.Value.Source is null ? null : CropOf(page.Image, kv.Value.Source, condoCrops)));
            return new PageReading(kind, condo, condoFields) { Turn = turned, EngineRotation = page.Rotation };
        }

        if (kind != PageKind.DeedFront) return new PageReading(kind, null, null) { Turn = turned, EngineRotation = page.Rotation };

        var deed = CountRawangStrokes(DeedParser.Parse(page.Lines, page.Image.Width, page.Dropped), page.Image, cancellationToken);
        var crops = new Dictionary<string, string>();

        OcrFieldDto Dto(ParsedField f) => new(f.Value, f.Status, f.Source is null ? null : CropOf(page.Image, f.Source, crops));
        var fields = deed.Fields.ToDictionary(kv => kv.Key, kv => Dto(kv.Value));

        // Independent readings of the deed number: the vertical number printed in the right margin and the
        // "เลขที่" box at the top right. The back page's header is added by the caller once pages are paired.
        var (margin, marginConflict, marginOthers) = SkipMargin ? ((NumberEvidence?)null, false, (IReadOnlyList<NumberEvidence>)[]) : ReadMargin(page.Image, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var box = deed.BookLine is null ? null : ReadBox(page, deed.BookLine);
        fields["titleNumber"] = new OcrFieldDto(null, OcrFieldStatus.NotFound, null);

        return new PageReading(PageKind.DeedFront, deed, fields, new TitleNumberEvidence(margin, marginConflict, box, marginOthers))
        { Turn = turned, EngineRotation = page.Rotation };
    }

    // The recogniser cannot spell the quadrant III (see QuadrantStrokes), so the rawang line is read once more on its own
    // (a few milliseconds) to get the characters' positions, and the bars of the quadrant are counted from the image.
    // Only a rawang value that sits on one line is checked; anything else keeps the text as read.
    private ParsedDeed CountRawangStrokes(ParsedDeed deed, Raster image, CancellationToken cancellationToken)
    {
        if (!deed.Fields.TryGetValue("rawang", out var field) || field.Value is null || field.Source is null) return deed;
        var valueLines = field.Source.Where(l => l.Text.Count(ThaiDigits.IsDigit) >= 8).ToList();
        if (valueLines.Count != 1) return deed;

        cancellationToken.ThrowIfCancellationRequested();
        var (_, spans, line) = engine.ReadLineSpans(image, valueLines[0].Box);
        var counted = DeedParser.ApplyQuadrantStrokes(field, QuadrantStrokes.Count(spans, line));
        return ReferenceEquals(counted, field) ? deed : deed with { Fields = new Dictionary<string, ParsedField>(deed.Fields) { ["rawang"] = counted } };
    }

    /// <summary>
    /// Reads the page upright. The engine already turns a page 180 degrees when it reads badly, but it cannot
    /// tell a scan lying on its side (90 or 270 degrees) from one with a lot of vertical text. So when the
    /// page as given is not a deed, it is read again turned a quarter each way and the orientation in which
    /// the deed keywords are found is used. A page whose orientation is not confirmed by those keywords is
    /// never parsed, so no value (and no deed number) is ever taken from a page that may be sideways.
    /// </summary>
    internal static (OcrPage Page, PageKind Kind, int Turn) Orient(Func<int, OcrPage> readTurned)
    {
        var page = readTurned(0);
        var kind = DeedParser.Classify(page.Lines.Concat(page.Dropped));
        if (kind != PageKind.NotADeed || page.Lines.Count + page.Dropped.Count == 0) return (page, kind, 0);

        foreach (var turn in new[] { 1, -1 })
        {
            var turned = readTurned(turn);
            var turnedKind = DeedParser.Classify(turned.Lines.Concat(turned.Dropped));
            if (turnedKind != PageKind.NotADeed) return (turned, turnedKind, turn);
        }

        return (page, PageKind.NotADeed, 0);
    }

        // The number runs vertically down the lower right edge (the strip starts below the sidebar, which carries
    // the PARENT deed's number). Rotate that strip upright and read it, widening it
    // step by step (auto-orientation is off: the rotation is known). One strip is sometimes a digit short,
    // so the reading is a vote: the first value two strips agree on. If every strip read something
    // different there is no winner and the first one is returned as a conflict.
    private (NumberEvidence? Reading, bool Conflict, IReadOnlyList<NumberEvidence> Others) ReadMargin(Raster page, CancellationToken cancellationToken)
    {
        var readings = new List<NumberEvidence>();
        foreach (var start in MarginStarts)
        {
            var strip = page.Crop((int)(start * page.Width), (int)(0.4 * page.Height), page.Width, page.Height).Rot90(1);
            cancellationToken.ThrowIfCancellationRequested();
            var read = engine.ReadPage(strip, orientation: false, cancellationToken: cancellationToken);
            foreach (var line in read.Lines)
                if (DeedParser.ExtractTitleNumber(line.Text) is { } digits)
                {
                    readings.Add(new NumberEvidence(digits, CropOf(read.Image, [line], [])));
                    break;
                }

            if (readings.GroupBy(r => r.Digits).Any(g => g.Count() >= 2)) break;
        }

        if (readings.Count == 0) return (null, false, []);
        var top = readings.GroupBy(r => r.Digits).OrderByDescending(g => g.Count()).ThenBy(g => readings.IndexOf(g.First())).ToList();
        var conflict = top.Count > 1 && top[1].Count() == top[0].Count();
        return (top[0].First(), conflict, [.. top.Skip(1).Select(g => g.First())]); // every other distinct strip reading is a candidate
    }

    /// <summary>
    /// The line above "เล่ม" that holds the box, and what to read from it. <c>Above</c> is that line, <c>Candidate</c>
    /// the line the number is read from (the number line right of a lone label, else the same line), <c>Text</c> the
    /// text to read the number from, <c>LabelRight</c> the label's right edge when the label stands alone.
    /// </summary>
    internal static (OcrLine Above, OcrLine Candidate, string Text, bool Labelled, float? LabelRight)? PickBoxLine(
        IReadOnlyList<OcrLine> all, OcrLine bookLine, float pageWidth)
    {
        var (bx0, bx1, by0, _) = Bounds(bookLine.Box);
        var lineHeight = (bookLine.Box[0] - bookLine.Box[3]).Length();
        var above = all
            .Where(l => l != bookLine)
            .Select(l => (Line: l, B: Bounds(l.Box)))
            .Where(t => t.B.Y1 <= by0 + lineHeight * 0.3 && by0 - t.B.Y1 <= 3 * lineHeight
                        && Math.Min(t.B.X1, bx1) - Math.Max(t.B.X0, bx0) > 0.3 * Math.Min(t.B.X1 - t.B.X0, bx1 - bx0))
            .OrderByDescending(t => t.B.Y1)
            .Select(t => t.Line)
            .FirstOrDefault();
        if (above is null) return null;

        if (DeedParser.FindBoxLabel(above.Text) is not { } label) return (above, above, above.Text, false, null);

        var own = above.Text[label.End..];
        if (own.Any(ThaiDigits.IsDigit)) return (above, above, own, true, null);

        // the label stands alone: the number is the line to its right on the same row, never the parent deed's sidebar
        var (_, lx1, ly0, ly1) = Bounds(above.Box);
        var next = all.Where(l => l != above && l != bookLine && l.Text.Any(ThaiDigits.IsDigit))
            .Select(l => (Line: l, B: Bounds(l.Box)))
            .Where(t => t.B.X0 >= lx1 - 0.5 * lineHeight && t.B.X0 < DeedParser.SidebarX * pageWidth
                        && Math.Min(t.B.Y1, ly1) - Math.Max(t.B.Y0, ly0) > 0.5 * Math.Min(t.B.Y1 - t.B.Y0, ly1 - ly0))
            .OrderBy(t => t.B.X0)
            .Select(t => t.Line)
            .FirstOrDefault();
        return (above, next ?? above, next?.Text ?? "", true, lx1);
    }

    // The deed number box is the line directly above "เล่ม ... หน้า ..." in the right-hand column. It is hatched
    // and often reads as garbage, so any line there counts, even a low-confidence one. The line above "เล่ม" is
    // either the whole box ("ฟิที 22700") or just the printed label "เลขที่", with the number a separate line to
    // its right on the same row: then the number line is the candidate, never the label. Three readings of it:
    //   1. the text of that line as the full-page pass read it (often exact where the zoomed crop is not);
    //   2. a loose crop, enlarged, read as one line: around the line, or when only the label was found, from the
    //      label's right edge across the number area;
    //   3. the same crop thresholded with Otsu, which drops the hatching's faint ink.
    // The box number is the one most variants read (two of three; if all differ, the first in this order).
    private NumberEvidence? ReadBox(OcrPage page, OcrLine bookLine)
    {
        if (PickBoxLine(page.Lines.Concat(page.Dropped).ToList(), bookLine, page.Image.Width) is not var (above, candidate, candidateText, labelled, labelRight))
            return null;

        var (x0, x1, y0, y1) = Bounds(candidate.Box);
        var w = x1 - x0;
        var h = y1 - y0;
        int left = (int)(x0 - 0.10 * w), right = (int)Math.Ceiling(x1 + 0.15 * w);
        if (labelRight is { } edge)
        {
            // from the label's right edge; with no number line seen, as far right as the label is wide, three times
            left = (int)edge;
            right = candidate == above ? (int)Math.Ceiling(edge + 3 * (x1 - x0)) : right;
            var (_, _, ly0, ly1) = Bounds(above.Box);
            y0 = Math.Min(y0, ly0);
            y1 = Math.Max(y1, ly1);
            h = y1 - y0;
        }

        var region = page.Image.Crop(left, (int)(y0 - 0.40 * h), Math.Min(right, page.Image.Width), (int)Math.Ceiling(y1 + 0.40 * h));
        var big = region.Resize(region.Width * 2, region.Height * 2);

        // Always the label-anchored extraction: a short or garbled box reading is kept (the resolver lists it as a
        // candidate that cannot outvote a 5-7 digit reading) rather than thrown away.
        string? Extract(string text) => DeedParser.ExtractBoxNumber(text, labelled);
        var digits = TitleNumberResolver.Majority([
            Extract(candidateText),
            Extract(engine.RecognizeLine(big).Text),
            Extract(engine.RecognizeLine(big.Otsu()).Text),
        ]);
        return digits is null ? null : new NumberEvidence(digits, region.ToJpegDataUrl(0, 0, region.Width, region.Height));
    }

    private static (float X0, float X1, float Y0, float Y1) Bounds(Vector2[] box) =>
        (box.Min(p => p.X), box.Max(p => p.X), box.Min(p => p.Y), box.Max(p => p.Y));

    // The crop is the union of the source lines' boxes with a little air around it, taken from the page image
    // the lines were read from. Fields read from the same lines share one crop.
    private static string CropOf(Raster image, IReadOnlyList<OcrLine> source, Dictionary<string, string> cache)
    {
        var boxes = source.Select(l => Bounds(l.Box)).ToList();
        float x0 = boxes.Min(b => b.X0), x1 = boxes.Max(b => b.X1), y0 = boxes.Min(b => b.Y0), y1 = boxes.Max(b => b.Y1);
        var h = boxes.Max(b => b.Y1 - b.Y0);
        var key = $"{x0:F0},{y0:F0},{x1:F0},{y1:F0}";
        if (cache.TryGetValue(key, out var cached)) return cached;
        return cache[key] = image.ToJpegDataUrl(
            (int)(x0 - 0.25 * h), (int)(y0 - 0.3 * h), (int)Math.Ceiling(x1 + 0.25 * h), (int)Math.Ceiling(y1 + 0.3 * h));
    }
}
