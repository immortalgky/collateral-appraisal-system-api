using Shared.CQRS;

namespace Appraisal.Application.Features.Appraisals.GetAppraisalLineage;

public record GetAppraisalLineageQuery(Guid AppraisalId) : IQuery<GetAppraisalLineageResult>;
