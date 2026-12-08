using Request.Infrastructure.Ocr;
namespace Request.Application.Features.RequestTitles.OcrPreview;

/// <summary>
/// Read title deeds from scans. Like the Excel import this only previews: it takes no request id and saves
/// nothing; the browser shows the result for confirmation and adds the accepted rows to the form.
/// </summary>
public class OcrPreviewEndpoints : ICarterModule
{
    // The whole request: the files plus a 1 MB allowance for the multipart envelope, as the document upload does. Under
    // IIS' maxAllowedContentLength (102 MB, see deploy/README.md) and under FormOptions.MultipartBodyLengthLimit (128 MB).
    private const long MaxRequestBytes = OcrPreviewLimits.MaxTotalBytes + 1024 * 1024;

    // Shown to the user as it is: "The system is reading other users' documents, please try again."
    internal const string BusyDetail = "ระบบกำลังอ่านเอกสารของผู้ใช้อื่นอยู่ กรุณาลองใหม่อีกครั้ง";

    private static readonly string[] AllowedExtensions = [".jpg", ".jpeg", ".png", ".pdf"];

    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost("/requests/titles/ocr-preview",
                async (IFormFileCollection files, ISender sender, CancellationToken cancellationToken) =>
                {
                    if (files.Count == 0)
                        return Problem("No files", "Upload at least one JPG, PNG or PDF file.");
                    if (files.Count > OcrPreviewLimits.MaxFiles)
                        return Problem("Too many files", $"At most {OcrPreviewLimits.MaxFiles} files can be read at once.");

                    if (files.Sum(f => f.Length) > OcrPreviewLimits.MaxTotalBytes)
                        return Problem("Too much data", $"The files add up to more than {OcrPreviewLimits.MaxTotalBytes / (1024 * 1024)} MB.");

                    foreach (var file in files)
                    {
                        if (!AllowedExtensions.Contains(Path.GetExtension(file.FileName), StringComparer.OrdinalIgnoreCase))
                            return Problem("Invalid file type", $"'{Path.GetFileName(file.FileName)}': only JPG, PNG and PDF files are supported.");
                        if (file.Length > OcrPreviewLimits.MaxFileBytes)
                            return Problem("File too large",
                                $"'{Path.GetFileName(file.FileName)}' is larger than {OcrPreviewLimits.MaxFileBytes / (1024 * 1024)} MB.");
                    }

                    // The magic-byte, page-count and size checks that matter run again inside the handler, on the content itself.
                    var uploads = files.Select(f => new OcrUploadFile(Path.GetFileName(f.FileName), f.OpenReadStream)).ToList();
                    try
                    {
                        var result = await sender.Send(new OcrPreviewQuery(uploads), cancellationToken);
                        return Results.Ok(result);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // the user closed the dialog: normal, nothing to log, nobody is listening for the answer
                        return Results.StatusCode(StatusCodes.Status499ClientClosedRequest);
                    }
                    catch (OcrBusyException)
                    {
                        return Results.Problem(title: "Busy", detail: BusyDetail, statusCode: StatusCodes.Status503ServiceUnavailable);
                    }
                })
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxRequestBytes))
            .WithName("PreviewTitleOcr")
            .Accepts<IFormFileCollection>("multipart/form-data")
            .Produces<OcrPreviewResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("RequestTitles")
            .WithSummary("Read title deeds from uploaded images or PDFs and return a preview")
            .WithDescription(
                "Multipart field 'files': up to 10 JPG/PNG/PDF files, 100 MB each and 100 MB in total, 50 pages in total. Nothing is saved. " +
                "Each deed front found comes back in 'deeds' with every field's value, a status " +
                "(Read | CrossChecked | Uncertain | NotFound) and a small image crop of where it was read; " +
                "pages that are not a deed front come back in 'skippedPages' with a reason. " +
                "A field that could not be read is null, never guessed.")
            .DisableAntiforgery()
            .RequireAuthorization();
    }

    private static IResult Problem(string title, string detail)
        => Results.Problem(title: title, detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
