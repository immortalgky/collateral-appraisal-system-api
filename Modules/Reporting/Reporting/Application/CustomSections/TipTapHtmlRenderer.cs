using System.Net;
using System.Text;
using System.Text.Json;

namespace Reporting.Application.CustomSections;

/// <summary>
/// Turns the TipTap JSON of a custom report-book section into the HTML the book prints. A WHITELIST, never a sanitiser:
/// only the node types listed below are written, in the shapes listed below; every text is HTML-encoded; no attribute of the
/// JSON is ever copied (the few the whitelist reads — heading level, column count, col/row span, photo id, caption — are
/// parsed to numbers / a Guid / encoded text first); an unknown node, mark or attribute is dropped. An image source never comes
/// from the JSON: <c>galleryImage.photoId</c> is looked up in <paramref name="photoSources"/> (the gallery photos of THIS appraisal,
/// resolved by the loader) and a photo that is not there is dropped.
/// </summary>
internal static class TipTapHtmlRenderer
{
    public const int MaxJsonChars = 512 * 1024;
    public const int MaxDepth = 20;
    private const int MaxCaptionChars = 200;
    private const int MaxSpan = 10;
    private const int MaxIndent = 4;
    // The editor's table always spans the A4 sheet's content width (the book's margins: 15mm at the sides, 10mm landscape), in CSS px at 96 dpi:
    // (210 - 2*15)mm and (297 - 2*10)mm. Keep in step with the FE's pageLayout.ts geometry().
    private const double PortraitContentPx = (210 - 2 * 15) * 96 / 25.4;
    private const double LandscapeContentPx = (297 - 2 * 10) * 96 / 25.4;
    private const double MinUnsetColPx = 24;
    private const int MinColWidth = 24;
    private const int MaxColWidth = 1200;

    // Closed sets: the only strings that ever reach a class or a CSS value. Input is matched against them, never copied.
    private static readonly string[] Aligns = ["left", "center", "right", "justify"];

    /// <summary>Every <c>galleryImage.photoId</c> in the document (what the loader has to resolve). Garbage → empty.</summary>
    public static HashSet<Guid> CollectPhotoIds(string? json)
    {
        var ids = new HashSet<Guid>();
        if (Parse(json) is not { } doc)
            return ids;
        using (doc)
            Walk(doc.RootElement, 0, ids);
        return ids;
    }

    /// <summary>True when the doc's first node is a level-1 heading with <c>hideTitle: true</c> (the JSON literal only). Garbage / anything else is false.</summary>
    public static bool HidesTitle(string? json)
    {
        if (Parse(json) is not { } doc)
            return false;
        using (doc)
        {
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object && Type(root) == "doc" && root.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.Array && content.GetArrayLength() > 0 && content[0] is var first
                && Type(first) == "heading" && IntAttr(first, "level") == 1 && Attr(first, "hideTitle") is { ValueKind: JsonValueKind.True };
        }
    }

    /// <summary>The section body as HTML, without its leading level-1 title heading when <paramref name="title"/> is non-empty ("" when the JSON is empty, too big, too deep or not a TipTap document).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S2583:Conditionally executed code should be reachable",
        Justification = "hasPending is set by an orientation pageBreak earlier in the loop; the branch is covered by the mixed-orientation tests in TipTapHtmlRendererTests.")]
    public static string Render(string? json, string? title, bool landscape, IReadOnlyDictionary<Guid, string> photoSources)
    {
        if (Parse(json) is not { } doc)
            return string.Empty;
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Type(root) != "doc" || !root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                return string.Empty;

            var blocks = content.EnumerateArray().ToList();
            // The editor starts every titled doc with the section title as a level-1 heading, and the template already prints the numbered title
            // from Title, so that first heading is skipped. Its text is deliberately NOT compared with Title: the FE derives Title from this heading,
            // so a difference can only be stale data, and printing the heading as well would put the title on the page twice.
            // An untitled page (empty Title, no heading printed by the template) keeps an H1 the user typed at the top.
            if (!string.IsNullOrWhiteSpace(title) && blocks.Count > 0 && Type(blocks[0]) == "heading" && IntAttr(blocks[0], "level") == 1)
                blocks.RemoveAt(0);
            // a page break at the very end would leave a blank page
            while (blocks.Count > 0 && blocks[^1].ValueKind == JsonValueKind.Object && Type(blocks[^1]) == "pageBreak")
                blocks.RemoveAt(blocks.Count - 1);

            // Mixed orientation: a pageBreak that names an orientation starts a new page in it, until the next one that names an orientation. The section's own
            // orientation (the template's wrapper) is the first run's. A run that changes the orientation is wrapped in the element the book already prints landscape
            // pages in (.landscape-page) or, for portrait, its mirror (.portrait-page); the wrapper itself carries the page break, so no plain break is added next to it
            // (no blank page), and a break that names the orientation already in force is just a plain page break. A break with nothing after it prints nothing.
            var sb = new StringBuilder();
            var landscapeNow = landscape;
            var wrapped = false;
            var hasPending = false;        // an orientation break waiting for the next block (breaks in a row collapse into the last one)
            var pendingLandscape = false;
            foreach (var block in blocks)
            {
                if (Type(block) == "pageBreak")
                {
                    if (BreakOrientation(block) is { } want)
                    {
                        hasPending = true;
                        pendingLandscape = want;
                    }
                    else if (!hasPending)
                        Block(block, Parent.Doc, 1, photoSources, landscapeNow ? LandscapeContentPx : PortraitContentPx, sb);   // a plain break right after an orientation break would add a blank page
                    continue;
                }
                if (hasPending)
                {
                    if (pendingLandscape != landscapeNow)
                    {
                        if (wrapped)
                            sb.Append("</div>");
                        sb.Append(pendingLandscape ? "<div class=\"landscape-page\">" : "<div class=\"portrait-page\" data-orientation=\"portrait\">");
                        wrapped = true;
                        landscapeNow = pendingLandscape;
                    }
                    else
                        sb.Append("<div class=\"cs-pb\"></div>");
                    hasPending = false;
                }
                Block(block, Parent.Doc, 1, photoSources, landscapeNow ? LandscapeContentPx : PortraitContentPx, sb);
            }
            if (wrapped)
                sb.Append("</div>");
            return sb.ToString();
        }
    }

    private enum Parent { Doc, Item, Cell }

    // pageBreak.orientation: exactly "landscape" (true) or "portrait" (false); anything else is a plain break
    private static bool? BreakOrientation(JsonElement node) =>
        Attr(node, "orientation") is { ValueKind: JsonValueKind.String } o ? o.GetString() switch { "landscape" => true, "portrait" => false, _ => null } : null;

    private static JsonDocument? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxJsonChars)
            return null;
        try
        {
            return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Type(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;

    private static IEnumerable<JsonElement> Children(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray() : [];

    private static JsonElement? Attr(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("attrs", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty(name, out var v) ? v : null;

    private static int? IntAttr(JsonElement node, string name) => Attr(node, name) switch
    {
        { ValueKind: JsonValueKind.Number } v when v.TryGetInt32(out var n) => n,
        { ValueKind: JsonValueKind.String } v when int.TryParse(v.GetString(), out var n) => n,
        _ => null,
    };

    private static void Walk(JsonElement node, int depth, HashSet<Guid> ids)
    {
        if (depth > MaxDepth)
            return;
        if (Type(node) == "galleryImage" && Attr(node, "photoId") is { ValueKind: JsonValueKind.String } p && Guid.TryParse(p.GetString(), out var id))
            ids.Add(id);
        foreach (var child in Children(node))
            Walk(child, depth + 1, ids);
    }

    // "[" is written as a character reference so a typed [[PAGE:id]] can never be taken for the contents tokens the assembler fills in
    private static string Enc(string? s) => WebUtility.HtmlEncode(s ?? string.Empty).Replace("[", "&#91;", StringComparison.Ordinal);

    private static void Block(JsonElement node, Parent parent, int depth, IReadOnlyDictionary<Guid, string> photos, double contentPx, StringBuilder sb)
    {
        if (depth > MaxDepth)
            return;
        var type = Type(node);
        switch (type)
        {
            case "paragraph":
                sb.Append("<p class=\"cs-p").Append(AlignClass(node));
                if (IntAttr(node, "indent") is { } indent and > 0 and <= MaxIndent)   // out of range: dropped, not clamped
                    sb.Append(" cs-in").Append(indent.ToString(System.Globalization.CultureInfo.InvariantCulture));
                sb.Append("\">");
                var before = sb.Length;
                Inline(node, sb);
                if (sb.Length == before)
                    sb.Append("&nbsp;");
                sb.Append("</p>");
                break;

            case "heading" when parent == Parent.Doc:
                var level = IntAttr(node, "level");
                if (level is 1 or 2)
                {
                    // bar: only the JSON literal true -> the short form's grey section bar (a fixed class; the look is in the CSS)
                    var bar = Attr(node, "bar") is { ValueKind: JsonValueKind.True } ? " cs-bar" : "";
                    sb.Append(level == 1 ? "<div class=\"bk-h2 cs-h" : "<div class=\"bk-h2 sub cs-h cs-h2").Append(bar).Append(AlignClass(node)).Append("\"><span>");
                    Inline(node, sb);
                    sb.Append("</span></div>");
                }
                else
                {
                    sb.Append("<p class=\"cs-p\">");
                    Inline(node, sb);
                    sb.Append("</p>");
                }
                break;

            case "bulletList" or "orderedList" when depth < MaxDepth:
                var tag = type == "bulletList" ? "ul" : "ol";
                sb.Append('<').Append(tag).Append(" class=\"cs-l\"");
                // an ordered list may start above 1 (TipTap's default attribute): written as an integer of our own, 2..9999
                if (type == "orderedList" && IntAttr(node, "start") is { } start and > 1)
                    sb.Append(" start=\"").Append(Math.Min(start, 9999).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('"');
                sb.Append('>');
                foreach (var item in Children(node))
                    if (Type(item) == "listItem")
                    {
                        sb.Append("<li>");
                        foreach (var inner in Children(item))
                            if (Type(inner) is "paragraph" or "bulletList" or "orderedList")
                                Block(inner, Parent.Item, depth + 2, photos, contentPx, sb);
                        sb.Append("</li>");
                    }
                sb.Append("</").Append(tag).Append('>');
                break;

            case "table" when parent == Parent.Doc:
                var rows = Children(node).Where(r => Type(r) == "tableRow").ToList();
                var colgroup = ColGroup(rows.FirstOrDefault(), contentPx);
                var plain = Attr(node, "borderless") is { ValueKind: JsonValueKind.True };   // only the JSON literal true
                sb.Append("<table class=\"vt cs-t").Append(plain ? " cs-t-plain" : "").Append(Attr(node, "compact") is { ValueKind: JsonValueKind.True } ? " cs-compact" : "").Append(colgroup.Length > 0 ? " cs-fixed" : "").Append("\">").Append(colgroup).Append("<tbody>");
                foreach (var row in rows)
                {
                    sb.Append("<tr>");
                    foreach (var cell in Children(row))
                    {
                        var ct = Type(cell);
                        if (ct is not ("tableCell" or "tableHeader"))
                            continue;
                        var cellTag = ct == "tableHeader" ? "th" : "td";
                        sb.Append('<').Append(cellTag);
                        Span(cell, "colspan", sb);
                        Span(cell, "rowspan", sb);
                        sb.Append('>');
                        foreach (var inner in Children(cell))
                            if (Type(inner) is "paragraph" or "bulletList" or "orderedList" or "galleryImage")
                                Block(inner, Parent.Cell, depth + 3, photos, contentPx, sb);
                        sb.Append("</").Append(cellTag).Append('>');
                    }
                    sb.Append("</tr>");
                }
                sb.Append("</tbody></table>");
                break;

            case "pageBreak" when parent == Parent.Doc:
                sb.Append("<div class=\"cs-pb\"></div>");
                break;

            // a single image in a table cell: the same figure as in an image row, its width a percent of the cell's content width
            case "galleryImage" when parent == Parent.Cell:
                AppendFigure(node, photos, "cs-fig cs-fig-cell", sb);
                break;

            case "imageRow" when parent == Parent.Doc:
                ImageRow(node, photos, sb);
                break;

            // anything else — an unknown node, a node in a place the whitelist does not allow — is dropped with its children
        }
    }

    // "" unless the first row carries editor column widths (px). Written as percentages of our own (2 decimals), never as the raw px.
    // Like the editor: the table spans the sheet's content width and the columns without a width (null / 0) share what the set ones leave,
    // equally, never less than MinUnsetColPx each; then everything is normalised to 100%.
    private static string ColGroup(JsonElement row, double contentPx)
    {
        var widths = new List<double?>();
        foreach (var cell in Children(row))
        {
            if (Type(cell) is not ("tableCell" or "tableHeader"))
                continue;
            var span = Math.Clamp(IntAttr(cell, "colspan") ?? 1, 1, MaxSpan);
            var cw = Attr(cell, "colwidth") is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToList() : [];
            var valid = cw.Count == span && cw.All(w => w.ValueKind == JsonValueKind.Number && w.TryGetInt32(out var n) && n is 0 or (>= MinColWidth and <= MaxColWidth));
            for (var i = 0; i < span; i++)
                widths.Add(valid && cw[i].GetInt32() is > 0 and var px ? px : null);   // 0 = unset, like a missing width
        }
        var known = widths.Where(w => w.HasValue).Select(w => w!.Value).ToList();
        if (known.Count == 0)
            return string.Empty;
        var unset = widths.Count - known.Count;
        var each = unset == 0 ? 0 : Math.Max(MinUnsetColPx, Math.Max(0, contentPx - known.Sum()) / unset);
        var total = known.Sum() + each * unset;
        var sb = new StringBuilder("<colgroup>");
        foreach (var w in widths)
            sb.Append("<col style=\"width:").Append(((w ?? each) / total * 100).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)).Append("%\"/>");
        return sb.Append("</colgroup>").ToString();
    }

    // " cs-a-center" etc. from the closed set; "" for null / anything else
    private static string AlignClass(JsonElement node) =>
        Attr(node, "textAlign") is { ValueKind: JsonValueKind.String } v && Aligns.FirstOrDefault(a => a == v.GetString()) is { } a ? " cs-a-" + a : "";

    private static void Span(JsonElement cell, string name, StringBuilder sb)
    {
        if (IntAttr(cell, name) is { } n and > 1)
            sb.Append(' ').Append(name).Append("=\"").Append(Math.Min(n, MaxSpan).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('"');
    }

    // <figure><img/><figcaption/></figure> for one galleryImage. The source is NEVER read from the JSON: photoId is looked up in the photos of THIS appraisal
    // (resolved by the loader), and an image that is not there is dropped. width: an integer percent 10..100 (a JSON number only), written as a fixed style of
    // our own; anything else is dropped (full width).
    private static void AppendFigure(JsonElement image, IReadOnlyDictionary<Guid, string> photos, string figureClass, StringBuilder sb)
    {
        if (Attr(image, "photoId") is not { ValueKind: JsonValueKind.String } p || !Guid.TryParse(p.GetString(), out var id) || !photos.TryGetValue(id, out var src))
            return;
        var pct = Attr(image, "width") is { ValueKind: JsonValueKind.Number } w && w.TryGetInt32(out var n) && n is >= 10 and <= 100 ? n : 0;
        // align: exactly "left" / "right" get a fixed class; "center", null and anything else keep the default (centred)
        var align = Attr(image, "align") is { ValueKind: JsonValueKind.String } al ? al.GetString() switch { "left" => " cs-fig-l", "right" => " cs-fig-r", _ => "" } : "";
        sb.Append("<figure class=\"").Append(figureClass).Append(align).Append(pct > 0 ? " cs-fig-w\" style=\"width:" + pct.ToString(System.Globalization.CultureInfo.InvariantCulture) + "%\">" : "\">");
        sb.Append("<img alt=\"\" src=\"").Append(Enc(src)).Append("\"/>");
        if (Attr(image, "caption") is { ValueKind: JsonValueKind.String } c && c.GetString() is { Length: > 0 } caption)
            sb.Append("<figcaption>").Append(Enc(caption.Length > MaxCaptionChars ? caption[..MaxCaptionChars] : caption)).Append("</figcaption>");
        sb.Append("</figure>");
    }

    private static void ImageRow(JsonElement node, IReadOnlyDictionary<Guid, string> photos, StringBuilder sb)
    {
        var columns = Math.Clamp(IntAttr(node, "columns") ?? 1, 1, 3);
        var figures = new StringBuilder();
        foreach (var image in Children(node))
            if (Type(image) == "galleryImage")
                AppendFigure(image, photos, "cs-fig", figures);
        if (figures.Length > 0)
            sb.Append("<div class=\"cs-img c").Append(columns).Append("\">").Append(figures).Append("</div>");
    }

    private static void Inline(JsonElement node, StringBuilder sb)
    {
        foreach (var child in Children(node))
        {
            switch (Type(child))
            {
                case "text" when child.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String:
                    var (bold, italic, underline, style, dotted) = Marks(child);
                    if (bold) sb.Append("<strong>");
                    if (italic) sb.Append("<em>");
                    if (underline) sb.Append("<u>");
                    if (dotted) sb.Append("<span class=\"cs-dot\">");
                    if (style.Length > 0) sb.Append("<span style=\"").Append(style).Append("\">");
                    sb.Append(Enc(t.GetString()));   // an NBSP survives encoding (&#160;), so NBSP-only dotted text keeps its width
                    if (style.Length > 0) sb.Append("</span>");
                    if (dotted) sb.Append("</span>");
                    if (underline) sb.Append("</u>");
                    if (italic) sb.Append("</em>");
                    if (bold) sb.Append("</strong>");
                    break;
                case "hardBreak":
                    sb.Append("<br/>");
                    break;
                // the short form's box (book-short-funcs sf_box); only a JSON boolean counts, anything else drops the node
                case "checkbox" when Attr(child, "checked") is { ValueKind: JsonValueKind.True or JsonValueKind.False } ck:
                    sb.Append(ck.ValueKind == JsonValueKind.True ? "<i class=\"bx on\"></i>" : "<i class=\"bx\"></i>");
                    break;
            }
        }
    }

    // a canonical point size: "6pt" .. "36pt" in 0.5pt steps, written without trailing zeros ("6.5pt", never "6.50pt", "06pt" or "+6pt")
    private static bool IsPointSize(string s)
    {
        if (!s.EndsWith("pt", StringComparison.Ordinal)) return false;
        var n = s[..^2];
        return n.Length is > 0 and <= 4
            && decimal.TryParse(n, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var v)
            && v is >= 6 and <= 36 && v % 0.5m == 0
            && v.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) == n;
    }

    // fixed "color:#rrggbb;font-size:Npt" built only from a strict #rrggbb colour (written lowercase) and a canonical point size
    private static string TextStyle(JsonElement mark)
    {
        var color = Attr(mark, "color") is { ValueKind: JsonValueKind.String } c ? c.GetString() is { Length: 7 } hex && hex[0] == '#' && hex.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0 ? hex.ToLowerInvariant() : null : null;   // exactly #rrggbb, never a regex "$" (it allows a trailing newline)
        var size = Attr(mark, "fontSize") is { ValueKind: JsonValueKind.String } f ? f.GetString() is { } fs && IsPointSize(fs) ? fs : null : null;
        return (color, size) switch
        {
            (null, null) => string.Empty,
            (not null, null) => "color:" + color,
            (null, not null) => "font-size:" + size,
            _ => "color:" + color + ";font-size:" + size,
        };
    }

    private static (bool Bold, bool Italic, bool Underline, string Style, bool Dotted) Marks(JsonElement text)
    {
        bool bold = false, italic = false, underline = false, dotted = false;
        var style = string.Empty;
        if (text.TryGetProperty("marks", out var marks) && marks.ValueKind == JsonValueKind.Array)
            foreach (var mark in marks.EnumerateArray())
                switch (Type(mark))
                {
                    case "bold": bold = true; break;
                    case "italic": italic = true; break;
                    case "underline": underline = true; break;
                    case "dotted": dotted = true; break;
                    case "textStyle": style = TextStyle(mark); break;
                }
        return (bold, italic, underline, style, dotted);
    }
}
