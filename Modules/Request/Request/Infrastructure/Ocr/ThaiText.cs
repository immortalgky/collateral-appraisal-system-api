using System.Text;
using System.Text.RegularExpressions;

namespace Request.Infrastructure.Ocr;

/// <summary>
/// Port of the model's thai_norm.canonical plus the two small text fixes the line engine applies
/// (fix_scripts, invalid_share). One canonical spelling per rendered Thai string, so the parser can
/// compare text exactly.
/// </summary>
internal static partial class ThaiText
{
    private const string VowelMarks = "ัิีึืฺุู็";
    private const string ToneMarks = "่้๊๋์๎";
    private const char Nikhahit = 'ํ';

    private static readonly Dictionary<int, int> Pua = new()
    {
        [0xF700] = 0x0E10, [0xF701] = 0x0E34, [0xF702] = 0x0E35, [0xF703] = 0x0E36, [0xF704] = 0x0E37,
        [0xF705] = 0x0E48, [0xF706] = 0x0E49, [0xF707] = 0x0E4A, [0xF708] = 0x0E4B, [0xF709] = 0x0E4C,
        [0xF70A] = 0x0E48, [0xF70B] = 0x0E49, [0xF70C] = 0x0E4A, [0xF70D] = 0x0E4B, [0xF70E] = 0x0E4C,
        [0xF70F] = 0x0E0D, [0xF710] = 0x0E31, [0xF711] = 0x0E4D, [0xF712] = 0x0E47, [0xF713] = 0x0E48,
        [0xF714] = 0x0E49, [0xF715] = 0x0E4A, [0xF716] = 0x0E4B, [0xF717] = 0x0E4C, [0xF718] = 0x0E38,
        [0xF719] = 0x0E39, [0xF71A] = 0x0E3A,
    };

    // zero-width space/joiners, word joiner, soft hyphen, BOM
    private static readonly HashSet<int> Drop = [0x200B, 0x200C, 0x200D, 0x2060, 0x00AD, 0xFEFF];

    [GeneratedRegex("[ัิีึืฺุู็่้๊๋์๎ํ]{2,}")]
    private static partial Regex MarkRun();

    [GeneratedRegex("([่-๋]?)ํ([่-๋]?)า")]
    private static partial Regex SaraAm();

    [GeneratedRegex(@"[ \t\f\v]+")]
    private static partial Regex Spaces();

    // A lone Latin W glued to Thai letters is a Thai พ in a bold font; a Latin O or Arabic 0 touching a
    // Thai digit is a Thai zero. Neither pattern occurs in real text.
    [GeneratedRegex(@"(?<![A-Za-z])[Ww](?=\.?[ก-ฮเ-ไ])")]
    private static partial Regex LoneW();

    [GeneratedRegex("(?<=[๐-๙])[Oo0]|[Oo0](?=[๐-๙])")]
    private static partial Regex ZeroInThai();

    public static string Canonical(string? text)
    {
        var sb = new StringBuilder((text ?? "").Length);
        foreach (var ch in text ?? "")
        {
            if (Drop.Contains(ch)) continue;
            if (ch == ' ') sb.Append(' ');
            else if (Pua.TryGetValue(ch, out var mapped)) sb.Append((char)mapped);
            else sb.Append(ch);
        }

        var t = sb.ToString().Normalize(NormalizationForm.FormC);
        t = MarkRun().Replace(t, OrderMarks);
        t = SaraAm().Replace(t, m => m.Groups[1].Value + m.Groups[2].Value + "ำ");
        t = t.Replace("เเ", "แ").Replace("ำำ", "ำ");
        t = t.Replace("\r\n", "\n").Replace('\r', '\n');
        return string.Join("\n", t.Split('\n').Select(l => Spaces().Replace(l, " ").Trim())).Trim();
    }

    // vowel marks first, then tone marks, then nikhahit; a doubled mark renders as one
    private static string OrderMarks(Match m)
    {
        var sorted = m.Value.Select((c, i) => (c, i))
            .OrderBy(x => VowelMarks.Contains(x.c) ? 0 : ToneMarks.Contains(x.c) ? 1 : 2)
            .ThenBy(x => x.i)
            .Select(x => x.c);
        var sb = new StringBuilder();
        foreach (var c in sorted)
            if (sb.Length == 0 || sb[^1] != c)
                sb.Append(c);
        return sb.ToString();
    }

    public static string FixScripts(string text) => ZeroInThai().Replace(LoneW().Replace(text, "พ"), "๐");

    private static bool IsThai(char c) => c >= '฀' && c <= '๿';

    private static bool IsMark(char c) => (c >= 'ั' && c <= 'ื') || c is 'ุ' or 'ู' or 'ฺ'
        or '็' or '่' or '้' or '๊' or '๋' or '์' or 'ํ' or '๎';

    private static bool IsLeading(char c) => c >= 'เ' && c <= 'ไ';

    private static bool IsConsonant(char c) => c >= 'ก' && c <= 'ฮ';

    /// <summary>
    /// Share of Thai characters that break Thai spelling: a mark with no consonant under it, or a
    /// leading vowel not followed by a consonant. Stamps and signatures score high; real text in an
    /// unfamiliar font scores near zero.
    /// </summary>
    public static double InvalidShare(string text)
    {
        int thai = 0, bad = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (!IsThai(ch)) continue;
            thai++;
            var prev = i > 0 ? text[i - 1] : ' ';
            if (IsMark(ch) && !(IsConsonant(prev) || (IsMark(prev) && i >= 2 && IsConsonant(text[i - 2]))))
                bad++;
            else if (IsLeading(ch) && !(i + 1 < text.Length && IsConsonant(text[i + 1])))
                bad++;
        }

        return thai == 0 ? 0 : (double)bad / thai;
    }
}
