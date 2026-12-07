using System.Text.Json;

namespace Reporting.Application.Models.Sections;

/// <summary>
/// What the appraiser stored for one parameter group on a property: the codes ticked (a bare code on older rows, a JSON
/// array now) and the free text typed for code 99 ("อื่นๆ"). Raw — no option list is needed to read it.
/// </summary>
public sealed record StoredChoice(IReadOnlyList<string> Codes, string? Other)
{
    public static readonly StoredChoice None = new([], null);

    /// <summary>Parses a stored column: null / blank = nothing ticked, "[..]" = a JSON array of codes, anything else = one code.</summary>
    public static StoredChoice Of(string? raw, string? other = null)
    {
        var otherText = string.IsNullOrWhiteSpace(other) ? null : other.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return otherText is null ? None : new StoredChoice([], otherText);

        var s = raw.Trim();
        List<string> codes;
        if (s.StartsWith('['))
        {
            try { codes = JsonSerializer.Deserialize<List<string>>(s) ?? []; }
            catch (JsonException) { codes = [s]; }
        }
        else
            codes = [s];

        return new StoredChoice(codes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct().ToList(), otherText);
    }

    /// <summary>Several rows of one property (titles of a land, ...) printed as one row of boxes: every code ticked on any of them, the other texts joined with ", ".</summary>
    public static StoredChoice Union(IEnumerable<StoredChoice> choices)
    {
        var list = choices.ToList();
        var texts = list.Select(c => c.Other).Where(t => t is not null).Distinct().ToList();
        return new StoredChoice(list.SelectMany(c => c.Codes).Distinct().ToList(), texts.Count == 0 ? null : string.Join(", ", texts));
    }
}

/// <summary>One active TH option of a parameter group (parameter.Parameters).</summary>
public sealed record ParamOption(string Code, string Label, int SeqNo);

/// <summary>One box of a checkbox row. <see cref="IsOther"/> = code 99: the label is the dotted line and <see cref="OtherText"/> the text written on it.</summary>
public sealed class CheckOption
{
    public string Code { get; init; } = "";
    public string Label { get; init; } = "";
    public bool On { get; init; }
    public bool IsOther { get; init; }
    public string? OtherText { get; init; }
}

/// <summary>The boxes of one row, in print order, and the width (mm) the widest one needs, which the template turns into a column count.</summary>
public sealed class CheckGroup
{
    public IReadOnlyList<CheckOption> Items { get; init; } = [];
    public double NeedMm { get; init; }
}
