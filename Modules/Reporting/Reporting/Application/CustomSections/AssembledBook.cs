namespace Reporting.Application.CustomSections;

/// <summary>Where one keyed part of the book landed in the assembled PDF.</summary>
/// <param name="PageApproximate">The section was continued on another part's page: the page is that part's first page, the section may start further down.</param>
public sealed record BookPartPlacement(Services.BookPartMeta Meta, string? PageLabel, int? StartPage, int? PageCount, bool PageApproximate);

/// <summary>The assembled book: the PDF, the keyed parts in print order and the number of pages of the PDF.</summary>
public sealed record AssembledBook(byte[] Pdf, IReadOnlyList<BookPartPlacement> Parts, int TotalPages);
