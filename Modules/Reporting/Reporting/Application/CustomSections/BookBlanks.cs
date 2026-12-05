using System.Net;
using System.Text.RegularExpressions;

namespace Reporting.Application.CustomSections;

/// <summary>
/// The fields a book part prints as "-" (no data), read from the part's HTML. Two sources: the BLANK comments of the labelled helpers (vk, vkm, sf_row, sf_fld), and every
/// other element whose whole text is "-" (a bare nz): named by the row label next to it (a table row's th or first cell, a kv row's key), else by the nearest heading before
/// it when it is a paragraph or box. A lone cell of a table with no row label cannot be named and is left out, and so is the summary form (the cover and summary parts).
/// </summary>
internal static class BookBlanks
{
    /// <summary>The labels, distinct, in print order.</summary>
    public static IReadOnlyList<string> Labels(string html, string key) =>
        [.. Find(html, key).OrderBy(f => f.At).Select(f => f.Label).Where(l => l.Length > 0).Distinct()];

    /// <summary>Where the elements that print a named blank start (the index of their opening tag): the "-" elements and the short form's blank rows. The live preview marks these.</summary>
    public static IReadOnlyList<int> Elements(string html, string key) =>
        [.. Find(html, key).Where(f => f.Element >= 0 && f.Label.Length > 0).Select(f => f.Element).Distinct().OrderBy(i => i)];

    private static List<(int At, string Label, int Element)> Find(string html, string key)
    {
        var found = new List<(int At, string Label, int Element)>();
        foreach (Match b in BlankMarker.Matches(html))
        {
            // a short-form row (sf_row) follows its comment directly: the row is the element
            var after = b.Index + b.Length;
            found.Add((b.Index, WebUtility.HtmlDecode(b.Groups["label"].Value).Trim(), html.AsSpan(after).StartsWith("<div class=\"row") ? after : -1));
        }

        if (key is not ("cover" or "summary"))
        {
            var headings = Heading.Matches(html).Select(h => (At: h.Index, Title: Text(h.Groups["inner"].Value))).ToList();
            foreach (Match d in DashNode.Matches(html))
            {
                var row = RowLabel.Match(html[Math.Max(0, d.Index - 300)..d.Index]);
                var label = row.Success ? Text(row.Groups["t"].Value)
                    : d.Groups["tag"].Value is "p" or "div" ? headings.LastOrDefault(h => h.At < d.Index).Title
                    : d.Groups["tag"].Value is "td" ? FirstCell(html, d.Index)
                    : null;
                if (!string.IsNullOrEmpty(label))
                    found.Add((d.Index, label, d.Index));
            }
        }
        return found;
    }

    /// <summary>The text of the first cell of the table row the cell at <paramref name="at"/> is in, when that is another cell ("พื้นที่ห้องชุด | - | - | -"); null otherwise.</summary>
    private static string? FirstCell(string html, int at)
    {
        var row = html.LastIndexOf("<tr", at, StringComparison.Ordinal);
        if (row < 0 || at - row > 2000)
            return null;
        var first = FirstCellText.Match(html, row, at - row);
        return first.Success && first.Index + first.Length <= at ? Text(first.Groups["t"].Value).TrimStart('-', ' ') : null;
    }

    /// <summary>The visible text of an element's inner html: tags dropped, entities decoded, spaces collapsed (the spans of a heading read "2.1 title").</summary>
    private static string Text(string inner) =>
        Spaces.Replace(WebUtility.HtmlDecode(Tags.Replace(inner.Replace("</span><span>", " "), "")), " ").Trim();

    private static readonly Regex Tags = new("<[^>]+>", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private static readonly Regex FirstCellText = new(@"<t[dh][^>]*>(?<t>.*?)</t[dh]>", RegexOptions.Compiled | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static readonly Regex Heading = new(
        @"<div class=""(?:bk-h1|bk-h2[^""]*|bar)""[^>]*>(?<inner>.*?)</div>", RegexOptions.Compiled | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    // an element whose whole text is "-"
    internal static readonly Regex DashNode = new(@"<(?<tag>p|div|span|td|th|li)\b[^>]*>\s*-\s*</\k<tag>>", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    // what labels a "-" cell: the th before it in its table row, the key of a kv row (span.k, or the first span of a machine kv row), or the label of a vk row
    private static readonly Regex RowLabel = new(
        @"(?:<th[^>]*>(?<t>[^<]*)</th>\s*|<span class=""k"">(?<t>[^<]*)</span>|<span class=""l[^""]*"">(?<t>[^<]*)</span><span class=""c[^""]*"">:</span>|<span>(?<t>[^<]*)</span><span>:</span>)\s*$",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    internal static readonly Regex BlankMarker = new(@"<!-- BLANK: (?<label>[^\r\n]*?) -->", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
}
