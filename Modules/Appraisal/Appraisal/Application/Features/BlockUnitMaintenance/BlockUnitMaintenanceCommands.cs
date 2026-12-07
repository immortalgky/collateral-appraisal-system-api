namespace Appraisal.Application.Features.BlockUnitMaintenance;

// ----- Save from the screen -----

public record SaveBlockUnitsCommand(Guid AppraisalId, IReadOnlyList<SaveBlockUnitItem> Units)
    : ICommand, ITransactionalCommand<IAppraisalUnitOfWork>;

public class SaveBlockUnitsCommandHandler(
    BlockUnitBookReader reader,
    BlockUnitChangeWriter writer,
    ILogger<SaveBlockUnitsCommandHandler> logger) : ICommandHandler<SaveBlockUnitsCommand>
{
    public async Task<Unit> Handle(SaveBlockUnitsCommand command, CancellationToken cancellationToken)
    {
        if (command.Units.Count > BlockUnitExcel.MaxRows)
            throw new BadRequestException($"Too many units. Maximum allowed is {BlockUnitExcel.MaxRows}.");

        var book = await reader.GetByIdAsync(command.AppraisalId, cancellationToken);
        var isCondo = book.ProjectType == ProjectType.Condo.Code;

        // A null Override keeps the unit's current override, the way a null Sale leaves the sale alone.
        var currentOverride = book.Units.GroupBy(u => u.ProjectUnitId).ToDictionary(g => g.Key, g => g.First().Override);
        var edits = command.Units
            .Select(u => new UnitEdit(
                u.ProjectUnitId,
                u.Override ?? currentOverride.GetValueOrDefault(u.ProjectUnitId, UnitValues.Empty),
                u.Sale))
            .ToList();
        var plan = BlockUnitEditPlanner.Plan(isCondo, book.Units, edits);
        if (plan.Errors.Count > 0)
            throw new BulkUploadParseException([.. plan.Errors.Select(e => new { row = e.Row, message = e.Message })]);

        await writer.WriteAsync(command.AppraisalId, plan.Plans, BlockUnitChangeWriter.SourceScreen, cancellationToken);

        logger.LogInformation(
            "Block unit maintenance: {Units} unit(s), {Fields} field change(s) saved for appraisal {AppraisalId}.",
            plan.Plans.Count, plan.Plans.Sum(p => p.Changes.Count), command.AppraisalId);
        return Unit.Value;
    }
}

// ----- Clear one unit's override -----

public record ClearUnitOverrideCommand(Guid AppraisalId, Guid ProjectUnitId)
    : ICommand, ITransactionalCommand<IAppraisalUnitOfWork>;

public class ClearUnitOverrideCommandHandler(
    BlockUnitBookReader reader,
    BlockUnitChangeWriter writer) : ICommandHandler<ClearUnitOverrideCommand>
{
    public async Task<Unit> Handle(ClearUnitOverrideCommand command, CancellationToken cancellationToken)
    {
        var book = await reader.GetByIdAsync(command.AppraisalId, cancellationToken);
        if (book.Units.All(u => u.ProjectUnitId != command.ProjectUnitId))
            throw new NotFoundException("Unit", command.ProjectUnitId);

        var isCondo = book.ProjectType == ProjectType.Condo.Code;
        // Empty override + no sale change: the planner turns it into "drop the override row".
        var plan = BlockUnitEditPlanner.Plan(isCondo, book.Units,
            [new UnitEdit(command.ProjectUnitId, UnitValues.Empty, null)]);

        // Restoring the book key can collide with a unit already overridden to it.
        if (plan.Errors.Count > 0)
            throw new BulkUploadParseException([.. plan.Errors.Select(e => new { row = e.Row, message = e.Message })]);

        await writer.WriteAsync(command.AppraisalId, plan.Plans, BlockUnitChangeWriter.SourceClear, cancellationToken);
        return Unit.Value;
    }
}

// ----- Apply the Excel -----

public record ApplyBlockUnitsExcelCommand(Guid AppraisalId, Stream File)
    : ICommand<ApplyBlockUnitsExcelResult>, ITransactionalCommand<IAppraisalUnitOfWork>;

public class ApplyBlockUnitsExcelCommandHandler(
    BlockUnitBookReader reader,
    BlockUnitChangeWriter writer,
    ILogger<ApplyBlockUnitsExcelCommandHandler> logger)
    : ICommandHandler<ApplyBlockUnitsExcelCommand, ApplyBlockUnitsExcelResult>
{
    public async Task<ApplyBlockUnitsExcelResult> Handle(
        ApplyBlockUnitsExcelCommand command, CancellationToken cancellationToken)
    {
        var book = await reader.GetByIdAsync(command.AppraisalId, cancellationToken);

        // Re-parsed here rather than trusting the preview: the file, or the book, may have changed since.
        var (plan, errors) = BlockUnitExcel.ReadAndPlan(command.File, book);
        if (errors.Count > 0)
            throw new BulkUploadParseException([.. errors.Select(e => new { row = e.Row, message = e.Message })]);

        await writer.WriteAsync(command.AppraisalId, plan.Plans, BlockUnitChangeWriter.SourceUpload, cancellationToken);

        var fields = plan.Plans.Sum(p => p.Changes.Count);
        logger.LogInformation(
            "Block unit maintenance: Excel applied to appraisal {AppraisalId}, {Units} unit(s), {Fields} field change(s).",
            command.AppraisalId, plan.Plans.Count, fields);
        return new ApplyBlockUnitsExcelResult(plan.Plans.Count, fields);
    }
}
