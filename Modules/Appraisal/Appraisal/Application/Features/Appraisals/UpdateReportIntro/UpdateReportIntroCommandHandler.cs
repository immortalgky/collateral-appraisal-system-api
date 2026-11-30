using Appraisal.Domain.Appraisals;
using Appraisal.Infrastructure;
using Shared.CQRS;

namespace Appraisal.Application.Features.Appraisals.UpdateReportIntro;

public class UpdateReportIntroCommandHandler(AppraisalDbContext dbContext)
    : ICommandHandler<UpdateReportIntroCommand, UpdateReportIntroResult>
{
    public async Task<UpdateReportIntroResult> Handle(UpdateReportIntroCommand command, CancellationToken cancellationToken)
    {
        if (!await dbContext.Appraisals.AnyAsync(a => a.Id == command.AppraisalId, cancellationToken))
            throw new AppraisalNotFoundException(command.AppraisalId);

        var intro = await dbContext.AppraisalReportIntros
            .FirstOrDefaultAsync(i => i.AppraisalId == command.AppraisalId, cancellationToken);

        if (intro is null)
        {
            intro = AppraisalReportIntro.Create(command.AppraisalId);
            dbContext.AppraisalReportIntros.Add(intro);
        }

        intro.Update(command.Assignment, command.ValuationPurpose, command.PropertyCharacteristics);

        await dbContext.SaveChangesAsync(cancellationToken);

        return new UpdateReportIntroResult(intro.Assignment, intro.ValuationPurpose, intro.PropertyCharacteristics);
    }
}
