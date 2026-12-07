namespace Reporting.Application.CustomSections;

/// <summary>
/// One custom section of the report book (appraisal.AppraisalReportSections) as the book template sees it. The loader fills the stored
/// columns and <see cref="Html"/>; the template's layout step adds <c>placed</c> (the system key it prints at), <c>is_rep</c> (it replaces that
/// system part) and <c>number</c> — see book-main-layout.
/// </summary>
public sealed class CustomSection
{
    public Guid Id { get; init; }
    public string Title { get; init; } = string.Empty;
    public string AnchorKey { get; init; } = string.Empty;
    public string? ReplacesKey { get; init; }
    public bool StartNewPage { get; init; } = true;
    public string Orientation { get; init; } = "Portrait";
    public int SortOrder { get; init; }

    /// <summary>The rendered body (see <see cref="TipTapHtmlRenderer"/>); null when only the structure was loaded.</summary>
    public RawHtml? Html { get; init; }

    /// <summary>
    /// The content's title line (its first node, a level-1 heading) carries <c>hideTitle: true</c>: the template then does not print "N. Title" in the body.
    /// The section keeps its number, its contents line and its outline item; only the printed heading is left out.
    /// </summary>
    public bool HideHeading { get; init; }

    /// <summary>The template's part id (the contents line asks for its page with it).</summary>
    public string PartId => "c" + Id.ToString("N");

    /// <summary>The outline key of this section.</summary>
    public string Key => BookPartKeys.CustomPrefix + Id.ToString("D");

    public bool IsLandscape => string.Equals(Orientation, "Landscape", StringComparison.OrdinalIgnoreCase);
}
