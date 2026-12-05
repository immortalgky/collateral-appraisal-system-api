using System.Text.RegularExpressions;

namespace Appraisal.Domain.Appraisals;

/// <summary>
/// A custom section the appraiser adds to the book (child of <see cref="AppraisalReportBook"/>).
/// It prints after <see cref="AnchorPartKey"/>, or - when <see cref="ReplacesPartKey"/> is set - replaces that part
/// (then the anchor is the same key). The same sections serve both book formats; Reporting maps the keys to template parts.
/// </summary>
public partial class AppraisalReportSection : Entity<Guid>
{
    public const int MaxTitleLength = 200;
    public const int MaxKeyLength = 40;

    /// <summary>The numbered parts (mirrors Reporting's BookPartKeys.Main): the only anchors an inserted section can print after.</summary>
    public static readonly IReadOnlyList<string> NumberedParts =
        ["intro", "location", "title", "property", "law", "analysis", "valuation", "conclusion", "comparison"];

    /// <summary>The replaceable parts that carry no section number: a replacement of one of these may be untitled (an empty title = a page with no heading).</summary>
    public static readonly IReadOnlyList<string> UnnumberedParts = ["cover", "summary", "appendix", "attach"];

    /// <summary>The parts a section may replace: every part of the book (mirrors Reporting's BookPartKeys.Replaceable): the numbered sections, the cover, the summary, the appendix and the attachments.</summary>
    public static readonly IReadOnlyList<string> ReplaceableParts = [.. NumberedParts, .. UnnumberedParts];

    public const string Portrait = "Portrait";
    public const string Landscape = "Landscape";

    public Guid AppraisalReportBookId { get; private set; }
    public string Title { get; private set; } = default!;
    public string ContentJson { get; private set; } = default!;
    public string AnchorPartKey { get; private set; } = default!;
    public string? ReplacesPartKey { get; private set; }
    public bool StartNewPage { get; private set; } = true;
    public string Orientation { get; private set; } = Portrait;
    public int SortOrder { get; private set; }

    private AppraisalReportSection()
    {
        // For EF Core
    }

    internal static AppraisalReportSection Create(Guid bookId, string title, string contentJson, string? anchorPartKey,
        string? replacesPartKey, bool startNewPage, string orientation, int sortOrder)
    {
        var section = new AppraisalReportSection { Id = Guid.CreateVersion7(), AppraisalReportBookId = bookId, SortOrder = sortOrder };
        section.Set(title, contentJson, anchorPartKey, replacesPartKey, startNewPage, orientation);
        return section;
    }

    internal void Set(string title, string contentJson, string? anchorPartKey, string? replacesPartKey,
        bool startNewPage, string orientation)
    {
        // one line: the title is written into the book's "<!-- KEY: key|number|flags|title -->" marker, and a heading line break (Shift+Enter) reaches us as "\n"
        title = BlankRuns().Replace(title ?? string.Empty, " ").Trim();
        if (title.Length > MaxTitleLength)
            throw new DomainException($"Section title must be at most {MaxTitleLength} characters.");
        if (orientation is not (Portrait or Landscape))
            throw new DomainException($"Orientation must be '{Portrait}' or '{Landscape}'.");

        if (replacesPartKey is not null && !ReplaceableParts.Contains(replacesPartKey))
            throw new DomainException($"ReplacesPartKey must be one of: {string.Join(", ", ReplaceableParts)}.");

        // An empty title is a page with no heading and no number: an insertion, or a replacement of a part that has no number. A numbered part keeps its heading.
        if (title.Length == 0 && replacesPartKey is not null && !UnnumberedParts.Contains(replacesPartKey))
            throw new DomainException($"Section title is required when replacing '{replacesPartKey}'.");

        // A replacement sits where the part it replaces sits, so the anchor is implied.
        anchorPartKey ??= replacesPartKey;
        CheckAnchor(anchorPartKey, replacesPartKey);

        ReportSectionContent.Validate(contentJson);

        Title = title;
        ContentJson = contentJson;
        AnchorPartKey = anchorPartKey!;
        ReplacesPartKey = replacesPartKey;
        StartNewPage = startNewPage;
        Orientation = orientation;
    }

    internal void MoveTo(string? anchorPartKey, int sortOrder)
    {
        CheckAnchor(anchorPartKey, ReplacesPartKey);
        AnchorPartKey = anchorPartKey!;
        SortOrder = sortOrder;
    }

    [GeneratedRegex(@"[\s\p{Cc}]+")]
    private static partial Regex BlankRuns();

    private static void CheckAnchor(string? anchorPartKey, string? replacesPartKey)
    {
        // a replacement's anchor is the part it replaces; an inserted section prints after a numbered part, any other key would silently print at the end
        if (replacesPartKey is not null)
        {
            if (anchorPartKey != replacesPartKey)
                throw new DomainException("A replacement section's anchor must be the part it replaces.");
        }
        else if (anchorPartKey is null || !NumberedParts.Contains(anchorPartKey))
            throw new DomainException($"AnchorPartKey must be one of: {string.Join(", ", NumberedParts)}.");
    }
}
