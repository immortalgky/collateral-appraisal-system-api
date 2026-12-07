using Reporting.Application.Services;
using Reporting.Infrastructure.Templates;
using Scriban;
using Scriban.Runtime;

namespace Reporting.Infrastructure.Rendering;

/// <summary>
/// Renders a Scriban HTML template against a model and splits the result at
/// <c>&lt;!-- SLOT: name --&gt;</c> markers into ordered <see cref="RenderSegment"/>s.
///
/// How slot splitting works:
///   1. The template is rendered entirely by Scriban first (substitutions, loops, etc.)
///   2. The rendered HTML string is then split on <c>&lt;!-- SLOT: {name} --&gt;</c>
///      tokens (case-sensitive).
///   3. Each HTML chunk BEFORE a SLOT marker becomes an <see cref="HtmlSegment"/>.
///   4. Each SLOT marker becomes an <see cref="AttachmentSlotSegment"/> whose
///      DocumentIds are looked up from the model's AttachmentsBySlot dictionary.
///   5. If no SLOT markers exist, one <see cref="HtmlSegment"/> is returned.
///
/// CSS page-break: the template itself should inject <c>page-break-before: always</c>
/// on any element that must start a new PDF page (already included in the v1 template).
/// </summary>
internal sealed class ScribanTemplateRenderer(
    ILogger<ScribanTemplateRenderer> logger) : ITemplateRenderer
{
    // Regex-free split: we look for literal <!-- SLOT: xxx --> tokens.
    private const string SlotPrefix = "<!-- SLOT: ";
    private const string PartPrefix = "<!-- PART: ";
    private const string CaptionPrefix = "<!-- CAPTION: ";
    private const string KeyPrefix = "<!-- KEY: ";
    private const string SlotSuffix = " -->";

    public async Task<IReadOnlyList<RenderSegment>> RenderAsync(
        string templateHtml,
        object model,
        CancellationToken cancellationToken)
    {
        var renderedHtml = await RenderRawAsync(templateHtml, model, cancellationToken);

        // ── Extract attachment slot map from model ────────────────────────────
        var attachmentsBySlot = ExtractAttachmentsBySlot(model);

        // ── Split on <!-- SLOT: name --> markers ──────────────────────────────
        return SplitIntoSegments(renderedHtml, attachmentsBySlot);
    }

    public async Task<string> RenderRawAsync(
        string templateHtml,
        object model,
        CancellationToken cancellationToken)
    {
        // ── Build Scriban script context ─────────────────────────────────────
        var template = Template.Parse(templateHtml);

        if (template.HasErrors)
        {
            var errors = string.Join("; ", template.Messages.Select(m => m.ToString()));
            logger.LogError("Scriban template parse errors: {Errors}", errors);
            throw new InvalidOperationException($"Template parse failed: {errors}");
        }

        // Materialise the model into a ScriptObject graph with ALL string values
        // HTML-encoded. Scriban does NOT auto-escape, and the rendered HTML is loaded
        // by real headless Chromium — so DB-sourced free text (customer/owner names,
        // committee comments) must be encoded here, at the single chokepoint, to prevent
        // stored-XSS / layout corruption. Numbers/dates/bools pass through unchanged so
        // math.format / thai.date keep working.
        var scriptObject = new ScriptObject();
        scriptObject.Add("model", ToScriptValue(model));
        // `thai` helper object: thai.baht_text / thai.date / thai.date_short.
        scriptObject.Add("thai", ThaiScribanFunctions.Create());

        var context = new TemplateContext
        {
            MemberRenamer = StandardMemberRenamer.Rename,
            // Enables {{ include 'partials/...' }} — lets composite reports share sections.
            TemplateLoader = new FilePartialTemplateLoader(),
            // Scriban defaults to 1000 iterations per loop, which is a template-authoring
            // guard, not a report limit: a block/project legitimately lists every unit it
            // owns and real projects already exceed 1,600.
            // The budget is per loop STATEMENT but is not reset when an enclosing loop
            // re-enters it, so for the book report's nested loops (section-appendix's
            // for-group/for-image, section-comparison's for-table/for-row/for-value) 100,000
            // is the total across every pass, not the count of any one pass. Still orders of
            // magnitude above anything real, and it throws with the limit in the message —
            // so a report that ever outgrows it fails loudly rather than arriving short.
            LoopLimit = 100_000,
            // Scriban also caps the RENDERED OUTPUT (LimitToString, default 1 MiB) and — unlike
            // the loop limit — it does not throw: it stops writing mid-token, appends "...", and
            // returns success. The truncated HTML then sails through PDF assembly and reaches the
            // user looking complete, just short: once the loop limit above was raised, the block
            // form silently dropped units 157–1,614 and the job still reported success.
            // Content inside an {{ include }} is charged to the budget more than once, so the
            // real ceiling is far below 1 MiB of finished document and cannot be derived from
            // the document's size — measured on that report, 1 MiB was spent by ~120 KB of
            // output. Disable it and let LoopLimit above be the guard: that one bounds the
            // INPUT, which we can reason about, and fails loudly instead of shipping half a
            // report.
            LimitToString = 0
        };
        // Pin formatting culture so math.format separators are deterministic across
        // servers regardless of the host/request locale (invariant = "1,234,567.89").
        context.PushCulture(System.Globalization.CultureInfo.InvariantCulture);
        context.PushGlobal(scriptObject);

        return await template.RenderAsync(context);
    }

    /// <summary>
    /// Recursively converts a model object graph into Scriban values, HTML-encoding every
    /// string. POCO properties are renamed to snake_case; numbers/dates/bools/Guids pass
    /// through so template formatting (math.format, thai.date) still works. Lists become
    /// ScriptArray (so <c>.size</c> and for-loops work); dictionaries become ScriptObject.
    /// </summary>
    private static object? ToScriptValue(object? value)
    {
        if (value is null)
            return null;
        if (value is string s)
            return System.Net.WebUtility.HtmlEncode(s);
        // markup the custom-section renderer already made safe (whitelist + encoded text): the one thing that is not encoded again
        if (value is Reporting.Application.CustomSections.RawHtml raw)
            return raw.Value;
        if (value is bool or char
            or sbyte or byte or short or ushort or int or uint or long or ulong
            or float or double or decimal
            or DateTime or DateTimeOffset or TimeSpan or Guid or Enum)
            return value;

        if (value is System.Collections.IDictionary dict)
        {
            var obj = new ScriptObject();
            foreach (System.Collections.DictionaryEntry e in dict)
                obj[Convert.ToString(e.Key) ?? string.Empty] = ToScriptValue(e.Value);
            return obj;
        }

        if (value is System.Collections.IEnumerable seq)
        {
            var arr = new ScriptArray();
            foreach (var item in seq)
                arr.Add(ToScriptValue(item));
            return arr;
        }

        // Plain POCO — expose each readable property under its snake_case name.
        var script = new ScriptObject();
        foreach (var prop in value.GetType().GetProperties(
                     System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
                continue;
            script[StandardMemberRenamer.Rename(prop)] = ToScriptValue(prop.GetValue(value));
        }
        return script;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<Guid>> ExtractAttachmentsBySlot(object model)
    {
        // Use reflection to find a property named AttachmentsBySlot on the model.
        var prop = model.GetType().GetProperty("AttachmentsBySlot");
        if (prop?.GetValue(model) is IReadOnlyDictionary<string, IReadOnlyList<Guid>> dict)
            return dict;
        return new Dictionary<string, IReadOnlyList<Guid>>();
    }

    private static IReadOnlyList<RenderSegment> SplitIntoSegments(
        string renderedHtml,
        IReadOnlyDictionary<string, IReadOnlyList<Guid>> attachmentsBySlot)
    {
        var segments = new List<RenderSegment>();
        var remaining = renderedHtml.AsSpan();

        // The assembler renders EVERY HtmlSegment as its own standalone PDF, so each one must be
        // a complete document. Splitting on SLOT markers leaves only the first chunk carrying the
        // original <head> — every later fragment would render with NO stylesheet, so an appendix
        // image would fall back to its intrinsic pixel size and overflow (and be clipped by) the
        // page. Re-attach the document shell to those fragments.
        var (prelude, epilogue) = ExtractDocumentShell(renderedHtml);

        // A template that uses PART markers (the appraisal book) is cut into parts: everything before the first
        // marker is only the document shell (doctype, <head> styles, <body>), carried to every part but never
        // rendered on its own — otherwise the stylesheet text would count as a page of content.
        var partsMode = renderedHtml.Contains(PartPrefix, StringComparison.Ordinal);
        var isFirstHtmlChunk = !partsMode;
        BookPart? current = null;

        void AddHtml(string html)
        {
            if (partsMode && current is null)
                return;
            if (!HasRenderableContent(html))
                return;

            var part = current;
            if (partsMode && part is not null && ParseKey(html, part.Id) is { } meta)
            {
                part = part with { Meta = meta };

                // A custom section that does not start a new page continues the part before it (one PDF, so the text really flows on):
                // only onto a plain body part (not a captioned image group, not an attachment slot).
                if (meta.Merge && segments.Count > 0 && segments[^1] is HtmlSegment { Part: { Kind: BookPartKind.Body, Caption: null } hostPart } host
                    && hostPart.Meta is not null && host.Html.EndsWith(epilogue, StringComparison.Ordinal))
                {
                    segments[^1] = new HtmlSegment(
                        host.Html[..^epilogue.Length] + html + epilogue,
                        hostPart with { Merged = [.. hostPart.Merged ?? [], meta] });
                    return;
                }
            }

            // The first chunk already opens the document; later ones need the shell re-applied.
            segments.Add(new HtmlSegment(
                isFirstHtmlChunk ? html + epilogue : prelude + html + epilogue, part));
            isFirstHtmlChunk = false;
        }

        while (true)
        {
            var slotStart = remaining.IndexOf(SlotPrefix, StringComparison.Ordinal);
            var partStart = remaining.IndexOf(PartPrefix, StringComparison.Ordinal);
            if (slotStart < 0 && partStart < 0)
            {
                // No more markers — everything remaining is an HTML fragment
                AddHtml(remaining.ToString());
                break;
            }

            var isPart = partStart >= 0 && (slotStart < 0 || partStart < slotStart);
            var markerStart = isPart ? partStart : slotStart;

            // Emit the HTML up to the marker
            AddHtml(remaining[..markerStart].ToString());

            if (isPart)
            {
                remaining = remaining[(markerStart + PartPrefix.Length)..];
                var partEnd = remaining.IndexOf(SlotSuffix, StringComparison.Ordinal);
                if (partEnd < 0)
                    break; // Malformed marker — stop processing

                current = ParsePart(remaining[..partEnd].ToString());
                remaining = remaining[(partEnd + SlotSuffix.Length)..];

                // An optional <!-- CAPTION: text --> right after the PART marker: the title block stamped on every page of the part.
                if (remaining.StartsWith(CaptionPrefix, StringComparison.Ordinal) && remaining.IndexOf(SlotSuffix, StringComparison.Ordinal) is > 0 and var capEnd)
                {
                    var partCaption = remaining[CaptionPrefix.Length..capEnd].ToString().Trim();
                    if (partCaption.Length > 0)
                        current = current with { Caption = partCaption };
                    remaining = remaining[(capEnd + SlotSuffix.Length)..];
                }
                continue;
            }

            // Parse the slot name
            remaining = remaining[(markerStart + SlotPrefix.Length)..];
            var slotEnd = remaining.IndexOf(SlotSuffix, StringComparison.Ordinal);
            if (slotEnd < 0)
                break; // Malformed marker — stop processing

            var slotName = remaining[..slotEnd].ToString().Trim();
            remaining = remaining[(slotEnd + SlotSuffix.Length)..];

            // An optional <!-- CAPTION: text --> right after the marker: printed on the slot's first PDF page.
            string? caption = null;
            if (remaining.StartsWith(CaptionPrefix, StringComparison.Ordinal))
            {
                var capEnd = remaining.IndexOf(SlotSuffix, StringComparison.Ordinal);
                if (capEnd > 0)
                {
                    caption = remaining[CaptionPrefix.Length..capEnd].ToString().Trim();
                    remaining = remaining[(capEnd + SlotSuffix.Length)..];
                }
            }

            // An optional <!-- KEY: … --> after that (book only): the appendix / photo-topic group (stable key and heading) this slot's pages belong to.
            BookPartMeta? slotMeta = null;
            if (remaining.StartsWith(KeyPrefix, StringComparison.Ordinal) && remaining.IndexOf(SlotSuffix, StringComparison.Ordinal) is > 0 and var keyEnd)
            {
                slotMeta = ParseKey(remaining[..(keyEnd + SlotSuffix.Length)].ToString(), null);
                remaining = remaining[(keyEnd + SlotSuffix.Length)..];
            }

            var documentIds = attachmentsBySlot.TryGetValue(slotName, out var ids)
                ? ids
                : Array.Empty<Guid>();

            segments.Add(new AttachmentSlotSegment(slotName, documentIds, string.IsNullOrEmpty(caption) ? null : caption, slotMeta));
        }

        // Always return at least one segment so the assembler has something to work with
        if (segments.Count == 0)
            segments.Add(new HtmlSegment("<html><body></body></html>"));

        return segments.AsReadOnly();
    }

    private static readonly System.Text.RegularExpressions.Regex KeyMarker = new(
        @"<!-- KEY: (?<key>[^|<>]*)\|(?<no>[^|<>]*)\|(?<flags>[^|<>]*)\|(?<title>[^\r\n]*?) -->",
        System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>The first <c>&lt;!-- KEY: … --&gt;</c> comment of a part's HTML (see <see cref="BookPartMeta"/>); null when the template wrote none.</summary>
    internal static BookPartMeta? ParseKey(string html, string? partId)
    {
        var m = KeyMarker.Match(html);
        if (!m.Success || m.Groups["key"].Value.Length == 0)
            return null;

        var flags = m.Groups["flags"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // the number is printed as "7" or "7." (the conclusion's own heading text); only its digits matter
        var digits = new string(m.Groups["no"].Value.TakeWhile(char.IsDigit).ToArray());
        return new BookPartMeta(
            m.Groups["key"].Value,
            int.TryParse(digits, out var n) ? n : null,
            System.Net.WebUtility.HtmlDecode(m.Groups["title"].Value),
            flags.Contains("merge"),
            flags.FirstOrDefault(f => f.StartsWith("replaces=", StringComparison.Ordinal))?["replaces=".Length..],
            partId,
            Reporting.Application.CustomSections.BookBlanks.Labels(html, m.Groups["key"].Value) is { Count: > 0 } blanks ? blanks : null);
    }

    /// <summary>"raw", "front" or "body", optionally followed by an id: <c>body s1</c>. Anything else counts as raw
    /// (no chrome, no number) so a typo in a template can never put a running header on the bank's pasted pages.</summary>
    private static BookPart ParsePart(string marker)
    {
        var words = marker.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var kind = words.Length > 0 ? words[0].ToLowerInvariant() switch
        {
            "front" => BookPartKind.Front,
            "body" => BookPartKind.Body,
            _ => BookPartKind.Raw
        } : BookPartKind.Raw;
        return new BookPart(kind, words.Length > 1 ? words[1] : null);
    }

    /// <summary>
    /// Splits the rendered document into the shell that must wrap every standalone fragment:
    /// everything up to and including the opening <c>&lt;body&gt;</c> tag (doctype, &lt;html&gt;,
    /// and critically the &lt;head&gt; with the stylesheet), plus the matching closing tags.
    /// Returns empty strings when the template has no &lt;body&gt; (a bare fragment template),
    /// in which case fragments are emitted unchanged.
    /// </summary>
    private static (string Prelude, string Epilogue) ExtractDocumentShell(string renderedHtml)
    {
        var bodyStart = renderedHtml.IndexOf("<body", StringComparison.OrdinalIgnoreCase);
        if (bodyStart < 0)
            return (string.Empty, string.Empty);

        var bodyTagEnd = renderedHtml.IndexOf('>', bodyStart);
        if (bodyTagEnd < 0)
            return (string.Empty, string.Empty);

        return (renderedHtml[..(bodyTagEnd + 1)], "</body></html>");
    }

    /// <summary>
    /// True if the HTML fragment has visible content worth rendering to a PDF page.
    /// Fragments that are only whitespace or bare closing/structural tags (e.g. the
    /// trailing <c>&lt;/body&gt;&lt;/html&gt;</c> after the last SLOT marker) are skipped
    /// so they don't produce an empty trailing page.
    /// </summary>
    // Static compiled Regex instances with a 1-second match timeout (ReDoS hardening — S6444).
    private static readonly System.Text.RegularExpressions.Regex _mediaTagRegex =
        new(@"<(img|svg|canvas)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled,
            TimeSpan.FromSeconds(1));

    private static readonly System.Text.RegularExpressions.Regex _htmlTagRegex =
        new(@"<[^>]*>",
            System.Text.RegularExpressions.RegexOptions.Compiled,
            TimeSpan.FromSeconds(1));

    private static bool HasRenderableContent(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return false;

        // Media tags carry visible content with no text (e.g. an image-only appendix page).
        if (_mediaTagRegex.IsMatch(html))
            return true;

        // Strip tags; if nothing but whitespace remains, there's no visible text.
        var withoutTags = _htmlTagRegex.Replace(html, string.Empty);
        return !string.IsNullOrWhiteSpace(withoutTags);
    }
}

/// <summary>
/// Renames C# PascalCase members to snake_case for Scriban template access.
/// e.g. CustomerName → customer_name, LoanAmount → loan_amount.
/// </summary>
file static class StandardMemberRenamer
{
    public static string Rename(System.Reflection.MemberInfo member)
    {
        // Convert PascalCase to snake_case
        var name = member.Name;
        var sb = new System.Text.StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c) && i > 0)
                sb.Append('_');
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}
