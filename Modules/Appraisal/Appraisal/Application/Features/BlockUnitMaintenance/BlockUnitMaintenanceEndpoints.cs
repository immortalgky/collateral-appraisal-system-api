namespace Appraisal.Application.Features.BlockUnitMaintenance;

/// <summary>
/// Block unit maintenance on the appraisal book: overrides and unit sale status.
/// Reads need BLOCK_UNIT_MAINT_VIEW; everything that changes data needs BLOCK_UNIT_MAINT_EDIT. The Excel
/// preview counts as an edit: it exists only to apply an upload.
/// </summary>
public class BlockUnitMaintenanceEndpoints : ICarterModule
{
    private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const long MaxFileSize = 10 * 1024 * 1024; // 10 MB, like the other unit uploads

    public void AddRoutes(IEndpointRouteBuilder app)
    {
        const string root = "/block-unit-maintenance/appraisals";

        app.MapGet($"{root}/by-number/{{appraisalNumber}}", async (
                string appraisalNumber, ISender sender, CancellationToken ct) =>
                Results.Ok(await sender.Send(new GetBlockBookByNumberQuery(appraisalNumber), ct)))
            .WithName("GetBlockUnitBookByNumber")
            .Produces<BlockBookDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Block book with its units, overrides and sale status")
            .WithDescription("404 for an unknown appraisal number; 400 when it is not a Completed block book.")
            .WithTags("BlockUnitMaintenance")
            .RequireAuthorization("BlockUnitMaintenanceView");

        app.MapPut($"{root}/{{appraisalId:guid}}/units", async (
                Guid appraisalId, SaveBlockUnitsRequest request, ISender sender, CancellationToken ct) =>
            {
                await sender.Send(new SaveBlockUnitsCommand(appraisalId, request.Units ?? []), ct);
                return Results.NoContent();
            })
            .WithName("SaveBlockUnits")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Replace the overrides and sale status of the listed units")
            .WithDescription(
                "Override fields are replaced in full; a value equal to the book is stored as null and a unit " +
                "with no override left loses its row. 400 carries one rowErrors entry per problem.")
            .WithTags("BlockUnitMaintenance")
            .RequireAuthorization("BlockUnitMaintenanceEdit");

        app.MapDelete($"{root}/{{appraisalId:guid}}/units/{{projectUnitId:guid}}/override", async (
                Guid appraisalId, Guid projectUnitId, ISender sender, CancellationToken ct) =>
            {
                await sender.Send(new ClearUnitOverrideCommand(appraisalId, projectUnitId), ct);
                return Results.NoContent();
            })
            .WithName("ClearBlockUnitOverride")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Clear one unit's override")
            .WithTags("BlockUnitMaintenance")
            .RequireAuthorization("BlockUnitMaintenanceEdit");

        app.MapGet($"{root}/{{appraisalId:guid}}/excel", async (
                Guid appraisalId, ISender sender, CancellationToken ct) =>
            {
                var file = await sender.Send(new GetBlockUnitsExcelQuery(appraisalId), ct);
                return Results.File(file.Content, XlsxContentType, file.FileName);
            })
            .WithName("DownloadBlockUnitsExcel")
            .Produces(StatusCodes.Status200OK, contentType: XlsxContentType)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Excel template pre-filled with the current effective values")
            .WithTags("BlockUnitMaintenance")
            .RequireAuthorization("BlockUnitMaintenanceView");

        app.MapPost($"{root}/{{appraisalId:guid}}/excel/preview", async (
                Guid appraisalId, IFormFile file, ISender sender, CancellationToken ct) =>
            {
                if (FileProblem(file) is { } problem) return problem;
                using var stream = file.OpenReadStream();
                return Results.Ok(await sender.Send(new PreviewBlockUnitsExcelQuery(appraisalId, stream), ct));
            })
            .WithName("PreviewBlockUnitsExcel")
            .Accepts<IFormFile>("multipart/form-data")
            .Produces<PreviewBlockUnitsExcelResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Dry run of the Excel upload: the changes it would make and its errors")
            .WithTags("BlockUnitMaintenance")
            .RequireAuthorization("BlockUnitMaintenanceEdit")
            .DisableAntiforgery();

        app.MapPost($"{root}/{{appraisalId:guid}}/excel", async (
                Guid appraisalId, IFormFile file, ISender sender, CancellationToken ct) =>
            {
                if (FileProblem(file) is { } problem) return problem;
                using var stream = file.OpenReadStream();
                return Results.Ok(await sender.Send(new ApplyBlockUnitsExcelCommand(appraisalId, stream), ct));
            })
            .WithName("ApplyBlockUnitsExcel")
            .Accepts<IFormFile>("multipart/form-data")
            .Produces<ApplyBlockUnitsExcelResult>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithSummary("Apply the Excel; the whole file is rejected if any row has an error")
            .WithTags("BlockUnitMaintenance")
            .RequireAuthorization("BlockUnitMaintenanceEdit")
            .DisableAntiforgery();

        app.MapGet($"{root}/{{appraisalId:guid}}/units/{{projectUnitId:guid}}/history", async (
                Guid appraisalId, Guid projectUnitId, ISender sender, CancellationToken ct) =>
                Results.Ok(await sender.Send(new GetBlockUnitHistoryQuery(appraisalId, projectUnitId), ct)))
            .WithName("GetBlockUnitHistory")
            .Produces<IReadOnlyList<BlockUnitHistoryDto>>()
            .WithSummary("Change history of one unit, newest first")
            .WithTags("BlockUnitMaintenance")
            .RequireAuthorization("BlockUnitMaintenanceView");
    }

    private static IResult? FileProblem(IFormFile file)
    {
        if (!string.Equals(Path.GetExtension(file.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            return Results.Problem(title: "Invalid file type", detail: "Only .xlsx files are allowed.",
                statusCode: StatusCodes.Status400BadRequest);
        if (file.Length > MaxFileSize)
            return Results.Problem(title: "File too large", detail: "File size must not exceed 10 MB.",
                statusCode: StatusCodes.Status400BadRequest);
        return null;
    }
}
