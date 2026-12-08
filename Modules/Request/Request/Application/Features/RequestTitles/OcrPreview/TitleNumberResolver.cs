namespace Request.Application.Features.RequestTitles.OcrPreview;

/// <summary>One reading of the deed number and the crop it was read from.</summary>
internal sealed record NumberEvidence(string Digits, string Crop);

/// <summary>
/// Settles the deed number from up to three independent readings: the vertical number in the right margin,
/// the "เลขที่" box at the top right, and the header of the deed's back page.
/// The value is always filled with the majority reading and every reading is offered as a candidate when they differ,
/// so the user can switch. The status is CrossChecked when at least two counted sources agree on the winning value AND
/// that value has a strict majority of the counted votes (2 against 1 is CrossChecked, 1 against 1 or three different
/// readings are Uncertain); otherwise Uncertain (a single box or back reading, or any other split).
/// Counted votes: a margin whose own strips tied does not count, and a short (1-4 digit) reading does not vote while a
/// 5-7 digit one exists; both stay candidates. Only 5-7 digit readings can cross-check: short readings that agree stay Uncertain. A tie in the value goes to the more reliable source: Margin, then Box,
/// then BackHeader, the tied margin last. The margin contributes its top reading to the vote; its other distinct strip
/// readings (<paramref name="marginOthers"/>) are candidates only.
/// </summary>
internal static class TitleNumberResolver
{
    public static OcrFieldDto Resolve(NumberEvidence? margin, bool marginConflict, NumberEvidence? box, NumberEvidence? back,
        IReadOnlyList<NumberEvidence>? marginOthers = null)
    {
        var others = margin is null ? [] : marginOthers ?? [];

        // the readings that vote, in the order that breaks a tie
        var sources = new List<(string Source, NumberEvidence Evidence)>();
        if (margin is not null && !marginConflict) sources.Add(("Margin", margin));
        if (box is not null) sources.Add(("Box", box));
        if (back is not null) sources.Add(("BackHeader", back));
        if (margin is not null && marginConflict) sources.Add(("Margin", margin));

        if (sources.Count == 0) return new OcrFieldDto(null, OcrFieldStatus.NotFound, null);

        // every reading, margin first, as the user sees them
        IReadOnlyList<OcrCandidateDto> Candidates() =>
        [
            .. margin is null ? [] : new[] { new OcrCandidateDto(margin.Digits, margin.Crop, "Margin") },
            .. others.Where(o => o.Digits != margin!.Digits).Select(o => new OcrCandidateDto(o.Digits, o.Crop, "Margin")),
            .. box is null ? [] : new[] { new OcrCandidateDto(box.Digits, box.Crop, "Box") },
            .. back is null ? [] : new[] { new OcrCandidateDto(back.Digits, back.Crop, "BackHeader") },
        ];

        var distinctAll = sources.Select(s => s.Evidence.Digits).Distinct().Count();
        var otherStrips = others.Any(o => o.Digits != margin!.Digits);

        // The counted votes: not a tied margin, not a short reading beside a long one.
        var counting = marginConflict ? sources.Where(s => s.Source != "Margin").ToList() : sources;
        var voters = counting.Any(s => s.Evidence.Digits.Length >= 5) ? counting.Where(s => s.Evidence.Digits.Length >= 5).ToList() : counting;
        // Only 5-7 digit readings can cross-check: short ones agreeing with each other (old handwritten deeds) stay Uncertain.
        if (voters.Count >= 2 && voters.All(s => s.Evidence.Digits.Length >= 5))
        {
            var top = voters.GroupBy(s => s.Evidence.Digits).OrderByDescending(g => g.Count()).ThenBy(g => sources.IndexOf(g.First())).First();
            if (top.Count() >= 2 && top.Count() * 2 > voters.Count)
            {
                var settled = top.First().Evidence;
                return new OcrFieldDto(settled.Digits, OcrFieldStatus.CrossChecked, settled.Crop, distinctAll > 1 || otherStrips ? Candidates() : null);
            }
        }

        if (distinctAll == 1)
        {
            var (first, evidence) = sources[0];
            var otherReadings = otherStrips ? Candidates() : null;
            // two sources that agree but do not count toward a cross-check (a tied margin and one other)
            if (sources.Count >= 2) return new OcrFieldDto(evidence.Digits, OcrFieldStatus.Uncertain, evidence.Crop, otherReadings);

            // One source alone. Only the margin number is trusted to stand by itself; a box or a back header alone
            // is shown for the user to confirm.
            var status = first == "Margin" && !marginConflict ? OcrFieldStatus.Read : OcrFieldStatus.Uncertain;
            return new OcrFieldDto(evidence.Digits, status, evidence.Crop, otherReadings);
        }

        // Any other split: the majority among the sources that can vote, the best-trusted source on a tie; the value is still filled.
        var fallback = sources.Any(s => s.Evidence.Digits.Length >= 5) ? sources.Where(s => s.Evidence.Digits.Length >= 5).ToList() : sources;
        var winner = fallback.GroupBy(s => s.Evidence.Digits).OrderByDescending(g => g.Count()).ThenBy(g => sources.IndexOf(g.First())).First().First();
        return new OcrFieldDto(winner.Evidence.Digits, OcrFieldStatus.Uncertain, winner.Evidence.Crop, Candidates());
    }

    private static readonly string[] NumericFields =
        ["bookNumber", "pageNumber", "landParcelNumber", "surveyNumber", "rawang", "areaRai", "areaNgan", "areaSquareWa"];

    /// <summary>
    /// A page whose deed number was not settled (none found, or a lone box / back-header reading, or readings
    /// that disagree) is nearly always an older handwritten deed. Handwritten digits come back from the recogniser
    /// with HIGH confidence and the 4 MB model reads handwriting about 10 % of the time, so on such a page no number
    /// can be called Read: every numeric field drops to Uncertain. The values stay as suggestions, for the user to check.
    /// A deed number that is only Uncertain counts too: the short (1-4 digit) numbers now accepted behind a label
    /// are old handwritten deeds, and Read on such a page is the one thing that must not happen.
    /// </summary>
    public static Dictionary<string, OcrFieldDto> DistrustNumbersIfNoDeedNumber(IReadOnlyDictionary<string, OcrFieldDto> fields)
    {
        var result = fields.ToDictionary(kv => kv.Key, kv => kv.Value);
        if (result["titleNumber"].Status is OcrFieldStatus.Read or OcrFieldStatus.CrossChecked) return result;

        foreach (var key in NumericFields)
            if (result.TryGetValue(key, out var f) && f.Status == OcrFieldStatus.Read)
                result[key] = f with { Status = OcrFieldStatus.Uncertain };
        return result;
    }

    /// <summary>
    /// The reading most variants gave. Two of three win; when they all differ (or only two read something and differ)
    /// the first one in the order given wins. Null only when no variant read a number.
    /// </summary>
    public static string? Majority(IEnumerable<string?> variants)
    {
        var numbers = variants.Where(v => v is not null).Select(v => v!).ToList();
        return numbers.GroupBy(n => n).OrderByDescending(g => g.Count()).ThenBy(g => numbers.IndexOf(g.Key)).FirstOrDefault()?.Key;
    }
}
