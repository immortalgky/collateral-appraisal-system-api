using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Reporting.Application.Services;
using Reporting.Infrastructure.Rendering;
using SkiaSharp;

namespace Reporting.Application.CustomSections;

/// <summary>
/// One part of the book as a standalone html page for the report-book editor's live preview (GET /appraisals/{id}/report-book/parts/{key}/html): the part's own
/// html from the book render (no PDF), the fields printed as "-" highlighted, the images embedded, the page laid out at A4 width with the part's margins.
/// The page is only for that preview: the book's PDF never goes through here.
/// With <c>seed</c> it is the starting point of a hand-written section instead (?seed=true): the same html without the blank highlight and without any image, because the
/// editor turns it into its own nodes (headings, tables, rows) and cannot take the book's photos.
/// The pieces the book prints on landscape pages carry <c>data-orientation="landscape"</c> (the <c>.landscape-page</c> element itself, with the classes of the book's context
/// elements it sits in added so it still looks as printed when moved); everything else is portrait.
/// </summary>
internal static class BookPartPreview
{
    // an embedded image is at most this many pixels on its longer side, JPEG, and the page embeds at most this much (base64) in all; the rest get an empty pixel
    private const int MaxEdge = 1024;
    private const int JpegQuality = 72;
    private const long EmbedBudget = 6L * 1024 * 1024;
    private const long MaxFileBytes = 50L * 1024 * 1024;
    private const long MaxDecodeBytes = 128L * 1024 * 1024;
    private const string EmptyPixel = "data:image/gif;base64,R0lGODlhAQABAAAAACH5BAEKAAEALAAAAAABAAEAAAICTAEAOw==";

    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".gif", ".bmp"];

    private static readonly Regex Comments = new(@"<!-- (?:KEY|BLANK): [^\r\n]*? -->", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    // The element the PDF prints on landscape pages (CSS .landscape-page { page: landscape }, @page landscape = A4 landscape) gets the attribute the preview's planner reads; there is
    // no other rule: whatever the book prints landscape is exactly what carries this class. The planner lays such a piece out as a sheet of its own, away from the elements it sits in,
    // and the book's css reaches into it from them (.vm hides the method's section-bar and sets its table size, .bk and .cs set the text size and the editor content's styles): so the
    // piece also carries the classes of those context elements, and its descendants match the same rules wherever it is put. Where it stays, the rules are simply met twice.
    private static readonly Regex DivTag = new(@"<div\b[^>]*>|</div>", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex ClassWord = new("\\bclass=\"(?<c>[^\"]*)\"", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex ClassAttribute = new("\\sclass=\"(?<c>[^\"]*)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly string[] ContextClasses = ["bk", "vm", "cs", "sub-an", "cmp-model"];   // .vm, .sub-an and .cmp-model are the containers whose css hides a method's section-bar / method-banner

    private static string MarkLandscape(string html)
    {
        var open = new List<string[]>();   // the class lists of the divs that are open at this point
        var sb = new StringBuilder();
        var from = 0;
        foreach (Match tag in DivTag.Matches(html))
        {
            if (tag.Value.StartsWith("</", StringComparison.Ordinal))
            {
                if (open.Count > 0)
                    open.RemoveAt(open.Count - 1);
                continue;
            }
            var classes = ClassAttribute.Match(tag.Value) is { Success: true } c ? c.Groups["c"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
            open.Add(classes);
            if (!classes.Contains("landscape-page") || tag.Value.Contains("data-orientation=", StringComparison.Ordinal))
                continue;

            var context = ContextClasses.Where(k => !classes.Contains(k) && open.Take(open.Count - 1).Any(o => o.Contains(k))).ToList();
            var marked = ClassAttribute.Replace(tag.Value, m => $" class=\"{string.Join(' ', classes.Concat(context))}\"", 1);
            sb.Append(html, from, tag.Index - from).Append(marked, 0, marked.Length - 1).Append(" data-orientation=\"landscape\">");
            from = tag.Index + tag.Length;
        }
        return from == 0 ? html : sb.Append(html, from, html.Length - from).ToString();
    }

    private static readonly Regex Images = new(@"<img\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex FileSrc = new("""(?<pre>\ssrc\s*=\s*)(?<q>["'])(?<url>file:[^"']*)\k<q>""", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>
    /// The part with this stable key as one html document, or null when the book does not print it. The appendix and the attachments are a divider followed by one part per
    /// group (and the attached PDFs, which are not previewed): those are joined into the same document. A section merged into the part before it is found through its host.
    /// </summary>
    public static string? Extract(IReadOnlyList<RenderSegment> segments, string key, bool seed = false)
    {
        var parts = new List<string>();
        BookPartKind? kind = null;
        foreach (var html in segments.OfType<HtmlSegment>())
        {
            var k = html.Part?.Meta?.Key;
            if (kind is null)
            {
                if (k == key || html.Part?.Merged?.Any(m => m.Key == key) == true)
                {
                    kind = html.Part?.Kind;
                    parts.Add(Prepare(html.Html, key, seed));
                }
                continue;
            }

            // what follows belongs to the key until the next keyed part: the parts a section opens inside itself (no key of their own, same kind of page), and for the
            // appendix / attachments the parts of their groups
            var inside = k is null ? html.Part?.Kind == kind
                : key is "appendix" or "attach" && (k.StartsWith(BookPartKeys.AppendixGroupPrefix, StringComparison.Ordinal) || k.StartsWith(BookPartKeys.PhotoTopicPrefix, StringComparison.Ordinal));
            if (!inside)
                break;
            parts.Add(Prepare(html.Html, key, seed));
        }
        return parts.Count == 0 ? null : Layout(Join(parts), highlight: !seed);
    }

    /// <summary>The fields printed as "-" (see <see cref="BookBlanks"/>) get the class <c>bk-blank</c>; the KEY and BLANK comments are dropped.</summary>
    private static string Prepare(string html, string key, bool seed)
    {
        var marked = html;
        if (seed)
            marked = Images.Replace(marked, string.Empty);
        else
            foreach (var start in BookBlanks.Elements(html, key).OrderByDescending(i => i))
                marked = AddClass(marked, start);
        return MarkLandscape(Comments.Replace(marked, string.Empty));
    }

    private static string AddClass(string html, int tagStart)
    {
        var end = html.IndexOf('>', tagStart);
        if (end < 0)
            return html;
        var tag = html[tagStart..end];
        var cls = ClassWord.Match(tag);
        var marked = cls.Success
            ? tag[..cls.Groups["c"].Index] + cls.Groups["c"].Value + " bk-blank" + tag[(cls.Groups["c"].Index + cls.Groups["c"].Length)..]
            : tag + " class=\"bk-blank\"";
        return html[..tagStart] + marked + html[end..];
    }

    /// <summary>Where a part of the book starts inside the range: in the PDF every part opens a new page, so the planner of the preview starts a new sheet here. It has no size of its own.</summary>
    internal const string PartBreak = "<div class=\"bk-part-break\" aria-hidden=\"true\"></div>";

    // the first part is a whole document (its head carries the book's styles); the others add their body to it, each after a part break
    private static string Join(List<string> parts)
    {
        if (parts.Count == 1)
            return parts[0];
        var first = parts[0];
        var close = first.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return close < 0 ? first + string.Concat(parts.Skip(1).Select(p => PartBreak + p)) : first[..close] + string.Concat(parts.Skip(1).Select(p => PartBreak + Body(p))) + first[close..];
    }

    private static string Body(string html)
    {
        var open = html.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
        var start = open < 0 ? -1 : html.IndexOf('>', open);
        var close = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return start < 0 || close < start ? html : html[(start + 1)..close];
    }

    /// <summary>The preview's own css, last in the head: a white A4-wide sheet with the margins the printed page has (from the part's pdf-margin comments), a height that is the content's own, the cover and the company letter after it as one page box each, and the highlight of the blanks.</summary>
    private static string Layout(string html, bool highlight)
    {
        var style = $$"""
            <style>/* live preview only */
            html { background:#e5e7eb; height:auto; }
            /* the cover is one printed page: it fills the page's content area (its own css says 100vh, which in a frame that grows to its content never ends) and the logo is placed against it */
            .cover { min-height:calc(297mm - {{PuppeteerPdfRenderer.ResolveTopMargin(html)}} - {{PuppeteerPdfRenderer.ResolveBottomMargin(html)}}); position:relative; border-bottom:1px dashed #94a3b8; }
            .letter { min-height:calc(297mm - {{PuppeteerPdfRenderer.ResolveTopMargin(html)}} - {{PuppeteerPdfRenderer.ResolveBottomMargin(html)}}); border-bottom:1px dashed #94a3b8; }
            body { height:auto; box-sizing:border-box; width:210mm; max-width:100%; margin:0 auto; padding:{{PuppeteerPdfRenderer.ResolveTopMargin(html)}} {{PuppeteerPdfRenderer.ResolveHorizontalMargin(html)}} {{PuppeteerPdfRenderer.ResolveBottomMargin(html)}}; background:#fff; }
            .bk-part-break { display:block; height:0; margin:0; padding:0; border:0; }
            {{(highlight ? ".bk-blank { background:#fde68a !important; outline:1px solid #f59e0b; }" : "")}}
            </style>
            """;
        var head = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return head < 0 ? style + html : html.Insert(head, style);
    }

    /// <summary>
    /// Replaces every <c>src="file://…"</c> (the appendix, the photos, the maps) with the image itself as a data URI, downscaled and re-encoded as a JPEG, so the page needs
    /// nothing from the server (it is shown in a sandboxed frame that sends no cookies). Only image files are read; one that cannot be decoded, or that is over the page's
    /// budget, gets an empty pixel.
    /// </summary>
    public static string InlineImages(string html, ILogger logger)
    {
        var cache = new Dictionary<string, string>(StringComparer.Ordinal);
        long spent = 0;
        return FileSrc.Replace(html, m =>
        {
            var url = m.Groups["url"].Value;
            if (!cache.TryGetValue(url, out var uri))
            {
                uri = Embed(WebUtility.HtmlDecode(url), spent, logger) ?? EmptyPixel;
                spent += uri.Length;
                cache[url] = uri;
            }
            var q = m.Groups["q"].Value;
            return $"{m.Groups["pre"].Value}{q}{uri}{q}";
        });
    }

    private static string? Embed(string url, long spent, ILogger logger)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsFile)
                return null;
            var path = uri.LocalPath;
            if (!ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) || !File.Exists(path) || new FileInfo(path).Length > MaxFileBytes)
                return null;

            using var stream = File.OpenRead(path);
            using var codec = SKCodec.Create(stream);
            if (codec is null)
                return null;

            // decode straight to the smallest size the codec offers that still covers the preview's size, so a big photo is not decoded in full
            var info = codec.Info;
            var scaled = codec.GetScaledDimensions(Math.Min(1f, (float)MaxEdge / Math.Max(info.Width, info.Height)));
            if ((long)scaled.Width * scaled.Height * 4 > MaxDecodeBytes)
                return null;
            using var decoded = SKBitmap.Decode(codec, new SKImageInfo(scaled.Width, scaled.Height));
            if (decoded is null)
                return null;

            using var upright = Upright(decoded, codec.EncodedOrigin);
            var factor = Math.Min(1.0, (double)MaxEdge / Math.Max(upright.Width, upright.Height));
            using var sized = factor < 1
                ? upright.Resize(new SKImageInfo((int)Math.Max(1, upright.Width * factor), (int)Math.Max(1, upright.Height * factor)), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
                : upright.Copy();
            if (sized is null)
                return null;

            // flat on white (the page is white): a transparent map or logo stays readable as a JPEG
            using var flat = new SKBitmap(sized.Width, sized.Height);
            using (var canvas = new SKCanvas(flat))
            {
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(sized, 0, 0);
            }
            using var image = SKImage.FromBitmap(flat);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
            var result = "data:image/jpeg;base64," + Convert.ToBase64String(data.ToArray());
            return spent + result.Length > EmbedBudget ? null : result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or UriFormatException)
        {
            logger.LogWarning(ex, "A preview image could not be embedded");
            return null;
        }
    }

    // a photo's EXIF orientation is lost when it is re-encoded, so it is applied here (the three common turns; mirrored ones are left as they are)
    private static SKBitmap Upright(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        var turn = origin switch { SKEncodedOrigin.RightTop => 90, SKEncodedOrigin.BottomRight => 180, SKEncodedOrigin.LeftBottom => 270, _ => 0 };
        if (turn == 0)
            return bitmap.Copy();
        var swap = turn != 180;
        var turned = new SKBitmap(swap ? bitmap.Height : bitmap.Width, swap ? bitmap.Width : bitmap.Height);
        using var canvas = new SKCanvas(turned);
        canvas.Translate(turned.Width / 2f, turned.Height / 2f);
        canvas.RotateDegrees(turn);
        canvas.Translate(-bitmap.Width / 2f, -bitmap.Height / 2f);
        canvas.DrawBitmap(bitmap, 0, 0);
        return turned;
    }
}
