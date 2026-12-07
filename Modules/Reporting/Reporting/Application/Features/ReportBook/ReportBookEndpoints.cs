using Microsoft.EntityFrameworkCore;
using Reporting.Application.CustomSections;
using Reporting.Application.Models;
using Reporting.Application.Providers.Sections;
using Reporting.Application.Services;
using Reporting.Data;

namespace Reporting.Application.Features.ReportBook;

/// <summary>
/// The report-book editor's read side (custom report-book sections, the writes live in the Appraisal module):
///   GET  /appraisals/{id}/report-book/outline           the book's parts in print order with their page numbers
///   GET  /appraisals/{id}/report-book/parts/{key}/html  one part as a standalone html page (current data), for the live preview; ?seed=true: the start of a hand-written section
///   GET  /appraisals/{id}/report-book/values            the values the book prints, for the editor's value picker
/// Auth: login-only like the other report preview endpoints (GET /reports/...); no permission policy per project convention.
/// </summary>
public sealed class ReportBookEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("/appraisals/{appraisalId:guid}/report-book/outline", GetOutlineAsync)
            .RequireAuthorization()
            .WithTags("Reports")
            .WithName("GetReportBookOutline")
            .WithSummary("The report book's parts in print order, with page numbers from the last generated preview")
            .Produces<BookOutline>()
            .Produces(404);

        app.MapGet("/appraisals/{appraisalId:guid}/report-book/parts/{key}/html", GetPartHtmlAsync)
            .RequireAuthorization()
            .WithTags("Reports")
            .WithName("GetReportBookPartHtml")
            .WithSummary("One part of the book (by its stable key) as a standalone html page from current data, for the editor's live preview")
            .Produces(200, contentType: "text/html")
            .Produces(404);

        app.MapGet("/appraisals/{appraisalId:guid}/report-book/values", GetValuesAsync)
            .RequireAuthorization()
            .WithTags("Reports")
            .WithName("GetReportBookValues")
            .WithSummary("The values the book prints (customer, report number, deed numbers, value …) for the value picker")
            .Produces<IReadOnlyList<BookValue>>()
            .Produces(404);
    }

    private sealed class BookHead
    {
        public Guid Id { get; init; }
        public string? ReportFormat { get; init; }
        public string? HiddenPartKeys { get; init; }
    }

    private static async Task<IResult> GetOutlineAsync(
        Guid appraisalId,
        ISqlConnectionFactory connectionFactory,
        ReportingDbContext dbContext,
        ReportGenerationService reportService,
        CancellationToken ct)
    {
        string? format;
        IReadOnlyList<string> hiddenParts;
        IReadOnlyList<CustomSection> sections;
        string? appendixState;
        using (var connection = connectionFactory.CreateNewConnection())
        {
            var head = await connection.QueryFirstOrDefaultAsync<BookHead>(new CommandDefinition(
                """
                SELECT a.Id, rb.ReportFormat, rb.HiddenPartKeys
                FROM appraisal.Appraisals a
                LEFT JOIN appraisal.AppraisalReportBooks rb ON rb.AppraisalId = a.Id
                WHERE a.Id = @AppraisalId AND a.IsDeleted = 0
                """, new { AppraisalId = appraisalId }, cancellationToken: ct));
            if (head is null)
                return Results.NotFound(new { error = $"Appraisal '{appraisalId}' not found." });
            format = head.ReportFormat;
            hiddenParts = BookOutlineBuilder.SplitKeys(head.HiddenPartKeys);
            sections = await CustomSectionLoader.LoadAsync(connection, appraisalId, withBody: false, ct);
            // the appendix's groups, photos per row and files decide its pages as much as the sections do (two small selects, the book's own loader)
            appendixState = (await AppendixSectionLoader.LoadAsync(connection, appraisalId, ct)).Section?.StateHash;
        }

        // the last preview of this appraisal's book and the outline stored next to it
        var entityId = appraisalId.ToString();
        var recent = await dbContext.ReportJobs.AsNoTracking()
            .Where(j => j.ReportTypeKey == "appraisal-book" && j.EntityId == entityId && j.Status == ReportJobStatus.Completed && j.StoragePath != null)
            .OrderByDescending(j => j.CompletedAt)
            .Select(j => new { j.Id, j.StoragePath })
            .Take(5)
            .ToListAsync(ct);
        // the newest preview whose PDF is still there (an artifact the cleanup removed, or one written on another node, is no preview)
        var preview = BookOutlineStore.LatestExisting(recent.Select(j => (j.Id, j.StoragePath)), File.Exists);
        var stored = await BookOutlineStore.TryReadAsync(preview?.Path, ct);

        // the structure is made now (HTML only, no browser): the fields a part prints blank follow the data, which the fingerprint does not cover
        var structure = (await reportService.BuildOutlineStructureAsync(entityId, ct)).Outline;

        // sections and format unchanged since that preview, and the same parts in the same state: the stored pages are still true, so only they are taken over
        if (stored is not null && stored.Fingerprint == BookOutlineBuilder.Fingerprint(format, sections, appendixState, hiddenParts)
            && BookOutlineBuilder.WithPagesOf(structure, stored.Outline) is { } withPages)
            return Results.Ok(withPages with { PreviewJobId = preview?.Id });

        // otherwise the old pages no longer match it, so they are left out
        return Results.Ok(structure with { GeneratedAt = stored?.Outline.GeneratedAt, PagesStale = stored is not null, PreviewJobId = preview?.Id });
    }

    // a stable key: a system part ("location"), "custom:{guid}" or an appendix group ("appendix-group:{guid}")
    private static readonly System.Text.RegularExpressions.Regex PartKey = new("^[a-z0-9:-]{1,80}$", System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    [System.Diagnostics.CodeAnalysis.SuppressMessage("SonarQube", "S7039:Content Security Policy should be strict",
        Justification =
            "The policy is already locked down: sandbox (no scripts, forms, popups or same-origin access), default-src 'none', and only data: images and fonts. " +
            "'unsafe-inline' is limited to style-src because the book's own html carries inline styles (page layout, TipTap colours and sizes); the page runs no script and loads nothing from anywhere.")]
    internal static async Task<IResult> GetPartHtmlAsync(
        Guid appraisalId,
        string key,
        ISqlConnectionFactory connectionFactory,
        ReportGenerationService reportService,
        HttpContext http,
        CancellationToken ct,
        bool seed = false)
    {
        if (!PartKey.IsMatch(key))
            return Results.NotFound(new { error = $"The book has no part '{key}'." });

        using (var connection = connectionFactory.CreateNewConnection())
        {
            var found = await connection.QueryFirstOrDefaultAsync<Guid?>(new CommandDefinition(
                "SELECT Id FROM appraisal.Appraisals WHERE Id = @AppraisalId AND IsDeleted = 0", new { AppraisalId = appraisalId }, cancellationToken: ct));
            if (found is null)
                return Results.NotFound(new { error = $"Appraisal '{appraisalId}' not found." });
        }

        var html = await reportService.RenderBookPartHtmlAsync(appraisalId.ToString(), key, ct, seed);
        if (html is null)
            return Results.NotFound(new { error = $"The book has no part '{key}'." });

        // the page is a document of its own for a sandboxed frame: if it is opened directly it still runs nothing and loads nothing from anywhere
        http.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; img-src data:; style-src 'unsafe-inline'; font-src data:";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.CacheControl = "no-store";
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static async Task<IResult> GetValuesAsync(
        Guid appraisalId,
        IReportRegistry registry,
        CancellationToken ct)
    {
        var registration = registry.TryGet("appraisal-book");
        if (registration is null || !registration.IsEnabled)
            return Results.NotFound(new { error = "Report type 'appraisal-book' not found." });
        try
        {
            return Results.Ok(BookValues.From((AppraisalSummaryModel)await registration.Provider.GetModelAsync(appraisalId.ToString(), ct)));
        }
        catch (NotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
    }
}
