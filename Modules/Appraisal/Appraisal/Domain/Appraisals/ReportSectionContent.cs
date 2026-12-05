using System.Text;
using System.Text.Json;

namespace Appraisal.Domain.Appraisals;

/// <summary>
/// Validates the TipTap document stored in <see cref="AppraisalReportSection.ContentJson"/>.
/// Whitelist only: unknown node types, marks and attributes are rejected (the text itself is data - Reporting
/// HTML-encodes it - so "&lt;script&gt;" inside a text node is allowed). Throws <see cref="DomainException"/> (400).
/// </summary>
public static class ReportSectionContent
{
    public const int MaxBytes = 512 * 1024;
    public const int MaxDepth = 20;
    public const int MaxCaptionLength = 200;
    public const int MaxSpan = 10;

    // Which node may sit directly inside which: exactly what the Reporting renderer prints, so nothing is saved that would silently drop out of the book.
    // A node type that is not a key (hardBreak, pageBreak, checkbox, galleryImage, text) is a leaf. Keep in step with TipTapHtmlRenderer.
    private static readonly string[] Inline = ["text", "hardBreak", "checkbox"];
    private static readonly string[] Blocks = ["paragraph", "bulletList", "orderedList"];
    private static readonly Dictionary<string, string[]> Children = new()
    {
        ["doc"] = ["paragraph", "heading", "bulletList", "orderedList", "table", "pageBreak", "imageRow"],
        ["paragraph"] = Inline,
        ["heading"] = Inline,
        ["bulletList"] = ["listItem"],
        ["orderedList"] = ["listItem"],
        ["listItem"] = Blocks,
        ["table"] = ["tableRow"],
        ["tableRow"] = ["tableCell", "tableHeader"],
        ["tableCell"] = [.. Blocks, "galleryImage"],      // a single image (or several stacked) in a cell; no imageRow, table, heading or pageBreak
        ["tableHeader"] = [.. Blocks, "galleryImage"],
        ["imageRow"] = ["galleryImage"],
    };

    private static readonly HashSet<string> NodeKeys = ["type", "content", "attrs", "marks", "text"];
    private static readonly HashSet<string> Marks = ["bold", "italic", "underline", "dotted"];

    // Alignment / font sizes: closed sets, and a colour is exactly #rrggbb, so nothing else can ever reach a CSS value.
    private static readonly HashSet<string> Aligns = ["left", "center", "right", "justify"];
    public const int MaxIndent = 4;
    public const int MinColWidth = 24;   // an entry may also be 0 = "unset" (TipTap's value for a merged / unresized column)
    public const int MaxColWidth = 1200;

    public static void Validate(string? contentJson)
    {
        if (string.IsNullOrWhiteSpace(contentJson))
            throw Bad("ContentJson is required.");
        if (Encoding.UTF8.GetByteCount(contentJson) > MaxBytes)
            throw Bad($"ContentJson must not exceed {MaxBytes / 1024} KB.");

        JsonDocument doc;
        try
        {
            // Parser guard only (stack safety); the node-depth limit is checked below.
            doc = JsonDocument.Parse(contentJson, new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            throw Bad("ContentJson is not valid JSON, or is nested too deeply.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Type(root) != "doc")
                throw Bad("ContentJson root must be a 'doc' node.");
            Node(root, 1, parent: null);
        }
    }

    private static void Node(JsonElement node, int depth, string? parent, bool firstOfDoc = false)
    {
        if (depth > MaxDepth) throw Bad($"ContentJson is nested deeper than {MaxDepth} levels.");
        if (node.ValueKind != JsonValueKind.Object) throw Bad("Every content item must be an object.");

        foreach (var p in node.EnumerateObject())
            if (!NodeKeys.Contains(p.Name)) throw Bad($"Unknown node property '{p.Name}'.");

        var type = Type(node) ?? throw Bad("A node has no 'type'.");
        if (parent is not null && !(Children.TryGetValue(parent, out var allowed) && allowed.Contains(type)))
            throw Bad($"'{type}' is not allowed inside '{parent}'.");
        node.TryGetProperty("attrs", out var attrs);
        node.TryGetProperty("content", out var content);

        switch (type)
        {
            case "doc" when parent is null:
            case "hardBreak" or "bulletList" or "listItem" or "tableRow":
                NoAttrs(type, attrs);
                break;
            case "checkbox":
                OnlyAttrs(type, attrs, "checked", ("checked", v => v.ValueKind is JsonValueKind.True or JsonValueKind.False));
                break;
            case "pageBreak":
                // orientation: the page the break starts is landscape / portrait (null or absent = a plain break, same orientation)
                OnlyAttrs(type, attrs, null, ("orientation", v => Null(v) || (v.ValueKind == JsonValueKind.String && v.GetString() is "landscape" or "portrait")));
                break;
            case "table":
                OnlyAttrs(type, attrs, null, ("borderless", v => Null(v) || v.ValueKind == JsonValueKind.True),   // true = a plain label | value layout, no borders
                    ("compact", v => Null(v) || v.ValueKind == JsonValueKind.True));       // true = tight rows like the book's own data tables
                break;
            case "paragraph":
                OnlyAttrs(type, attrs, null, ("textAlign", Align), ("indent", v => Null(v) || Int(v, 0, MaxIndent)));
                break;
            case "orderedList":
                OnlyAttrs(type, attrs, null, ("start", v => Int(v, 1, 9999) || Null(v)));
                break;
            case "heading":
                OnlyAttrs(type, attrs, "level", ("level", v => Int(v, 1, 2)), ("textAlign", Align), ("bar", v => Null(v) || v.ValueKind == JsonValueKind.True),
                    ("hideTitle", v => Null(v) || v.ValueKind == JsonValueKind.True));
                // hideTitle = true is the title line's own flag: only on the doc's first node, a level-1 heading (null is the same as absent, anywhere)
                if (attrs.ValueKind == JsonValueKind.Object && attrs.TryGetProperty("hideTitle", out var hide) && hide.ValueKind == JsonValueKind.True
                    && !(firstOfDoc && attrs.TryGetProperty("level", out var lv) && lv.GetInt32() == 1))
                    throw Bad("'hideTitle' is only allowed on the document's first node, a level-1 heading.");
                break;
            case "tableHeader" or "tableCell":
                OnlyAttrs(type, attrs, null, ("colspan", v => Int(v, 1, MaxSpan)), ("rowspan", v => Int(v, 1, MaxSpan)),
                    ("colwidth", v => Null(v) || (v.ValueKind == JsonValueKind.Array && v.EnumerateArray().All(w => Int(w, 0, 0) || Int(w, MinColWidth, MaxColWidth)))));
                // one width per spanned column
                if (attrs.ValueKind == JsonValueKind.Object && attrs.TryGetProperty("colwidth", out var cw) && cw.ValueKind == JsonValueKind.Array)
                {
                    var span = attrs.TryGetProperty("colspan", out var cs) ? cs.GetInt32() : 1;
                    if (cw.GetArrayLength() != span) throw Bad($"'{type}' colwidth must have one entry per spanned column.");
                }
                break;
            case "imageRow":
                OnlyAttrs(type, attrs, "columns", ("columns", v => Int(v, 1, 3)));
                break;
            case "galleryImage":
                OnlyAttrs(type, attrs, "photoId",
                    ("photoId", v => v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out _)),
                    ("caption", v => Null(v) || (v.ValueKind == JsonValueKind.String && v.GetString()!.Length <= MaxCaptionLength)),
                    ("width", v => Null(v) || Int(v, 10, 100)),   // percent of the image's slot / cell
                    ("align", v => Null(v) || (v.ValueKind == JsonValueKind.String && v.GetString() is "left" or "center" or "right")));   // inside that frame; null = center
                break;
            case "text":
                NoAttrs(type, attrs);
                if (!node.TryGetProperty("text", out var t) || t.ValueKind != JsonValueKind.String)
                    throw Bad("A text node needs a string 'text'.");
                if (content.ValueKind != JsonValueKind.Undefined) throw Bad("A text node cannot have content.");
                MarkList(node);
                return;
            default:
                throw Bad($"Node type '{type}' is not allowed.");
        }

        if (type != "text" && node.TryGetProperty("text", out _)) throw Bad($"'{type}' cannot have text.");
        if (node.TryGetProperty("marks", out _)) throw Bad($"'{type}' cannot have marks.");

        if (content.ValueKind == JsonValueKind.Undefined || content.ValueKind == JsonValueKind.Null) return;
        if (content.ValueKind != JsonValueKind.Array) throw Bad("'content' must be an array.");
        if (type is "hardBreak" or "pageBreak" or "galleryImage" or "checkbox" && content.GetArrayLength() > 0)
            throw Bad($"'{type}' cannot have content.");

        var index = 0;
        foreach (var child in content.EnumerateArray())
        {
            Node(child, depth + 1, type, firstOfDoc: type == "doc" && index++ == 0);
        }
    }

    private static void MarkList(JsonElement node)
    {
        if (!node.TryGetProperty("marks", out var marks) || marks.ValueKind == JsonValueKind.Null) return;
        if (marks.ValueKind != JsonValueKind.Array) throw Bad("'marks' must be an array.");
        foreach (var m in marks.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object) throw Bad("A mark must be an object.");
            var mt = Type(m);
            var isStyle = mt == "textStyle";
            foreach (var p in m.EnumerateObject())
                if (p.Name != "type" && !(isStyle && p.Name == "attrs")) throw Bad($"Unknown mark property '{p.Name}'.");
            if (mt is null || !(isStyle || Marks.Contains(mt)))
                throw Bad($"Mark '{mt}' is not allowed (bold, italic, underline, dotted, textStyle only).");
            if (isStyle)
            {
                m.TryGetProperty("attrs", out var a);
                OnlyAttrs(mt!, a, null, ("color", v => Null(v) || (v.ValueKind == JsonValueKind.String && IsHexColor(v.GetString()!))),
                    ("fontSize", v => Null(v) || (v.ValueKind == JsonValueKind.String && IsPointSize(v.GetString()!))));
            }
        }
    }

    private static string? Type(JsonElement e) =>
        e.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;

    // exactly "#" + 6 hex digits (a hand-rolled check: a regex "$" would also let a trailing newline through)
    private static bool IsHexColor(string s) => s.Length == 7 && s[0] == '#' && s.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    // a canonical point size: "6pt" .. "36pt" in 0.5pt steps, written without trailing zeros ("6.5pt", never "6.50pt", "06pt" or "+6pt")
    private static bool IsPointSize(string s)
    {
        if (!s.EndsWith("pt", StringComparison.Ordinal)) return false;
        var n = s[..^2];
        return n.Length is > 0 and <= 4
            && double.TryParse(n, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var v)
            && v is >= 6 and <= 36 && v * 2 == Math.Floor(v * 2)
            && v.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) == n;
    }

    private static bool Null(JsonElement v) => v.ValueKind == JsonValueKind.Null;

    private static bool Align(JsonElement v) =>
        Null(v) || (v.ValueKind == JsonValueKind.String && Aligns.Contains(v.GetString()!));

    private static bool Int(JsonElement v, int min, int max) =>
        v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) && i >= min && i <= max;

    private static void NoAttrs(string type, JsonElement attrs)
    {
        if (attrs.ValueKind == JsonValueKind.Undefined || attrs.ValueKind == JsonValueKind.Null) return;
        if (attrs.ValueKind == JsonValueKind.Object && !attrs.EnumerateObject().Any()) return;
        throw Bad($"'{type}' does not take attributes.");
    }

    // rules: (key, validator) ...; an attr key that is not listed, or fails its validator, is rejected.
    private static void OnlyAttrs(string type, JsonElement attrs, string? requiredKey, params (string Key, Func<JsonElement, bool> Ok)[] ruleList)
    {
        var rules = ruleList.ToDictionary(r => r.Key, r => r.Ok);
        var must = requiredKey;

        var seen = false;
        if (attrs.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in attrs.EnumerateObject())
            {
                if (!rules.TryGetValue(p.Name, out var ok))
                    throw Bad($"Attribute '{p.Name}' is not allowed on '{type}'.");
                if (!ok(p.Value)) throw Bad($"Attribute '{p.Name}' of '{type}' has an invalid value.");
                if (p.Name == must) seen = true;
            }
        }
        else if (attrs.ValueKind != JsonValueKind.Undefined && attrs.ValueKind != JsonValueKind.Null)
            throw Bad($"'attrs' of '{type}' must be an object.");

        if (must is not null && !seen) throw Bad($"'{type}' requires attribute '{must}'.");
    }

    private static DomainException Bad(string message) => new($"Invalid report section content: {message}");
}
