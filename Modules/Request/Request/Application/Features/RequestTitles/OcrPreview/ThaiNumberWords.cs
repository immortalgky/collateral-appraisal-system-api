using System.Globalization;

namespace Request.Application.Features.RequestTitles.OcrPreview;

/// <summary>
/// Reads an area spelled out in Thai words, e.g. "สามสิบเจ็ดเศษสองส่วนสิบตารางวา" = 37.2 sq.wa. The deed
/// prints the area twice, as numbers and as words; the number boxes come out of OCR wrong far more often
/// than the words do, so the words are the source. Anything that is not consumed completely returns null.
/// </summary>
internal static class ThaiNumberWords
{
    private static readonly (string Word, int Value)[] Digits =
    [
        ("ศูนย์", 0), ("หนึ่ง", 1), ("เอ็ด", 1), ("สอง", 2), ("ยี่", 2), ("สาม", 3), ("สี่", 4),
        ("ห้า", 5), ("หก", 6), ("เจ็ด", 7), ("แปด", 8), ("เก้า", 9),
    ];

    private static readonly (string Word, int Value)[] Multipliers =
        [("สิบ", 10), ("ร้อย", 100), ("พัน", 1000), ("หมื่น", 10_000), ("แสน", 100_000)];

    /// <summary>True when the text holds a number word (สอง, สิบ, ร้อย, ...): it is meant to be read as a quantity.</summary>
    public static bool ContainsNumberWord(string text) => Digits.Any(d => text.Contains(d.Word, StringComparison.Ordinal)) || Multipliers.Any(m => text.Contains(m.Word, StringComparison.Ordinal));

    /// <summary>A whole number in words ("ยี่สิบสอง" = 22), or null if any part is not a number word.</summary>
    public static int? ParseInteger(string words)
    {
        var s = words;
        long total = 0;
        int? pending = null;
        var lastMultiplier = int.MaxValue;
        var any = false;
        while (s.Length > 0)
        {
            var digit = Digits.Where(d => s.StartsWith(d.Word, StringComparison.Ordinal)).OrderByDescending(d => d.Word.Length).FirstOrDefault();
            if (digit.Word is not null)
            {
                if (pending is not null) return null; // two digits in a row
                pending = digit.Value;
                s = s[digit.Word.Length..];
                any = true;
                continue;
            }

            var mult = Multipliers.FirstOrDefault(m => s.StartsWith(m.Word, StringComparison.Ordinal));
            if (mult.Word is null) return null;
            if (mult.Value >= lastMultiplier) return null; // "สิบสิบ", "ร้อยสิบพัน"
            lastMultiplier = mult.Value;
            total += (long)(pending ?? 1) * mult.Value;
            pending = null;
            s = s[mult.Word.Length..];
            any = true;
        }

        if (!any) return null;
        total += pending ?? 0;
        return total is >= 0 and <= 999_999 ? (int)total : null;
    }

    /// <summary>
    /// "[N ไร่] [N งาน] [N [เศษ D ส่วนสิบ] ตารางวา]", the whole of it. The parentheses the deed prints
    /// around it are optional. Missing parts are zero, because the sentence is the full area.
    /// </summary>
    public static (int Rai, int Ngan, decimal SquareWa)? ParseArea(string text)
    {
        var s = new string(text.Where(c => !char.IsWhiteSpace(c) && c is not ('(' or ')')).ToArray());
        if (s.Length == 0) return null;

        int rai = 0, ngan = 0;
        var consumedUnit = false;

        var i = s.IndexOf("ไร่", StringComparison.Ordinal);
        if (i >= 0)
        {
            if (ParseInteger(s[..i]) is not { } r) return null;
            rai = r;
            s = s[(i + "ไร่".Length)..];
            consumedUnit = true;
        }

        i = s.IndexOf("งาน", StringComparison.Ordinal);
        if (i >= 0)
        {
            if (ParseInteger(s[..i]) is not { } n) return null;
            ngan = n;
            s = s[(i + "งาน".Length)..];
            consumedUnit = true;
        }

        decimal wa = 0;
        if (s.Length > 0)
        {
            if (!s.EndsWith("ตารางวา", StringComparison.Ordinal)) return null;
            if (ParseSquareWa(s[..^"ตารางวา".Length]) is not { } w) return null;
            wa = w;
            consumedUnit = true;
        }

        if (!consumedUnit || ngan > 3 || wa >= 400 || rai > 99_999) return null;
        return (rai, ngan, wa);
    }

    // "สิบแปดเศษเก้าส่วนสิบ" = 18 + 9/10. The fraction is tenths or hundredths of a square wa.
    private static decimal? ParseSquareWa(string body)
    {
        if (body.Length == 0) return null;
        var split = body.IndexOf("เศษ", StringComparison.Ordinal);
        var whole = split < 0 ? body : body[..split];
        decimal value = 0;
        if (whole.Length > 0)
        {
            if (ParseInteger(whole) is not { } w) return null;
            value = w;
        }
        else if (split < 0) return null;

        if (split < 0) return value;

        var frac = body[(split + "เศษ".Length)..];
        int denominator;
        if (frac.EndsWith("ส่วนสิบ", StringComparison.Ordinal))
        {
            denominator = 10;
            frac = frac[..^"ส่วนสิบ".Length];
        }
        else if (frac.EndsWith("ส่วนร้อย", StringComparison.Ordinal))
        {
            denominator = 100;
            frac = frac[..^"ส่วนร้อย".Length];
        }
        else return null;

        if (ParseInteger(frac) is not { } numerator || numerator >= denominator) return null;
        return value + (decimal)numerator / denominator;
    }

    /// <summary>Invariant text for a decimal without trailing zeros ("37.2", "40", "0.5").</summary>
    public static string Format(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
