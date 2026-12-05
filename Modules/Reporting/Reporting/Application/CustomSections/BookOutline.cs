using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Reporting.Application.Services;

namespace Reporting.Application.CustomSections;

/// <summary>One line of the book's outline (GET /appraisals/{id}/report-book/outline), in print order.</summary>
/// <param name="Key">A system key ("location", "property", "appendix" …) or "custom:{sectionId}".</param>
/// <param name="Kind">"system" | "custom".</param>
/// <param name="Number">The section number it prints; null for the appendix / attachments and for a skipped part.</param>
/// <param name="PageLabel">The printed page label of its first page ("5"); null before any preview, for a skipped part, or when the pages are stale.</param>
/// <param name="StartPage">1-based page of the PDF it starts on.</param>
/// <param name="Status">"printed" | "skipped" (not in this book, or a replacement the book type ignores) | "replaced" (a custom section stands in for it).</param>
/// <param name="PageApproximate">A section that continues another part's page reports that part's first page.</param>
public sealed record BookOutlineItem(
    string Key, string Kind, Guid? SectionId, string Title, int? Number, string? PageLabel, int? StartPage, int? PageCount,
    string Status, Guid? ReplacedBySectionId, bool Replaceable, bool Insertable, bool PageApproximate)
{
    /// <summary>The labels of the fields a printed system part prints as "-" (no data), distinct, in print order; current without a preview. Fields printed without a label cannot be named and are not listed. Null for any other item and in an outline stored before this existed.</summary>
    public IReadOnlyList<string>? Blanks { get; init; }
}

/// <param name="GeneratedAt">When the preview the pages come from was made; null when there was none.</param>
/// <param name="PagesStale">Sections changed since that preview: the structure is current, the page columns are empty until the next preview.</param>
/// <param name="PreviewJobId">The report job whose PDF is the last preview (GET /reports/jobs/{id}/download); set by the outline endpoint, null when there is none.</param>
public sealed record BookOutline(DateTime? GeneratedAt, string Format, int? TotalPages, bool PagesStale, IReadOnlyList<BookOutlineItem> Items, Guid? PreviewJobId = null)
{
    /// <summary>
    /// The page range of each appendix / attachment group that prints (images and/or PDFs), in print order, apart from <see cref="Items"/>.
    /// Always listed; its page fields are null in the same cases as the items' (no preview, or <see cref="PagesStale"/>). A Photos-tab topic has no
    /// appendix row, so it is listed by its topic id (see <see cref="BookAppendixGroup"/>.Kind); a group of a legacy-layout book is not listed. A sidecar stored before this existed reads as empty.
    /// </summary>
    public IReadOnlyList<BookAppendixGroup> AppendixGroups { get; init; } = [];
}

/// <summary>One appendix group's pages; the range covers its image pages and its merged PDF pages.</summary>
/// <param name="Kind">"appendix" (a formal group: <paramref name="AppendixId"/> is AppraisalAppendix.Id = AppraisalAppendixDto.id, <paramref name="TopicId"/> null) or
/// "photoTopic" (a Photos-tab topic: <paramref name="TopicId"/> is PhotoTopics.Id = PhotoTopicDto.id of GET /appraisals/{id}/photo-topics, <paramref name="AppendixId"/> null).</param>
/// <param name="Title">The group's heading as printed (the type's Thai name or the topic's name); null when it has none.</param>
/// <param name="PageLabel">The printed label of its first page; <paramref name="EndPageLabel"/> of its last (equal for one page).</param>
public sealed record BookAppendixGroup(string Kind, Guid? AppendixId, Guid? TopicId, string? Title, int? StartPage, int? PageCount, string? PageLabel, string? EndPageLabel);

/// <summary>What is stored next to a generated preview PDF: the outline and the fingerprint of the sections it was made from.</summary>
public sealed record StoredBookOutline(string Fingerprint, BookOutline Outline);

/// <summary>Builds the outline from the keyed parts of the rendered book (and, after assembly, their pages).</summary>
public static class BookOutlineBuilder
{
    private static readonly string[] MainBodyTypes = ["standard", "condo", "machine"];

    // the book types that have an appendix part (the others, the legacy layouts, print theirs without a key and never list it)
    private static readonly string[] AppendixBodyTypes = ["standard", "condo", "machine", "construction", "block"];

    /// <summary>The keyed parts of a rendered (not yet assembled) book, with no pages: the outline's cheap path.</summary>
    public static IReadOnlyList<BookPartPlacement> PlacementsOf(IEnumerable<RenderSegment> segments)
    {
        var placements = new List<BookPartPlacement>();
        foreach (var segment in segments)
        {
            if (segment is AttachmentSlotSegment { Group: { } group })
                placements.Add(new BookPartPlacement(group, null, null, null, false));
            if (segment is not HtmlSegment { Part: { } part })
                continue;
            if (part.Meta is { } meta)
                placements.Add(new BookPartPlacement(meta, null, null, null, false));
            foreach (var merged in part.Merged ?? [])
                placements.Add(new BookPartPlacement(merged, null, null, null, true));
        }
        return placements;
    }

    /// <summary>The keys of the stored comma separated list (appraisal.AppraisalReportBooks.HiddenPartKeys); empty for null.</summary>
    public static IReadOnlyList<string> SplitKeys(string? keys) =>
        keys is { Length: > 0 } ? keys.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];

    public static BookOutline Build(
        IReadOnlyList<BookPartPlacement> parts, string? bodyType, string? bookFormat, IReadOnlyList<CustomSection> sections, int? totalPages = null, DateTime? generatedAt = null, IReadOnlyList<string>? hiddenParts = null)
    {
        var isMain = MainBodyTypes.Contains(bodyType);
        // only the numbered flow takes an inserted section (the other books print theirs at the end), never the front matter, the appendix or the attachments
        bool CanInsertAfter(string key) => isMain && key is not (BookPartKeys.Appendix or BookPartKeys.Attachments or BookPartKeys.Cover or BookPartKeys.Summary);
        // only the numbered books honour a hidden part, as they do a replacement
        var hidden = isMain ? hiddenParts ?? [] : [];
        var items = new List<BookOutlineItem>();
        var printed = new HashSet<string>();
        var replaced = new Dictionary<string, (Guid Id, int? Number)>();
        var groups = new Dictionary<string, List<BookPartPlacement>>();   // insertion order = print order (never removed from)

        foreach (var p in parts)
        {
            var m = p.Meta;
            if (m.Key.StartsWith(BookPartKeys.AppendixGroupPrefix, StringComparison.Ordinal) || m.Key.StartsWith(BookPartKeys.PhotoTopicPrefix, StringComparison.Ordinal))
            {
                groups[m.Key] = groups.TryGetValue(m.Key, out var pieces) ? [.. pieces, p] : [p];
                continue;
            }
            if (m.Key.StartsWith(BookPartKeys.CustomPrefix, StringComparison.Ordinal) && Guid.TryParse(m.Key[BookPartKeys.CustomPrefix.Length..], out var sectionId))
            {
                if (m.Replaces is { } target)
                    replaced[target] = (sectionId, m.Number);
                items.Add(new BookOutlineItem(m.Key, "custom", sectionId, m.Title, m.Number, p.PageLabel, p.StartPage, p.PageCount, "printed", null, false, false, p.PageApproximate));
            }
            else
            {
                printed.Add(m.Key);
                items.Add(new BookOutlineItem(m.Key, "system", null, m.Title, m.Number, p.PageLabel, p.StartPage, p.PageCount, "printed", null,
                    isMain && BookPartKeys.Replaceable.Contains(m.Key), CanInsertAfter(m.Key), false)
                {
                    Blanks = m.Blanks ?? [],
                });
            }
        }

        // a replaced system part is listed (not printed) right before the section that stands in for it
        foreach (var (key, by) in replaced)
        {
            var at = items.FindIndex(i => i.SectionId == by.Id);
            items.Insert(Math.Max(at, 0), new BookOutlineItem(key, "system", null, BookPartKeys.Titles.GetValueOrDefault(key, key), by.Number, null, null, null,
                "replaced", by.Id, true, CanInsertAfter(key), false));
            printed.Add(key);
        }

        // the parts of the numbered flow this book does not have (no law records, no title documents in a machinery book …)
        if (isMain)
        {
            var anchors = sections.ToDictionary(s => s.Id, s => s.AnchorKey);
            string? previous = null;
            foreach (var key in BookPartKeys.Main)
            {
                if (!printed.Contains(key))
                {
                    // after the previous part and the sections that print right after it (its replacement and the ones anchored at it)
                    // with no part before it (the intro), after the front matter (cover, summary)
                    var at = items.FindLastIndex(i => i.Kind == "system" && (previous is null ? i.Key is BookPartKeys.Cover or BookPartKeys.Summary : i.Key == previous));
                    var anchor = at >= 0 ? items[at].Key : null;
                    while (at >= 0 && at + 1 < items.Count && items[at + 1] is { Kind: "custom", SectionId: { } id } && anchors.GetValueOrDefault(id) == anchor)
                        at++;
                    items.Insert(at + 1, new BookOutlineItem(key, "system", null, BookPartKeys.Titles[key], null, null, null, null,
                        hidden.Contains(key) ? "hidden" : "skipped", null, false, false, false));
                }
                previous = key;
            }

            // a hidden part outside the numbered flow: the cover and the summary lead the list, the appendix and the attachments close it
            foreach (var key in new[] { BookPartKeys.Cover, BookPartKeys.Summary, BookPartKeys.Appendix, BookPartKeys.Attachments })
            {
                if (!hidden.Contains(key) || printed.Contains(key))
                    continue;
                var item = new BookOutlineItem(key, "system", null, BookPartKeys.Titles[key], null, null, null, null, "hidden", null, false, false, false);
                if (key is BookPartKeys.Cover)
                    items.Insert(0, item);
                else if (key is BookPartKeys.Summary)
                    items.Insert(items.FindIndex(i => i.Key == BookPartKeys.Cover) + 1, item);
                else
                    items.Add(item);
            }
        }

        // The appendix is where documents are uploaded, so its row is always there: a book that prints nothing of it lists it as skipped (before the attachments, when they are listed)
        if (AppendixBodyTypes.Contains(bodyType) && !printed.Contains(BookPartKeys.Appendix) && !hidden.Contains(BookPartKeys.Appendix))
        {
            var empty = new BookOutlineItem(BookPartKeys.Appendix, "system", null, BookPartKeys.Titles[BookPartKeys.Appendix], null, null, null, null,
                "skipped", null, isMain && BookPartKeys.Replaceable.Contains(BookPartKeys.Appendix), false, false);
            var attach = items.FindIndex(i => i.Kind == "system" && i.Key == BookPartKeys.Attachments);
            items.Insert(attach < 0 ? items.Count : attach, empty);
        }

        // a section the book did not print at all (a replacement in a block / construction book, where replacements are ignored)
        foreach (var s in sections.Where(s => !items.Any(i => i.SectionId == s.Id)))
            items.Add(new BookOutlineItem(s.Key, "custom", s.Id, s.Title, null, null, null, null, "skipped", null, false, false, false));

        return new BookOutline(generatedAt, string.Equals(bookFormat, "short", StringComparison.OrdinalIgnoreCase) ? "Short" : "Full", totalPages, false, items)
        {
            AppendixGroups = [.. groups.Select(g => GroupRange(g.Key, g.Value)).OfType<BookAppendixGroup>()]
        };
    }

    /// <summary>
    /// A freshly built structure with the page columns of a stored outline, when that outline lists the same items in the same order and state; null when it does not
    /// (the pages would not belong to these parts). Everything else, the fields a part prints blank included, is the fresh structure's: data changes do not touch the fingerprint.
    /// </summary>
    public static BookOutline? WithPagesOf(BookOutline fresh, BookOutline stored)
    {
        if (!fresh.Items.Select(i => (i.Key, i.Status)).SequenceEqual(stored.Items.Select(i => (i.Key, i.Status))))
            return null;
        var items = fresh.Items.Zip(stored.Items, (f, s) => f with { PageLabel = s.PageLabel, StartPage = s.StartPage, PageCount = s.PageCount, PageApproximate = s.PageApproximate });
        return fresh with { GeneratedAt = stored.GeneratedAt, TotalPages = stored.TotalPages, PagesStale = false, Items = [.. items], AppendixGroups = stored.AppendixGroups };
    }

    /// <summary>A group's image part and its merged PDF pages sit one after the other, so its range runs from the first piece's page to the end of the last.</summary>
    private static BookAppendixGroup? GroupRange(string key, List<BookPartPlacement> pieces)
    {
        var isTopic = key.StartsWith(BookPartKeys.PhotoTopicPrefix, StringComparison.Ordinal);
        if (!Guid.TryParse(key[(isTopic ? BookPartKeys.PhotoTopicPrefix : BookPartKeys.AppendixGroupPrefix).Length..], out var id))
            return null;
        var (kind, appendixId, topicId) = isTopic ? ("photoTopic", (Guid?)null, (Guid?)id) : ("appendix", id, null);
        var title = pieces.Select(p => p.Meta.Title).FirstOrDefault(t => !string.IsNullOrEmpty(t));

        var (first, last) = (pieces[0], pieces[^1]);
        if (pieces.Any(p => p.StartPage is null || p.PageCount is null))
            return new BookAppendixGroup(kind, appendixId, topicId, title, null, null, null, null);

        var count = pieces.Sum(p => p.PageCount!.Value);
        // body pages are numbered 1, 2, 3 … without a gap, so the last label counts on from the last piece's first
        var end = int.TryParse(last.PageLabel, out var lastFirst) ? (lastFirst + last.PageCount!.Value - 1).ToString() : null;
        return new BookAppendixGroup(kind, appendixId, topicId, title, first.StartPage, count, first.PageLabel, end);
    }

    /// <summary>
    /// A hash of what decides the outline's structure (the format, the hidden parts and every section's placement, not its text) and the appendix's pagination (<see cref="Models.Sections.AppendixSection.StateHash"/>):
    /// equal = a stored outline still describes the book. A book with no appendix hashes as it did before the appendix was part of it.
    /// </summary>
    public static string Fingerprint(string? bookFormat, IEnumerable<CustomSection> sections, string? appendixState = null, IReadOnlyList<string>? hiddenParts = null)
    {
        var sb = new StringBuilder(string.Equals(bookFormat, "short", StringComparison.OrdinalIgnoreCase) ? "short" : "full");
        foreach (var s in sections)
            sb.Append('\n').Append(s.Id).Append('|').Append(s.AnchorKey).Append('|').Append(s.ReplacesKey).Append('|').Append(s.StartNewPage)
              .Append('|').Append(s.Orientation).Append('|').Append(s.SortOrder).Append('|').Append(s.Title);
        if (appendixState is not null)
            sb.Append("\nappendix:").Append(appendixState);
        if (hiddenParts is { Count: > 0 })
            sb.Append("\nhidden:").Append(string.Join(',', hiddenParts));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}

/// <summary>The outline stored next to a preview PDF: <c>{jobId}.pdf</c> → <c>{jobId}.outline.json</c> (removed with it by the artifact cleanup).</summary>
public static class BookOutlineStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The newest preview whose PDF is still on disk, from candidates newest first; null when none.</summary>
    public static (Guid Id, string Path)? LatestExisting(IEnumerable<(Guid Id, string? Path)> newestFirst, Func<string, bool> exists)
    {
        foreach (var (id, path) in newestFirst)
            if (!string.IsNullOrEmpty(path) && exists(path))
                return (id, path);
        return null;
    }

    public static string PathFor(string pdfPath) => Path.ChangeExtension(pdfPath, ".outline.json");

    public static Task WriteAsync(string pdfPath, StoredBookOutline stored, CancellationToken ct) =>
        File.WriteAllTextAsync(PathFor(pdfPath), JsonSerializer.Serialize(stored, Json), ct);

    /// <summary>Null when there is none or it cannot be read (an old / partial file is just "no stored outline").</summary>
    public static async Task<StoredBookOutline?> TryReadAsync(string? pdfPath, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(pdfPath) || PathFor(pdfPath) is not { } path || !File.Exists(path))
            return null;
        try
        {
            return JsonSerializer.Deserialize<StoredBookOutline>(await File.ReadAllTextAsync(path, ct), Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }
}
