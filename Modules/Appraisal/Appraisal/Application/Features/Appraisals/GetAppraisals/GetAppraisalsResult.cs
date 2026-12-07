using Appraisal.Application.Features.Appraisals.Shared;
using Shared.Pagination;

namespace Appraisal.Application.Features.Appraisals.GetAppraisals;

/// <summary>
/// Result of getting all Appraisals
/// </summary>
public record GetAppraisalsResult(PaginatedResult<AppraisalDto> Result, AppraisalFacets? Facets = null);

/// <summary>
/// DTO for Appraisal list item
/// </summary>
public record AppraisalDto
{
    // Core Fields
    public Guid Id { get; init; }
    public string? AppraisalNumber { get; init; }
    public Guid RequestId { get; init; }
    public string? RequestNumber { get; init; }
    public string Status { get; init; } = null!;
    public string AppraisalType { get; init; } = null!;
    public int? InspectionNumber { get; init; }
    public string Priority { get; init; } = null!;
    public bool IsPma { get; init; }
    public bool IsSuspended { get; init; }
    public string? Purpose { get; init; }
    public string? Channel { get; init; }
    public string? BankingSegment { get; init; }
    public decimal? FacilityLimit { get; init; }
    public string? RequestedBy { get; init; }
    public DateTime? RequestedAt { get; init; }
    public int? SLAHours { get; init; }
    public DateTime? SLADueDate { get; init; }
    public string? SLAStatus { get; init; }
    public int PropertyCount { get; init; }

    /// <summary>Distinct property type codes on this appraisal, comma-joined (e.g. "B, L, LB").</summary>
    public string? PropertyTypes { get; init; }
    public DateTime? CreatedAt { get; init; }
    public decimal? AppraisalValue { get; init; }

    // Assignment Info (from latest active assignment — stores username like "P5229")
    public string? AssigneeUserId { get; init; }
    public string? AssigneeCompanyId { get; init; }
    public string? AssignmentType { get; init; }
    public string? AssignmentStatus { get; init; }
    public DateTime? AssignedDate { get; init; }
    public string? CompanyName { get; init; }
    /// <summary>Thai name; null when the company has none. The client picks by its own locale.</summary>
    public string? CompanyNameLocal { get; init; }

    // Customer Info
    public string? CustomerName { get; init; }

    /// <summary>
    /// How many customers the request carries. <see cref="CustomerName"/> is only one of them —
    /// the view takes a TOP 1 — while the customer search matches ANY of them, so a row can
    /// legitimately answer a search for a name it does not display. The list shows "+N" off this.
    /// </summary>
    public int CustomerCount { get; init; }

    // Location Info (from first property's land detail)
    public string? Province { get; init; }
    public string? District { get; init; }
    public string? SubDistrict { get; init; }

    // Appointment
    public DateTime? AppointmentDateTime { get; init; }

    // Columns the view has always returned but the DTO used to drop on the floor. Adding them
    // costs nothing at query time — the page already does SELECT * and Dapper binds by name.
    // The view must never REORDER columns, and may only gain them at the END: RCAS001/002/004/
    // 008/009/010 bind SELECT * from their own reporting views to positional records. Those views
    // name every column they take from this one (none selects v.*), so an appended column never
    // reaches them — a reordered or inserted one could, through any future v.*.

    /// <summary>Groups appraisals raised together; null for a standalone one.</summary>
    public string? GroupTag { get; init; }

    /// <summary>SLAHours expressed in 8-hour working days, computed by the view.</summary>
    public decimal? SLABusinessDays { get; init; }

    /// <summary>
    /// The bank's own appraiser following up an External assignment. AssigneeUserId is only
    /// populated for Internal ones, so without this an external row can only show the company —
    /// not which member of staff is accountable for it.
    /// </summary>
    public string? InternalAppraiserId { get; init; }

    /// <summary>
    /// <b>Always null today.</b> The column exists on the view and on AppraisalAssignment, but
    /// nothing ever writes it — every assignment path sets only InternalAppraiserId, and
    /// AppraisalAssignment.InternalAppraiserName has no setter (unlike ExternalAppraiserName,
    /// which SetExternalAppraiser populates). Confirmed against the database: 0 of 105,491
    /// assignments carry a value. Resolve the display name from InternalAppraiserId instead until
    /// an assignment path starts writing this.
    /// </summary>
    public string? InternalAppraiserName { get; init; }
    public string? ExternalAppraiserId { get; init; }
    public string? ExternalAppraiserName { get; init; }

    /// <summary>First-submission timestamp — the SLA end-point.</summary>
    public DateTime? SubmittedAt { get; init; }

    /// <summary>
    /// Display name ("First Last") of <see cref="AssigneeUserId"/>, resolved by the view from
    /// auth.AspNetUsers. Null for External work (no AssigneeUserId) and for a code with no user row.
    /// </summary>
    public string? AssigneeName { get; init; }

    /// <summary>User code of the request's requestor (RM), e.g. "P5229" — the value the
    /// <c>requestor</c> filter matches.</summary>
    public string? RequestorCode { get; init; }

    /// <summary>Requestor's name as the request recorded it.</summary>
    public string? RequestorName { get; init; }

    /// <summary>
    /// The appraisal (valuation) date: ValuationDate (re-derived from the latest appointment on every
    /// pricing save). Null until a valuation date exists; no CompletedAt fallback.
    /// </summary>
    public DateTime? AppraisalDate { get; init; }

    // SLA Computed
    public int? ElapsedHours { get; init; }
    public int? RemainingHours { get; init; }

    /// <summary>
    /// The most recent <c>Finalized</c> Quotation Request that has a number and that this appraisal was
    /// ever attached to.
    /// Populated only by GET /appraisals/eligible-for-quotation; null on every other endpoint.
    /// </summary>
    public string? PreviouslyQuotedNumber { get; init; }

    /// <summary>
    /// Why this row answers the all-fields <c>search</c>: every field that matched, ordered by rank
    /// band (document, customer, property), then field name, then value. That is a stable order,
    /// not a measure of how exact each match is. The search reaches columns the list never shows (a
    /// previous appraisal number, a title deed), so without this a row can be in the result with no
    /// visible reason. Null when there is no <c>search</c> (the pinned single-field filters need no
    /// explanation) and on every endpoint other than GET /appraisals. Empty in the rare case the row
    /// changed between the page query and the match query.
    /// </summary>
    public IReadOnlyList<SearchMatch>? MatchedOn { get; init; }

    public string? PrevAppraisalNumber { get; init; }

    /// <summary>
    /// Only with <c>groupByMatch=true</c> on an all-fields search, else null. The group this row is
    /// listed under: the key of the highest-priority field that matched (the <c>matchedOn</c> field
    /// keys, with every address field folded into <c>address</c>). See
    /// <see cref="AppraisalSearchPredicate.GroupOrder"/> for the priority order.
    /// </summary>
    public string? MatchGroup { get; init; }

    /// <summary>Appraisals in <see cref="MatchGroup"/> across the whole result, not just this page. Null unless grouped.</summary>
    public int? MatchGroupCount { get; init; }

    /// <summary>
    /// True when this group's first row is on an earlier page, so the page opens mid-group. Reliable
    /// for the first group on the page, which is the only one that can be a continuation. Null unless grouped.
    /// </summary>
    public bool? MatchGroupContinued { get; init; }
}

/// <summary>
/// <b>No longer produced.</b> <c>GetAppraisalsResult.Facets</c> is always <c>null</c>; this record
/// is kept only so the response shape does not change for a client still reading the property.
///
/// Status counts used to be computed here. They were dropped because the chip row that displayed
/// them was removed from the client, and the count is expensive in a way the page is not: it
/// GROUP BYs the whole matching set, so it cannot stop at one page. See the remarks in
/// GetAppraisalsQueryHandler for the measurements.
///
/// If a facet is ever needed again, add it as an opt-in dimension (<c>?groupBy=</c>, the way
/// <c>/tasks/me/group-counts</c> does it) rather than computing one on every list request.
/// </summary>
public record AppraisalFacets
{
    /// <summary>Always empty — see the remarks on <see cref="AppraisalFacets"/>.</summary>
    public List<FacetItem> Status { get; init; } = [];

    /// <summary>Always empty — see the remarks on <see cref="AppraisalFacets"/>.</summary>
    public List<FacetItem> SlaStatus { get; init; } = [];

    /// <summary>Always empty — see the remarks on <see cref="AppraisalFacets"/>.</summary>
    public List<FacetItem> Priority { get; init; } = [];

    /// <summary>Always empty — see the remarks on <see cref="AppraisalFacets"/>.</summary>
    public List<FacetItem> AppraisalType { get; init; } = [];

    /// <summary>Always empty — see the remarks on <see cref="AppraisalFacets"/>.</summary>
    public List<FacetItem> AssignmentType { get; init; } = [];
}

public record FacetItem(string Value, int Count);
