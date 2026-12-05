using Appraisal.Application.Features.Appraisals.GetReportBook;
using Appraisal.Application.Features.Appraisals.UpdateReportFormat;
using Appraisal.Domain.Appraisals;
using Appraisal.Domain.Appraisals.Exceptions;
using Appraisal.Infrastructure;
using Appraisal.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Shared.Data.Interceptors;
using Shared.Identity;
using Shared.Time;
using AppraisalAggregate = Appraisal.Domain.Appraisals.Appraisal;

namespace Appraisal.Tests.Application.Features;

/// <summary>The book's stored settings (format) and the 404s of its read side; the intro text is no longer stored.</summary>
public class ReportBookTests
{
    private readonly AppraisalDbContext _db;
    private AppraisalReportBookRepository Books => new(_db);

    public ReportBookTests()
    {
        // The audit columns are required; production fills them in an interceptor, so the test does too.
        var clock = Substitute.For<IDateTimeProvider>();
        clock.ApplicationNow.Returns(new DateTime(2026, 11, 29, 10, 0, 0));
        var user = Substitute.For<ICurrentUserService>();
        user.UserCode.Returns("EMP042");
        _db = new AppraisalDbContext(new DbContextOptionsBuilder<AppraisalDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new AuditableEntityInterceptor(clock, user))
            .Options);
    }

    private async Task<Guid> GivenAppraisalAsync()
    {
        var appraisal = AppraisalAggregate.Create(Guid.NewGuid(), "New", "Normal", new DateTime(2026, 1, 1));
        _db.Appraisals.Add(appraisal);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return appraisal.Id;
    }

    private Task SetFormatAsync(Guid id, string format) =>
        new UpdateReportFormatCommandHandler(Books).Handle(new UpdateReportFormatCommand(id, format), TestContext.Current.CancellationToken);

    [Fact]
    public async Task Get_returns_Full_and_no_sections_when_nothing_is_saved()
    {
        var id = await GivenAppraisalAsync();

        var result = await new GetReportBookQueryHandler(_db).Handle(new GetReportBookQuery(id), TestContext.Current.CancellationToken);

        Assert.Equal(("Full", 0), (result.ReportFormat, result.Sections.Count));
    }

    [Fact]
    public async Task Report_format_is_stored_on_the_one_row_of_the_book_and_read_back()
    {
        var id = await GivenAppraisalAsync();

        await SetFormatAsync(id, "Short");
        await SetFormatAsync(id, "Short");

        Assert.Equal(1, await _db.AppraisalReportBooks.CountAsync(b => b.AppraisalId == id, TestContext.Current.CancellationToken));
        var read = await new GetReportBookQueryHandler(_db).Handle(new GetReportBookQuery(id), TestContext.Current.CancellationToken);
        Assert.Equal("Short", read.ReportFormat);
    }

    [Fact]
    public async Task Report_format_creates_the_row_when_none_exists_and_404s_for_an_unknown_appraisal()
    {
        var id = await GivenAppraisalAsync();
        await new UpdateReportFormatCommandHandler(Books).Handle(new UpdateReportFormatCommand(id, "Short"), TestContext.Current.CancellationToken);
        Assert.Equal("Short", (await _db.AppraisalReportBooks.SingleAsync(b => b.AppraisalId == id, TestContext.Current.CancellationToken)).ReportFormat);

        await Assert.ThrowsAsync<AppraisalNotFoundException>(() =>
            new UpdateReportFormatCommandHandler(Books).Handle(new UpdateReportFormatCommand(Guid.NewGuid(), "Short"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("Full", true)]
    [InlineData("Short", true)]
    [InlineData("short", false)]
    [InlineData("", false)]
    public void The_format_validator_accepts_only_Full_or_Short(string format, bool valid)
    {
        Assert.Equal(valid, new UpdateReportFormatCommandValidator().Validate(new UpdateReportFormatCommand(Guid.NewGuid(), format)).IsValid);
        if (!valid) Assert.Throws<ArgumentOutOfRangeException>(() => AppraisalReportBook.Create(Guid.NewGuid()).SetReportFormat(format));
    }

    [Fact]
    public async Task An_unknown_appraisal_is_a_404_for_both_get_and_the_format_update()
    {
        var unknown = Guid.NewGuid();

        await Assert.ThrowsAsync<AppraisalNotFoundException>(() =>
            new GetReportBookQueryHandler(_db).Handle(new GetReportBookQuery(unknown), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<AppraisalNotFoundException>(() => SetFormatAsync(unknown, "Short"));
    }
}
