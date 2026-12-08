using System.Globalization;
using Request.Infrastructure.Ocr;

namespace Request.Application.Features.RequestTitles.OcrPreview;

/// <summary>A label found in OCR text: [Start, End) in the original string, and how many edits away it was.</summary>
internal readonly record struct LabelHit(int Start, int End, int Distance);

/// <summary>
/// Label matching that survives OCR garbling. Labels come out as "เลขทตน๖๑๖" for "เลขที่ดิน", so a label
/// is compared on its consonant/vowel skeleton (tone marks and above/below vowels dropped, spaces
/// dropped) with a small edit distance. This is only ever used to find WHERE a value is; the value
/// itself is then read verbatim and never fuzzy-matched.
/// </summary>
internal static class FuzzyText
{
    /// <summary>Text without non-spacing marks and whitespace, plus where each kept char sat in the original.</summary>
    public static string Skeleton(string text, out int[] map)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        var idx = new List<int>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(c);
            idx.Add(i);
        }

        map = [.. idx];
        return sb.ToString();
    }

    public static string Skeleton(string text) => Skeleton(text, out _);

    /// <summary>
    /// Best occurrence of <paramref name="label"/> (compared as a skeleton) starting within the first
    /// <paramref name="maxStart"/> skeleton characters of <paramref name="text"/>: fewest edits, then earliest.
    /// </summary>
    public static LabelHit? Find(string text, string label, int maxDist, int maxStart = int.MaxValue, Func<string, bool>? accept = null)
    {
        var sk = Skeleton(text, out var map);
        var lab = Skeleton(label);
        LabelHit? best = null;
        for (var s = 0; s < sk.Length && s <= maxStart; s++)
        foreach (var len in new[] { lab.Length, lab.Length + 1, lab.Length - 1 }) // full-length window wins a tie
        {
            if (len < 1 || s + len > sk.Length) continue;
            var d = Distance(lab, sk.AsSpan(s, len));
            if (d > maxDist) continue;
            if (accept is not null && !accept(text[map[s]..(map[s + len - 1] + 1)])) continue;
            if (best is not null && d >= best.Value.Distance) continue;

            // the tone marks written after the last letter belong to the label too
            var end = map[s + len - 1] + 1;
            while (end < text.Length && CharUnicodeInfo.GetUnicodeCategory(text[end]) == UnicodeCategory.NonSpacingMark) end++;
            best = new LabelHit(map[s], end, d);
        }

        return best;
    }

    /// <summary>Levenshtein distance.</summary>
    public static int Distance(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }

        return prev[b.Length];
    }

    /// <summary>
    /// The run of digits right after a label (Thai digits read as Arabic), allowing a few separator
    /// characters in between. Null when the label is not followed by a number: nothing is guessed.
    /// </summary>
    public static string? DigitsAfter(string text, int from, int maxLength = 10) => DigitsAfter(text, from, out _, maxLength);

    /// <param name="end">Index just past the digits, or <paramref name="from"/> when there are none.</param>
    public static string? DigitsAfter(string text, int from, out int end, int maxLength = 10)
    {
        var i = from;
        while (i < text.Length && (char.IsWhiteSpace(text[i]) || ".:,;_|-–—'\"`".Contains(text[i]))) i++;
        var start = i;
        while (i < text.Length && ThaiDigits.IsDigit(text[i])) i++;
        var digits = ThaiDigits.ToArabic(text[start..i]);
        if (digits.Length >= 1 && digits.Length <= maxLength)
        {
            end = i;
            return digits;
        }

        end = from;
        return null;
    }
}
