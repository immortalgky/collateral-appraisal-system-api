using System.Text.RegularExpressions;
using Reporting.Application.Models.Sections;

namespace Reporting.Application.Providers;

/// <summary>
/// Builds the rows of the short-form (ฉบับย่อ) checkbox pages: every ACTIVE TH option of a parameter group, in its own order
/// (SeqNo, then code), code 99 "อื่นๆ" always last, the stored codes ticked. One mapper for every group, so the pages can never
/// disagree on how a stored value is read.
/// </summary>
public static partial class CheckboxRows
{
    private const string OtherCode = "99";

    // Rough mm per Thai character at the page's 9.5pt, plus the box and its gap; what the template divides a row's width by.
    private const double MmPerChar = 1.72;
    private const double BoxMm = 7.5;
    private const int OtherLabelChars = 16;

    /// <summary>Thai vowel signs and tone marks stack on the base letter and take no width.</summary>
    [GeneratedRegex("[ัิ-ฺ็-๎]")]
    private static partial Regex CombiningMarks();

    internal static int VisibleLength(string s) => CombiningMarks().Replace(s, "").Length;

    /// <summary>
    /// The row for one group. Ticked = a stored code that is an active option. A stored code that is NOT an active option any more
    /// (a retired or mistyped one) is kept as an extra ticked box labelled with the raw code, just before "อื่นๆ", so a stored value is never
    /// silently dropped. The 99 text prints only while 99 is ticked (text left in the box after 99 was unticked is stale).
    /// </summary>
    public static CheckGroup Build(IReadOnlyList<ParamOption>? options, StoredChoice? stored)
    {
        stored ??= StoredChoice.None;
        var ticked = stored.Codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ordered = (options ?? [])
            .OrderBy(o => o.Code == OtherCode).ThenBy(o => o.SeqNo).ThenBy(o => o.Code, StringComparer.Ordinal)
            .ToList();
        var known = ordered.Select(o => o.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var items = new List<CheckOption>();
        foreach (var o in ordered.Where(o => o.Code != OtherCode))
            items.Add(new CheckOption { Code = o.Code, Label = o.Label, On = ticked.Contains(o.Code) });
        foreach (var code in stored.Codes.Where(c => !known.Contains(c) && c != OtherCode))
            items.Add(new CheckOption { Code = code, Label = code, On = true });
        // 99 shows up when it is an option, or when it was stored although the group has no such option (the text still has a line to sit on).
        if (known.Contains(OtherCode) || ticked.Contains(OtherCode))
        {
            var on = ticked.Contains(OtherCode);
            items.Add(new CheckOption { Code = OtherCode, Label = "อื่นๆ", On = on, IsOther = true, OtherText = on ? stored.Other : null });
        }

        var widest = items.Count == 0 ? 0 : items.Max(i => i.IsOther ? OtherLabelChars : VisibleLength(i.Label));
        return new CheckGroup { Items = items, NeedMm = widest * MmPerChar + BoxMm };
    }

    /// <summary>One <see cref="CheckGroup"/> per group name; a group the property stored nothing for is an empty row of boxes.</summary>
    public static Dictionary<string, CheckGroup> BuildAll(
        IEnumerable<string> groups,
        IReadOnlyDictionary<string, IReadOnlyList<ParamOption>> options,
        IReadOnlyDictionary<string, StoredChoice> stored) =>
        groups.ToDictionary(g => g, g => Build(options.GetValueOrDefault(g), stored.GetValueOrDefault(g)));
}
