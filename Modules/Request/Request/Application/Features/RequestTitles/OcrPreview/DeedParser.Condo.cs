using System.Text.RegularExpressions;
using Request.Infrastructure.Ocr;

namespace Request.Application.Features.RequestTitles.OcrPreview;

/// <summary>
/// The condominium unit title (หนังสือกรรมสิทธิ์ห้องชุด, อ.ช.2). Same rules as the deed front: every value is read
/// from the text after its own printed label, a value ends at the next label or the end of its line, nothing is
/// guessed and no digit is fuzzy-matched. A shape (digits and "/") can only upgrade a value to Read.
/// </summary>
internal static partial class DeedParser
{
    // ── Condo labels ──────────────────────────────────────────────────────────
    private const string CondoLocation = "ที่ตั้งห้องชุด";
    private const string CondoStatement = "หนังสือกรรมสิทธิ์ห้องชุด";
    private const string CondoAuthority = "ออกโดยอาศัยอำนาจตามพระราชบัญญัติอาคารชุด";
    private const string CondoPlan = "แผนผังห้องชุด";
    private const string CondoName = "ชื่ออาคารชุด";
    private const string CondoRegistration = "ทะเบียนอาคารชุดเลขที่";
    private const string CondoRoom = "ห้องชุดเลขที่";
    private const string CondoFloor = "ชั้นที่";
    private const string CondoBuilding = "อาคารเลขที่";
    private const string CondoArea = "เนื้อที่ประมาณ";
    private const string LandLocation = "ตำแหน่งที่ดิน";
    private const string LandTitles = "โฉนดที่ดินเลขที่";
    private const string CondoWord = "ห้องชุด";

    // Phrases only a condo title carries, each with the edits an OCR slip can cost.
    private static readonly (string Phrase, int MaxDist)[] CondoFrontPhrases =
    [
        (CondoLocation, 3), (CondoStatement, 5), (CondoPlan, 3), (CondoName, 3), (CondoRegistration, 4), (CondoRoom, 3),
    ];

    /// <summary>
    /// A condo front: the sentence only the title carries ("ออกโดยอาศัยอำนาจตามพระราชบัญญัติอาคารชุด") AND one of its
    /// own labels. A valuation report that merely talks about a condominium repeats the labels but not that sentence.
    /// </summary>
    private static bool IsCondoFront(IReadOnlyList<string> texts) =>
        texts.Any(t => FuzzyText.Find(t, CondoAuthority, 10) is not null)
        && CondoFrontPhrases.Any(p => texts.Any(t => FuzzyText.Find(t, p.Phrase, p.MaxDist) is not null));

    // The labels of the fields in the right-hand block, each with the edits tolerated. The tightest match wins per line.
    private static readonly (string Field, string Label, int MaxDist)[] CondoFields =
    [
        ("roomNumber", CondoRoom, 4), ("floorNumber", CondoFloor, 1), ("buildingNumber", CondoBuilding, 3),
        ("condoName", CondoName, 3), ("condoRegistrationNumber", CondoRegistration, 3),
    ];

    // A label that starts the line, with the label allowed to lose up to three letters to the scan.
    private static (int End, int Dist)? LabelAtStart(string text, string label, int maxDist)
    {
        var sk = FuzzyText.Skeleton(text, out var map);
        var lab = FuzzyText.Skeleton(label);
        (int End, int Dist, int Len)? best = null;
        for (var s = 0; s <= 1 && s < sk.Length; s++)
        for (var len = Math.Max(1, lab.Length - 3); len <= lab.Length + 1; len++)
        {
            if (s + len > sk.Length) continue;
            var d = FuzzyText.Distance(lab, sk.AsSpan(s, len));
            if (d > maxDist || (best is { } b && (d > b.Dist || (d == b.Dist && len <= b.Len)))) continue;
            var end = map[s + len - 1] + 1;
            if (HasDigit(text[map[s]..end])) continue;
            // the tone marks written after the last letter belong to the label too
            while (end < text.Length && System.Globalization.CharUnicodeInfo.GetUnicodeCategory(text[end]) == System.Globalization.UnicodeCategory.NonSpacingMark) end++;
            best = (end, d, len);
        }

        return best is { } r ? (r.End, r.Dist) : null;
    }

    // The condo field a line starts with: the closest label.
    private static (string Field, int End)? CondoFieldOf(string text) =>
        CondoFields.Select(f => (f.Field, Hit: LabelAtStart(text, f.Label, f.MaxDist)))
            .Where(x => x.Hit is not null).OrderBy(x => x.Hit!.Value.Dist).Select(x => ((string, int)?)(x.Field, x.Hit!.Value.End)).FirstOrDefault();

    [GeneratedRegex(@"^\d+(?:[/\-]\d+)*$")]
    private static partial Regex SlashedNumber();

    private static ParsedField CondoToken(string tail, List<OcrLine> parts, bool nameLike = false)
    {
        var text = tail.Trim(' ', '.', ':', ',', ';', '_', '|', '-', '\'', '"');
        if (nameLike) return text.Length >= 2 ? new ParsedField(Regex.Replace(text, @"\s+", " ", RegexOptions.None, RegexTimeout), OcrFieldStatus.Uncertain, parts) : ParsedField.NotFound;

        // The first word is the value when it has the shape of a number (digits and "/"): Read. Otherwise the whole trimmed
        // text after the label, as read, is a suggestion; only an empty tail is no value.
        var token = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (token is null) return ParsedField.NotFound;
        var value = ThaiDigits.ToArabic(token).Trim('.', ',', ':', ';');
        if (value.Length > 0 && SlashedNumber().IsMatch(value)) return new ParsedField(value, OcrFieldStatus.Read, parts);
        var asRead = Regex.Replace(ThaiDigits.ToArabic(text), @"\s+", " ", RegexOptions.None, RegexTimeout).Trim();
        return asRead.Length == 0 ? ParsedField.NotFound : new ParsedField(asRead, OcrFieldStatus.Uncertain, parts);
    }

    private static bool IsCondoLabel(OcrLine l) => CondoFieldOf(l.Text) is not null;

    /// <param name="lines">Kept lines of the page in reading order.</param>
    internal static ParsedDeed ParseCondo(IReadOnlyList<OcrLine> lines, double pageWidth, IReadOnlyList<OcrLine>? faintLines = null)
    {
        var main = lines.Where(l => l.Box.Min(p => p.X) < SidebarX * pageWidth).ToList();
        var labelRows = Rows(main.Concat((faintLines ?? []).Where(l => l.DropReason == "low_confidence" && l.Box.Min(p => p.X) < SidebarX * pageWidth)));
        var fields = new Dictionary<string, ParsedField> { ["titleType"] = new(TitleType, OcrFieldStatus.Read) };

        int RowOf(string phrase, int dist) => main.Where(l => FuzzyText.Find(l.Text, phrase, dist) is not null).Select(l => l.Row).DefaultIfEmpty(-1).Min();
        var headingRow = RowOf(CondoLocation, 3);
        var landRow = RowOf(LandLocation, 2);
        var authorityRow = main.Where(l => FuzzyText.Find(l.Text, CondoAuthority, 8, 3) is not null).Select(l => l.Row).DefaultIfEmpty(int.MaxValue).Min();
        var ownerRow = main.Where(l => FuzzyText.Find(l.Text, ToOwner, 1, 0) is not null).Select(l => l.Row).DefaultIfEmpty(int.MaxValue).Min();
        var cutRow = Math.Min(authorityRow, ownerRow);
        var rightEdge = main.Where(l => FuzzyText.Find(l.Text, CondoLocation, 3) is not null).Select(l => (float?)l.Box.Min(p => p.X)).FirstOrDefault();

        // The block of fields under "ที่ตั้งห้องชุด": the first line that starts with each label, top to bottom.
        var claimed = new HashSet<OcrLine>();
        foreach (var f in CondoFields) fields[f.Field] = ParsedField.NotFound;
        foreach (var row in labelRows.Where(r => r[0].Row > headingRow && r[0].Row < cutRow))
        for (var k = 0; k < row.Count; k++)
        {
            if (CondoFieldOf(row[k].Text) is not var (field, end) || fields[field].Status != OcrFieldStatus.NotFound || claimed.Contains(row[k])) continue;
            claimed.Add(row[k]);
            var (tail, parts) = AfterLabel(row, k, end, t => t.Any(char.IsLetterOrDigit), IsCondoLabel);
            parts.ForEach(p => claimed.Add(p));
            var value = CondoToken(tail, parts, nameLike: field == "condoName");
            if (field == "floorNumber" && FuzzyText.DigitsAfter(tail, 0) is { } floor) value = new ParsedField(floor, OcrFieldStatus.Read, parts);
            fields[field] = value;
            if (value.Status == OcrFieldStatus.NotFound) parts.Where(p => p != row[k]).ToList().ForEach(p => claimed.Remove(p));
        }

        // One sample so far: these three are never called Read until more condo titles have been checked.
        foreach (var key in new[] { "roomNumber", "floorNumber", "condoRegistrationNumber" })
            if (fields[key].Status == OcrFieldStatus.Read) fields[key] = fields[key] with { Status = OcrFieldStatus.Uncertain };

        fields["usableArea"] = ReadCondoArea(labelRows, cutRow);
        fields["titleNumber"] = ReadLandTitles(labelRows, headingRow, landRow, cutRow, rightEdge, claimed);
        foreach (var l in fields.Values.Where(f => f.Source is not null).SelectMany(f => f.Source!)) claimed.Add(l);

        fields["ownerName"] = ReadOwner(labelRows.SelectMany(r => r).ToList(), authorityRow);

        // The land's address sits on the left; whatever a field above already took is not part of it.
        var (sub, district, province) = ReadTitleAddress(Rows(main.Where(l => !claimed.Contains(l))), authorityRow, null);
        return new ParsedDeed(fields, sub, district, province, null);
    }

    // "เนื้อที่ประมาณ ๓๕.๐๙ ตารางเมตร": the number after that label, never the room's or the balcony's printed areas.
    private static ParsedField ReadCondoArea(List<List<OcrLine>> rows, int cutRow)
    {
        foreach (var row in rows.Where(r => r[0].Row > cutRow))
        for (var k = 0; k < row.Count; k++)
        {
            if (LabelAtStart(row[k].Text, CondoArea, 2) is not var (end, _)) continue;
            var (tail, parts) = AfterLabel(row, k, end, HasDigit);
            var m = Regex.Match(ThaiDigits.ToArabic(tail), @"^[^\d]{0,3}(\d+(?:\.\d+)?)(.*)$", RegexOptions.None, RegexTimeout);
            if (!m.Success) continue;
            var unit = FuzzyText.Find(m.Groups[2].Value, "ตารางเมตร", 2, 3) is not null;
            return new ParsedField(m.Groups[1].Value, unit ? OcrFieldStatus.Read : OcrFieldStatus.Uncertain, parts);
        }

        return ParsedField.NotFound;
    }

    // "ตั้งอยู่บนที่ดิน โฉนดที่ดินเลขที่ …": a list of numbers that may wrap onto the line above the label or the one below.
    // The lines that belong to it are the ones in the left column, between ตำแหน่งที่ดิน and the next printed label,
    // that hold no letters. Several numbers are joined with ", ".
    private static ParsedField ReadLandTitles(List<List<OcrLine>> rows, int headingRow, int landRow, int cutRow, float? rightEdge, HashSet<OcrLine> claimed)
    {
        foreach (var (row, k, hit) in FindLabel(rows.Where(r => r[0].Row < cutRow).ToList(), LandTitles, 2, 2))
        {
            var (tail, parts) = AfterLabel(row, k, hit.End, HasDigit);
            var found = new List<OcrLine>(parts);
            var texts = new List<(int Row, float X, string Text)> { (row[0].Row, parts[0].Box.Min(p => p.X), tail) };

            // lines of the same list on the rows just above and below: digits only, in the left column
            bool Left(OcrLine l) => rightEdge is null || l.Box.Max(p => p.X) <= rightEdge;
            foreach (var direction in new[] { -1, 1 })
            {
                var r = row[0].Row;
                for (var step = 0; step < 2; step++)
                {
                    var next = rows.Where(x => direction < 0 ? x[0].Row < r : x[0].Row > r).OrderBy(x => direction < 0 ? -x[0].Row : x[0].Row).FirstOrDefault();
                    if (next is null || (direction < 0 && next[0].Row <= landRow)) break;
                    var mine = next.Where(l => l.DropReason is null && Left(l)).ToList();
                    if (mine.Any(l => l.Text.Any(char.IsLetter))) break;
                    r = next[0].Row;
                    foreach (var l in mine.Where(l => HasDigit(l.Text)))
                    {
                        found.Add(l);
                        texts.Add((l.Row, l.Box.Min(p => p.X), l.Text));
                    }
                }
            }

            var numbers = texts.OrderBy(t => t.Row).ThenBy(t => t.X)
                .SelectMany(t => Regex.Matches(ThaiDigits.ToArabic(t.Text), @"\d+", RegexOptions.None, RegexTimeout).Select(m => m.Value)).ToList();
            if (numbers.Count == 0) continue;
            foreach (var l in found) claimed.Add(l);
            // one source and no way to cross-check it: a suggestion with its crop
            return new ParsedField(string.Join(", ", numbers), OcrFieldStatus.Uncertain, found);
        }

        return ParsedField.NotFound;
    }
}
