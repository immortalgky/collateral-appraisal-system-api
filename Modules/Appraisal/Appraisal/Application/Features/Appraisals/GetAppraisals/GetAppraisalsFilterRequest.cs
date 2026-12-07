namespace Appraisal.Application.Features.Appraisals.GetAppraisals;

/// <summary>
/// Filter request for GetAppraisals query.
/// Supports text search, multi-value filters, date ranges, geographic, and sorting.
/// </summary>
public record GetAppraisalsFilterRequest(
    // Text search (matches AppraisalNumber or CustomerName)
    string? Search = null,

    // Exact / multi-value filters (comma-separated for IN)
    string? Status = null,
    string? Priority = null,
    string? AppraisalType = null,
    string? SlaStatus = null,
    string? AssignmentType = null,

    // Assignment filters (AssigneeUserId stores username like "P5229", not a GUID)
    string? AssigneeUserId = null,
    string? AssigneeCompanyId = null,

    // Request metadata
    string? Channel = null,
    string? BankingSegment = null,
    bool? IsPma = null,

    // Geographic
    string? Province = null,
    string? District = null,

    // Date ranges
    DateTime? CreatedFrom = null,
    DateTime? CreatedTo = null,
    DateTime? SlaDueDateFrom = null,
    DateTime? SlaDueDateTo = null,
    DateTime? AssignedDateFrom = null,
    DateTime? AssignedDateTo = null,
    DateTime? AppointmentDateFrom = null,
    DateTime? AppointmentDateTo = null,

    // Sorting
    string? SortBy = null,
    string? SortDir = null
)
{
    // Additive fields set via init setters. All of these are bound by the list and export
    // endpoints; CustomerName / AppraisalNumber / RequestNumber back the search-field selector,
    // which lets a caller search one column instead of OR-ing three.
    public string? CustomerName { get; init; }
    public string? AppraisalNumber { get; init; }

    /// <summary>Matches request.Requests.RequestNumber; needs the view (it is a joined column).</summary>
    public string? RequestNumber { get; init; }
    public string? Purpose { get; init; }

    // Matches appraisals having at least one property of the given type(s); comma-separated for IN.
    public string? PropertyType { get; init; }
    public string? SubDistrict { get; init; }

    /// <summary>
    /// The request's requestor (RM) user code(s), e.g. "P5229"; comma-separated for IN. Matched on
    /// request.Requests.Requestor — who asked for the appraisal, not who keyed the request.
    /// </summary>
    public string? Requestor { get; init; }
    public DateTime? RequestedAtFrom { get; init; }
    public DateTime? RequestedAtTo { get; init; }

    /// <summary>Range on the view's AppraisalDate (valuation date); needs the view.</summary>
    public DateTime? AppraisalDateFrom { get; init; }
    public DateTime? AppraisalDateTo { get; init; }

    /// <summary>
    /// Group the all-fields <see cref="Search"/> result by the highest-priority field that matched.
    /// Ignored unless <see cref="Search"/> is a non-empty term; false leaves the list exactly as it was.
    /// </summary>
    public bool GroupByMatch { get; init; }
}
