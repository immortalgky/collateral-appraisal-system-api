using System.Text.RegularExpressions;
using Request.Infrastructure.Ocr;

namespace Request.Application.Features.RequestTitles.OcrPreview;

public static class OcrFieldStatus
{
    public const string Read = "Read";
    public const string CrossChecked = "CrossChecked";
    public const string Uncertain = "Uncertain";
    public const string NotFound = "NotFound";
}

internal enum PageKind
{
    DeedFront,
    DeedBack,
    CondoFront,
    CondoBack,
    NotADeed
}

/// <param name="Source">The OCR lines the value was read from (label and value can be separate lines), so the caller can cut an image crop of that spot.</param>
internal sealed record ParsedField(string? Value, string Status, IReadOnlyList<OcrLine>? Source = null)
{
    public static readonly ParsedField NotFound = new(null, OcrFieldStatus.NotFound);
}

/// <summary>Everything read off one deed front except the title number, which needs more than this page's text.</summary>
internal sealed record ParsedDeed(
    IReadOnlyDictionary<string, ParsedField> Fields,
    string? SubDistrictName,
    string? DistrictName,
    string? ProvinceName,
    OcrLine? BookLine);

/// <summary>
/// Reads the printed fields of a น.ส.4 จ. (title deed) front from recognised OCR lines.
///
/// Every value is found by anchoring on its printed label, matched fuzzily because OCR garbles labels,
/// and then read verbatim. A value that cannot be read is left null: nothing is guessed, no digit is
/// ever fuzzy-matched. Thai digits become Arabic. Pure text in, text out; never logs what it reads.
/// </summary>
internal static partial class DeedParser
{
    // Sonar S6444: every static Regex call below passes this timeout.
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Lines starting this far right (share of page width) are the sidebar for the PARENT deed ("แยกจากโฉนด": its
    /// เล่ม/หน้า/หน้าสำรวจ), not this deed. The sidebar starts at 84-87 % on the scans seen; the real right-hand
    /// column (เล่ม, อำเภอ, จังหวัด, the deed number box) starts near 66 %. 80 % sits between them with room for a
    /// slightly shifted scan.
    /// </summary>
    internal const double SidebarX = 0.80;

    // ── Labels (matched on their skeleton, see FuzzyText) ─────────────────────
    private const string Statement = "เป็นหนังสือสำคัญแสดงกรรมสิทธิ์";
    private const string AuthorityClause = "ออกโดยอาศัยอำนาจตามประมวลกฎหมายที่ดิน";
    private const string Rawang = "ระวาง";
    private const string LandParcel = "เลขที่ดิน";
    private const string Survey = "หน้าสำรวจ";
    private const string Book = "เล่ม";
    private const string PageWord = "หน้า";
    private const string ToOwner = "ให้แก่";
    private const string Nationality = "สัญชาติ";
    private const string LivesAt = "อยู่บ้านเลขที่";
    private const string BackTitle = "สารบัญจดทะเบียน";
    private const string SubDistrictLabel = "ตำบล";
    private const string DistrictLabel = "อำเภอ";
    private const string ProvinceLabel = "จังหวัด";

    public const string TitleType = "DEED";

    // ── Page classification ───────────────────────────────────────────────────

    /// <summary>
    /// A front carries the sentence only a deed front has ("เป็นหนังสือสำคัญแสดงกรรมสิทธิ์" or "ออกโดยอาศัย
    /// อำนาจตามประมวลกฎหมายที่ดิน") AND its map-sheet / parcel labels at the start of their lines. The heading
    /// "โฉนดที่ดิน" alone proves nothing: contracts and the back page repeat it. A back carries
    /// "สารบัญจดทะเบียน". Anything else is not a deed. Pass every line, including the low-confidence ones: a
    /// faint sentence still counts as evidence.
    /// </summary>
    internal static PageKind Classify(IEnumerable<OcrLine> lines)
    {
        // Only lines that run horizontally count. A page lying on its side is still read (the engine reads tall
        // boxes turned), but its keywords come from tall boxes, which says the page is not upright yet.
        var texts = lines.Where(l => (l.Box[0] - l.Box[1]).Length() >= (l.Box[0] - l.Box[3]).Length()).Select(l => l.Text).ToList();

        bool Any(Func<string, bool> p) => texts.Any(p);
        var sentence = Any(t => FuzzyText.Find(t, Statement, 5) is not null)
                       || Any(t => FuzzyText.Find(t, AuthorityClause, 8) is not null);
        var rawang = Any(t => FuzzyText.Find(t, Rawang, 1, 1) is not null);
        var parcel = Any(t => FuzzyText.Find(t, LandParcel, 2, 1) is not null);
        var survey = Any(t => FuzzyText.Find(t, Survey, 2, 1) is not null);

        // A condo title has its own sentence and labels; a page that looks like both kinds is neither,
        // so it is never parsed as the wrong one.
        var deedFront = sentence && (rawang || (parcel && survey));
        var condoFront = IsCondoFront(texts);
        if (deedFront) return condoFront ? PageKind.NotADeed : PageKind.DeedFront;
        if (condoFront) return PageKind.CondoFront;
        if (Any(t => FuzzyText.Find(t, BackTitle, 3) is not null))
            return Any(t => FuzzyText.Find(t, CondoWord, 0) is not null) ? PageKind.CondoBack : PageKind.DeedBack;
        return PageKind.NotADeed;
    }

    // ── Fields ────────────────────────────────────────────────────────────────

    // Reading order puts the lines of one visual row together. A label and its value are often separate
    // lines on that row ("ระวาง" ... "7421 1 3366-2"), so a value is read from the rest of the label's line
    // and, if that holds no value yet, from the next line(s) of the same row.
    private static List<List<OcrLine>> Rows(IEnumerable<OcrLine> lines) =>
        lines.GroupBy(l => l.Row).OrderBy(g => g.Key).Select(g => g.OrderBy(l => l.Box.Min(p => p.X)).ToList()).ToList();

    // A low-confidence line may carry the LABEL (the faint "เลขที่ดิน" next to a clearly read "127"), but a value
    // is only ever taken from a line that passed the confidence filter.
    // stopAt: the value ends at the first line it is true for (the next label, another field's value, the column's edge).
    private static (string Tail, List<OcrLine> Parts) AfterLabel(List<OcrLine> row, int k, int labelEnd, Func<string, bool> hasValue, Func<OcrLine, bool>? stopAt = null, bool allowInvalidThai = false)
    {
        // allowInvalidThai: the engine drops a line whose Thai letters are garbled even when its digits are sure
        // (confidence 0.8-0.9), and a garbled label shares its line with the value: "เลจทีิ่น ๑๒๗".
        var tail = row[k].DropReason is null || (allowInvalidThai && row[k].DropReason == "invalid_thai") ? row[k].Text[labelEnd..] : "";
        var parts = new List<OcrLine> { row[k] };
        for (var j = k + 1; j < row.Count && parts.Count < 3 && !hasValue(tail); j++)
        {
            if (stopAt?.Invoke(row[j]) == true) break;
            if (row[j].DropReason is not null) continue;
            tail += " " + row[j].Text;
            parts.Add(row[j]);
        }

        return (tail, parts);
    }

    private static bool HasDigit(string s) => s.Any(ThaiDigits.IsDigit);

    // The label, searched at the start of every line of every row.
    // A label never swallows digits: "เลขท๒๕" matching เลขที่ดิน would eat the first digits of a deed number.
    private static IEnumerable<(List<OcrLine> Row, int K, LabelHit Hit)> FindLabel(
        List<List<OcrLine>> rows, string label, int maxDist, int maxStart, Func<string, bool>? accept = null)
    {
        foreach (var row in rows)
        for (var k = 0; k < row.Count; k++)
            if (FuzzyText.Find(row[k].Text, label, maxDist, maxStart, matched => !HasDigit(matched) && (accept?.Invoke(matched) ?? true)) is { } hit)
                yield return (row, k, hit);
    }

    /// <param name="lines">Kept lines of the page in reading order.</param>
    /// <param name="pageWidth">Width in pixels of the image the lines' boxes are in.</param>
    /// <param name="faintLines">Lines the confidence filter dropped; they can only serve as a label next to a value read from a kept line.</param>
    internal static ParsedDeed Parse(IReadOnlyList<OcrLine> lines, double pageWidth, IReadOnlyList<OcrLine>? faintLines = null)
    {
        var main = lines.Where(l => l.Box.Min(p => p.X) < SidebarX * pageWidth).ToList();
        var rows = Rows(main);
        var labelRows = Rows(main.Concat((faintLines ?? []).Where(l => l.DropReason == "low_confidence" && l.Box.Min(p => p.X) < SidebarX * pageWidth)));
        var numberRows = Rows(labelRows.SelectMany(r => r).Concat(
            (faintLines ?? []).Where(l => l.DropReason == "invalid_thai" && l.Box.Min(p => p.X) < SidebarX * pageWidth)));
        var fields = new Dictionary<string, ParsedField>
        {
            ["titleType"] = new(TitleType, OcrFieldStatus.Read),
            ["titleNumber"] = ParsedField.NotFound,
        };

        fields["landParcelNumber"] = ReadNumberAfter(numberRows, LandParcel, 2, 1);
        fields["surveyNumber"] = ReadNumberAfter(numberRows, Survey, 2, 1);

        var (book, page, bookLine) = ReadBookAndPage(labelRows, [.. lines, .. faintLines ?? []]);
        fields["bookNumber"] = book;
        fields["pageNumber"] = page;

        var area = ReadArea(main, rows);
        fields["areaRai"] = area.Rai;
        fields["areaNgan"] = area.Ngan;
        fields["areaSquareWa"] = area.SquareWa;

        // Read last: the rawang's value stops at the next label and at any line another field has already taken,
        // the deed-number box included, so it never runs across to a neighbour's number. (The title number's
        // other source, the margin strip, lies past the sidebar cut and is not among these lines.)
        var claimed = fields.Values.Where(f => f.Source is not null).SelectMany(f => f.Source!).ToHashSet();
        if (bookLine is not null && DeedPageReader.PickBoxLine([.. lines, .. faintLines ?? []], bookLine, (float)pageWidth) is { } box)
        {
            claimed.Add(box.Above);
            claimed.Add(box.Candidate);
        }

        fields["rawang"] = ReadRawang(labelRows, claimed);

        // The "ออกโดยอาศัยอำนาจ…" clause is long and unique, so it is the reliable divider between the land
        // block above and the owner block below.
        var authorityRow = main.Where(l => FuzzyText.Find(l.Text, AuthorityClause, 8, 3) is not null)
            .Select(l => l.Row).DefaultIfEmpty(int.MaxValue).Min();

        // A suggestion anyway, so faint lines count too: a company name often comes back below the confidence cut.
        fields["ownerName"] = ReadOwner(labelRows.SelectMany(r => r).ToList(), authorityRow);

        var (sub, district, province) = ReadTitleAddress(rows, authorityRow, bookLine);
        return new ParsedDeed(fields, sub, district, province, bookLine);
    }

    // The first label within the edit budget that is followed by a number: that number is the value.
    private static ParsedField ReadNumberAfter(List<List<OcrLine>> rows, string label, int maxDist, int maxStart)
    {
        foreach (var (row, k, hit) in FindLabel(rows, label, maxDist, maxStart))
        {
            var (tail, parts) = AfterLabel(row, k, hit.End, HasDigit, allowInvalidThai: true);
            if (FuzzyText.DigitsAfter(tail, 0) is { } digits)
                // digits taken from a line the engine flagged as garbled Thai are not sure to be clean: a suggestion
                return new ParsedField(digits, parts.Any(p => p.DropReason == "invalid_thai") ? OcrFieldStatus.Uncertain : OcrFieldStatus.Read, parts);
        }

        return ParsedField.NotFound;
    }

    // 4 digits, the map-sheet quadrant, 4 digits, a dash and the sub-sheet. The quadrant is a ROMAN numeral
    // on the deed and in stored data; OCR reads its strokes as 1, l, | or !, so those count as I.
    [GeneratedRegex(@"^(\d{4})\s*([1Il|!V]{1,4}?)\s*(\d{4})-(\d{1,2})$")]
    private static partial Regex RawangShape();

    // ระวาง "7421 I 3366-2". A value in that shape with a recognisable quadrant (I, II, III or IV) is Read and
    // written with the Roman numeral and single spaces. Anything else that still looks like a sheet reference is
    // returned as it was read, as a suggestion to check.
    private static ParsedField ReadRawang(List<List<OcrLine>> rows, HashSet<OcrLine> claimed)
    {
        bool Stop(OcrLine l) => claimed.Contains(l) || StartsOtherLabel(l.Text);

        // A label match with a tail is not enough: a look-alike row above the real one ("ระหว่าง") must not win. The first hit whose
        // shape gives Read wins; failing that, the tail with the most digits (ties by order), else the first with any text, is the suggestion.
        var candidates = new RawangCandidates();

        // One label hit's tail: the Read field if its shape is a rawang, else null after noting it as a suggestion.
        ParsedField? Evaluate(string tail, List<OcrLine> parts)
        {
            var raw = ThaiDigits.ToArabic(tail);
            var value = Regex.Replace(new string(raw.Select(c => c is '.' or ';' or ':' ? ' ' : c)
                .Where(c => c is (>= '0' and <= '9') or '-' or ',' or ' ' or 'I' or 'l' or '|' or '!' or 'V').ToArray()).Trim(), @"\s+", " ", RegexOptions.None, RegexTimeout);
            value = Regex.Replace(value, @"(?<!\d),|,(?!\d)", " ", RegexOptions.None, RegexTimeout).Trim(); // a comma only stays between two digits ("37,4")
            value = Regex.Replace(value, @"\s+", " ", RegexOptions.None, RegexTimeout);

            // The shape can only upgrade a value to Read. Anything else is the text after the label as it was read (up to the
            // next label or a line another field took), for the user to check; only an empty tail is no value.
            var m = RawangShape().Match(value);
            var quadrant = m.Success ? m.Groups[2].Value.Replace('1', 'I').Replace('l', 'I').Replace('|', 'I').Replace('!', 'I') : "";
            if (quadrant is "I" or "II" or "III" or "IV")
                return new ParsedField($"{m.Groups[1].Value} {quadrant} {m.Groups[3].Value}-{m.Groups[4].Value}", OcrFieldStatus.Read, parts);
            var asRead = Regex.Replace(raw, @"\s+", " ", RegexOptions.None, RegexTimeout).Trim(' ', '.', ':', ';', ',', '_', '|', '-');
            if (asRead.Length == 0) return null;
            candidates.Add(new ParsedField(asRead, OcrFieldStatus.Uncertain, parts));
            return null;
        }

        static bool Enough(string t) => t.Count(ThaiDigits.IsDigit) >= 8;
        var hits = FindLabel(rows, Rawang, 1, 1).ToList();
        var sawDigits = false;
        foreach (var (row, k, hit) in hits)
        {
            var (tail, parts) = AfterLabel(row, k, hit.End, Enough, Stop);
            sawDigits |= HasDigit(tail);
            if (Evaluate(tail, parts) is { } read) return read;
        }

        // Only when no label read any digit on its own row: a value the reading order put on another row (see BesideLabel).
        // Asked after every hit has been read, so a look-alike label can never out-rank the real label's own tail.
        if (!sawDigits)
            foreach (var (row, k, _) in hits)
                if (BesideLabel(rows, row[k], Enough, Stop) is { } beside && Evaluate(beside.Tail, beside.Parts) is { } read)
                    return read;

        return candidates.Best;
    }

    // The rawang tails that were not a full shape: the suggestion is the one with the most digits (ties by order: a words
    // row or a row with few digits ranks below), else the first with any text.
    private sealed class RawangCandidates
    {
        private ParsedField? _suggestion, _anyTail;
        private int _bestDigits;

        public void Add(ParsedField found)
        {
            _anyTail ??= found;
            var digits = found.Value!.Count(char.IsAsciiDigit);
            if (digits <= _bestDigits) return;
            _suggestion = found;
            _bestDigits = digits;
        }

        public ParsedField Best => _suggestion ?? _anyTail ?? ParsedField.NotFound;
    }

    // The value split around its quadrant: the first 4 digits, whatever stands before the 4 digits that precede the dash
    // (the quadrant as read, even glued to the first group as "74211I"), the sheet "3366-13" and the rest as read.
    // Only an ASCII '-' is seen here: ReadRawang's value filter keeps no other dash, and a value that lost its dash that way is left as read.
    [GeneratedRegex(@"^(\d{4})(.*?)(\d{4}-\d{1,2})(.*)$", RegexOptions.None, 1000)]
    private static partial Regex RawangParts();

    /// <summary>
    /// The recogniser cannot spell III (see <see cref="QuadrantStrokes"/>), so the quadrant of a rawang is also counted
    /// from the ink. <paramref name="strokes"/> is that count, or null when it cannot be trusted: then the field is
    /// returned exactly as read, and so is one whose OCR quadrant holds a V. A count of 1-3 replaces the quadrant, written I / II / III with single spaces and the
    /// rest of the value as read. The status stays what it was only when the OCR's own quadrant was the same count;
    /// any disagreement (a different count, a glued or missing quadrant) makes the value a suggestion to check.
    /// </summary>
    internal static ParsedField ApplyQuadrantStrokes(ParsedField rawang, int? strokes)
    {
        if (strokes is not (>= 1 and <= 3) || rawang.Value is null) return rawang;
        var m = RawangParts().Match(rawang.Value);
        if (!m.Success) return rawang;

        // the OCR's own count: only bars (1 l | !) make a count, anything else in the quadrant slot (V, a dot, nothing) is none
        var read = m.Groups[2].Value.Replace(" ", "", StringComparison.Ordinal);
        // an IV is never counted down to I. The value was filtered to digits, dashes and I/V on its way here, so a v, Ⅳ or ⅳ is
        // already gone from it: look at the text of the lines it was read from.
        if (QuadrantStrokes.HasV(read) || rawang.Source?.Any(l => QuadrantStrokes.HasV(l.Text)) == true) return rawang;
        // only the quadrant slot is rewritten: anything in it but bars and dots (a digit the first group lost, as in
        // "74216 III 3366-13", a letter), or more than 3 characters ("74211 III 3366-13", "7421 III 13366-13": a digit
        // beside the numeral), is a value that must not be dropped, so the field stays as read. A dot does reach here: a
        // value that is not a full rawang shape is returned as read, and a dot is kept in it ("7421 . 3366-13").
        if (read.Length > 3 || !read.All(c => c is '1' or 'I' or 'l' or '|' or '!' or '.')) return rawang;
        var ocr = read.Length > 0 && !read.Contains('.') ? read.Length : (int?)null;
        var roman = new string('I', strokes.Value);
        var status = ocr == strokes ? rawang.Status : OcrFieldStatus.Uncertain;
        return rawang with { Value = $"{m.Groups[1].Value} {roman} {m.Groups[3].Value}{m.Groups[4].Value}", Status = status };
    }

    // The reading order can put a label and its value on different rows (a skewed scan, or a line of handwriting between
    // them), and then the label's own row holds no value. The value is still the kept line to the right of the label at
    // its height, whatever row it was put on. It stops at the same lines the row reading does (the next label, a line
    // another field took). Null when those lines hold no digit.
    private static (string Tail, List<OcrLine> Parts)? BesideLabel(
        List<List<OcrLine>> rows, OcrLine label, Func<string, bool> hasValue, Func<OcrLine, bool> stopAt)
    {
        static float Top(OcrLine l) => l.Box.Min(p => p.Y);
        static float Bottom(OcrLine l) => l.Box.Max(p => p.Y);
        static float Left(OcrLine l) => l.Box.Min(p => p.X);
        var height = Bottom(label) - Top(label);
        var beside = rows.SelectMany(r => r)
            .Where(l => l != label && l.DropReason is null && Left(l) >= label.Box.Max(p => p.X) - 0.5 * height
                        && Math.Min(Bottom(label), Bottom(l)) - Math.Max(Top(label), Top(l)) > 0.5 * Math.Min(height, Bottom(l) - Top(l)))
            .OrderBy(Left).ToList();

        var found = new List<OcrLine> { label };
        var text = new System.Text.StringBuilder();
        foreach (var l in beside)
        {
            if (stopAt(l) || found.Count >= 3 || hasValue(text.ToString())) break;
            text.Append(' ').Append(l.Text);
            found.Add(l);
        }

        return HasDigit(text.ToString()) ? (text.ToString(), found) : null;
    }

    // "เล่ม ๒๕๕๔ หน้า ๑๕": the book number must be there for the page to count.
    private static (ParsedField Book, ParsedField Page, OcrLine? Line) ReadBookAndPage(List<List<OcrLine>> rows, IReadOnlyList<OcrLine> everyLine)
    {
        // "ล่ม" often loses its leading เ; a match that took in ข or ๆ is the "เลขที่" deed-number label instead.
        foreach (var (row, k, hit) in FindLabel(rows, Book, 1, 1, m => !m.Contains('ข') && !m.Contains('ๆ')))
        {
            // "เล" inside "เลขท่ดิน" / "เลซท": the label of the parcel or the deed-number box, not "เล่ม". A real เล่ม is
            // followed by its number, not by more letters of the same word.
            var after = row[k].Text[hit.End..];
            if (after.Length > 0 && after[0] is >= 'ก' and <= 'ฮ') continue;

            var (tail, parts) = AfterLabel(row, k, hit.End, t => t.Count(ThaiDigits.IsDigit) >= 2);
            if (FuzzyText.DigitsAfter(tail, 0, out var end) is not { } book) continue;

            var page = ParsedField.NotFound;
            var rest = tail[end..];
            var labelInBookLine = FuzzyText.Find(rest, PageWord, 0, 2) is not null;
            if (FuzzyText.Find(rest, PageWord, 0, 2) is { } p && FuzzyText.DigitsAfter(rest, p.End) is { } pageNo)
                page = new ParsedField(pageNo, OcrFieldStatus.Read, parts);
            else page = ReadPageBesideBook(everyLine, parts, labelInBookLine);
            return (new ParsedField(book, OcrFieldStatus.Read, parts), page, row[k]);
        }

        return (ParsedField.NotFound, ParsedField.NotFound, null);
    }

    // The หน้า label and its number are often separate lines, and a skewed scan can put them on another reading row than
    // เล่ม. So the page is found by position: the number is the nearest line to the right of the label at the same height,
    // and the label is either at the end of the book line or a line of its own right of the book value. Every line of the
    // page is considered, not only the left of the sidebar cut: on some scans the page number sits at 80-83 % of the width.
    // The survey label "หน้าสำรวจ" starts the same way and is never it.
    private static ParsedField ReadPageBesideBook(IReadOnlyList<OcrLine> everyLine, List<OcrLine> bookParts, bool labelInBookLine)
    {
        float Top(OcrLine l) => l.Box.Min(p => p.Y);
        float Bottom(OcrLine l) => l.Box.Max(p => p.Y);
        float Left(OcrLine l) => l.Box.Min(p => p.X);
        float Right(OcrLine l) => l.Box.Max(p => p.X);
        bool SameHeight(OcrLine a, OcrLine b) => Math.Min(Bottom(a), Bottom(b)) - Math.Max(Top(a), Top(b)) > 0.5 * Math.Min(Bottom(a) - Top(a), Bottom(b) - Top(b));

        var bookHeight = bookParts.Max(l => Bottom(l) - Top(l));
        ParsedField ValueRightOf(OcrLine anchor, List<OcrLine> source)
        {
            var value = everyLine.Where(l => l.DropReason is null && l != anchor && !bookParts.Contains(l) && Left(l) >= Right(anchor) - 0.5 * bookHeight && SameHeight(anchor, l))
                .OrderBy(Left).FirstOrDefault();
            return value is not null && FuzzyText.DigitsAfter(value.Text, 0) is { } digits
                ? new ParsedField(digits, OcrFieldStatus.Read, [.. source, value])
                : ParsedField.NotFound;
        }

        if (labelInBookLine)
        {
            var anchor = bookParts.OrderByDescending(Right).First();
            if (ValueRightOf(anchor, bookParts) is { Status: not OcrFieldStatus.NotFound } found) return found;
        }

        var bookEnd = bookParts.Max(Right);
        foreach (var label in everyLine.Where(l => !bookParts.Contains(l) && Left(l) >= bookEnd - 0.5 * bookHeight && bookParts.Any(b => SameHeight(b, l))
                                                   && FuzzyText.Find(l.Text, PageWord, 0, 2) is not null && FuzzyText.Find(l.Text, Survey, 2, 1) is null)
                     .OrderBy(Left))
        {
            var hit = FuzzyText.Find(label.Text, PageWord, 0, 2)!.Value;
            var own = label.DropReason is null ? FuzzyText.DigitsAfter(label.Text, hit.End) : null;
            if (own is not null) return new ParsedField(own, OcrFieldStatus.Read, [label]);
            if (ValueRightOf(label, [.. bookParts.Take(1), label]) is { Status: not OcrFieldStatus.NotFound } found) return found;
        }

        return ParsedField.NotFound;
    }

    // ── Area ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// A piece of text that may hold the words sentence: what follows a "(" up to the earliest "ตารางวา" (within one edit) or the
    /// next "(", the text before the first "(" (the prefix: it can never be complete), or a text with no "(" at all. The
    /// segment's text is cut at that "ตารางวา" and its end is read as exactly "ตารางวา".
    /// </summary>
    private readonly record struct AreaSegment(string Text, bool Complete, bool HasAreaWords, bool Prefix = false);

    private static List<AreaSegment> AreaSegments(string text)
    {
        var opens = new List<int>();
        for (var i = text.IndexOf('('); i >= 0; i = text.IndexOf('(', i + 1)) opens.Add(i);

        var segments = new List<AreaSegment>();
        if (opens.Count == 0 || HasAreaWords(text[..opens[0]]))
        {
            var (body, hit) = CutAtLabel(text, 0, 0, opens.Count == 0 ? text.Length : opens[0]);
            segments.Add(new(body, false, hit || HasAreaWords(body), Prefix: true));
        }

        for (var k = 0; k < opens.Count; k++)
        {
            var (body, hit) = CutAtLabel(text, opens[k], opens[k] + 1, k + 1 < opens.Count ? opens[k + 1] : text.Length);
            segments.Add(new(body, hit, hit || HasAreaWords(body)));
        }

        return segments;
    }

    // text[from..limit] cut at the earliest "ตารางวา" found scanning from scanFrom (within one edit), the end read as exactly
    // "ตารางวา". A hit may start one character early (an extra letter counting as the edit) or one late (a dropped "ต"): of the
    // first few starts the closest wins, and on an equal distance every cut point between the tied starts is tried, the latest first, and the first that parses is kept.
    private static (string Body, bool Hit) CutAtLabel(string text, int from, int scanFrom, int limit)
    {
        var hits = new List<(int Start, int Distance)>();
        var firstP = -1;
        for (var p = scanFrom; p < limit && (firstP < 0 || p <= firstP + 2); p++)
            if (FuzzyText.Find(text[p..limit], "ตารางวา", 1, 0) is { } h)
            {
                firstP = firstP < 0 ? p : firstP;
                hits.Add((p + h.Start, h.Distance));
            }

        if (hits.Count == 0) return (text[from..limit], false);
        var best = hits.Min(h => h.Distance);
        // Every cut point from the latest tied start back to the earliest, latest first: it keeps the most of the text before the
        // label (a dropped "ต" after "สี่" would otherwise let the earlier start swallow the "ส" and the whole word), and a stray
        // mark left by the garbled "ต" ("สี่ัารางวา") sits between the two starts and is cut off by a cut point in between.
        var tied = hits.Where(h => h.Distance == best).Select(h => h.Start).ToList();
        var lo = tied.Min();
        var hi = tied.Max();
        var bodies = Enumerable.Range(lo, hi - lo + 1).Reverse().Select(st => text[from..st] + "ตารางวา").ToList();
        return (bodies.FirstOrDefault(b => ThaiNumberWords.ParseArea(b) is not null) ?? bodies[0], true);
    }

    private static bool HasAreaWords(string s) => s.Contains("ไร่") || s.Contains("งาน") || s.Contains("ตารางวา") || ThaiNumberWords.ContainsNumberWord(s);

    private static (ParsedField Rai, ParsedField Ngan, ParsedField SquareWa) ReadArea(List<OcrLine> lines, List<List<OcrLine>> rows)
    {
        // 1. The words sentence "(สิบแปดเศษเก้าส่วนสิบตารางวา)", Read when it is complete. Exact words or nothing. A whole row first
        // (the detector can cut the sentence into two lines), then single lines. Each "(" starts a segment (AreaSegments) that
        // ends at the earliest "ตารางวา" after it or at the next "(" ; a ")" is ignored, it is often lost or stray. The first
        // complete segment wins. A segment with no area word at all ("(ลงชื่อ)") is skipped; one that has area words but does
        // not parse ends the search for a Read.
        (ParsedField, ParsedField, ParsedField)? partial = null;
        foreach (var (text, source) in rows.Where(r => r.Count > 1).Select(r => (string.Join(" ", r.Select(l => l.Text)), (IReadOnlyList<OcrLine>)r))
                     .Concat(lines.Select(l => (l.Text, (IReadOnlyList<OcrLine>)[l]))))
        {
            if (FuzzyText.Find(text, "ตารางวา", 1) is null && !text.Contains("ไร่") && !text.Contains("งาน")) continue;

            var segments = AreaSegments(text);
            foreach (var seg in segments.Where(g => !g.Prefix))
            {
                if (!seg.HasAreaWords) continue;
                if (seg.Complete && ThaiNumberWords.ParseArea(seg.Text) is { } full)
                    return (new ParsedField(full.Rai.ToString(), OcrFieldStatus.Read, source), new ParsedField(full.Ngan.ToString(), OcrFieldStatus.Read, source),
                        new ParsedField(ThaiNumberWords.Format(full.SquareWa), OcrFieldStatus.Read, source));
                break;
            }

            // what is left (a half sentence, a tail, a failed segment) is a suggestion: the first segment that parses, cut at its own end
            foreach (var seg in segments.Where(g => g.HasAreaWords))
            {
                if (ThaiNumberWords.ParseArea(seg.Text) is not { } a) continue;
                partial ??= (new ParsedField(a.Rai.ToString(), OcrFieldStatus.Uncertain, source), new ParsedField(a.Ngan.ToString(), OcrFieldStatus.Uncertain, source),
                    new ParsedField(ThaiNumberWords.Format(a.SquareWa), OcrFieldStatus.Uncertain, source));
                break;
            }
        }

        // 2. The printed numbers on the "เนื้อที่ประมาณ" line misread often (a decimal point comes out as a digit), so they are only
        // ever a suggestion. They rank above a partial words sentence, whose missing parts would count as 0.
        foreach (var line in lines)
        {
            var text = ThaiDigits.ToArabic(line.Text);
            var wa = Regex.Match(text, @"(\d+(?:\.\d+)?)\s*ตารางวา", RegexOptions.None, RegexTimeout);
            if (!wa.Success) continue;

            var rai = Regex.Match(text, @"(\d{1,5})\s*ไร่", RegexOptions.None, RegexTimeout);
            var ngan = Regex.Match(text, @"(\d)\s*งาน", RegexOptions.None, RegexTimeout);
            ParsedField Of(Match m) => m.Success ? new(m.Groups[1].Value, OcrFieldStatus.Uncertain, [line]) : ParsedField.NotFound;
            return (Of(rai), Of(ngan), new(wa.Groups[1].Value, OcrFieldStatus.Uncertain, [line])); // as read: no range check, no reformatting
        }

        // 3. a partial words sentence, only when there is no numerals reading
        if (partial is { } p) return p;

        return (ParsedField.NotFound, ParsedField.NotFound, ParsedField.NotFound);
    }

    // ── Owner ─────────────────────────────────────────────────────────────────

    // The text after "ให้แก่" up to "สัญชาติ". Names garble, so it is always only a suggestion. The name is often a line of
    // its own next to the label ("ให้แก่" | "บริษัท … จำกัด" | "สัญชาติ ไทย"): then it is the lines to the right of the label on
    // that row, up to the nationality or address label.
    private static ParsedField ReadOwner(List<OcrLine> lines, int authorityRow)
    {
        // "ใหแก" is four letters: a one-letter slip matches the repeated "ใหย กรมที่ดิน" header text. So a
        // slip is only tolerated below the authority clause, where the owner block really is.
        var below = authorityRow != int.MaxValue;
        foreach (var line in lines.Where(l => !below || l.Row > authorityRow))
        {
            if (FuzzyText.Find(line.Text, ToOwner, below ? 1 : 0, 0) is not { } hit) continue;

            var source = new List<OcrLine> { line };
            var text = line.Text[hit.End..]; // a faint line may carry the name too: it is only ever a suggestion
            if (!text.Any(char.IsLetterOrDigit))
            {
                text = "";
                var x = line.Box.Min(p => p.X);
                foreach (var next in lines.Where(l => l.Row == line.Row && l != line && l.DropReason is null && l.Box.Min(p => p.X) > x).OrderBy(l => l.Box.Min(p => p.X)).Take(3))
                {
                    if (FuzzyText.Find(next.Text, Nationality, 1, 1) is not null || FuzzyText.Find(next.Text, LivesAt, 2, 1) is not null) break;
                    text += " " + next.Text;
                    source.Add(next);
                }
            }

            var stop = text.Length;
            foreach (var marker in new[] { Nationality, LivesAt })
                if (FuzzyText.Find(text, marker, marker == Nationality ? 1 : 2) is { } m)
                    stop = Math.Min(stop, m.Start);

            var name = text[..stop].Trim(' ', '.', ':', '-', ',');
            if (name.Length > 0)
                return new ParsedField(name, OcrFieldStatus.Uncertain, source);
        }

        return ParsedField.NotFound;
    }

    // ── Title address ─────────────────────────────────────────────────────────

    /// <summary>
    /// ตำบล / อำเภอ / จังหวัด of the LAND, from the block above the owner. The owner's own address line,
    /// below "ให้แก่", also carries ตำบล/อำเภอ/จังหวัด and must not be taken. The block ends at the first row
    /// that holds "ให้แก่", the "ออกโดยอาศัยอำนาจ…" clause or "อยู่บ้านเลขที่", whichever comes first.
    /// </summary>
    private static (string?, string?, string?) ReadTitleAddress(List<List<OcrLine>> rows, int authorityRow, OcrLine? bookLine)
    {
        var cutRow = authorityRow;

        // Only without that clause do the short markers count, and then only nearly exact.
        if (cutRow == int.MaxValue)
            cutRow = rows.SelectMany(r => r)
                .Where(l => FuzzyText.Find(l.Text, ToOwner, 0, 0) is not null || FuzzyText.Find(l.Text, LivesAt, 1, 0) is not null)
                .Select(l => l.Row).DefaultIfEmpty(int.MaxValue).Min();

        // Without a marker there is no safe way to tell the land's address from the owner's.
        if (cutRow == int.MaxValue) return (null, null, null);

        string? sub = null, district = null, province = null;
        foreach (var row in rows.Where(r => r[0].Row < cutRow))
        foreach (var (label, name) in LabelledNames(string.Join(" ", row.Select(l => l.Text))))
        {
            if (label == SubDistrictLabel) sub ??= name;
            else if (label == DistrictLabel) district ??= name;
            else province ??= name;
        }

        // The อำเภอ label is often too garbled to find ("ำเกจ เมืองนนทบุรี"), but the line is always the one right
        // under เล่ม/หน้า in the same column.
        if (district is null && bookLine is not null) district = DistrictUnder(rows, bookLine);

        return (sub, district, province);
    }

    /// <summary>
    /// The district on the line directly under the เล่ม line, when it is a short unreadable label followed by a name.
    /// Position only: a line that is itself a ตำบล/จังหวัด line, or has no label-like first word, gives nothing.
    /// </summary>
    private static string? DistrictUnder(List<List<OcrLine>> rows, OcrLine book)
    {
        var (bx0, bx1, _, by1) = (book.Box.Min(p => p.X), book.Box.Max(p => p.X), book.Box.Min(p => p.Y), book.Box.Max(p => p.Y));
        var h = (book.Box[0] - book.Box[3]).Length();
        var below = rows.SelectMany(r => r).Where(l => l != book && l.Box.Min(p => p.Y) >= by1 - 0.3 * h && l.Box.Min(p => p.Y) - by1 <= h
                                                       && Math.Min(l.Box.Max(p => p.X), bx1) - Math.Max(l.Box.Min(p => p.X), bx0) > 0.3 * Math.Min(l.Box.Max(p => p.X) - l.Box.Min(p => p.X), bx1 - bx0))
            .OrderBy(l => l.Box.Min(p => p.Y)).FirstOrDefault();
        if (below is null || FindAddressLabel(below.Text) is { Label: not DistrictLabel }) return null;

        var space = below.Text.IndexOf(' ');
        if (space < 1 || FuzzyText.Skeleton(below.Text[..space]).Length > 6) return null;
        var name = CleanName(below.Text[space..]);
        return name.Length > 0 ? name : null;
    }

    private static readonly string[] AddressLabels = [SubDistrictLabel, DistrictLabel, ProvinceLabel];

    // The first address label in the text (exact matches win a tie): อำเภอ is allowed a second edit when it starts the line, because
    // its leading อ is often lost ("ำเภจ"); the other two stay strict.
    private static (string Label, LabelHit Hit)? FindAddressLabel(string text)
    {
        (string, LabelHit)? best = null;
        foreach (var label in AddressLabels)
        {
            var hit = FuzzyText.Find(text, label, 1);
            if (label == DistrictLabel && hit is null) hit = FuzzyText.Find(text, label, 2, 1);
            if (hit is not { } h) continue;
            // the label that comes first: a garbled ตำบล ("ตำยล", one edit) must not be skipped because the จังหวัด after it is exact
            if (best is null || h.Start < best.Value.Item2.Start || (h.Start == best.Value.Item2.Start && h.Distance < best.Value.Item2.Distance))
                best = (label, h);
        }

        return best;
    }

    private static IEnumerable<(string Label, string Name)> LabelledNames(string line)
    {
        var rest = line;
        while (FindAddressLabel(rest) is var (label, hit))
        {
            var after = rest[hit.End..];
            var cut = after.Length;
            if (FindAddressLabel(after) is var (_, next)) cut = Math.Min(cut, next.Start);
            if (FuzzyText.Find(after, Statement, 6) is { } stmt) cut = Math.Min(cut, stmt.Start);

            var name = CleanName(after[..cut]);
            if (name.Length > 0) yield return (label, name);
            rest = after[cut..];
        }
    }

    private static string CleanName(string s)
    {
        var kept = new string(s.Where(c => c is (>= 'ก' and <= '๎') or ' ').ToArray());
        return Regex.Replace(kept, @"\s+", " ", RegexOptions.None, RegexTimeout).Trim();
    }

    // ── Title number ──────────────────────────────────────────────────────────

    /// <summary>
    /// A deed number out of OCR text: with a few separators or stray marks tolerated ("2-5 531-5", "2า1 5 697"),
    /// but not a line that is mostly something else. Null otherwise. Without a label to anchor it (the margin
    /// strip) a number must be 5-7 digits; a shorter one is only taken where <paramref name="minDigits"/> is lowered
    /// because the caller found a deed-number label.
    /// </summary>
    internal static string? ExtractTitleNumber(string text, int minDigits = 5)
    {
        var arabic = ThaiDigits.ToArabic(text);
        var digits = new string(arabic.Where(char.IsAsciiDigit).ToArray());
        // hyphens, dots and spaces between digits are normal; letters and other marks are noise
        var noise = arabic.Count(c => !char.IsAsciiDigit(c) && !char.IsWhiteSpace(c) && c is not ('-' or '.' or ','));
        if (digits.Length < minDigits || digits.Length > 7 || noise > 0.3 * digits.Length) return null;
        // a stray mark may hide a digit: a short number never tolerates one, only a 5-7 digit number does
        return digits.Length < 5 && noise > 0 ? null : digits;
    }

    // A garbled "เลขที่" is at most four letters ("ฟิที 22700"); longer than that is some other text.
    private const int MaxLabelFragment = 4;

    /// <summary>
    /// The deed number out of the line(s) right of the "เลขที่" box label, 1-7 digits. <paramref name="labelled"/>
    /// says the label was found on its own (then the text is just the number). Otherwise a bare number must be
    /// 5-7 digits, and a shorter one is only taken behind a short garbled label fragment ("ฟิที 22700", fragment
    /// stripped before the noise check) that is not another label (rawang, parcel, survey, book, page, house number).
    /// </summary>
    internal static string? ExtractBoxNumber(string text, bool labelled)
    {
        var arabic = ThaiDigits.ToArabic(text);
        var first = arabic.IndexOfAny("0123456789".ToCharArray());
        if (first < 0) return null;
        var fragment = arabic[..first];
        if (fragment.Trim().Length > 0)
        {
            if (FuzzyText.Skeleton(fragment).Length > MaxLabelFragment || IsOtherLabel(fragment)) return null;
            labelled = true;
        }

        return ExtractTitleNumber(arabic[first..], labelled ? 1 : 5);
    }

    private const string BoxLabel = "เลขที่";

    /// <summary>
    /// The printed "เลขที่" of the deed-number box at the start of a line. "เลขที่ดิน" (the land parcel number) is
    /// the same word plus ดิน and is never this label; the house number "บ้านเลขที่" does not start the line.
    /// </summary>
    internal static LabelHit? FindBoxLabel(string text) =>
        FuzzyText.Find(text, LandParcel, 1, 1, m => !HasDigit(m)) is not null
            ? null
            : FuzzyText.Find(text, BoxLabel, 1, 1, m => !HasDigit(m));

    // A line that opens with another field's label ends the value being read.
    private static bool StartsOtherLabel(string text) =>
        FuzzyText.Find(text, LandParcel, 1, 1, m => !HasDigit(m)) is not null || FuzzyText.Find(text, Survey, 1, 1, m => !HasDigit(m)) is not null
        || FuzzyText.Find(text, Book, 0, 1, m => !HasDigit(m)) is not null || FindBoxLabel(text) is not null;

    private static bool IsOtherLabel(string s) =>
        FuzzyText.Find(s, Rawang, 1) is not null || FuzzyText.Find(s, LandParcel, 1) is not null
        || FuzzyText.Find(s, Survey, 1) is not null || FuzzyText.Find(s, LivesAt, 1) is not null
        || FuzzyText.Find(s, Book, 0) is not null || FuzzyText.Find(s, PageWord, 0) is not null;

    /// <summary>
    /// The deed number after the back-header label, 1-7 digits. As before 5-7 digits may carry stray marks; a
    /// shorter number must start the text and nothing with digits may follow it ("1875 อำเภอ…" gives 1875).
    /// </summary>
    internal static string? ExtractBackNumber(string tail)
    {
        if (ExtractTitleNumber(tail) is { } digits) return digits;
        if (FuzzyText.DigitsAfter(tail, 0, out var end, 7) is not { } lead) return null;
        return tail[end..].Any(ThaiDigits.IsDigit) ? null : lead;
    }

    private const string BackHeader = "โฉนดที่ดินเลขที่";
    private const string BackHeaderShort = "โฉนดเลขที่";
    private const string BackHeaderTail = "ที่ดินเลขที่"; // "โฉนด" lost to the scan

    private static readonly (string Label, int MaxDist)[] BackLabels = [(BackHeader, 2), (BackHeaderShort, 1), (BackHeaderTail, 1)];

    /// <summary>
    /// The deed number in the header of a back page, "โฉนดที่ดินเลขที่ ๒๕๕๓๑๕" (or "โฉนดเลขที่"; a continuation sheet
    /// starts "ใบต่อโฉนดที่ดินเลขที่", hence the few characters allowed before the label). The label is found
    /// fuzzily, the digits after it are taken exactly. Only lines that passed the confidence filter are used.
    /// The number is looked for on the label's row first (a number of 5+ digits before any shorter one: a stray
    /// mark on the row must not stand in for it), then, because a skewed scan splits one visual row into two
    /// reading rows, on the line right of the label at about the same height.
    /// </summary>
    internal static (string Digits, IReadOnlyList<OcrLine> Lines)? ParseBackNumber(IEnumerable<OcrLine> lines)
    {
        var kept = lines.Where(l => l.DropReason is null).ToList();
        var rows = Rows(kept);
        var hits = BackLabels.SelectMany(b => FindLabel(rows, b.Label, b.MaxDist, 4)).ToList();

        foreach (var (row, k, hit) in hits)
        foreach (var hasValue in new Func<string, bool>[] { t => t.Count(ThaiDigits.IsDigit) >= 5, HasDigit })
        {
            var (tail, parts) = AfterLabel(row, k, hit.End, hasValue);
            if (ExtractBackNumber(tail) is { } digits) return (digits, parts);
        }

        foreach (var (row, k, hit) in hits)
        {
            var label = row[k];
            if (label.Box.Length == 0) continue;
            var (_, lx1, ly0, ly1) = (label.Box.Min(p => p.X), label.Box.Max(p => p.X), label.Box.Min(p => p.Y), label.Box.Max(p => p.Y));
            var h = ly1 - ly0;
            var next = kept.Where(l => l != label && l.Box.Length > 0 && l.Text.Any(ThaiDigits.IsDigit) && l.Box.Min(p => p.X) >= lx1 - 0.5 * h
                                       && Math.Abs((l.Box.Min(p => p.Y) + l.Box.Max(p => p.Y)) / 2 - (ly0 + ly1) / 2) <= 1.2 * h)
                .OrderBy(l => l.Box.Min(p => p.X)).FirstOrDefault();
            if (next is not null && ExtractBackNumber(next.Text) is { } digits) return (digits, [label, next]);
        }

        return null;
    }
}
