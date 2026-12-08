namespace Appraisal.Application.Features.Appraisals.GetAppraisalLineage;

/// <summary>
/// The Appraisal Lineage of <see cref="SelectedAppraisalId"/>: every appraisal linked to it through
/// Previous Appraisal links, in both directions and across the block / unit boundary. Edges are implied by
/// <see cref="AppraisalLineageNodeDto.ParentId"/>; the client lays the canvas out.
/// </summary>
public record GetAppraisalLineageResult(
    Guid SelectedAppraisalId,
    bool Truncated,
    IReadOnlyList<AppraisalLineageNodeDto> Nodes);

/// <summary>
/// One appraisal in the lineage. <see cref="AppraisalId"/> is null only for a Legacy Book.
/// <see cref="ParentId"/> is the parent after deleted appraisals are skipped, so it can differ from the
/// stored PrevAppraisalId. A null <see cref="ParentId"/> marks a top node; when a Legacy Book node is present
/// (<see cref="IsLegacyBook"/>), it is the parent of every top node. Inspection numbering is NOT derived from a
/// lineage: <see cref="InspectionNumber"/> is the stored value. <see cref="CompletedAt"/> is the committee approval
/// date, often weeks after <see cref="AppraisalDate"/>; null until approved, on a cancelled appraisal and on a
/// Legacy Book (the old system gives no approval date).
/// </summary>
public record AppraisalLineageNodeDto(
    Guid? AppraisalId,
    Guid? ParentId,
    string? AppraisalNumber,
    string? Status,
    string? AppraisalType,
    string? Purpose,
    int? InspectionNumber,
    DateTime? AppraisalDate,
    decimal? AppraisalValue,
    bool ValueWithheld,
    bool IsLegacyBook,
    DateTime? CreatedAt,
    string? CancelReason,
    DateTime? CompletedAt);
