using Shared.CQRS;

namespace Appraisal.Application.Features.Appraisals.GetReportBook;

/// <summary>Query for the stored book settings (format and intro texts) of an appraisal.</summary>
public record GetReportBookQuery(Guid AppraisalId) : IQuery<GetReportBookResult>;
