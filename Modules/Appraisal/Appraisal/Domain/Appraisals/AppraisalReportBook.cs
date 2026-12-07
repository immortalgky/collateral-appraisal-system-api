namespace Appraisal.Domain.Appraisals;

/// <summary>
/// The settings of an appraisal's book (one row per appraisal, unique index): the layout (<see cref="ReportFormat"/>) and the custom sections.
/// The intro page is not stored: the book prints the system's own text, and an appraiser who wants other words replaces it with a section.
/// </summary>
public class AppraisalReportBook : Entity<Guid>
{
    public Guid AppraisalId { get; private set; }

    /// <summary>Book layout, <see cref="ReportFormats"/>. No row means Full. Locked by the endpoint once the appraisal is closed.</summary>
    public string ReportFormat { get; private set; } = ReportFormats.Full;

    public const int MaxHiddenPartKeysLength = 400;

    /// <summary>The most custom sections one book holds.</summary>
    public const int MaxSections = 50;

    /// <summary>The parts the book leaves out, comma separated in print order (one nullable column); null = none. Use <see cref="HiddenParts"/>.</summary>
    public string? HiddenPartKeys { get; private set; }

    /// <summary>The keys of the parts the book does not print (see <see cref="HidePart"/>).</summary>
    public IReadOnlyList<string> HiddenParts => HiddenPartKeys is { Length: > 0 } keys ? keys.Split(',') : [];

    private readonly List<AppraisalReportSection> _sections = [];

    /// <summary>Custom sections the appraiser added. Print position = anchor part, then SortOrder.</summary>
    public IReadOnlyList<AppraisalReportSection> Sections => _sections.AsReadOnly();

    private AppraisalReportBook()
    {
        // For EF Core
    }

    public static AppraisalReportBook Create(Guid appraisalId) => new()
    {
        Id = Guid.CreateVersion7(),
        AppraisalId = appraisalId
    };

    public void SetReportFormat(string format)
    {
        if (!ReportFormats.IsValid(format))
            throw new ArgumentOutOfRangeException(nameof(format), $"ReportFormat must be '{ReportFormats.Full}' or '{ReportFormats.Short}'.");
        ReportFormat = format;
    }

    /// <summary>
    /// Leaves a part out of the book (and takes it out of the numbering and the contents). Only a part a section can replace can be hidden: the numbered sections, the cover,
    /// the summary, the appendix and the attachments. A part that has a replacement cannot be hidden (delete the replacement first). Hiding twice is fine.
    /// </summary>
    public void HidePart(string key)
    {
        CheckPartKey(key);
        if (_sections.Any(s => s.ReplacesPartKey == key))
            throw new ConflictException($"The '{key}' part has a replacement section: delete it before hiding the part.", "PART_HAS_REPLACEMENT");
        SetHidden(HiddenParts.Append(key));
    }

    /// <summary>Prints a hidden part again. Showing a part that is not hidden is fine.</summary>
    public void ShowPart(string key)
    {
        CheckPartKey(key);
        SetHidden(HiddenParts.Where(k => k != key));
    }

    private static void CheckPartKey(string key)
    {
        if (!AppraisalReportSection.ReplaceableParts.Contains(key))
            throw new DomainException($"A part to hide must be one of: {string.Join(", ", AppraisalReportSection.ReplaceableParts)}.");
    }

    // in the print order of the parts, so the stored text does not depend on the order they were hidden in
    private void SetHidden(IEnumerable<string> keys)
    {
        var ordered = keys.Distinct().OrderBy(k => AppraisalReportSection.ReplaceableParts.ToList().IndexOf(k)).ToList();
        HiddenPartKeys = ordered.Count == 0 ? null : string.Join(',', ordered);
    }

    public AppraisalReportSection AddSection(string title, string contentJson, string? anchorPartKey,
        string? replacesPartKey, bool startNewPage = true, string orientation = AppraisalReportSection.Portrait)
    {
        EnsureSingleReplacement(replacesPartKey, exceptId: null);
        EnsureNotHidden(replacesPartKey);
        var anchor = anchorPartKey ?? replacesPartKey;
        var next = _sections.Where(s => s.AnchorPartKey == anchor).Select(s => s.SortOrder).DefaultIfEmpty(-1).Max() + 1;

        var section = AppraisalReportSection.Create(Id, title, contentJson, anchorPartKey, replacesPartKey,
            startNewPage, orientation, next);
        // last, so a body that can never be saved is refused for that reason first
        if (_sections.Count >= MaxSections)
            throw new ConflictException($"A book holds at most {MaxSections} custom sections: delete one before adding another.", "TOO_MANY_SECTIONS");
        _sections.Add(section);
        return section;
    }

    public void UpdateSection(Guid sectionId, string title, string contentJson, string? anchorPartKey,
        string? replacesPartKey, bool startNewPage, string orientation)
    {
        var section = Find(sectionId);
        EnsureSingleReplacement(replacesPartKey, exceptId: sectionId);
        EnsureNotHidden(replacesPartKey);
        section.Set(title, contentJson, anchorPartKey, replacesPartKey, startNewPage, orientation);
    }

    public void RemoveSection(Guid sectionId) => _sections.Remove(Find(sectionId));

    /// <summary>Moves sections to a new anchor / position. Ids not listed keep their place; a replacement cannot leave its part.</summary>
    public void ReorderSections(IReadOnlyList<(Guid Id, string AnchorPartKey, int SortOrder)> order)
    {
        if (order.Select(o => o.Id).Distinct().Count() != order.Count)
            throw new DomainException("A section appears more than once in the order.");
        foreach (var o in order)
            Find(o.Id).MoveTo(o.AnchorPartKey, o.SortOrder);
    }

    private AppraisalReportSection Find(Guid sectionId) =>
        _sections.FirstOrDefault(s => s.Id == sectionId)
        ?? throw new NotFoundException("Report section", sectionId);

    private void EnsureNotHidden(string? replacesPartKey)
    {
        if (replacesPartKey is not null && HiddenParts.Contains(replacesPartKey))
            throw new ConflictException($"The '{replacesPartKey}' part is hidden: show it before replacing it.", "PART_HIDDEN");
    }

    private void EnsureSingleReplacement(string? replacesPartKey, Guid? exceptId)
    {
        if (replacesPartKey is not null && _sections.Any(s => s.ReplacesPartKey == replacesPartKey && s.Id != exceptId))
            throw new ConflictException($"The '{replacesPartKey}' part already has a replacement section.", "DUPLICATE_REPLACEMENT");
    }
}
