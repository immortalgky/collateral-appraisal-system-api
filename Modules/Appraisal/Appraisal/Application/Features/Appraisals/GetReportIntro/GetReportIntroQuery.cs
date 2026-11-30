using Shared.CQRS;

namespace Appraisal.Application.Features.Appraisals.GetReportIntro;

/// <summary>Query for the stored report intro texts (1.1, 1.2, 1.4) of an appraisal.</summary>
public record GetReportIntroQuery(Guid AppraisalId) : IQuery<GetReportIntroResult>;
