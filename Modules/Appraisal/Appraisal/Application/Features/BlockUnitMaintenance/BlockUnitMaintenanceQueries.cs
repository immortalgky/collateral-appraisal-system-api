using Dapper;

namespace Appraisal.Application.Features.BlockUnitMaintenance;

// ----- Book + units by appraisal number -----

public record GetBlockBookByNumberQuery(string AppraisalNumber) : IQuery<BlockBookDto>;

public class GetBlockBookByNumberQueryHandler(BlockUnitBookReader reader)
    : IQueryHandler<GetBlockBookByNumberQuery, BlockBookDto>
{
    public Task<BlockBookDto> Handle(GetBlockBookByNumberQuery query, CancellationToken cancellationToken) =>
        reader.GetByNumberAsync(query.AppraisalNumber.Trim(), cancellationToken);
}

// ----- Excel template -----

public record BlockUnitsExcelFile(byte[] Content, string FileName);

public record GetBlockUnitsExcelQuery(Guid AppraisalId) : IQuery<BlockUnitsExcelFile>;

public class GetBlockUnitsExcelQueryHandler(BlockUnitBookReader reader)
    : IQueryHandler<GetBlockUnitsExcelQuery, BlockUnitsExcelFile>
{
    public async Task<BlockUnitsExcelFile> Handle(GetBlockUnitsExcelQuery query, CancellationToken cancellationToken)
    {
        var book = await reader.GetByIdAsync(query.AppraisalId, cancellationToken);
        var isCondo = book.ProjectType == ProjectType.Condo.Code;
        return new BlockUnitsExcelFile(
            BlockUnitExcel.BuildTemplate(isCondo, book.Units, book.AppraisalNumber), $"block-units-{book.AppraisalNumber}.xlsx");
    }
}

// ----- Excel preview (dry run) -----

public record PreviewBlockUnitsExcelQuery(Guid AppraisalId, Stream File) : IQuery<PreviewBlockUnitsExcelResult>;

public class PreviewBlockUnitsExcelQueryHandler(BlockUnitBookReader reader)
    : IQueryHandler<PreviewBlockUnitsExcelQuery, PreviewBlockUnitsExcelResult>
{
    public async Task<PreviewBlockUnitsExcelResult> Handle(
        PreviewBlockUnitsExcelQuery query, CancellationToken cancellationToken)
    {
        var book = await reader.GetByIdAsync(query.AppraisalId, cancellationToken);
        var isCondo = book.ProjectType == ProjectType.Condo.Code;
        var (plan, errors) = BlockUnitExcel.ReadAndPlan(query.File, book);

        var changes = plan.Plans
            .SelectMany(p => p.Changes.Select(c => new ExcelChangeDto(
                p.Unit.ProjectUnitId, p.Unit.SequenceNumber, BlockUnitEditPlanner.UnitLabel(p.Unit, isCondo),
                c.Field, c.From, c.To)))
            .ToList();

        return new PreviewBlockUnitsExcelResult(changes, [.. errors.Select(e => new ExcelErrorDto(e.Row, e.Message))]);
    }
}

// ----- Per-unit history -----

public record GetBlockUnitHistoryQuery(Guid AppraisalId, Guid ProjectUnitId) : IQuery<IReadOnlyList<BlockUnitHistoryDto>>;

public class GetBlockUnitHistoryQueryHandler(ISqlConnectionFactory connectionFactory)
    : IQueryHandler<GetBlockUnitHistoryQuery, IReadOnlyList<BlockUnitHistoryDto>>
{
    public async Task<IReadOnlyList<BlockUnitHistoryDto>> Handle(
        GetBlockUnitHistoryQuery query, CancellationToken cancellationToken)
    {
        using var connection = connectionFactory.GetOpenConnection();

        // Column order matches BlockUnitHistoryDto (Dapper maps positional records by order).
        var rows = await connection.QueryAsync<BlockUnitHistoryDto>(new CommandDefinition(
            """
            SELECT Field, OldValue, NewValue, ChangedBy, ChangedOn, Source
            FROM appraisal.ProjectUnitChangeHistory
            WHERE AppraisalId = @AppraisalId AND ProjectUnitId = @ProjectUnitId
            ORDER BY ChangedOn DESC, Field
            """,
            new { query.AppraisalId, query.ProjectUnitId },
            cancellationToken: cancellationToken));

        return rows.ToList();
    }
}
